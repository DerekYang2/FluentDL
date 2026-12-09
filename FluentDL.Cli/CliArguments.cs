using FluentDL.Core.Sources;

namespace FluentDL.Cli;

public enum CliCommandKind
{
    Help,
    WishlistDownload,
    CheckSettings,
    Stream,
    UpdateYtdlp,
}

public enum CliQuality
{
    Lossless,
    Mp3,
}

public sealed record CliOptions(
    CliCommandKind Command,
    IReadOnlyList<string> Sources,
    CliQuality Quality,
    string? OutputDirectory,
    string? SettingsPath,
    bool RemoveDone,
    bool StrictIsrc,
    bool DryRun,
    bool AllowLossy = false,
    bool IncludeOwned = false,
    bool PreferYtdlp = false,
    string? YtdlpPath = null);

public sealed record CliParseResult(CliOptions? Options, string? Error)
{
    public bool IsSuccess => Options is not null && Error is null;
}

public static class CliArguments
{
    public static readonly IReadOnlyList<string> DefaultSources =
    [
        SourceIds.Qobuz,
        SourceIds.Tidal,
        SourceIds.Deezer,
    ];

    public static readonly IReadOnlyList<string> DefaultStreamSources =
    [
        SourceIds.Tidal,
        SourceIds.Deezer,
        SourceIds.Qobuz,
    ];

    public static readonly IReadOnlySet<string> SupportedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SourceIds.Qobuz,
        SourceIds.Tidal,
        SourceIds.Deezer,
        SourceIds.YouTube,
    };

    public static string HelpText => """
        fluentdl-cli - Headless FluentDL plugin for Hydrate Player (Wishlist Actions & Stream Providers)

        Usage:
          fluentdl-cli wishlist-download [options]
          fluentdl-cli stream [options]
          fluentdl-cli check-settings [--settings <path>]
          fluentdl-cli update-ytdlp [--ytdlp <path>] [--settings <path>]
          fluentdl-cli --help

        Commands:
          wishlist-download   Read Hydrate Wishlist JSON from stdin, match and download tracks,
                              and stream JSONL progress events to stdout.
          stream              Implement Hydrate Player's streamProviders v1 protocol (smartShuffle
                              and preview modes), reading one JSON request from stdin and writing
                              a single compact JSON response line to stdout.
          check-settings      Report where FluentDL settings are loaded from and which sources
                              have credentials configured (booleans only, no secrets).
          update-ytdlp        Locate yt-dlp.exe and run self-update (-U), emitting a JSON report.

        Options for wishlist-download:
          --sources <list>    Comma-separated source order (default: qobuz,tidal,deezer).
                              Supported: qobuz, tidal, deezer, youtube
          --quality <mode>    Download quality: lossless or mp3 (default: lossless).
          --allow-lossy       Allow lossy fallback when --quality lossless is requested.
          --out <dir>         Output directory (overrides stdin musicFolders and FluentDL settings).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          --remove-done       Set "remove": true on done events (omitted otherwise; always false during --dry-run).
          --strict-isrc       Match tracks by ISRC only when resolving across sources.
          --include-owned     Download items even when marked owned in the Wishlist payload.
          --dry-run           Resolve matches without downloading files.
          -h, --help          Show this help text.

        Options for stream:
          --sources <list>    Comma-separated source order (default: tidal,deezer,qobuz, or youtube
                              when --prefer-ytdlp is passed without --sources).
                              Supported: qobuz, tidal, deezer, youtube
          --quality <mode>    Download quality: lossless or mp3 (default: lossless).
          --allow-lossy       Allow lossy fallback when --quality lossless is requested.
          --prefer-ytdlp      Prefer yt-dlp for YouTube preview/smartShuffle streaming.
          --ytdlp <path>      Explicit path to yt-dlp.exe (or directory containing it).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          --strict-isrc       Match tracks by ISRC only when resolving across sources.
          -h, --help          Show this help text.

        Options for update-ytdlp:
          --ytdlp <path>      Explicit path to yt-dlp.exe (or directory containing it).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help          Show this help text.
        """;

    public static CliParseResult Parse(string[] args)
    {
        if (args.Length == 0)
            return new CliParseResult(null, "Missing command. Use 'wishlist-download', 'stream', 'check-settings', 'update-ytdlp', or '--help'.");

        var first = args[0].Trim();
        if (IsHelpToken(first))
            return Success(CliCommandKind.Help);

        if (string.Equals(first, "check-settings", StringComparison.OrdinalIgnoreCase))
            return ParseCheckSettings(args[1..]);

        if (string.Equals(first, "wishlist-download", StringComparison.OrdinalIgnoreCase))
            return ParseWishlistDownload(args[1..]);

        if (string.Equals(first, "stream", StringComparison.OrdinalIgnoreCase))
            return ParseStream(args[1..]);

        if (string.Equals(first, "update-ytdlp", StringComparison.OrdinalIgnoreCase))
            return ParseUpdateYtdlp(args[1..]);

        return new CliParseResult(null, $"Unknown command '{first}'. Use 'wishlist-download', 'stream', 'check-settings', 'update-ytdlp', or '--help'.");
    }

    private static CliParseResult ParseCheckSettings(string[] args)
    {
        string? settingsPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--settings", out var value, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = value;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for check-settings.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.CheckSettings,
                Sources: DefaultSources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false),
            null);
    }

    private static CliParseResult ParseWishlistDownload(string[] args)
    {
        IReadOnlyList<string> sources = DefaultSources;
        var quality = CliQuality.Lossless;
        string? outputDirectory = null;
        string? settingsPath = null;
        var removeDone = false;
        var strictIsrc = false;
        var dryRun = false;
        var allowLossy = false;
        var includeOwned = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                var parsed = ParseSources(rawSources!);
                if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                sources = parsed.Sources!;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--quality", out var rawQuality, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                if (string.Equals(rawQuality, "lossless", StringComparison.OrdinalIgnoreCase))
                {
                    quality = CliQuality.Lossless;
                }
                else if (string.Equals(rawQuality, "mp3", StringComparison.OrdinalIgnoreCase))
                {
                    quality = CliQuality.Mp3;
                }
                else
                {
                    return new CliParseResult(null, $"Invalid quality '{rawQuality}'. Expected 'lossless' or 'mp3'.");
                }
                continue;
            }

            if (TryReadValueOption(args, ref i, "--out", out var rawOut, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                outputDirectory = rawOut;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (string.Equals(token, "--remove-done", StringComparison.OrdinalIgnoreCase))
            {
                removeDone = true;
                continue;
            }

            if (string.Equals(token, "--strict-isrc", StringComparison.OrdinalIgnoreCase))
            {
                strictIsrc = true;
                continue;
            }

            if (string.Equals(token, "--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
                continue;
            }

            if (string.Equals(token, "--allow-lossy", StringComparison.OrdinalIgnoreCase))
            {
                allowLossy = true;
                continue;
            }

            if (string.Equals(token, "--include-owned", StringComparison.OrdinalIgnoreCase))
            {
                includeOwned = true;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for wishlist-download.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.WishlistDownload,
                Sources: sources,
                Quality: quality,
                OutputDirectory: outputDirectory,
                SettingsPath: settingsPath,
                RemoveDone: removeDone,
                StrictIsrc: strictIsrc,
                DryRun: dryRun,
                AllowLossy: allowLossy,
                IncludeOwned: includeOwned),
            null);
    }

    private static CliParseResult ParseStream(string[] args)
    {
        IReadOnlyList<string>? explicitSources = null;
        var quality = CliQuality.Lossless;
        string? settingsPath = null;
        string? ytdlpPath = null;
        var allowLossy = false;
        var preferYtdlp = false;
        var strictIsrc = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                var parsed = ParseSources(rawSources!);
                if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                explicitSources = parsed.Sources!;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--quality", out var rawQuality, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                if (string.Equals(rawQuality, "lossless", StringComparison.OrdinalIgnoreCase))
                {
                    quality = CliQuality.Lossless;
                }
                else if (string.Equals(rawQuality, "mp3", StringComparison.OrdinalIgnoreCase))
                {
                    quality = CliQuality.Mp3;
                }
                else
                {
                    return new CliParseResult(null, $"Invalid quality '{rawQuality}'. Expected 'lossless' or 'mp3'.");
                }
                continue;
            }

            if (TryReadValueOption(args, ref i, "--ytdlp", out var rawYtdlp, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                ytdlpPath = rawYtdlp;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (string.Equals(token, "--allow-lossy", StringComparison.OrdinalIgnoreCase))
            {
                allowLossy = true;
                continue;
            }

            if (string.Equals(token, "--prefer-ytdlp", StringComparison.OrdinalIgnoreCase))
            {
                preferYtdlp = true;
                continue;
            }

            if (string.Equals(token, "--strict-isrc", StringComparison.OrdinalIgnoreCase))
            {
                strictIsrc = true;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for stream.");
        }

        IReadOnlyList<string> resolvedSources = explicitSources
            ?? (preferYtdlp ? [SourceIds.YouTube] : DefaultStreamSources);

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.Stream,
                Sources: resolvedSources,
                Quality: quality,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: strictIsrc,
                DryRun: false,
                AllowLossy: allowLossy,
                IncludeOwned: false,
                PreferYtdlp: preferYtdlp,
                YtdlpPath: ytdlpPath),
            null);
    }

    private static CliParseResult ParseUpdateYtdlp(string[] args)
    {
        string? ytdlpPath = null;
        string? settingsPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--ytdlp", out var rawYtdlp, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                ytdlpPath = rawYtdlp;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for update-ytdlp.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.UpdateYtdlp,
                Sources: [SourceIds.YouTube],
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                YtdlpPath: ytdlpPath),
            null);
    }

    private static (IReadOnlyList<string>? Sources, string? Error) ParseSources(string raw)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.ToLowerInvariant();
            if (!SupportedSources.Contains(normalized))
                return (null, $"Unsupported source '{part}'. Supported sources: qobuz, tidal, deezer, youtube.");
            if (seen.Add(normalized))
                list.Add(normalized);
        }

        if (list.Count == 0)
            return (null, "--sources requires at least one source (qobuz, tidal, deezer, youtube).");

        return (list, null);
    }

    private static bool TryReadValueOption(string[] args, ref int index, string optionName, out string? value, out string? error)
    {
        value = null;
        error = null;
        var token = args[index];

        if (string.Equals(token, optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length)
            {
                error = $"Option '{optionName}' requires a value.";
                return true;
            }

            value = args[++index];
            if (string.IsNullOrWhiteSpace(value))
            {
                error = $"Option '{optionName}' cannot be empty.";
                return true;
            }

            return true;
        }

        var prefix = optionName + "=";
        if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = token[prefix.Length..];
            if (string.IsNullOrWhiteSpace(value))
            {
                error = $"Option '{optionName}' cannot be empty.";
                return true;
            }

            return true;
        }

        return false;
    }

    private static bool IsHelpToken(string token) =>
        string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "help", StringComparison.OrdinalIgnoreCase);

    private static CliParseResult Success(CliCommandKind kind) =>
        new(new CliOptions(kind, DefaultSources, CliQuality.Lossless, null, null, false, false, false), null);
}
