using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentDL.Cli.Output;
using FluentDL.Core.Sources;
using FluentDL.Services.Matching;
using Newtonsoft.Json;

namespace FluentDL.Cli.Settings;

public enum CliConfigValueKind
{
    String,
    Path,
    Boolean,
    EndpointUrl,
    OutputFormat,
}

/// <summary>A key accepted by <c>fluentdl-cli config set/unset</c>.</summary>
public sealed record CliConfigKey(
    string Name,
    string SettingKey,
    CliConfigValueKind Kind,
    bool IsSecret,
    string? EnvironmentVariable);

public sealed record CliEnvironmentOverride(string Variable, string SettingKey, CliConfigValueKind Kind);

internal enum CliPlatform
{
    Windows,
    MacOS,
    Linux,
}

/// <summary>
/// The standalone CLI's own <c>settings.json</c>: <c>%APPDATA%\fluentdl-cli</c> on Windows,
/// <c>~/Library/Application Support/fluentdl-cli</c> on macOS, and <c>$XDG_CONFIG_HOME/fluentdl-cli</c> (default
/// <c>~/.config/fluentdl-cli</c>) on Linux. Values use FluentDL's LocalSettings.json format: every value is a JSON
/// string that holds the JSON-encoded setting. Writes are atomic, and on Linux and macOS the folder is created with
/// mode 0700 and the file with mode 0600. FluentDL Desktop's own settings files are never written.
/// </summary>
public static class CliConfigStore
{
    public const string SettingsPathEnvironmentVariable = "FLUENTDL_SETTINGS_PATH";
    public const string DirectoryName = "fluentdl-cli";
    public const string FileName = "settings.json";

    private const UnixFileMode OwnerOnlyDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static readonly IReadOnlyList<CliConfigKey> Keys =
    [
        new("deezer-arl", SettingKeys.DeezerArl, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_DEEZER_ARL"),
        new("qobuz-user-id", SettingKeys.QobuzId, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_QOBUZ_USER_ID"),
        new("qobuz-auth-token", SettingKeys.QobuzToken, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_QOBUZ_AUTH_TOKEN"),
        new("qobuz-app-id", SettingKeys.QobuzAppId, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_QOBUZ_APP_ID"),
        new("qobuz-app-secret", SettingKeys.QobuzAppSecret, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_QOBUZ_APP_SECRET"),
        new("spotify-client-id", SettingKeys.SpotifyClientId, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_SPOTIFY_CLIENT_ID"),
        new("spotify-client-secret", SettingKeys.SpotifyClientSecret, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_SPOTIFY_CLIENT_SECRET"),
        new("tidal-client-id", SettingKeys.TidalClientId, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_TIDAL_CLIENT_ID"),
        new("tidal-client-secret", SettingKeys.TidalClientSecret, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_TIDAL_CLIENT_SECRET"),
        new("download-dir", CliSettingKeys.DownloadDirectory, CliConfigValueKind.Path, IsSecret: false, "FLUENTDL_DOWNLOAD_DIR"),
        new("ffmpeg-path", CliSettingKeys.FFmpegPath, CliConfigValueKind.Path, IsSecret: false, "FLUENTDL_FFMPEG_PATH"),
        new("ytdlp-path", SettingKeys.YtdlpPath, CliConfigValueKind.Path, IsSecret: false, "FLUENTDL_YTDLP_PATH"),
        new("file-wildcard", CliSettingKeys.FileWildcard, CliConfigValueKind.String, IsSecret: false, null),
        new("subfolders", CliSettingKeys.Subfolders, CliConfigValueKind.Boolean, IsSecret: false, null),
        new("replaygain", CliSettingKeys.ReplayGainAutoApply, CliConfigValueKind.Boolean, IsSecret: false, null),
        new("output", CliSettingKeys.OutputFormat, CliConfigValueKind.OutputFormat, IsSecret: false, CliOutputResolver.OutputEnvironmentVariable),
        new("llm-match-enabled", SettingKeys.LlmMatchEnabled, CliConfigValueKind.Boolean, IsSecret: false, "FLUENTDL_LLM_MATCH_ENABLED"),
        new("llm-match-endpoint", SettingKeys.LlmMatchEndpoint, CliConfigValueKind.EndpointUrl, IsSecret: false, "FLUENTDL_LLM_MATCH_ENDPOINT"),
        new("llm-match-model", SettingKeys.LlmMatchModel, CliConfigValueKind.String, IsSecret: false, "FLUENTDL_LLM_MATCH_MODEL"),
        new("llm-match-api-key", SettingKeys.LlmMatchApiKey, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_LLM_MATCH_API_KEY"),
        new("llm-match-fallback-endpoint", SettingKeys.LlmMatchFallbackEndpoint, CliConfigValueKind.EndpointUrl, IsSecret: false, "FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT"),
        new("llm-match-fallback-model", SettingKeys.LlmMatchFallbackModel, CliConfigValueKind.String, IsSecret: false, "FLUENTDL_LLM_MATCH_FALLBACK_MODEL"),
        new("llm-match-fallback-api-key", SettingKeys.LlmMatchFallbackApiKey, CliConfigValueKind.String, IsSecret: true, "FLUENTDL_LLM_MATCH_FALLBACK_API_KEY"),
    ];

    public static readonly IReadOnlyList<CliEnvironmentOverride> EnvironmentOverrides = Keys
        .Where(k => k.EnvironmentVariable is not null)
        .Select(k => new CliEnvironmentOverride(k.EnvironmentVariable!, k.SettingKey, k.Kind))
        .ToArray();

    public static string KeyNames => string.Join(", ", Keys.Select(k => k.Name));

    public static bool TryGetKey(string? name, out CliConfigKey key)
    {
        key = Keys.FirstOrDefault(k => string.Equals(k.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))!;
        return key is not null;
    }

    /// <summary>Resolves the CLI settings file: <c>--settings</c>, then <c>FLUENTDL_SETTINGS_PATH</c>, then the default.</summary>
    public static string ResolvePath(string? explicitPath, Func<string, string?>? getEnvironmentVariable = null)
    {
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(ExpandHome(explicitPath.Trim()));

        var fromEnv = getEnv(SettingsPathEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return Path.GetFullPath(ExpandHome(fromEnv.Trim()));

        return DefaultPath(getEnv);
    }

    public static string DefaultPath(Func<string, string?>? getEnvironmentVariable = null) =>
        DefaultPathFor(
            CurrentPlatform,
            getEnvironmentVariable ?? Environment.GetEnvironmentVariable,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static CliPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? CliPlatform.Windows
        : OperatingSystem.IsMacOS() ? CliPlatform.MacOS
        : CliPlatform.Linux;

    internal static string DefaultPathFor(
        CliPlatform platform,
        Func<string, string?> getEnv,
        string? homeDirectory,
        string? appDataDirectory)
    {
        var home = !string.IsNullOrWhiteSpace(homeDirectory)
            ? homeDirectory
            : getEnv(platform == CliPlatform.Windows ? "USERPROFILE" : "HOME") ?? string.Empty;

        string root;
        switch (platform)
        {
            case CliPlatform.Windows:
                root = !string.IsNullOrWhiteSpace(appDataDirectory)
                    ? appDataDirectory
                    : getEnv("APPDATA") is { Length: > 0 } appData
                        ? appData
                        : Path.Combine(home, "AppData", "Roaming");
                break;
            case CliPlatform.MacOS:
                root = Path.Combine(home, "Library", "Application Support");
                break;
            default:
                // The XDG spec says relative XDG_CONFIG_HOME values are invalid and must be ignored.
                var xdg = getEnv("XDG_CONFIG_HOME");
                root = !string.IsNullOrWhiteSpace(xdg) && xdg.StartsWith('/')
                    ? xdg
                    : Path.Combine(home, ".config");
                break;
        }

        return Path.Combine(root, DirectoryName, FileName);
    }

    internal static string ExpandHome(string path)
    {
        if (path != "~"
            && !path.StartsWith("~/", StringComparison.Ordinal)
            && !path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return path;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(home))
            throw new ArgumentException("Cannot expand '~' because the user home directory is not set.", nameof(path));

        return path == "~"
            ? home
            : Path.Combine(home, path[2..].TrimStart('/', '\\'));
    }

    /// <summary>Validates <paramref name="raw"/> and encodes it the way FluentDL stores the setting.</summary>
    public static bool TryEncodeValue(CliConfigValueKind kind, string? raw, out string encoded, out string? error)
    {
        encoded = string.Empty;
        error = null;
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            error = "The value cannot be empty. Use 'config unset' to remove a setting.";
            return false;
        }

        switch (kind)
        {
            case CliConfigValueKind.Boolean:
                if (!TryParseBoolean(trimmed, out var flag))
                {
                    error = $"Expected true or false, not '{trimmed}'.";
                    return false;
                }
                encoded = flag ? "true" : "false";
                return true;

            case CliConfigValueKind.Path:
                try
                {
                    encoded = JsonConvert.SerializeObject(Path.GetFullPath(ExpandHome(trimmed.Trim('"'))));
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    error = $"Invalid path: {ex.Message}";
                    return false;
                }

            case CliConfigValueKind.EndpointUrl:
                var resolvedEndpoint = LlmMatchGuardrails.ResolvePresetOrEndpoint(trimmed);
                if (!LlmMatchGuardrails.TryNormalizeEndpoint(resolvedEndpoint, out _, out _, out var endpointError))
                {
                    error = endpointError ?? "Invalid endpoint URL.";
                    return false;
                }
                encoded = JsonConvert.SerializeObject(resolvedEndpoint);
                return true;

            case CliConfigValueKind.OutputFormat:
                if (!CliOutputResolver.TryParseFormat(trimmed, out var parsedFormat, out var formatError))
                {
                    error = formatError;
                    return false;
                }
                encoded = JsonConvert.SerializeObject(CliOutputResolver.FormatName(parsedFormat));
                return true;

            default:
                encoded = JsonConvert.SerializeObject(trimmed);
                return true;
        }
    }

    internal static bool TryParseBoolean(string raw, out bool value)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "yes" or "on":
                value = true;
                return true;
            case "false" or "0" or "no" or "off":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    /// <summary>Reads the file, or returns an empty dictionary when it doesn't exist.</summary>
    public static Dictionary<string, string> Read(string path) =>
        File.Exists(path)
            ? CliSettingsService.ReadJsonFile(path)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    public static void Set(string path, CliConfigKey key, string encodedValue)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureNotDesktopSettings(fullPath);

        var values = Read(fullPath);
        values[key.SettingKey] = encodedValue;
        Write(fullPath, values);
    }

    /// <returns><see langword="true"/> when the key was present and has been removed.</returns>
    public static bool Unset(string path, CliConfigKey key)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureNotDesktopSettings(fullPath);

        if (!File.Exists(fullPath))
            return false;

        var values = Read(fullPath);
        if (!values.Remove(key.SettingKey))
            return false;

        Write(fullPath, values);
        return true;
    }

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="values"/> (temp file, then move).</summary>
    public static void Write(string path, IReadOnlyDictionary<string, string> values)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureNotDesktopSettings(fullPath);

        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new IOException($"'{fullPath}' has no parent folder.");
        CreatePrivateDirectory(directory);

        var bytes = Serialize(values);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = OwnerOnlyFileMode;

            using (var stream = new FileStream(tempPath, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fullPath, OwnerOnlyFileMode);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static byte[] Serialize(IReadOnlyDictionary<string, string> values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in values)
                writer.WriteString(key, value);
            writer.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        var bytes = buffer.ToArray();
        CryptographicOperations.ZeroMemory(buffer.GetBuffer());
        return bytes;
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (Directory.Exists(directory))
            return;

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        // Only the folder that holds settings.json gets 0700. Parents such as ~/.config keep the default mode.
        var parent = Path.GetDirectoryName(directory);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        Directory.CreateDirectory(directory, OwnerOnlyDirectoryMode);
    }

    /// <summary>Refuses to write any of FluentDL Desktop's settings locations.</summary>
    internal static void EnsureNotDesktopSettings(string fullPath)
    {
        var normalized = StripDevicePrefix(Path.GetFullPath(fullPath));
        var resolved = ResolveFinalPath(normalized);

        CheckDesktopPath(normalized, fullPath);
        if (!string.Equals(resolved, normalized, StringComparison.Ordinal))
            CheckDesktopPath(resolved, fullPath);
    }

    private static void CheckDesktopPath(string candidatePath, string originalPath)
    {
        if (string.Equals(Path.GetExtension(candidatePath), ".dat", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to write '{originalPath}': fluentdl-cli never modifies FluentDL Desktop's settings hives.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedPath = Path.TrimEndingDirectorySeparator(candidatePath);

        foreach (var candidate in CliSettingsService.DesktopCandidates())
        {
            var desktopPath = Path.TrimEndingDirectorySeparator(StripDevicePrefix(Path.GetFullPath(candidate.Path)));
            if (string.Equals(desktopPath, trimmedPath, comparison))
                throw new InvalidOperationException($"Refusing to write '{originalPath}': fluentdl-cli never modifies FluentDL Desktop's settings. Use the CLI's own settings file instead.");

            if (candidate.IsHive)
            {
                var settingsDir = Path.GetDirectoryName(desktopPath);
                if (!string.IsNullOrEmpty(settingsDir))
                {
                    var trimmedDir = Path.TrimEndingDirectorySeparator(settingsDir);
                    var dirPrefix = trimmedDir.EndsWith(Path.DirectorySeparatorChar)
                        ? trimmedDir
                        : trimmedDir + Path.DirectorySeparatorChar;
                    if (string.Equals(trimmedPath, trimmedDir, comparison)
                        || trimmedPath.StartsWith(dirPrefix, comparison))
                    {
                        throw new InvalidOperationException($"Refusing to write '{originalPath}': fluentdl-cli never modifies FluentDL Desktop's settings hives.");
                    }
                }
            }
        }
    }

    private static string StripDevicePrefix(string path)
    {
        if (!OperatingSystem.IsWindows())
            return path;

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static string ResolveFinalPath(string fullPath)
    {
        var current = StripDevicePrefix(Path.GetFullPath(fullPath));
        for (var hop = 0; hop < 16; hop++)
        {
            var changed = false;
            var tail = new Stack<string>();
            var probe = current;
            while (!string.IsNullOrEmpty(probe))
            {
                try
                {
                    // Directory.ResolveLinkTarget handles existing directory symlinks/junctions; File.ResolveLinkTarget
                    // also resolves dangling file/directory symlinks without requiring stat() on the target.
                    var target = Directory.Exists(probe)
                        ? Directory.ResolveLinkTarget(probe, returnFinalTarget: true)
                        : File.ResolveLinkTarget(probe, returnFinalTarget: true);

                    if (target is not null)
                    {
                        var resolved = StripDevicePrefix(Path.GetFullPath(target.FullName));
                        while (tail.Count > 0)
                            resolved = Path.Combine(resolved, tail.Pop());
                        if (!string.Equals(resolved, current, StringComparison.Ordinal))
                        {
                            current = resolved;
                            changed = true;
                        }
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Continue checking parent segments if this segment cannot be inspected.
                }

                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
                    break;
                var name = Path.GetFileName(probe);
                if (!string.IsNullOrEmpty(name))
                    tail.Push(name);
                probe = parent;
            }

            if (!changed)
                break;
        }

        return StripDevicePrefix(Path.GetFullPath(current));
    }
}
