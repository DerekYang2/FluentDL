using System.Text;
using System.Text.Json;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Output;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using FluentDL.Services.Playlists;
using FluentDL.Services.Sources;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FluentDL.Cli;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> Main(string[] args)
    {
        // Capture TTY state and console width BEFORE RunMainAsync redirects Console.Out to stderr.
        var isStdoutRedirected = Console.IsOutputRedirected;
        var detectedWidth = isStdoutRedirected ? null : CliOutputResolver.TryGetConsoleWidth();

        // Switch an interactive Windows console to UTF-8 (CP 65001) while running so raw UTF-8 writes to
        // OpenStandardOutput/Error display middle dots and non-ASCII track titles cleanly instead of CP437 mojibake.
        Encoding? previousOutputEncoding = null;
        Encoding? previousInputEncoding = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (!isStdoutRedirected || !Console.IsErrorRedirected)
                {
                    previousOutputEncoding = Console.OutputEncoding;
                    Console.OutputEncoding = Utf8NoBom;
                }
            }
            catch { }

            try
            {
                if (!Console.IsInputRedirected)
                {
                    previousInputEncoding = Console.InputEncoding;
                    Console.InputEncoding = Utf8NoBom;
                }
            }
            catch { }
        }

        using var ansiScope = ConsoleAnsiScope.EnableIfInteractive(isStdoutRedirected);

        try
        {
            return await RunMainAsync(args, isStdoutRedirected, ansiScope.SupportsAnsi, detectedWidth);
        }
        finally
        {
            if (previousOutputEncoding is not null)
            {
                try { Console.OutputEncoding = previousOutputEncoding; } catch { }
            }
            if (previousInputEncoding is not null)
            {
                try { Console.InputEncoding = previousInputEncoding; } catch { }
            }
        }
    }

    private static async Task<int> RunMainAsync(
        string[] args,
        bool isStdoutRedirected,
        bool supportsAnsi,
        int? detectedWidth)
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
            Console.Error.WriteLine("Run 'fluentdl --help' for usage.");
            return 2;
        }

        var options = parse.Options!;
        if (options.Command == CliCommandKind.Help)
        {
            stdout.WriteLine(CliArguments.HelpText);
            return 0;
        }

        var output = CliOutputResolver.Resolve(
            options,
            isStdoutRedirected,
            supportsAnsi,
            detectedWidth,
            diagnostics: stderr);

        if (options.Command is CliCommandKind.ConfigPath or CliCommandKind.ConfigSet or CliCommandKind.ConfigUnset or CliCommandKind.ConfigShow or CliCommandKind.ConfigModels)
        {
            return await CliConfigCommands.RunAsync(
                options,
                stdout,
                Console.Error,
                openStdin: () => new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true),
                output: output);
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
        PlaylistProtocolWriter? activePlaylistJsonl = null;
        PrettyDownloadSink? activeDownloadSink = null;
        Action<string> writeSingleJson = line =>
        {
            wroteOutput = true;
            stdout.WriteLine(line);
        };

        try
        {
            return options.Command switch
            {
                CliCommandKind.CheckSettings => await RunCheckSettingsAsync(options, output, stdout, Console.Error),
                CliCommandKind.Download => await RunDownloadAsync(options, output, stdout, Console.Error, sink => activeDownloadSink = sink, cts.Token),
                CliCommandKind.Stream => await RunStreamAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.Search => await RunSearchAsync(options, output, writeSingleJson, stdout, Console.Error, cts.Token),
                CliCommandKind.Match => await RunMatchAsync(options, output, writeSingleJson, stdout, Console.Error, cts.Token),
                CliCommandKind.UpdateYtdlp => await RunUpdateYtdlpAsync(options, output, writeSingleJson, stdout, Console.Error, cts.Token),
                CliCommandKind.PlaylistsList => await RunPlaylistsListAsync(options, output, writeSingleJson, stdout, Console.Error, cts.Token),
                CliCommandKind.PlaylistsDebug => await RunPlaylistsDebugAsync(options, stdout, Console.Error, cts.Token),
                CliCommandKind.PlaylistsTracks => await RunPlaylistsTracksAsync(
                    options,
                    output,
                    options.JsonLines ? (activePlaylistJsonl = new PlaylistProtocolWriter(stdout)) : null,
                    writeSingleJson,
                    stdout,
                    Console.Error,
                    cts.Token),
                CliCommandKind.AuthLogin or CliCommandKind.AuthLogout or CliCommandKind.AuthStatus =>
                    await CliAuthCommands.RunAsync(
                        options,
                        stdout,
                        Console.Error,
                        openStdin: () => new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true),
                        output: output,
                        ct: cts.Token),
                _ => 2,
            };
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
        {
            activeDownloadSink?.ClearTransientLine();
            if (output.UsePretty)
                Console.Error.WriteLine(new AnsiStyle(output.UseColor).Yellow("Cancelled."));
            else
                Console.Error.WriteLine("[fluentdl] Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            activeDownloadSink?.ClearTransientLine();
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(Console.Error, ex.Message, output);
                return 1;
            }

            Console.Error.WriteLine($"[fluentdl] Fatal error: {ex.Message}");
            if (options.Command == CliCommandKind.Download)
                new ProtocolWriter(stdout).RunError(ex.Message);
            else if (options.Command == CliCommandKind.Stream && !wroteOutput)
                writeSingleJson(StreamResponse.Miss().ToJson());
            else if (options.Command == CliCommandKind.Search && !wroteOutput)
                writeSingleJson(SearchResponse.Failure(ex.Message).ToJson());
            else if (options.Command == CliCommandKind.Match && !wroteOutput)
                writeSingleJson(MatchResponse.Failure(ex.Message).ToJson());
            else if (options.Command == CliCommandKind.UpdateYtdlp && !wroteOutput)
                writeSingleJson(new UpdateYtdlpReport(Updated: false, AlreadyLatest: false, Path: null, Version: null, Output: ex.Message, Error: ex.Message).ToJson());
            else if (options.Command == CliCommandKind.PlaylistsList && !wroteOutput)
                writeSingleJson(new PlaylistListResponse { Ok = false, Error = ex.Message }.ToJson());
            else if (options.Command == CliCommandKind.PlaylistsTracks)
            {
                if (options.JsonLines)
                {
                    if (activePlaylistJsonl?.TerminalWritten != true)
                        (activePlaylistJsonl ?? new PlaylistProtocolWriter(stdout)).Error(ex.Message);
                }
                else if (!wroteOutput)
                {
                    writeSingleJson(PlaylistTracksResponse.Failure(ex.Message).ToJson());
                }
            }
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunCheckSettingsAsync(
        CliOptions options,
        CliOutputContext output,
        TextWriter stdout,
        TextWriter stderr)
    {
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            var ffmpegAvailable = CliAudioConverter.LocateFfmpegDirectory() is not null;
            var errorReport = new CheckSettingsReport(
                Loaded: false,
                Source: SettingsSourceKinds.None,
                Path: options.SettingsPath ?? Environment.GetEnvironmentVariable(CliConfigStore.SettingsPathEnvironmentVariable),
                Hint: ex.Message,
                Sources: new CheckSettingsSourcesReport(Qobuz: false, Tidal: false, TidalCatalog: false, Deezer: false, Spotify: false, SpotifyUser: false),
                YoutubeAvailable: ffmpegAvailable,
                YoutubeNote: CliSettingsService.YoutubeAvailabilityNote,
                HasDownloadDirectory: false,
                FfmpegAvailable: ffmpegAvailable,
                EnvironmentOverrides: []);
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                stdout.WriteLine(JsonSerializer.Serialize(errorReport, PrettyJsonOptions));
            }
            return 1;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        var report = await settings.BuildCheckReportAsync(converter.IsInitialized);
        if (output.UsePretty)
            PrettyFormatter.WriteCheckSettings(stdout, report, output);
        else
            stdout.WriteLine(JsonSerializer.Serialize(report, PrettyJsonOptions));
        return 0;
    }

    private static async Task<int> RunDownloadAsync(
        CliOptions options,
        CliOutputContext output,
        TextWriter stdout,
        TextWriter stderr,
        Action<PrettyDownloadSink?> registerSink,
        CancellationToken ct)
    {
        PrettyDownloadSink? prettySink = null;
        ProtocolWriter protocol;
        TextWriter diag;
        if (output.UsePretty)
        {
            prettySink = new PrettyDownloadSink(stdout, stderr, output);
            registerSink(prettySink);
            protocol = new ProtocolWriter(prettySink);
            diag = prettySink.WrapDiagnostics(stderr);
        }
        else
        {
            protocol = new ProtocolWriter(stdout);
            diag = stderr;
        }

        void EmitRunError(string message)
        {
            protocol.RunError(message);
            if (!output.UsePretty)
                stderr.WriteLine($"[fluentdl] {message}");
        }

        DownloadBatchPayload? payload = null;
        List<ParsedDownloadUrl>? parsedUrls = null;

        if (options.DownloadUrls is { Count: > 0 })
        {
            parsedUrls = new List<ParsedDownloadUrl>(options.DownloadUrls.Count);
            foreach (var rawUrl in options.DownloadUrls)
            {
                if (!DownloadInputResolver.TryParseUrl(rawUrl, out var parsed, out var urlError) || parsed is null)
                {
                    EmitRunError(urlError ?? $"Unsupported URL '{rawUrl}'.");
                    return 2;
                }
                parsedUrls.Add(parsed);
            }

            if (options.ExplicitSources
                && !options.Sources.Contains(SourceIds.YouTube, StringComparer.OrdinalIgnoreCase)
                && parsedUrls.Any(u => u.Kind == DownloadUrlKind.Track
                    && string.Equals(u.SourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase)))
            {
                EmitRunError("YouTube track URL cannot be downloaded when --sources excludes youtube. Include 'youtube' in --sources or omit --sources.");
                return 2;
            }
        }
        else if (!string.IsNullOrWhiteSpace(options.InputFile))
        {
            try
            {
                payload = await DownloadInputResolver.LoadFromInputFileAsync(options.InputFile, ct);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
            {
                EmitRunError($"Invalid --input file: {ex.Message}");
                return 2;
            }
        }
        else if (DownloadInputResolver.HasTrackMetadataFlags(options))
        {
            payload = DownloadInputResolver.BuildFromMetadataFlags(options);
        }
        else
        {
            if (!Console.IsInputRedirected)
            {
                EmitRunError("Provide a URL, --title/--artist/--isrc, --input <file>, or pipe a JSON batch on stdin. Run 'fluentdl --help' for examples.");
                return 2;
            }

            string stdinJson;
            using (var stdinReader = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                stdinJson = await stdinReader.ReadToEndAsync(ct);
            }

            try
            {
                payload = DownloadBatchPayload.Parse(stdinJson);
            }
            catch (Exception ex)
            {
                EmitRunError($"Invalid stdin JSON: {ex.Message}");
                return 2;
            }
        }

        if (payload is not null && payload.ProtocolVersion != 1)
            diag.WriteLine($"[fluentdl] Warning: unexpected protocolVersion {payload.ProtocolVersion}; proceeding with v1 parser.");

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: diag);
        }
        catch (Exception ex)
        {
            EmitRunError(ex.Message);
            return 1;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        SourceServices.Configure(settings, converter);

        var effectiveSources = DownloadInputResolver.ResolveEffectiveSources(options, parsedUrls);
        var effectiveOptions = ReferenceEquals(effectiveSources, options.Sources)
            ? options
            : options with { Sources = effectiveSources };

        await using var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter);

        if (parsedUrls is not null)
        {
            var linkBackends = FluentDLPlaylistBackendFactory.CreateBackends(serviceProvider);
            var playlistPipeline = new PlaylistPipeline(linkBackends, diag);
            var (expanded, expandError) = await DownloadInputResolver.ExpandUrlsAsync(
                parsedUrls,
                linkBackends,
                playlistPipeline,
                protocol,
                diag,
                ct);
            if (expanded is null || !string.IsNullOrWhiteSpace(expandError))
            {
                EmitRunError(expandError ?? "Could not resolve download URLs.");
                return 1;
            }
            payload = expanded;
        }

        if (payload?.Items is { Count: > 0 })
            protocol.SetBatchItems(payload.Items);

        var outputDirectory = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            effectiveOptions.OutputDirectory,
            payload!.MusicFolders,
            settings);

        var backends = FluentDLBackendFactory.CreateBackends(serviceProvider, effectiveOptions.Sources);
        var metadataTagger = new FallbackMetadataTagger(serviceProvider, diag);
        var pipeline = new DownloadPipeline(backends, settings, protocol, diag, metadataTagger: metadataTagger);

        var exitCode = await pipeline.ExecuteAsync(payload, effectiveOptions, outputDirectory, settings.WarningHint, ct);
        if (exitCode == 0)
            protocol.WriteSummary(effectiveOptions.DryRun);
        return exitCode;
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
            stderr.WriteLine($"[fluentdl] Invalid stdin JSON: {ex.Message}");
            return 2;
        }

        if (request.ProtocolVersion != 1)
            stderr.WriteLine($"[fluentdl] Warning: unexpected protocolVersion {request.ProtocolVersion}; proceeding with v1 parser.");

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl] {ex.Message}");
            writeSingleJson(StreamResponse.Miss().ToJson());
            return 1;
        }

        var configuredYtdlp = await settings.ReadSettingAsync<string>(SettingKeys.YtdlpPath);
        var resolvedYtdlp = YtDlpStreamHelper.LocateYtDlpExecutable(options.YtdlpPath, configuredYtdlp);
        if (!string.IsNullOrWhiteSpace(options.YtdlpPath) && resolvedYtdlp is null)
            stderr.WriteLine($"[fluentdl] Explicit --ytdlp path not found: '{options.YtdlpPath}'.");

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
        CliOutputContext output,
        Action<string> writeSingleJson,
        TextWriter stdout,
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
                var exe = YtDlpStreamHelper.ExecutableName;
                var reason = !string.IsNullOrWhiteSpace(options.YtdlpPath)
                    ? $"{exe} not found at explicit --ytdlp path '{options.YtdlpPath}'."
                    : $"{exe} not found. Pass --ytdlp <path>, run 'fluentdl config set ytdlp-path <path>', set FLUENTDL_YTDLP_PATH, or add {exe} to PATH.";
                if (output.UsePretty)
                {
                    PrettyFormatter.WriteError(stderr, reason, output);
                }
                else
                {
                    stderr.WriteLine($"[fluentdl] {reason}");
                    var missingReport = new UpdateYtdlpReport(
                        Updated: false,
                        AlreadyLatest: false,
                        Path: null,
                        Version: null,
                        Output: reason,
                        Error: reason);
                    writeSingleJson(missingReport.ToJson());
                }
                return 1;
            }

            var result = await YtDlpStreamHelper.UpdateYtDlpAsync(resolvedYtdlp, ct);
            var report = new UpdateYtdlpReport(
                Updated: result.Updated,
                AlreadyLatest: result.AlreadyLatest,
                Path: result.Path,
                Version: result.Version,
                Output: result.Output,
                Error: result.Error);

            if (output.UsePretty)
            {
                if (!result.Succeeded)
                    PrettyFormatter.WriteError(stderr, result.Error ?? result.Output, output);
                else
                    PrettyFormatter.WriteUpdateYtdlp(stdout, report, output);
            }
            else
            {
                if (!result.Succeeded)
                    stderr.WriteLine($"[fluentdl] {result.Error ?? result.Output}");
                writeSingleJson(report.ToJson());
            }
            return result.Succeeded ? 0 : 1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                var errorReport = new UpdateYtdlpReport(
                    Updated: false,
                    AlreadyLatest: false,
                    Path: resolvedYtdlp,
                    Version: null,
                    Output: ex.Message,
                    Error: ex.Message);
                writeSingleJson(errorReport.ToJson());
            }
            return 1;
        }
    }

    private static async Task<int> RunPlaylistsListAsync(
        CliOptions options,
        CliOutputContext output,
        Action<string> writeSingleJson,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                writeSingleJson(new PlaylistListResponse { Ok = false, Error = ex.Message }.ToJson());
            }
            return 1;
        }

        var converter = new CliAudioConverter();
        SourceServices.Configure(settings, converter);

        PlaylistListResponse response;
        await using (var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter))
        {
            var backends = FluentDLPlaylistBackendFactory.CreateBackends(serviceProvider);
            var pipeline = new PlaylistPipeline(backends, stderr);
            response = await pipeline.ListOwnedAsync(options.Sources, settings.WarningHint, ct);
        }

        if (output.UsePretty)
            PrettyFormatter.WritePlaylistsList(stdout, response, output);
        else
            writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> RunPlaylistsDebugAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var result = new Dictionary<string, object?>();
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            result["ok"] = false;
            result["stage"] = "settings";
            result["error"] = ex.Message;
            result["exception"] = DescribeException(ex);
            stdout.WriteLine(JsonSerializer.Serialize(result, PrettyJsonOptions));
            return 1;
        }

        result["settingsSource"] = settings.SourceKind;
        result["settingsPath"] = settings.SourcePath;
        if (!string.IsNullOrWhiteSpace(settings.WarningHint))
            result["settingsWarning"] = settings.WarningHint;

        var converter = new CliAudioConverter();
        SourceServices.Configure(settings, converter);
        await using var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter);
        var spotify = serviceProvider.GetRequiredService<SpotifySource>();
        spotify.SkipWebPlayerFallback = true;

        try
        {
            var connect = await spotify.ConnectAsync();
            result["connect"] = new Dictionary<string, object?>
            {
                ["connected"] = connect.Connected,
                ["message"] = connect.Message,
            };
            result["signedIn"] = spotify.IsSignedInForPlaylists;
            result["userId"] = spotify.UserAccountId;
            if (!spotify.IsSignedInForPlaylists)
            {
                result["ok"] = false;
                result["stage"] = "connect";
                result["error"] = "Spotify playlist sign-in is not active. Run 'fluentdl auth login spotify --settings <path>' first.";
                result["authorizationFailure"] = spotify.LastAuthorizationFailure;
                stdout.WriteLine(JsonSerializer.Serialize(result, PrettyJsonOptions));
                return 1;
            }

            var diagnostic = await spotify.DiagnoseOwnedPlaylistsAsync(ct);
            var dumpDirectory = Path.Combine(
                Path.GetTempPath(),
                "fluentdl-spotify-debug",
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dumpDirectory);
            var pages = new List<Dictionary<string, object?>>();
            for (var i = 0; i < diagnostic.Pages.Count; i++)
            {
                var page = diagnostic.Pages[i];
                var rawFile = Path.Combine(dumpDirectory, $"page-{i:D2}-offset-{page.RequestedOffset}.json");
                await File.WriteAllTextAsync(rawFile, page.RawJson, ct);
                pages.Add(new Dictionary<string, object?>
                {
                    ["requestedOffset"] = page.RequestedOffset,
                    ["responseOffset"] = page.ResponseOffset,
                    ["total"] = page.Total,
                    ["itemCount"] = page.ItemCount,
                    ["nullItems"] = page.NullItems,
                    ["invalidIds"] = page.InvalidIds,
                    ["duplicateIds"] = page.DuplicateIds,
                    ["missingOwners"] = page.MissingOwners,
                    ["ownedItems"] = page.OwnedItems,
                    ["anomalies"] = page.Anomalies,
                    ["rawFile"] = rawFile,
                });
            }

            result["diagnostic"] = new Dictionary<string, object?>
            {
                ["userId"] = diagnostic.UserId,
                ["pageCount"] = diagnostic.PageCount,
                ["returnedItems"] = diagnostic.ReturnedItems,
                ["ownedItems"] = diagnostic.OwnedItems,
                ["anomalies"] = diagnostic.Anomalies,
                ["rawPagesDirectory"] = dumpDirectory,
                ["pages"] = pages,
            };

            try
            {
                var owned = await spotify.GetOwnedPlaylistsAsync(ct);
                result["strictListing"] = new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["count"] = owned.Count,
                    ["playlists"] = owned.Select(playlist => new Dictionary<string, object?>
                    {
                        ["id"] = playlist.Id,
                        ["name"] = playlist.Name,
                        ["url"] = playlist.Url.AbsoluteUri,
                    }).ToArray(),
                };
            }
            catch (Exception ex)
            {
                result["strictListing"] = new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["exception"] = DescribeException(ex),
                };
            }

            result["ok"] = true;
            stdout.WriteLine(JsonSerializer.Serialize(result, PrettyJsonOptions));
            return 0;
        }
        catch (Exception ex)
        {
            result["ok"] = false;
            result["error"] = ex.Message;
            result["exception"] = DescribeException(ex);
            stdout.WriteLine(JsonSerializer.Serialize(result, PrettyJsonOptions));
            return 1;
        }
    }

    private static Dictionary<string, object?> DescribeException(Exception exception)
    {
        var chain = new List<Dictionary<string, object?>>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            chain.Add(new Dictionary<string, object?>
            {
                ["type"] = current.GetType().FullName,
                ["message"] = current.Message,
                ["hResult"] = current.HResult,
                ["source"] = current.Source,
                ["detail"] = current.ToString(),
            });
        }

        return new Dictionary<string, object?>
        {
            ["type"] = exception.GetType().FullName,
            ["message"] = exception.Message,
            ["detail"] = exception.ToString(),
            ["chain"] = chain,
        };
    }

    private static async Task<int> RunPlaylistsTracksAsync(
        CliOptions options,
        CliOutputContext output,
        PlaylistProtocolWriter? jsonlWriter,
        Action<string> writeSingleJson,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var url = options.PlaylistUrl;
        var source = options.PlaylistSource;
        var id = options.PlaylistId;
        var nameHint = options.PlaylistName;

        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(id))
        {
            if (!Console.IsInputRedirected)
            {
                const string msg = "Provide --url <url>, --source <source> --id <id>, or pipe a JSON request on stdin.";
                if (output.UsePretty)
                    PrettyFormatter.WriteError(stderr, msg, output);
                else
                    stderr.WriteLine($"[fluentdl] {msg}");
                return 2;
            }

            string stdinJson;
            using (var stdinReader = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                stdinJson = await stdinReader.ReadToEndAsync(ct);
            }

            PlaylistTracksRequest request;
            try
            {
                request = PlaylistTracksRequest.Parse(stdinJson);
            }
            catch (Exception ex)
            {
                if (output.UsePretty)
                {
                    PrettyFormatter.WriteError(stderr, $"Invalid stdin JSON: {ex.Message}", output);
                }
                else
                {
                    stderr.WriteLine($"[fluentdl] Invalid stdin JSON: {ex.Message}");
                    if (jsonlWriter is not null)
                        jsonlWriter.Error($"Invalid stdin JSON: {ex.Message}");
                    else
                        writeSingleJson(PlaylistTracksResponse.Failure($"Invalid stdin JSON: {ex.Message}").ToJson());
                }
                return 2;
            }

            if (request.ProtocolVersion != 1)
                stderr.WriteLine($"[fluentdl] Warning: unexpected protocolVersion {request.ProtocolVersion}; proceeding with v1 parser.");

            url = request.Url;
            source = request.Source;
            id = request.Id;
            nameHint ??= request.Name;
        }

        var resolution = PlaylistTargetResolver.Resolve(url, source, id, nameHint);
        if (!resolution.IsSuccess)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, resolution.Error!, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {resolution.Error}");
                if (jsonlWriter is not null)
                    jsonlWriter.Error(resolution.Error!);
                else
                    writeSingleJson(PlaylistTracksResponse.Failure(resolution.Error!).ToJson());
            }
            return 2;
        }

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                if (jsonlWriter is not null)
                    jsonlWriter.Error(ex.Message);
                else
                    writeSingleJson(PlaylistTracksResponse.Failure(ex.Message).ToJson());
            }
            return 1;
        }

        var converter = new CliAudioConverter();
        SourceServices.Configure(settings, converter);

        PlaylistReadExecutionResult execution;
        // Dispose serviceProvider BEFORE writing the final JSON line so disposal exceptions
        // cannot append a second JSON object to stdout.
        await using (var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter))
        {
            var backends = FluentDLPlaylistBackendFactory.CreateBackends(serviceProvider);
            var pipeline = new PlaylistPipeline(backends, stderr);
            execution = await pipeline.ReadTracksAsync(resolution.Target!, jsonlWriter, ct);
        }

        if (jsonlWriter is null)
        {
            if (output.UsePretty)
                PrettyFormatter.WritePlaylistsTracks(stdout, execution.Response, output);
            else
                writeSingleJson(execution.Response.ToJson());
        }

        return execution.ExitCode;
    }

    private static async Task<int> RunSearchAsync(
        CliOptions options,
        CliOutputContext output,
        Action<string> writeSingleJson,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                writeSingleJson(SearchResponse.Failure(ex.Message).ToJson());
            }
            return 1;
        }

        var converter = new CliAudioConverter();
        SourceServices.Configure(settings, converter);

        SearchResponse response;
        await using (var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter))
        {
            var backends = FluentDLLookupBackendFactory.CreateBackends(serviceProvider, options.Sources);
            var pipeline = new LookupPipeline(backends, stderr);
            response = await pipeline.SearchAsync(
                options.Query,
                options.Title,
                options.Artist,
                options.Album,
                options.Limit,
                settings.WarningHint,
                ct);
        }

        if (output.UsePretty)
            PrettyFormatter.WriteSearch(stdout, response, output);
        else
            writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> RunMatchAsync(
        CliOptions options,
        CliOutputContext output,
        Action<string> writeSingleJson,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        MatchBatchRequest request;
        var hasFlags = !string.IsNullOrWhiteSpace(options.Title)
            || !string.IsNullOrWhiteSpace(options.Artist)
            || !string.IsNullOrWhiteSpace(options.Album)
            || !string.IsNullOrWhiteSpace(options.Isrc)
            || options.DurationMs is not null;

        if (hasFlags)
        {
            if (string.IsNullOrWhiteSpace(options.Title) && string.IsNullOrWhiteSpace(options.Isrc))
            {
                const string msg = "Provide --title or --isrc when matching via command-line flags.";
                if (output.UsePretty)
                {
                    PrettyFormatter.WriteError(stderr, msg, output);
                }
                else
                {
                    stderr.WriteLine($"[fluentdl] {msg}");
                    writeSingleJson(MatchResponse.Failure(msg).ToJson());
                }
                return 2;
            }

            request = new MatchBatchRequest
            {
                Items =
                [
                    new MatchTrackInput
                    {
                        Title = options.Title?.Trim() ?? string.Empty,
                        Artist = options.Artist,
                        Album = options.Album,
                        Isrc = options.Isrc,
                        DurationMs = options.DurationMs,
                    },
                ],
            };
        }
        else
        {
            if (!Console.IsInputRedirected)
            {
                const string msg = "Provide track flags (--title/--artist/--isrc) or pipe a JSON track/batch payload on stdin.";
                if (output.UsePretty)
                {
                    PrettyFormatter.WriteError(stderr, msg, output);
                }
                else
                {
                    stderr.WriteLine($"[fluentdl] {msg}");
                    writeSingleJson(MatchResponse.Failure(msg).ToJson());
                }
                return 2;
            }

            string stdinJson;
            using (var stdinReader = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                stdinJson = await stdinReader.ReadToEndAsync(ct);
            }

            try
            {
                request = MatchBatchRequest.Parse(stdinJson);
            }
            catch (Exception ex)
            {
                if (output.UsePretty)
                {
                    PrettyFormatter.WriteError(stderr, $"Invalid stdin JSON: {ex.Message}", output);
                }
                else
                {
                    stderr.WriteLine($"[fluentdl] Invalid stdin JSON: {ex.Message}");
                    writeSingleJson(MatchResponse.Failure($"Invalid stdin JSON: {ex.Message}").ToJson());
                }
                return 2;
            }
        }

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            if (output.UsePretty)
            {
                PrettyFormatter.WriteError(stderr, ex.Message, output);
            }
            else
            {
                stderr.WriteLine($"[fluentdl] {ex.Message}");
                writeSingleJson(MatchResponse.Failure(ex.Message).ToJson());
            }
            return 1;
        }

        var converter = new CliAudioConverter();
        SourceServices.Configure(settings, converter);

        MatchResponse response;
        await using (var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter))
        {
            var backends = FluentDLLookupBackendFactory.CreateBackends(serviceProvider, options.Sources);
            var pipeline = new LookupPipeline(backends, stderr);
            response = await pipeline.MatchAsync(request, options.StrictIsrc, settings.WarningHint, ct);
        }

        if (output.UsePretty)
            PrettyFormatter.WriteMatch(stdout, response, output);
        else
            writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }
}
