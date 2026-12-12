using FluentDL.Cli.Settings;
using FluentDL.Core.Contracts.Services;
using FluentDL.Models;

namespace FluentDL.Cli.Pipeline;

/// <summary>
/// Resolves output directories and builds clean sanitized track file paths, respecting FluentDL's optional
/// subfolder and filename wildcard settings and matching FluentDL's default pattern
/// (<c>{position}. {artist} - {title} [{isrc}]</c> or <c>{position}. {artist} - {title}</c>).
/// </summary>
public static class TrackPathBuilder
{
    public const string DefaultFileWildcard = "{position}. {artist} - {title}";
    public const string DefaultFileWildcardWithIsrc = "{position}. {artist} - {title} [{isrc}]";
    public const string DefaultSubfolderWildcard = "{artist}/{year} - {album}";

    private const int MaxFileNameLength = 160;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // Windows' invalid file name characters on every platform, so Linux and macOS downloads get the same names as
    // Windows ones and stay valid when copied to NTFS or exFAT drives.
    private static readonly char[] InvalidFileNameChars =
    [
        .. Enumerable.Range(0, 32).Select(i => (char)i),
        '"', '<', '>', '|', ':', '*', '?', '\\', '/',
    ];

    /// <summary>
    /// Output directory precedence:
    /// 1. Explicit <c>--out</c> directory.
    /// 2. First valid entry in stdin <c>musicFolders</c> (preferring an existing directory).
    /// 3. FluentDL's saved <c>download_directory</c> setting.
    /// 4. User's Music folder.
    /// </summary>
    public static async Task<string> ResolveOutputDirectoryAsync(
        string? explicitOut,
        IReadOnlyList<string>? musicFolders,
        ILocalSettingsService settings,
        Func<string, bool>? directoryExists = null)
    {
        var dirExists = directoryExists ?? Directory.Exists;

        if (TryNormalizePath(explicitOut, out var cliOut))
            return cliOut;

        if (musicFolders is { Count: > 0 })
        {
            string? firstValidRooted = null;
            foreach (var candidate in musicFolders)
            {
                if (!TryNormalizePath(candidate, out var normalized))
                    continue;

                if (dirExists(normalized))
                    return normalized;

                if (firstValidRooted is null && IsRootAvailable(normalized, dirExists))
                    firstValidRooted = normalized;
            }

            if (firstValidRooted is not null)
                return firstValidRooted;
        }

        var savedDir = await settings.ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory);
        if (TryNormalizePath(savedDir, out var fromSettings))
            return fromSettings;

        var myMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (TryNormalizePath(myMusic, out var userMusic))
            return userMusic;

        return Path.GetFullPath(Environment.CurrentDirectory);
    }

    public static async Task<string> BuildPathWithoutExtensionAsync(
        SongSearchObject song,
        string baseOutputDirectory,
        ILocalSettingsService settings,
        bool createDirectories = true)
    {
        ArgumentNullException.ThrowIfNull(song);
        var directory = Path.GetFullPath(baseOutputDirectory);

        var createSubfolders = await settings.ReadSettingAsync<bool>(CliSettingKeys.Subfolders);
        if (createSubfolders)
        {
            var subfolderWildcard = await settings.ReadSettingAsync<string>(CliSettingKeys.SubfolderWildcard);
            if (string.IsNullOrWhiteSpace(subfolderWildcard))
                subfolderWildcard = DefaultSubfolderWildcard;

            var evaluatedSubfolder = GetSafeDirectoryPath(EvaluateWildcard(song, subfolderWildcard));
            if (!string.IsNullOrWhiteSpace(evaluatedSubfolder))
                directory = Path.Combine(directory, evaluatedSubfolder);
        }

        if (createDirectories)
            Directory.CreateDirectory(directory);

        var fileWildcard = await settings.ReadSettingAsync<string>(CliSettingKeys.FileWildcard);
        if (string.IsNullOrWhiteSpace(fileWildcard))
        {
            fileWildcard = string.IsNullOrWhiteSpace(song.Isrc)
                ? DefaultFileWildcard
                : DefaultFileWildcardWithIsrc;
        }

        var rawName = EvaluateWildcard(song, fileWildcard);
        if (string.IsNullOrWhiteSpace(rawName))
            rawName = string.IsNullOrWhiteSpace(song.Id) ? "track" : $"track_{song.Id}";

        var safeFileName = GetSafeFilename(rawName);
        return Path.GetFullPath(Path.Combine(directory, safeFileName));
    }

    public static string GetSafeFilename(string filename)
    {
        var cleaned = string.Join("_", (filename ?? string.Empty).Trim().Split(InvalidFileNameChars));
        cleaned = cleaned.Trim().TrimEnd('.', ' ');

        if (cleaned.Length > MaxFileNameLength)
        {
            cleaned = TruncateWithPreservedIsrc(cleaned, MaxFileNameLength, useUtf8Bytes: false);
        }

        // Enforce a 200-byte UTF-8 filename budget on Unix so multi-byte titles (e.g., CJK) plus extensions and
        // temporary staging suffixes never exceed Linux's 255-byte NAME_MAX.
        if (!OperatingSystem.IsWindows() && System.Text.Encoding.UTF8.GetByteCount(cleaned) > 200)
        {
            cleaned = TruncateWithPreservedIsrc(cleaned, 200, useUtf8Bytes: true);
        }

        if (string.IsNullOrWhiteSpace(cleaned))
            return "_";

        var dotIndex = cleaned.IndexOf('.');
        var stem = (dotIndex >= 0 ? cleaned[..dotIndex] : cleaned).TrimEnd(' ');
        if (ReservedWindowsNames.Contains(stem))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    internal static string TruncateWithPreservedIsrc(string cleaned, int maxBudget, bool useUtf8Bytes)
    {
        // Preserve a trailing " [ISRC]" suffix when truncating very long track titles so distinct recordings
        // sharing a long prefix do not collide on disk.
        string? preservedSuffix = null;
        var bracketOpen = cleaned.LastIndexOf(" [", StringComparison.Ordinal);
        if (bracketOpen > 0 && cleaned.EndsWith(']'))
        {
            var suffix = cleaned[bracketOpen..];
            var inner = suffix[2..^1];
            if (inner.Length is >= 8 and <= 20 && inner.All(char.IsAsciiLetterOrDigit))
                preservedSuffix = suffix;
        }

        int Measure(string s) => useUtf8Bytes ? System.Text.Encoding.UTF8.GetByteCount(s) : s.Length;

        if (preservedSuffix is not null && maxBudget > Measure(preservedSuffix) + 8)
        {
            var prefixBudget = maxBudget - Measure(preservedSuffix);
            return TruncatePrefix(cleaned[..bracketOpen], prefixBudget, useUtf8Bytes).TrimEnd('.', ' ') + preservedSuffix;
        }

        return TruncatePrefix(cleaned, maxBudget, useUtf8Bytes).TrimEnd('.', ' ');
    }

    private static string TruncatePrefix(string text, int budget, bool useUtf8Bytes)
    {
        if (!useUtf8Bytes)
        {
            if (text.Length <= budget)
                return text;
            var cut = budget;
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
                cut--;
            return text[..cut];
        }

        var used = 0;
        var lastGoodIndex = 0;
        for (var i = 0; i < text.Length;)
        {
            var runeLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var runeBytes = System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(i, runeLen));
            if (used + runeBytes > budget)
                break;
            used += runeBytes;
            i += runeLen;
            lastGoodIndex = i;
        }

        return text[..lastGoodIndex];
    }

    public static string GetSafeDirectoryPath(string path)
    {
        var normalized = (path ?? string.Empty).Trim().Replace('/', '\\');
        var segments = normalized
            .Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s is not "." and not "..")
            .Select(GetSafeFilename)
            .ToList();
        return string.Join(Path.DirectorySeparatorChar, segments);
    }

    public static string EvaluateWildcard(SongSearchObject song, string wildcard)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (string.IsNullOrEmpty(wildcard))
            return string.Empty;

        static string SanitizeToken(string? s) =>
            string.IsNullOrEmpty(s) ? string.Empty : s.Replace('/', '_').Replace('\\', '_');

        var album = SanitizeToken(song.AlbumName);
        var artistsAll = SanitizeToken(song.Artists);
        var artistsSorted = SanitizeToken(GetSortedArtists(song.Artists));
        var artistFirst = SanitizeToken(FirstArtist(song.Artists));
        var id = SanitizeToken(song.Id);
        var isrc = SanitizeToken(song.Isrc);
        var position = SanitizeToken(string.IsNullOrWhiteSpace(song.TrackPosition) ? "1" : song.TrackPosition);
        var date = SanitizeToken(song.ReleaseDate);
        var year = (song.ReleaseDate?.Length ?? 0) >= 4 ? SanitizeToken(song.ReleaseDate![..4]) : "YYYY";
        var title = SanitizeToken(song.Title);

        return wildcard
            .Replace("{album}", album, StringComparison.Ordinal)
            .Replace("{artist}", artistFirst, StringComparison.Ordinal)
            .Replace("{artists}", artistsAll, StringComparison.Ordinal)
            .Replace("{artists_sorted}", artistsSorted, StringComparison.Ordinal)
            .Replace("{id}", id, StringComparison.Ordinal)
            .Replace("{isrc}", isrc, StringComparison.Ordinal)
            .Replace("{position}", position, StringComparison.Ordinal)
            .Replace("{date}", date, StringComparison.Ordinal)
            .Replace("{year}", year, StringComparison.Ordinal)
            .Replace("{title}", title, StringComparison.Ordinal)
            .Trim();
    }

    private static string FirstArtist(string? artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
            return string.Empty;
        return artists.Split(',')[0].Trim();
    }

    private static string GetSortedArtists(string? artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
            return string.Empty;

        var sorted = artists
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", sorted);
    }

    private static bool TryNormalizePath(string? raw, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return false;

        try
        {
            var expanded = CliConfigStore.ExpandHome(trimmed);
            fullPath = Path.GetFullPath(expanded);
            return Path.IsPathRooted(fullPath);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRootAvailable(string fullPath, Func<string, bool> directoryExists)
    {
        var root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrEmpty(root) && directoryExists(root);
    }
}
