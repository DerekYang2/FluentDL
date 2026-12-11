using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Services.Tidal;
using Newtonsoft.Json;
using Windows.ApplicationModel;
using Windows.Storage;

namespace FluentDL.Cli.Settings;

public static class CliSettingKeys
{
    public const string DownloadDirectory = "download_directory";
    public const string FFmpegPath = "ffmpeg_path";
    public const string Subfolders = "subfolders";
    public const string SubfolderWildcard = "subfolder_wildcard";
    public const string FileWildcard = "file_naming_wildcard";
    public const string ReplayGainAutoApply = "replaygain_auto_apply";
    public const string ReplayGainOffset = "replaygain_offset";
    public const string ReplayGainPreventClipping = "replaygain_prevent_clipping";
}

public static class SettingsSourceKinds
{
    public const string ExplicitFile = "explicit-file";
    public const string MsixLocalSettings = "msix-local-settings";
    public const string UnpackagedJson = "unpackaged-json";
    public const string PackagedHive = "packaged-hive";
    public const string PackagedSideloadHive = "packaged-sideload-hive";
    public const string PackagedDevHive = "packaged-dev-hive";
    public const string None = "none";
}

public sealed record SettingsCandidate(string Kind, string Path, bool IsHive);

public sealed record CheckSettingsSourcesReport(
    [property: JsonPropertyName("qobuz")] bool Qobuz,
    [property: JsonPropertyName("tidal")] bool Tidal,
    [property: JsonPropertyName("tidalCatalog")] bool TidalCatalog,
    [property: JsonPropertyName("deezer")] bool Deezer,
    [property: JsonPropertyName("spotify")] bool Spotify = false,
    [property: JsonPropertyName("spotifyUser")] bool SpotifyUser = false);

public sealed record CheckSettingsReport(
    [property: JsonPropertyName("loaded")] bool Loaded,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("hint")] string? Hint,
    [property: JsonPropertyName("sources")] CheckSettingsSourcesReport Sources,
    [property: JsonPropertyName("youtubeAvailable")] bool YoutubeAvailable,
    [property: JsonPropertyName("youtubeNote")] string YoutubeNote,
    [property: JsonPropertyName("hasDownloadDirectory")] bool HasDownloadDirectory,
    [property: JsonPropertyName("ffmpegAvailable")] bool FfmpegAvailable);

/// <summary>
/// Read-only <see cref="ILocalSettingsService"/> for <c>fluentdl-cli</c> that loads FluentDL's JSON-encoded settings
/// without ever writing to FluentDL's files or ApplicationData container. In-memory writes (for example refreshed
/// TIDAL access tokens during a run) stay strictly in memory for the lifetime of the CLI process.
/// </summary>
public sealed class CliSettingsService : ILocalSettingsService
{
    public const string PackagedReleaseFamily = "DerekYang2.FluentDL_qy10v4cp46cw8";
    public const string PackagedSideloadFamily = "DerekYang2.FluentDL_wy26c2zx0nzdw";
    public const string PackagedDevFamily = "DerekYang2.FluentDL.Dev_qy10v4cp46cw8";
    public const string YoutubeAvailabilityNote = "YouTube requires no account credentials; downloads require FFmpeg or yt-dlp.";

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _values;
    private readonly string? _initialTidalRefreshToken;
    private readonly string? _initialTidalDownloadSession;
    private readonly string? _initialSpotifyUserSession;
    private readonly string? _initialSpotifyRefreshTokenHash;
    private readonly HashSet<string> _warnedRotatedKeys = new(StringComparer.Ordinal);
    private readonly TextWriter? _diagnostics;

    private static readonly byte[] SpotifySessionEntropy = Encoding.UTF8.GetBytes("FluentDL.SpotifyUserSession.v1");

    public string SourceKind { get; }
    public string? SourcePath { get; }
    public string? WarningHint { get; }
    public bool IsLoaded => SourceKind != SettingsSourceKinds.None;

    private CliSettingsService(
        Dictionary<string, string> values,
        string sourceKind,
        string? sourcePath,
        string? warningHint,
        TextWriter? diagnostics = null)
    {
        _values = values;
        // Force Overwrite=false in memory so FluentDL.Sources never silently overwrites existing library files.
        _values[SettingKeys.Overwrite] = "false";
        _initialTidalRefreshToken = ReadDecodedStringUnsafe(_values, SettingKeys.TidalRefreshToken);
        _initialTidalDownloadSession = ReadDecodedStringUnsafe(_values, SettingKeys.TidalDownloadSession);
        _initialSpotifyUserSession = ReadDecodedStringUnsafe(_values, SettingKeys.SpotifyUserSession);
        _initialSpotifyRefreshTokenHash = TryHashSpotifyRefreshToken(_initialSpotifyUserSession);
        _diagnostics = diagnostics;
        SourceKind = sourceKind;
        SourcePath = sourcePath;
        WarningHint = warningHint;
    }

    public static CliSettingsService CreateInMemory(
        IDictionary<string, string>? rawJsonValues = null,
        string sourceKind = SettingsSourceKinds.ExplicitFile,
        string? sourcePath = null,
        TextWriter? diagnostics = null)
    {
        var copy = rawJsonValues is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(rawJsonValues, StringComparer.Ordinal);
        return new CliSettingsService(copy, sourceKind, sourcePath, warningHint: null, diagnostics: diagnostics);
    }

    public static IReadOnlyList<SettingsCandidate> DefaultCandidates(string? localAppData = null)
    {
        var root = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            new SettingsCandidate(
                SettingsSourceKinds.UnpackagedJson,
                Path.Combine(root, "FluentDL", "ApplicationData", "LocalSettings.json"),
                IsHive: false),
            new SettingsCandidate(
                SettingsSourceKinds.PackagedHive,
                Path.Combine(root, "Packages", PackagedReleaseFamily, "Settings", "settings.dat"),
                IsHive: true),
            new SettingsCandidate(
                SettingsSourceKinds.PackagedSideloadHive,
                Path.Combine(root, "Packages", PackagedSideloadFamily, "Settings", "settings.dat"),
                IsHive: true),
            new SettingsCandidate(
                SettingsSourceKinds.PackagedDevHive,
                Path.Combine(root, "Packages", PackagedDevFamily, "Settings", "settings.dat"),
                IsHive: true),
        ];
    }

    /// <summary>
    /// Loads FluentDL settings in priority order:
    /// 1. Explicit <paramref name="explicitSettingsPath"/> file.
    /// 2. Packaged <c>ApplicationData.Current.LocalSettings</c> when running under FluentDL's MSIX package identity.
    /// 3. Unpackaged <c>%LOCALAPPDATA%\FluentDL\ApplicationData\LocalSettings.json</c>.
    /// 4. Packaged FluentDL WinRT <c>settings.dat</c> hive (release, then Dev).
    /// </summary>
    public static CliSettingsService Load(
        string? explicitSettingsPath = null,
        IReadOnlyList<SettingsCandidate>? candidates = null,
        Func<bool>? isMsix = null,
        Func<Dictionary<string, string>>? readMsixLocalSettings = null,
        Func<string, Dictionary<string, string>>? readHive = null,
        Func<string?>? getPackageFamilyName = null,
        TextWriter? diagnostics = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitSettingsPath))
        {
            var fullPath = Path.GetFullPath(explicitSettingsPath.Trim());
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Settings file not found: '{fullPath}'.", fullPath);

            var values = ReadJsonFile(fullPath);
            return new CliSettingsService(values, SettingsSourceKinds.ExplicitFile, fullPath, warningHint: null, diagnostics: diagnostics);
        }

        if ((isMsix ?? IsPackagedMsix)())
        {
            var familyName = (getPackageFamilyName ?? GetCurrentPackageFamilyName)();
            if (IsFluentDlPackageFamily(familyName))
            {
                try
                {
                    var msixValues = (readMsixLocalSettings ?? ReadCurrentMsixLocalSettings)();
                    return new CliSettingsService(msixValues, SettingsSourceKinds.MsixLocalSettings, sourcePath: null, warningHint: null, diagnostics: diagnostics);
                }
                catch (Exception ex)
                {
                    // Fall back to file/hive candidates if ApplicationData isn't accessible.
                    var fallback = LoadFromCandidates(candidates ?? DefaultCandidates(), readHive, diagnostics);
                    if (fallback.IsLoaded)
                        return fallback;
                    return new CliSettingsService([], SettingsSourceKinds.None, null, $"Could not read MSIX LocalSettings: {ex.Message}", diagnostics: diagnostics);
                }
            }
        }

        return LoadFromCandidates(candidates ?? DefaultCandidates(), readHive, diagnostics);
    }

    private static CliSettingsService LoadFromCandidates(
        IReadOnlyList<SettingsCandidate> candidates,
        Func<string, Dictionary<string, string>>? readHive,
        TextWriter? diagnostics)
    {
        string? hint = null;
        CliSettingsService? bestCandidate = null;
        var bestScore = -1;
        var hiveReader = readHive ?? (path => WinRtSettingsHiveReader.ReadAllStrings(path));

        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate.Path))
                continue;

            try
            {
                var values = candidate.IsHive
                    ? hiveReader(candidate.Path)
                    : ReadJsonFile(candidate.Path);

                var loaded = new CliSettingsService(values, candidate.Kind, candidate.Path, warningHint: null, diagnostics: diagnostics);
                var score = ScoreSourceCredentials(values);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCandidate = loaded;
                }
            }
            catch (SettingsHiveLockedException ex)
            {
                hint ??= ex.Message;
            }
            catch (SettingsHiveChangingException ex)
            {
                hint ??= ex.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                hint ??= $"Could not read settings from '{candidate.Path}': {ex.Message}";
            }
        }

        if (bestCandidate is not null)
        {
            return bestScore > 0 || hint is null
                ? bestCandidate
                : new CliSettingsService(
                    bestCandidate._values,
                    bestCandidate.SourceKind,
                    bestCandidate.SourcePath,
                    warningHint: hint,
                    diagnostics: diagnostics);
        }

        hint ??= "No FluentDL settings found. Sign in within FluentDL or pass --settings <path> with an exported settings JSON file.";
        return new CliSettingsService([], SettingsSourceKinds.None, null, hint, diagnostics: diagnostics);
    }

    internal static bool HasAnySourceCredentials(IReadOnlyDictionary<string, string> values) =>
        ScoreSourceCredentials(values) > 0;

    private static int ScoreSourceCredentials(IReadOnlyDictionary<string, string> values)
    {
        bool HasNonEmpty(string key) =>
            values.TryGetValue(key, out var raw)
            && !string.IsNullOrWhiteSpace(DecodeSetting<string>(raw));

        var score = 0;
        if (HasNonEmpty(SettingKeys.QobuzId) && HasNonEmpty(SettingKeys.QobuzToken))
            score += 4;
        if (HasNonEmpty(SettingKeys.TidalDownloadSession))
            score += 4;
        else if (HasNonEmpty(SettingKeys.TidalRefreshToken))
            score += 3;
        else if (HasNonEmpty(SettingKeys.TidalClientId) && HasNonEmpty(SettingKeys.TidalClientSecret))
            score += 2;
        if (HasNonEmpty(SettingKeys.DeezerArl))
            score += 4;
        if (HasNonEmpty(SettingKeys.SpotifyUserSession))
            score += 2;
        if (HasNonEmpty(SettingKeys.SpotifyClientId) && HasNonEmpty(SettingKeys.SpotifyClientSecret))
            score += 1;

        return score;
    }

    public static Dictionary<string, string> ReadJsonFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("The settings file is unexpectedly large.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return ParseJson(reader.ReadToEnd());
    }

    public static Dictionary<string, string> ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Settings JSON must be an object mapping keys to values.");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var raw = prop.Value.GetString();
                if (raw is not null)
                    result[prop.Name] = raw;
            }
            else if (prop.Value.ValueKind != JsonValueKind.Null && prop.Value.ValueKind != JsonValueKind.Undefined)
            {
                // Support plain hand-edited JSON primitives (numbers, booleans, arrays, objects).
                result[prop.Name] = prop.Value.GetRawText();
            }
        }

        return result;
    }

    public Task<T?> ReadSettingAsync<T>(string key)
    {
        string? raw;
        lock (_gate)
        {
            if (!_values.TryGetValue(key, out raw) || raw is null)
                return Task.FromResult<T?>(default);
        }

        return Task.FromResult(DecodeSetting<T>(raw));
    }

    public Task SaveSettingAsync<T>(string key, T value)
    {
        // Keep Overwrite disabled in CLI mode so FluentDL.Sources never silently overwrites existing library files.
        if (string.Equals(key, SettingKeys.Overwrite, StringComparison.Ordinal))
            return Task.CompletedTask;

        // Intentionally in-memory only: never modify FluentDL's persisted files or WinRT ApplicationData.
        var serialized = JsonConvert.SerializeObject(value);
        string? rotationWarning = null;

        lock (_gate)
        {
            _values[key] = serialized;

            if (string.Equals(key, SettingKeys.TidalRefreshToken, StringComparison.Ordinal))
            {
                var updated = DecodeSetting<string>(serialized);
                if (!string.Equals(updated, _initialTidalRefreshToken, StringComparison.Ordinal)
                    && _warnedRotatedKeys.Add(key))
                {
                    rotationWarning = "[fluentdl-cli] Warning: TIDAL rotated its refresh token in memory only (CLI settings are read-only). If TIDAL sign-in stops working, sign in again in FluentDL.";
                }
            }
            else if (string.Equals(key, SettingKeys.TidalDownloadSession, StringComparison.Ordinal))
            {
                var updated = DecodeSetting<string>(serialized);
                if (!string.Equals(updated, _initialTidalDownloadSession, StringComparison.Ordinal)
                    && _warnedRotatedKeys.Add(key))
                {
                    rotationWarning = "[fluentdl-cli] Warning: TIDAL rotated its session token in memory only (CLI settings are read-only). If TIDAL sign-in stops working, sign in again in FluentDL.";
                }
            }
            else if (string.Equals(key, SettingKeys.SpotifyUserSession, StringComparison.Ordinal))
            {
                var updated = DecodeSetting<string>(serialized);
                var hadInitial = !string.IsNullOrWhiteSpace(_initialSpotifyUserSession);
                if (hadInitial && !string.Equals(updated, _initialSpotifyUserSession, StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(updated))
                    {
                        if (_warnedRotatedKeys.Add(key))
                            rotationWarning = "[fluentdl-cli] Warning: Spotify cleared its user session in memory only (CLI settings are read-only). If Spotify playlist access stops working, sign in again in FluentDL.";
                    }
                    else
                    {
                        var updatedHash = TryHashSpotifyRefreshToken(updated);
                        var refreshRotated = _initialSpotifyRefreshTokenHash is null
                            || !string.Equals(updatedHash, _initialSpotifyRefreshTokenHash, StringComparison.Ordinal);
                        if (refreshRotated && _warnedRotatedKeys.Add(key))
                            rotationWarning = "[fluentdl-cli] Warning: Spotify rotated its user session in memory only (CLI settings are read-only). If Spotify playlist access stops working, sign in again in FluentDL.";
                    }
                }
            }
        }

        if (rotationWarning is not null)
        {
            try
            {
                var writer = _diagnostics ?? Console.Error;
                writer.WriteLine(rotationWarning);
                writer.Flush();
            }
            catch
            {
                // Ignore stderr write errors.
            }
        }

        return Task.CompletedTask;
    }

    public Task<string> ExportSettingsAsync()
    {
        // Deliberately return an empty object so accidental calls never leak persisted secrets.
        return Task.FromResult("{}");
    }

    public Task<string?> ImportSettingsAsync(string json) =>
        Task.FromResult<string?>("Importing settings is not supported in read-only CLI mode.");

    public Task ClearSettings()
    {
        lock (_gate)
        {
            _values.Clear();
            _values[SettingKeys.Overwrite] = "false";
        }
        return Task.CompletedTask;
    }

    public async Task<CheckSettingsReport> BuildCheckReportAsync(bool ffmpegAvailable)
    {
        var qobuzId = await ReadSettingAsync<string>(SettingKeys.QobuzId);
        var qobuzToken = await ReadSettingAsync<string>(SettingKeys.QobuzToken);
        var hasQobuz = !string.IsNullOrWhiteSpace(qobuzId) && !string.IsNullOrWhiteSpace(qobuzToken);

        var tidalDownloadSession = await ReadSettingAsync<string>(SettingKeys.TidalDownloadSession);
        var tidalRefreshToken = await ReadSettingAsync<string>(SettingKeys.TidalRefreshToken);
        var tidalClientId = await ReadSettingAsync<string>(SettingKeys.TidalClientId);
        var tidalClientSecret = await ReadSettingAsync<string>(SettingKeys.TidalClientSecret);
        var hasTidalCredentials = !string.IsNullOrWhiteSpace(tidalDownloadSession) || !string.IsNullOrWhiteSpace(tidalRefreshToken);
        var hasTidalOwnApp = !string.IsNullOrWhiteSpace(tidalClientId) && !string.IsNullOrWhiteSpace(tidalClientSecret);
        var hasTidalCatalog = hasTidalCredentials || hasTidalOwnApp || HasBuiltInTidalCatalogCredentials();

        var deezerArl = await ReadSettingAsync<string>(SettingKeys.DeezerArl);
        var hasDeezer = !string.IsNullOrWhiteSpace(deezerArl);

        var spotifyClientId = await ReadSettingAsync<string>(SettingKeys.SpotifyClientId);
        var spotifyClientSecret = await ReadSettingAsync<string>(SettingKeys.SpotifyClientSecret);
        var spotifyUserSession = await ReadSettingAsync<string>(SettingKeys.SpotifyUserSession);
        var hasSpotify = !string.IsNullOrWhiteSpace(spotifyClientId) && !string.IsNullOrWhiteSpace(spotifyClientSecret);
        var hasSpotifyUser = hasSpotify && !string.IsNullOrWhiteSpace(spotifyUserSession);

        var useYtdlp = await ReadSettingAsync<bool>(SettingKeys.UseYtdlp);
        var youtubeAvailable = ffmpegAvailable || useYtdlp;

        var downloadDir = await ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory);
        var hasDownloadDir = !string.IsNullOrWhiteSpace(downloadDir);

        return new CheckSettingsReport(
            Loaded: IsLoaded,
            Source: SourceKind,
            Path: SourcePath,
            Hint: WarningHint,
            Sources: new CheckSettingsSourcesReport(
                Qobuz: hasQobuz,
                Tidal: hasTidalCredentials,
                TidalCatalog: hasTidalCatalog,
                Deezer: hasDeezer,
                Spotify: hasSpotify,
                SpotifyUser: hasSpotifyUser),
            YoutubeAvailable: youtubeAvailable,
            YoutubeNote: YoutubeAvailabilityNote,
            HasDownloadDirectory: hasDownloadDir,
            FfmpegAvailable: ffmpegAvailable);
    }

    public override string ToString() => $"CliSettingsService {{ Source = {SourceKind}, Values = (hidden) }}";

    internal static T? DecodeSetting<T>(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return default;

        var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (targetType == typeof(string))
        {
            if (trimmed.StartsWith('"'))
            {
                try
                {
                    return (T?)(object?)JsonConvert.DeserializeObject<string>(trimmed);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    return (T?)(object?)raw;
                }
            }

            return (T?)(object?)raw;
        }

        try
        {
            return JsonConvert.DeserializeObject<T>(trimmed);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return default;
        }
    }

    private static bool HasBuiltInTidalCatalogCredentials()
    {
        var attrs = typeof(TidalApi).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        var hasId = attrs.Any(a => a.Key == "TidalClientId" && !string.IsNullOrWhiteSpace(a.Value));
        var hasSecret = attrs.Any(a => a.Key == "TidalClientSecret" && !string.IsNullOrWhiteSpace(a.Value));
        return hasId && hasSecret;
    }

    private static Dictionary<string, string> ReadCurrentMsixLocalSettings()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kvp in ApplicationData.Current.LocalSettings.Values)
        {
            if (kvp.Value is string str)
                result[kvp.Key] = str;
            else if (kvp.Value is not null)
                result[kvp.Key] = JsonConvert.SerializeObject(kvp.Value);
        }
        return result;
    }

    private static string? ReadDecodedStringUnsafe(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var raw) && raw is not null
            ? DecodeSetting<string>(raw)
            : null;

    private static string? TryHashSpotifyRefreshToken(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64) || !OperatingSystem.IsWindows())
            return null;

        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedBase64), SpotifySessionEntropy, DataProtectionScope.CurrentUser);
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("RefreshToken", out var tokenEl)
                    && tokenEl.ValueKind == JsonValueKind.String
                    && tokenEl.GetString() is { Length: > 0 } token)
                {
                    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch
        {
            // Ignore unreadable or non-DPAPI values.
        }

        return null;
    }

    public static bool IsFluentDlPackageFamily(string? familyName) =>
        !string.IsNullOrWhiteSpace(familyName)
        && (string.Equals(familyName, PackagedReleaseFamily, StringComparison.OrdinalIgnoreCase)
            || string.Equals(familyName, PackagedSideloadFamily, StringComparison.OrdinalIgnoreCase)
            || string.Equals(familyName, PackagedDevFamily, StringComparison.OrdinalIgnoreCase));

    public static string? GetCurrentPackageFamilyName()
    {
        if (!IsPackagedMsix())
            return null;

        try
        {
            return Package.Current.Id.FamilyName;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);

    public static bool IsPackagedMsix()
    {
        var length = 0;
        return GetCurrentPackageFullName(ref length, null) != 15700;
    }
}
