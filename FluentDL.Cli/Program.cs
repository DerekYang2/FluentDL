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
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> Main(string[] args)
    {
        // Switch an interactive Windows console to UTF-8 (CP 65001) while running so raw UTF-8 writes to
        // OpenStandardOutput/Error display middle dots and non-ASCII track titles cleanly instead of CP437 mojibake.
        Encoding? previousOutputEncoding = null;
        Encoding? previousInputEncoding = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (!Console.IsOutputRedirected || !Console.IsErrorRedirected)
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

        try
        {
            return await RunMainAsync(args);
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

    private static async Task<int> RunMainAsync(string[] args)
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

        if (options.Command is CliCommandKind.ConfigPath or CliCommandKind.ConfigSet or CliCommandKind.ConfigUnset or CliCommandKind.ConfigShow or CliCommandKind.ConfigModels)
        {
            return await CliConfigCommands.RunAsync(
                options,
                stdout,
                Console.Error,
                openStdin: () => new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true));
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
                CliCommandKind.Download => await RunDownloadAsync(options, stdout, Console.Error, cts.Token),
                CliCommandKind.Stream => await RunStreamAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.Search => await RunSearchAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.Match => await RunMatchAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.UpdateYtdlp => await RunUpdateYtdlpAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.PlaylistsList => await RunPlaylistsListAsync(options, writeSingleJson, Console.Error, cts.Token),
                CliCommandKind.PlaylistsTracks => await RunPlaylistsTracksAsync(
                    options,
                    options.JsonLines ? (activePlaylistJsonl = new PlaylistProtocolWriter(stdout)) : null,
                    writeSingleJson,
                    Console.Error,
                    cts.Token),
                CliCommandKind.AuthLogin or CliCommandKind.AuthLogout or CliCommandKind.AuthStatus =>
                    await CliAuthCommands.RunAsync(
                        options,
                        stdout,
                        Console.Error,
                        openStdin: () => new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true),
                        ct: cts.Token),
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
                Path: options.SettingsPath ?? Environment.GetEnvironmentVariable(CliConfigStore.SettingsPathEnvironmentVariable),
                Hint: ex.Message,
                Sources: new CheckSettingsSourcesReport(Qobuz: false, Tidal: false, TidalCatalog: false, Deezer: false, Spotify: false, SpotifyUser: false),
                YoutubeAvailable: ffmpegAvailable,
                YoutubeNote: CliSettingsService.YoutubeAvailabilityNote,
                HasDownloadDirectory: false,
                FfmpegAvailable: ffmpegAvailable,
                EnvironmentOverrides: []);
            stdout.WriteLine(JsonSerializer.Serialize(errorReport, PrettyJsonOptions));
            return 1;
        }

        var converter = new CliAudioConverter();
        await converter.InitializeAsync(settings);
        var report = await settings.BuildCheckReportAsync(converter.IsInitialized);
        stdout.WriteLine(JsonSerializer.Serialize(report, PrettyJsonOptions));
        return 0;
    }

    private static async Task<int> RunDownloadAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var protocol = new ProtocolWriter(stdout);

        DownloadBatchPayload? payload = null;
        List<ParsedDownloadUrl>? parsedUrls = null;

        if (options.DownloadUrls is { Count: > 0 })
        {
            parsedUrls = new List<ParsedDownloadUrl>(options.DownloadUrls.Count);
            foreach (var rawUrl in options.DownloadUrls)
            {
                if (!DownloadInputResolver.TryParseUrl(rawUrl, out var parsed, out var urlError) || parsed is null)
                {
                    var message = urlError ?? $"Unsupported URL '{rawUrl}'.";
                    protocol.RunError(message);
                    stderr.WriteLine($"[fluentdl-cli] {message}");
                    return 2;
                }
                parsedUrls.Add(parsed);
            }

            if (options.ExplicitSources
                && !options.Sources.Contains(SourceIds.YouTube, StringComparer.OrdinalIgnoreCase)
                && parsedUrls.Any(u => u.Kind == DownloadUrlKind.Track
                    && string.Equals(u.SourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase)))
            {
                const string message = "YouTube track URL cannot be downloaded when --sources excludes youtube. Include 'youtube' in --sources or omit --sources.";
                protocol.RunError(message);
                stderr.WriteLine($"[fluentdl-cli] {message}");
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
                protocol.RunError($"Invalid --input file: {ex.Message}");
                stderr.WriteLine($"[fluentdl-cli] Invalid --input file: {ex.Message}");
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
                const string message = "Provide a URL, --title/--artist/--isrc, --input <file>, or pipe a JSON batch on stdin. Run 'fluentdl-cli --help' for examples.";
                protocol.RunError(message);
                stderr.WriteLine($"[fluentdl-cli] {message}");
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
                protocol.RunError($"Invalid stdin JSON: {ex.Message}");
                stderr.WriteLine($"[fluentdl-cli] Invalid stdin JSON: {ex.Message}");
                return 2;
            }
        }

        if (payload is not null && payload.ProtocolVersion != 1)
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

        var effectiveSources = DownloadInputResolver.ResolveEffectiveSources(options, parsedUrls);
        var effectiveOptions = ReferenceEquals(effectiveSources, options.Sources)
            ? options
            : options with { Sources = effectiveSources };

        await using var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter);

        if (parsedUrls is not null)
        {
            var linkBackends = FluentDLPlaylistBackendFactory.CreateBackends(serviceProvider);
            var playlistPipeline = new PlaylistPipeline(linkBackends, stderr);
            var (expanded, expandError) = await DownloadInputResolver.ExpandUrlsAsync(
                parsedUrls,
                linkBackends,
                playlistPipeline,
                protocol,
                stderr,
                ct);
            if (expanded is null || !string.IsNullOrWhiteSpace(expandError))
            {
                var message = expandError ?? "Could not resolve download URLs.";
                protocol.RunError(message);
                stderr.WriteLine($"[fluentdl-cli] {message}");
                return 1;
            }
            payload = expanded;
        }

        var outputDirectory = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            effectiveOptions.OutputDirectory,
            payload!.MusicFolders,
            settings);

        var backends = FluentDLBackendFactory.CreateBackends(serviceProvider, effectiveOptions.Sources);
        var metadataTagger = new FallbackMetadataTagger(serviceProvider, stderr);
        var pipeline = new DownloadPipeline(backends, settings, protocol, stderr, metadataTagger: metadataTagger);

        return await pipeline.ExecuteAsync(payload, effectiveOptions, outputDirectory, settings.WarningHint, ct);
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
                var exe = YtDlpStreamHelper.ExecutableName;
                var reason = !string.IsNullOrWhiteSpace(options.YtdlpPath)
                    ? $"{exe} not found at explicit --ytdlp path '{options.YtdlpPath}'."
                    : $"{exe} not found. Pass --ytdlp <path>, run 'fluentdl-cli config set ytdlp-path <path>', set FLUENTDL_YTDLP_PATH, or add {exe} to PATH.";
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

    private static async Task<int> RunPlaylistsListAsync(
        CliOptions options,
        Action<string> writeSingleJson,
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
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            writeSingleJson(new PlaylistListResponse { Ok = false, Error = ex.Message }.ToJson());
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

        writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> RunPlaylistsTracksAsync(
        CliOptions options,
        PlaylistProtocolWriter? jsonlWriter,
        Action<string> writeSingleJson,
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
                stderr.WriteLine($"[fluentdl-cli] {msg}");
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
                stderr.WriteLine($"[fluentdl-cli] Invalid stdin JSON: {ex.Message}");
                if (jsonlWriter is not null)
                    jsonlWriter.Error($"Invalid stdin JSON: {ex.Message}");
                else
                    writeSingleJson(PlaylistTracksResponse.Failure($"Invalid stdin JSON: {ex.Message}").ToJson());
                return 2;
            }

            if (request.ProtocolVersion != 1)
                stderr.WriteLine($"[fluentdl-cli] Warning: unexpected protocolVersion {request.ProtocolVersion}; proceeding with v1 parser.");

            url = request.Url;
            source = request.Source;
            id = request.Id;
            nameHint ??= request.Name;
        }

        var resolution = PlaylistTargetResolver.Resolve(url, source, id, nameHint);
        if (!resolution.IsSuccess)
        {
            stderr.WriteLine($"[fluentdl-cli] {resolution.Error}");
            if (jsonlWriter is not null)
                jsonlWriter.Error(resolution.Error!);
            else
                writeSingleJson(PlaylistTracksResponse.Failure(resolution.Error!).ToJson());
            return 2;
        }

        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            if (jsonlWriter is not null)
                jsonlWriter.Error(ex.Message);
            else
                writeSingleJson(PlaylistTracksResponse.Failure(ex.Message).ToJson());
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
            writeSingleJson(execution.Response.ToJson());

        return execution.ExitCode;
    }

    private static async Task<int> RunSearchAsync(
        CliOptions options,
        Action<string> writeSingleJson,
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
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            writeSingleJson(SearchResponse.Failure(ex.Message).ToJson());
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

        writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> RunMatchAsync(
        CliOptions options,
        Action<string> writeSingleJson,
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
                stderr.WriteLine($"[fluentdl-cli] {msg}");
                writeSingleJson(MatchResponse.Failure(msg).ToJson());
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
                stderr.WriteLine($"[fluentdl-cli] {msg}");
                writeSingleJson(MatchResponse.Failure(msg).ToJson());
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
                stderr.WriteLine($"[fluentdl-cli] Invalid stdin JSON: {ex.Message}");
                writeSingleJson(MatchResponse.Failure($"Invalid stdin JSON: {ex.Message}").ToJson());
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
            stderr.WriteLine($"[fluentdl-cli] {ex.Message}");
            writeSingleJson(MatchResponse.Failure(ex.Message).ToJson());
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

        writeSingleJson(response.ToJson());
        return response.Ok ? 0 : 1;
    }
}
