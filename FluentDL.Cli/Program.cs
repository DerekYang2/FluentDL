using System.Text;
using System.Text.Json;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using Serilog;

namespace FluentDL.Cli;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
    };

    public static async Task<int> Main(string[] args)
    {
        // Capture raw stdout/stderr with UTF-8 (no BOM) and synchronize stderr/Console.Out/Console.Error so
        // third-party libraries can never pollute stdout's strict JSONL stream or interleave stderr writes.
        using var rawStdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom) { AutoFlush = true };
        using var rawStderr = new StreamWriter(Console.OpenStandardError(), Utf8NoBom) { AutoFlush = true };
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        Console.SetError(stderr);
        Console.SetOut(stderr);
        Log.Logger = Serilog.Core.Logger.None;

        var parse = CliArguments.Parse(args);
        if (!parse.IsSuccess)
        {
            Console.Error.WriteLine(parse.Error);
            Console.Error.WriteLine("Run 'fluentdl-cli --help' for usage.");
            return 2;
        }

        var options = parse.Options!;
        if (options.Command == CliCommandKind.Help)
        {
            stdout.WriteLine(CliArguments.HelpText);
            return 0;
        }

        // Best-effort sweep of stale staging and settings-hive directories left behind by killed runs.
        CliTempStorage.SweepStaleDirectories();

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            try { cts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += cancelHandler;

        var wroteOutput = false;
        Action<string> writeSingleJson = line =>
        {
            wroteOutput = true;
            stdout.WriteLine(line);
        };

        try
        {
            return options.Command switch
            {
                CliCommandKind.CheckSettings => await RunCheckSettingsAsync(options, stdout, Console.Error),
                CliCommandKind.WishlistDownload => await RunWishlistDownloadAsync(options, stdout, Console.Error, cts.Token),
                CliCommandKind.Stream => await RunStreamAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.UpdateYtdlp => await RunUpdateYtdlpAsync(options, writeSingleJson, Console.Error, cts.Token),
                _ => 2,
            };
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
        {
            Console.Error.WriteLine("[fluentdl-cli] Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[fluentdl-cli] Fatal error: {ex.Message}");
            if (options.Command == CliCommandKind.WishlistDownload)
                new ProtocolWriter(stdout).RunError(ex.Message);
            else if (options.Command == CliCommandKind.Stream && !wroteOutput)
                writeSingleJson(StreamResponse.Miss().ToJson());
            else if (options.Command == CliCommandKind.UpdateYtdlp && !wroteOutput)
                writeSingleJson(new UpdateYtdlpReport(Updated: false, AlreadyLatest: false, Path: null, Version: null, Output: ex.Message, Error: ex.Message).ToJson());
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunCheckSettingsAsync(CliOptions options, TextWriter stdout, TextWriter stderr)
    {
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            var ffmpegAvailable = CliAudioConverter.LocateFfmpegDirectory() is not null;
            var errorReport = new CheckSettingsReport(
                Loaded: false,
                Source: SettingsSourceKinds.None,
                Path: options.SettingsPath,
                Hint: ex.Message,
                Sources: new CheckSettingsSourcesReport(Qobuz: false, Tidal: false, TidalCatalog: false, Deezer: false),
                YoutubeAvailable: ffmpegAvailable,
                YoutubeNote: CliSettingsService.YoutubeAvailabilityNote,
                HasDownloadDirectory: false,
                FfmpegAvailable: ffmpegAvailable);
            stdout.WriteLine(JsonSerializer.Serialize(errorReport, PrettyJsonOptions));
            return 1;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        var report = await settings.BuildCheckReportAsync(converter.IsInitialized);
        stdout.WriteLine(JsonSerializer.Serialize(report, PrettyJsonOptions));
        return 0;
    }

    private static async Task<int> RunWishlistDownloadAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var protocol = new ProtocolWriter(stdout);

        string stdinJson;
        using (var stdinReader = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true))
        {
            stdinJson = await stdinReader.ReadToEndAsync(ct);
        }

        WishlistInputPayload payload;
        try
        {
            payload = WishlistInputPayload.Parse(stdinJson);
        }
        catch (Exception ex)
        {
            protocol.RunError($"Invalid stdin JSON: {ex.Message}");
            stderr.WriteLine($"[fluentdl-cli] Invalid stdin JSON: {ex.Message}");
            return 2;
        }

        if (payload.ProtocolVersion != 1)
            stderr.WriteLine($"[fluentdl-cli] Warning: unexpected protocolVersion {payload.ProtocolVersion}; proceeding with v1 parser.");

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            protocol.RunError(ex.Message);
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            return 1;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        SourceServices.Configure(settings, converter);

        var outputDirectory = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            options.OutputDirectory,
            payload.MusicFolders,
            settings);

        await using var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter);
        var backends = FluentDLBackendFactory.CreateBackends(serviceProvider, options.Sources);
        var pipeline = new WishlistDownloadPipeline(backends, settings, protocol, stderr);

        return await pipeline.ExecuteAsync(payload, options, outputDirectory, settings.WarningHint, ct);
    }

    private static async Task<int> RunStreamAsync(
        CliOptions options,
        Action<string> writeSingleJson,
        TextWriter stderr,
        CancellationToken ct)
    {
        string stdinJson;
        using (var stdinReader = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true))
        {
            stdinJson = await stdinReader.ReadToEndAsync(ct);
        }

        StreamRequest request;
        try
        {
            request = StreamRequest.Parse(stdinJson);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl-cli] Invalid stdin JSON: {ex.Message}");
            return 2;
        }

        if (request.ProtocolVersion != 1)
            stderr.WriteLine($"[fluentdl-cli] Warning: unexpected protocolVersion {request.ProtocolVersion}; proceeding with v1 parser.");

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            writeSingleJson(StreamResponse.Miss().ToJson());
            return 1;
        }

        var configuredYtdlp = await settings.ReadSettingAsync<string>(SettingKeys.YtdlpPath);
        var resolvedYtdlp = YtDlpStreamHelper.LocateYtDlpExecutable(options.YtdlpPath, configuredYtdlp);
        if (!string.IsNullOrWhiteSpace(options.YtdlpPath) && resolvedYtdlp is null)
            stderr.WriteLine($"[fluentdl-cli] Explicit --ytdlp path not found: '{options.YtdlpPath}'.");

        if (string.Equals(request.Mode?.Trim(), "preview", StringComparison.OrdinalIgnoreCase))
        {
            var previewYtdlp = new YtDlpStreamHelper(resolvedYtdlp, ffmpegDirectory: null, stderr);
            var previewPipeline = new StreamPipeline([], previewYtdlp, stderr);
            var previewExecution = await previewPipeline.ExecuteWithOutcomeAsync(request, options, ct);
            writeSingleJson(previewExecution.Response.ToJson());
            return previewExecution.ExitCode;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        SourceServices.Configure(settings, converter);

        var ytdlpHelper = new YtDlpStreamHelper(resolvedYtdlp, converter.FfmpegDirectory, stderr);

        StreamExecutionResult execution;
        // Dispose serviceProvider BEFORE writing the final JSON response so disposal exceptions
        // can never cause a second JSON line to be appended to stdout.
        await using (var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter))
        {
            var backends = FluentDLBackendFactory.CreateBackends(serviceProvider, options.Sources);
            var pipeline = new StreamPipeline(backends, ytdlpHelper, stderr);
            execution = await pipeline.ExecuteWithOutcomeAsync(request, options, ct, settings.WarningHint);
        }

        writeSingleJson(execution.Response.ToJson());
        return execution.ExitCode;
    }

    private static async Task<int> RunUpdateYtdlpAsync(
        CliOptions options,
        Action<string> writeSingleJson,
        TextWriter stderr,
        CancellationToken ct)
    {
        string? resolvedYtdlp = null;
        try
        {
            var settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
            var configuredYtdlp = await settings.ReadSettingAsync<string>(SettingKeys.YtdlpPath);
            resolvedYtdlp = YtDlpStreamHelper.LocateYtDlpExecutable(options.YtdlpPath, configuredYtdlp);
            if (resolvedYtdlp is null)
            {
                var reason = !string.IsNullOrWhiteSpace(options.YtdlpPath)
                    ? $"yt-dlp.exe not found at explicit --ytdlp path '{options.YtdlpPath}'."
                    : "yt-dlp.exe not found. Pass --ytdlp <path>, configure ytdlp_path in FluentDL, or add yt-dlp.exe to PATH.";
                stderr.WriteLine($"[fluentdl-cli] {reason}");
                var missingReport = new UpdateYtdlpReport(
                    Updated: false,
                    AlreadyLatest: false,
                    Path: null,
                    Version: null,
                    Output: reason,
                    Error: reason);
                writeSingleJson(missingReport.ToJson());
                return 1;
            }

            var result = await YtDlpStreamHelper.UpdateYtDlpAsync(resolvedYtdlp, ct);
            if (!result.Succeeded)
                stderr.WriteLine($"[fluentdl-cli] {result.Error ?? result.Output}");

            var report = new UpdateYtdlpReport(
                Updated: result.Updated,
                AlreadyLatest: result.AlreadyLatest,
                Path: result.Path,
                Version: result.Version,
                Output: result.Output,
                Error: result.Error);
            writeSingleJson(report.ToJson());
            return result.Succeeded ? 0 : 1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            var errorReport = new UpdateYtdlpReport(
                Updated: false,
                AlreadyLatest: false,
                Path: resolvedYtdlp,
                Version: null,
                Output: ex.Message,
                Error: ex.Message);
            writeSingleJson(errorReport.ToJson());
            return 1;
        }
    }
}
