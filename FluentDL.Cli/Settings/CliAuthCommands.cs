using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Output;
using FluentDL.Cli.Pipeline;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Services.Sources;
using FluentDL.Services.Tidal;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace FluentDL.Cli.Settings;

/// <summary>
/// Writable <see cref="ILocalSettingsService"/> scoped strictly to the CLI's own <c>settings.json</c> file
/// (enforcing <see cref="CliConfigStore.EnsureNotDesktopSettings"/> on every write). Read-only environment overrides
/// are visible to callers in memory but are never written back to disk. When <c>staged: true</c> is set, writes are
/// held in memory until <see cref="CommitKey"/> is explicitly called after sign-in succeeds so failed login attempts
/// never erase an existing saved session on disk.
/// </summary>
internal sealed class CliWritableSettingsService : ILocalSettingsService
{
    private readonly string _path;
    private readonly IReadOnlyDictionary<string, string> _readOnlyOverrides;
    private readonly bool _staged;
    private readonly Func<string, string?, bool>? _shouldCommitImmediately;
    private readonly Dictionary<string, string?> _stagedWrites = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public CliWritableSettingsService(
        string path,
        IReadOnlyDictionary<string, string>? readOnlyOverrides = null,
        bool staged = false,
        Func<string, string?, bool>? shouldCommitImmediately = null)
    {
        _path = Path.GetFullPath(path);
        CliConfigStore.EnsureNotDesktopSettings(_path);
        _readOnlyOverrides = readOnlyOverrides ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _staged = staged;
        _shouldCommitImmediately = shouldCommitImmediately;
    }

    public Task<T?> ReadSettingAsync<T>(string key)
    {
        if (_readOnlyOverrides.TryGetValue(key, out var envRaw))
            return Task.FromResult(CliSettingsService.DecodeSetting<T>(envRaw));

        lock (_gate)
        {
            if (_staged && _stagedWrites.TryGetValue(key, out var stagedRaw))
                return Task.FromResult(stagedRaw is null ? default : CliSettingsService.DecodeSetting<T>(stagedRaw));

            var values = CliConfigStore.Read(_path);
            if (!values.TryGetValue(key, out var raw) || raw is null)
                return Task.FromResult<T?>(default);
            return Task.FromResult(CliSettingsService.DecodeSetting<T>(raw));
        }
    }

    public Task SaveSettingAsync<T>(string key, T value)
    {
        var isRemove = value is null || (value is string str && str.Length == 0);
        var serialized = isRemove ? null : JsonConvert.SerializeObject(value);

        lock (_gate)
        {
            if (_staged && !(_shouldCommitImmediately?.Invoke(key, serialized) ?? false))
            {
                _stagedWrites[key] = serialized;
                return Task.CompletedTask;
            }

            _stagedWrites.Remove(key);
            WriteSingleKeyUnsafe(key, serialized);
        }

        return Task.CompletedTask;
    }

    /// <summary>Commits one staged key to <c>settings.json</c> atomically if it was written during the session.</summary>
    public void CommitKey(string key)
    {
        lock (_gate)
        {
            if (!_staged || !_stagedWrites.TryGetValue(key, out var serialized))
                return;

            WriteSingleKeyUnsafe(key, serialized);
            _stagedWrites.Remove(key);
        }
    }

    private void WriteSingleKeyUnsafe(string key, string? serialized)
    {
        CliConfigStore.EnsureNotDesktopSettings(_path);
        var values = CliConfigStore.Read(_path);
        if (serialized is null)
        {
            if (!values.Remove(key))
                return;
        }
        else
        {
            values[key] = serialized;
        }

        CliConfigStore.Write(_path, values);
    }

    public Task<string> ExportSettingsAsync() => Task.FromResult("{}");

    public Task<string?> ImportSettingsAsync(string json) =>
        Task.FromResult<string?>("Importing settings is not supported here.");

    public Task ClearSettings() => Task.CompletedTask;
}

/// <summary>
/// Runs <c>fluentdl-cli auth login|logout|status</c> using the shared OAuth clients in <c>FluentDL.Sources</c>.
/// Sessions are persisted only to the CLI's own <c>settings.json</c> (DPAPI on Windows, mode 0600 on Unix), and
/// stdout emits pure JSON with zero tokens or OAuth codes.
/// </summary>
internal static class CliAuthCommands
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        Func<TextReader>? openStdin = null,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<ILocalSettingsService, TidalDownloadClient>? createTidalClient = null,
        Action<SpotifySource>? configureSpotifySource = null,
        Action<Uri>? openBrowser = null,
        CliOutputContext? output = null,
        CancellationToken ct = default)
    {
        var outputContext = output ?? CliOutputContext.Json;
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var launchBrowser = openBrowser ?? TryOpenBrowser;

        if (options.Command == CliCommandKind.AuthStatus)
            return await StatusAsync(options, stdout, stderr, getEnv, outputContext);

        string path;
        try
        {
            path = CliConfigStore.ResolvePath(options.SettingsPath, getEnv);
            CliConfigStore.EnsureNotDesktopSettings(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            return Fail(stdout, stderr, outputContext, ex is InvalidOperationException ? 1 : 2, ex.Message, options.AuthProvider);
        }

        return options.Command switch
        {
            CliCommandKind.AuthLogin => options.AuthProvider switch
            {
                SourceIds.Tidal => await LoginTidalAsync(options, path, stdout, stderr, openStdin, createTidalClient, launchBrowser, outputContext, ct),
                SourceIds.Spotify => await LoginSpotifyAsync(options, path, stdout, stderr, getEnv, configureSpotifySource, launchBrowser, outputContext, ct),
                _ => Fail(stdout, stderr, outputContext, 2, $"Unsupported auth provider '{options.AuthProvider}'. Supported: tidal, spotify.", options.AuthProvider),
            },
            CliCommandKind.AuthLogout => Logout(options.AuthProvider, path, stdout, stderr, outputContext),
            _ => Fail(stdout, stderr, outputContext, 2, "Unknown auth subcommand."),
        };
    }

    private static async Task<int> LoginTidalAsync(
        CliOptions options,
        string path,
        TextWriter stdout,
        TextWriter stderr,
        Func<TextReader>? openStdin,
        Func<ILocalSettingsService, TidalDownloadClient>? createTidalClient,
        Action<Uri> launchBrowser,
        CliOutputContext output,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var settings = new CliWritableSettingsService(path, staged: true);
            var client = createTidalClient?.Invoke(settings) ?? new TidalDownloadClient(settings);

            var login = await client.BeginLoginAsync(ct);

            stderr.WriteLine("[fluentdl-cli] Open this URL in your browser and sign in to TIDAL:");
            stderr.WriteLine(login.Address.AbsoluteUri);
            stderr.WriteLine("[fluentdl-cli] After signing in, TIDAL redirects to a 'Page not found' URL starting with https://tidal.com/android/login/auth?code=...");
            stderr.WriteLine("[fluentdl-cli] Paste that full URL here and press Enter:");
            stderr.Flush();

            if (!options.NoBrowser)
                launchBrowser(login.Address);

            string? callbackUrl;
            var reader = openStdin?.Invoke();
            if (reader is null)
            {
                callbackUrl = await Console.In.ReadLineAsync(ct).AsTask().WaitAsync(ct);
            }
            else
            {
                using (reader)
                    callbackUrl = await reader.ReadLineAsync(ct).AsTask().WaitAsync(ct);
            }

            if (string.IsNullOrWhiteSpace(callbackUrl))
                return Fail(stdout, stderr, output, 2, "No TIDAL redirect URL was provided.", SourceIds.Tidal, path);

            await client.FinishLoginAsync(login, callbackUrl.Trim(), ct);
            var account = await client.GetAccountNameAsync(ct);
            if (!await client.HasSessionAsync())
                return Fail(stdout, stderr, output, 1, "TIDAL session could not be verified after sign-in.", SourceIds.Tidal, path);

            settings.CommitKey(SettingKeys.TidalDownloadSession);

            if (output.UsePretty)
            {
                PrettyFormatter.WriteAuthLogin(stdout, SourceIds.Tidal, path, account, output);
                return 0;
            }

            var result = new JsonObject
            {
                ["ok"] = true,
                ["provider"] = SourceIds.Tidal,
                ["signedIn"] = true,
                ["path"] = path,
            };
            if (!string.IsNullOrWhiteSpace(account))
                result["account"] = account;

            return Write(stdout, 0, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail(stdout, stderr, output, 130, "TIDAL sign-in cancelled.", SourceIds.Tidal, path);
        }
        catch (OperationCanceledException)
        {
            return Fail(stdout, stderr, output, 1, "TIDAL sign-in request timed out.", SourceIds.Tidal, path);
        }
        catch (KeyNotFoundException)
        {
            return Fail(stdout, stderr, output, 1, "TIDAL returned an unexpected OAuth response format.", SourceIds.Tidal, path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, SourceIds.Tidal, path);
        }
        catch (Exception ex)
        {
            return Fail(stdout, stderr, output, 1, $"TIDAL sign-in failed ({ex.GetType().Name}).", SourceIds.Tidal, path);
        }
    }

    private static async Task<int> LoginSpotifyAsync(
        CliOptions options,
        string path,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        Action<SpotifySource>? configureSpotifySource,
        Action<Uri> launchBrowser,
        CliOutputContext output,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            var envOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (envName, settingKey) in new[]
            {
                ("FLUENTDL_SPOTIFY_CLIENT_ID", SettingKeys.SpotifyClientId),
                ("FLUENTDL_SPOTIFY_CLIENT_SECRET", SettingKeys.SpotifyClientSecret),
            })
            {
                var raw = getEnv(envName);
                if (!string.IsNullOrWhiteSpace(raw) && CliConfigStore.TryEncodeValue(CliConfigValueKind.String, raw, out var encoded, out _))
                    envOverrides[settingKey] = encoded;
            }

            // Stage destructive clears and replacement-credential sessions so a failed login never deletes an existing
            // valid session on disk. If the existing saved session already matches the active (clientId, secret) pair,
            // allow non-empty refresh-token rotations to persist immediately so a transient profile failure cannot lose
            // a rotated refresh token.
            var probeSettings = new CliWritableSettingsService(path, envOverrides, staged: true);
            var clientId = await probeSettings.ReadSettingAsync<string>(SettingKeys.SpotifyClientId);
            var clientSecret = await probeSettings.ReadSettingAsync<string>(SettingKeys.SpotifyClientSecret);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                return Fail(
                    stdout,
                    stderr,
                    output,
                    2,
                    "Spotify client ID and secret are required. Run 'fluentdl-cli config set spotify-client-id <id>' and 'fluentdl-cli config set spotify-client-secret --stdin' first (or set FLUENTDL_SPOTIFY_CLIENT_ID and FLUENTDL_SPOTIFY_CLIENT_SECRET).",
                    SourceIds.Spotify,
                    path);
            }

            var existingMatchesCredentials = await HasMatchingSpotifySessionOnDiskAsync(probeSettings, clientId, clientSecret);
            var settings = new CliWritableSettingsService(
                path,
                envOverrides,
                staged: true,
                shouldCommitImmediately: (key, serialized) =>
                    existingMatchesCredentials
                    && string.Equals(key, SettingKeys.SpotifyUserSession, StringComparison.Ordinal)
                    && serialized is not null);

            var converter = new CliAudioConverter();
            SourceServices.Configure(settings, converter);

            await using var serviceProvider = FluentDLBackendFactory.BuildServiceProvider(settings, converter);
            var spotify = serviceProvider.GetRequiredService<SpotifySource>();
            spotify.SkipWebPlayerFallback = true;
            configureSpotifySource?.Invoke(spotify);
            var callbackUri = SpotifySource.GetCallbackUri();
            spotify.OpenBrowser = uri =>
            {
                stderr.WriteLine("[fluentdl-cli] Open this URL in your browser to authorize Spotify:");
                stderr.WriteLine(uri.AbsoluteUri);
                stderr.WriteLine($"[fluentdl-cli] Waiting for Spotify callback on {callbackUri} (ensure this exact Redirect URI is registered in your Spotify app)...");
                stderr.Flush();
                if (!options.NoBrowser)
                    launchBrowser(uri);
            };

            ct.ThrowIfCancellationRequested();
            await spotify.ConnectAsync().WaitAsync(ct);
            ct.ThrowIfCancellationRequested();

            // Check restored user authorization BEFORE HasDeveloperAppCredentials so a slow/failed 3s catalog probe
            // does not mask a successfully restored user session.
            if (!spotify.IsSignedInForPlaylists)
            {
                if (!spotify.HasDeveloperAppCredentials)
                {
                    return Fail(
                        stdout,
                        stderr,
                        output,
                        1,
                        "Could not verify Spotify developer credentials (rejected by Spotify or catalog check failed). Verify spotify-client-id and spotify-client-secret.",
                        SourceIds.Spotify,
                        path);
                }

                var authorized = await spotify.AuthorizePlaylistAsync(ct);
                if (!authorized || !spotify.IsSignedInForPlaylists)
                {
                    var detail = spotify.LastAuthorizationFailure
                        ?? "Spotify sign-in did not complete (cancelled, timed out, or missing playlist permissions).";
                    return Fail(stdout, stderr, output, 1, detail, SourceIds.Spotify, path);
                }
            }

            settings.CommitKey(SettingKeys.SpotifyUserSession);

            if (output.UsePretty)
            {
                PrettyFormatter.WriteAuthLogin(stdout, SourceIds.Spotify, path, spotify.UserAccountId, output);
                return 0;
            }

            var result = new JsonObject
            {
                ["ok"] = true,
                ["provider"] = SourceIds.Spotify,
                ["signedIn"] = true,
                ["path"] = path,
            };
            if (!string.IsNullOrWhiteSpace(spotify.UserAccountId))
                result["userId"] = spotify.UserAccountId;

            return Write(stdout, 0, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail(stdout, stderr, output, 130, "Spotify sign-in cancelled.", SourceIds.Spotify, path);
        }
        catch (OperationCanceledException)
        {
            return Fail(stdout, stderr, output, 1, "Spotify sign-in request timed out.", SourceIds.Spotify, path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, SourceIds.Spotify, path);
        }
        catch (Exception ex)
        {
            return Fail(stdout, stderr, output, 1, $"Spotify sign-in failed ({ex.GetType().Name}).", SourceIds.Spotify, path);
        }
    }

    private static int Logout(string? provider, string path, TextWriter stdout, TextWriter stderr, CliOutputContext output)
    {
        string[] keysToRemove = provider switch
        {
            SourceIds.Tidal => [SettingKeys.TidalDownloadSession, SettingKeys.TidalRefreshToken],
            SourceIds.Spotify => [SettingKeys.SpotifyUserSession],
            _ => [],
        };

        if (keysToRemove.Length == 0)
            return Fail(stdout, stderr, output, 2, $"Unsupported auth provider '{provider}'. Supported: tidal, spotify.", provider);

        var removed = false;
        try
        {
            if (File.Exists(path))
            {
                var values = CliConfigStore.Read(path);
                foreach (var key in keysToRemove)
                {
                    if (values.Remove(key))
                        removed = true;
                }

                if (removed)
                    CliConfigStore.Write(path, values);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, provider, path);
        }

        if (output.UsePretty)
        {
            PrettyFormatter.WriteAuthLogout(stdout, provider!, path, removed, output);
            return 0;
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["provider"] = provider,
            ["removed"] = removed,
            ["path"] = path,
        });
    }

    private static async Task<int> StatusAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        CliOutputContext output)
    {
        CliSettingsService settings;
        try
        {
            settings = CliSettingsService.Load(options.SettingsPath, diagnostics: stderr, getEnvironmentVariable: getEnv);
        }
        catch (Exception ex)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, path: options.SettingsPath ?? getEnv(CliConfigStore.SettingsPathEnvironmentVariable));
        }

        var report = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        if (output.UsePretty)
        {
            PrettyFormatter.WriteAuthStatus(stdout, report, output);
            return 0;
        }

        var envArray = new JsonArray();
        if (report.EnvironmentOverrides is not null)
        {
            foreach (var v in report.EnvironmentOverrides)
                envArray.Add(v);
        }

        var result = new JsonObject
        {
            ["ok"] = true,
            ["loaded"] = report.Loaded,
            ["source"] = report.Source,
            ["path"] = report.Path,
            ["providers"] = new JsonObject
            {
                ["tidal"] = report.Sources.Tidal,
                ["tidalCatalog"] = report.Sources.TidalCatalog,
                ["spotify"] = report.Sources.Spotify,
                ["spotifyUser"] = report.Sources.SpotifyUser,
                ["deezer"] = report.Sources.Deezer,
                ["qobuz"] = report.Sources.Qobuz,
            },
            ["environmentOverrides"] = envArray,
        };
        if (!string.IsNullOrWhiteSpace(report.OverlayPath))
            result["overlayPath"] = report.OverlayPath;
        if (!string.IsNullOrWhiteSpace(report.Hint))
            result["hint"] = report.Hint;

        return Write(stdout, 0, result);
    }

    private static async Task<bool> HasMatchingSpotifySessionOnDiskAsync(
        CliWritableSettingsService probeSettings,
        string clientId,
        string clientSecret)
    {
        try
        {
            var store = new FluentDL.Services.Playlists.SpotifyUserSessionStore(probeSettings);
            var session = await store.ReadAsync(clientId, clientSecret, () => true);
            return session is not null;
        }
        catch
        {
            return false;
        }
    }

    internal static void TryOpenBrowser(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http"))
            return;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var info = new ProcessStartInfo("open") { UseShellExecute = false };
                info.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(info);
            }
            else
            {
                var info = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                info.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(info);
            }
        }
        catch
        {
            // Ignore browser-launch failures (e.g., headless Linux / SSH); the URL is already printed to stderr.
        }
    }

    private static int Fail(
        TextWriter stdout,
        TextWriter stderr,
        CliOutputContext output,
        int exitCode,
        string message,
        string? provider = null,
        string? path = null)
    {
        if (output.UsePretty)
        {
            PrettyFormatter.WriteError(stderr, message, output);
            return exitCode;
        }

        stderr.WriteLine($"[fluentdl-cli] {message}");
        var json = new JsonObject { ["ok"] = false };
        if (provider is not null)
            json["provider"] = provider;
        if (path is not null)
            json["path"] = path;
        json["error"] = message;
        return Write(stdout, exitCode, json);
    }

    private static int Write(TextWriter stdout, int exitCode, JsonObject json)
    {
        stdout.WriteLine(json.ToJsonString(PrettyJsonOptions));
        return exitCode;
    }
}
