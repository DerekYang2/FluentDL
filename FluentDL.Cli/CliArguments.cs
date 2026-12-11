using FluentDL.Core.Sources;

namespace FluentDL.Cli;

public enum CliCommandKind
{
    Help,
    Download,
    CheckSettings,
    Stream,
    UpdateYtdlp,
    PlaylistsList,
    PlaylistsTracks,
    Search,
    Match,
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
    string? YtdlpPath = null,
    string? PlaylistUrl = null,
    string? PlaylistSource = null,
    string? PlaylistId = null,
    string? PlaylistName = null,
    bool JsonLines = false,
    bool TagFromInput = false,
    string? Query = null,
    string? Title = null,
    string? Artist = null,
    string? Album = null,
    string? Isrc = null,
    int? DurationMs = null,
    int Limit = 10);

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

    public static readonly IReadOnlyList<string> DefaultPlaylistSources =
    [
        SourceIds.Spotify,
        SourceIds.Tidal,
        SourceIds.Qobuz,
        SourceIds.Deezer,
    ];

    public static readonly IReadOnlySet<string> SupportedPlaylistSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SourceIds.Spotify,
        SourceIds.Tidal,
        SourceIds.Qobuz,
        SourceIds.Deezer,
    };

    public static readonly IReadOnlyList<string> DefaultLookupSources =
    [
        SourceIds.Qobuz,
        SourceIds.Tidal,
        SourceIds.Deezer,
        SourceIds.YouTube,
    ];

    public static readonly IReadOnlySet<string> SupportedLookupSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SourceIds.Spotify,
        SourceIds.Tidal,
        SourceIds.Qobuz,
        SourceIds.Deezer,
        SourceIds.YouTube,
    };

    public static readonly IReadOnlySet<string> SupportedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SourceIds.Qobuz,
        SourceIds.Tidal,
        SourceIds.Deezer,
        SourceIds.YouTube,
    };

    public static string HelpText => """
        fluentdl-cli - Headless command-line interface for FluentDL

        Usage:
          fluentdl-cli download [options]
          fluentdl-cli stream [options]
          fluentdl-cli search [<query>] [options]
          fluentdl-cli match [options]
          fluentdl-cli playlists list [options]
          fluentdl-cli playlists tracks [options]
          fluentdl-cli check-settings [--settings <path>]
          fluentdl-cli update-ytdlp [--ytdlp <path>] [--settings <path>]
          fluentdl-cli --help

        Commands:
          download            Read a JSON track list from stdin, match and download tracks,
                              and stream JSONL progress events to stdout.
          stream              Resolve a stream URL or staged audio file from a JSON request on stdin
                              and write a single compact JSON response line to stdout.
          search              Search tracks across one or more FluentDL sources and print JSON candidates.
          match               Match one track (flags) or a batch (JSON on stdin) across every requested
                              source and print per-source match details, IDs, URLs, and duration deltas.
          playlists list      List owned playlists across signed-in FluentDL accounts as JSON.
          playlists tracks    Fetch all tracks in a public or signed-in playlist (by URL or source + ID,
                              or from a JSON request on stdin) as JSON or streaming JSONL.
          check-settings      Report where FluentDL settings are loaded from and which sources
                              have credentials configured (booleans only, no secrets).
          update-ytdlp        Locate yt-dlp.exe and run self-update (-U), emitting a JSON report.

        Options for download:
          --sources <list>    Comma-separated source order (default: qobuz,tidal,deezer).
                              Supported: qobuz, tidal, deezer, youtube
          --quality <mode>    Download quality: lossless or mp3 (default: lossless).
          --allow-lossy       Allow lossy fallback when --quality lossless is requested.
          --out <dir>         Output directory (overrides stdin musicFolders and FluentDL settings).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          --remove-done       Set "remove": true on done events (omitted otherwise; always false during --dry-run).
          --strict-isrc       Match tracks by ISRC only when resolving across sources.
          --include-owned     Download items even when marked owned in the input payload.
          --dry-run           Resolve matches without downloading files.
          --tag-from-input    Override filenames and embedded tags from metadataUrl / catalog IDs / input fields
                              on any source (enabled automatically for YouTube fallbacks).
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

        Options for playlists list:
          --sources <list>    Comma-separated sources to query (default: spotify,tidal,qobuz,deezer).
                              Supported: spotify, tidal, qobuz, deezer
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help          Show this help text.

        Options for playlists tracks:
          --url <url>         Playlist URL or spotify:playlist:<id> URI (Spotify, TIDAL, Qobuz, Deezer, YouTube).
          --source <source>   Source ID when using --id (spotify, tidal, qobuz, deezer, youtube).
          --id <id>           Playlist ID on --source (for example from 'playlists list').
          --name <name>       Optional playlist name hint.
          --jsonl             Stream JSONL status, playlist, track chunk, and done events to stdout.
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help          Show this help text.
          (If neither --url nor --source/--id is passed, reads a JSON request from stdin.)

        Options for search:
          <query> | --query <q> Free-text search query.
          --title <t>           Track title filter (uses structured search when combined with --artist/--album).
          --artist <a>          Artist filter.
          --album <al>          Album filter.
          --sources <list>      Comma-separated sources (default: qobuz,tidal,deezer,youtube).
                                Supported: spotify, tidal, qobuz, deezer, youtube
          --limit <n>           Maximum results per source (1-50, default: 10).
          --settings <path>     Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help            Show this help text.

        Options for match:
          --title <t>           Track title (or pipe JSON track/batch on stdin).
          --artist <a>          Artist name (or comma-separated artists).
          --album <al>          Optional album name.
          --isrc <isrc>         Optional ISRC.
          --duration-ms <ms>    Optional track duration in milliseconds.
          --sources <list>      Comma-separated sources to query (default: qobuz,tidal,deezer,youtube).
                                Supported: spotify, tidal, qobuz, deezer, youtube
          --strict-isrc         Require ISRC matching on supporting sources.
          --settings <path>     Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help            Show this help text.

        Options for update-ytdlp:
          --ytdlp <path>      Explicit path to yt-dlp.exe (or directory containing it).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help          Show this help text.
        """;

    public static CliParseResult Parse(string[] args)
    {
        if (args.Length == 0)
            return new CliParseResult(null, "Missing command. Use 'download', 'stream', 'search', 'match', 'playlists', 'check-settings', 'update-ytdlp', or '--help'.");

        var first = args[0].Trim();
        if (IsHelpToken(first))
            return Success(CliCommandKind.Help);

        if (string.Equals(first, "check-settings", StringComparison.OrdinalIgnoreCase))
            return ParseCheckSettings(args[1..]);

        if (string.Equals(first, "download", StringComparison.OrdinalIgnoreCase))
            return ParseDownload(args[1..]);

        if (string.Equals(first, "stream", StringComparison.OrdinalIgnoreCase))
            return ParseStream(args[1..]);

        if (string.Equals(first, "search", StringComparison.OrdinalIgnoreCase))
            return ParseSearch(args[1..]);

        if (string.Equals(first, "match", StringComparison.OrdinalIgnoreCase))
            return ParseMatch(args[1..]);

        if (string.Equals(first, "playlists", StringComparison.OrdinalIgnoreCase))
            return ParsePlaylists(args[1..]);

        if (string.Equals(first, "update-ytdlp", StringComparison.OrdinalIgnoreCase))
            return ParseUpdateYtdlp(args[1..]);

        return new CliParseResult(null, $"Unknown command '{first}'. Use 'download', 'stream', 'search', 'match', 'playlists', 'check-settings', 'update-ytdlp', or '--help'.");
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

    private static CliParseResult ParseDownload(string[] args)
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
        var tagFromInput = false;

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

            if (string.Equals(token, "--tag-from-input", StringComparison.OrdinalIgnoreCase))
            {
                tagFromInput = true;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for download.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.Download,
                Sources: sources,
                Quality: quality,
                OutputDirectory: outputDirectory,
                SettingsPath: settingsPath,
                RemoveDone: removeDone,
                StrictIsrc: strictIsrc,
                DryRun: dryRun,
                AllowLossy: allowLossy,
                IncludeOwned: includeOwned,
                TagFromInput: tagFromInput),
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

    private static CliParseResult ParseSearch(string[] args)
    {
        IReadOnlyList<string> sources = DefaultLookupSources;
        string? query = null;
        string? title = null;
        string? artist = null;
        string? album = null;
        string? settingsPath = null;
        var limit = 10;
        var endOfOptions = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!endOfOptions && token == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (endOfOptions)
            {
                query = string.IsNullOrWhiteSpace(query) ? token : $"{query} {token}";
                continue;
            }

            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--query", out var rawQuery, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                query = rawQuery;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--title", out var rawTitle, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                title = rawTitle;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--artist", out var rawArtist, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                artist = rawArtist;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--album", out var rawAlbum, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                album = rawAlbum;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                var parsed = ParseLookupSources(rawSources!);
                if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                sources = parsed.Sources!;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--limit", out var rawLimit, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                if (!int.TryParse(rawLimit, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedLimit)
                    || parsedLimit < 1
                    || parsedLimit > 50)
                {
                    return new CliParseResult(null, $"Invalid --limit '{rawLimit}'. Expected an integer between 1 and 50.");
                }
                limit = parsedLimit;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (!token.StartsWith('-'))
            {
                query = string.IsNullOrWhiteSpace(query) ? token : $"{query} {token}";
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for search.");
        }

        if (string.IsNullOrWhiteSpace(query)
            && string.IsNullOrWhiteSpace(title)
            && string.IsNullOrWhiteSpace(artist)
            && string.IsNullOrWhiteSpace(album))
        {
            return new CliParseResult(null, "Missing search query. Pass a query string or at least one of --title, --artist, or --album.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.Search,
                Sources: sources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                Query: query,
                Title: title,
                Artist: artist,
                Album: album,
                Limit: limit),
            null);
    }

    private static CliParseResult ParseMatch(string[] args)
    {
        IReadOnlyList<string> sources = DefaultLookupSources;
        string? title = null;
        string? artist = null;
        string? album = null;
        string? isrc = null;
        int? durationMs = null;
        string? settingsPath = null;
        var strictIsrc = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--title", out var rawTitle, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                title = rawTitle;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--artist", out var rawArtist, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                artist = rawArtist;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--album", out var rawAlbum, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                album = rawAlbum;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--isrc", out var rawIsrc, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                isrc = rawIsrc;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--duration-ms", out var rawDuration, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                if (!int.TryParse(rawDuration, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedDuration)
                    || parsedDuration <= 0)
                {
                    return new CliParseResult(null, $"Invalid --duration-ms '{rawDuration}'. Expected a positive integer.");
                }
                durationMs = parsedDuration;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                var parsed = ParseLookupSources(rawSources!);
                if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                sources = parsed.Sources!;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (string.Equals(token, "--strict-isrc", StringComparison.OrdinalIgnoreCase))
            {
                strictIsrc = true;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for match.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.Match,
                Sources: sources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: strictIsrc,
                DryRun: false,
                Title: title,
                Artist: artist,
                Album: album,
                Isrc: isrc,
                DurationMs: durationMs),
            null);
    }

    private static (IReadOnlyList<string>? Sources, string? Error) ParseLookupSources(string raw)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.ToLowerInvariant();
            if (!SupportedLookupSources.Contains(normalized))
                return (null, $"Unsupported source '{part}'. Supported sources: spotify, tidal, qobuz, deezer, youtube.");
            if (seen.Add(normalized))
                list.Add(normalized);
        }

        if (list.Count == 0)
            return (null, "--sources requires at least one source (spotify, tidal, qobuz, deezer, youtube).");

        return (list, null);
    }

    private static CliParseResult ParsePlaylists(string[] args)
    {
        if (args.Length == 0)
            return new CliParseResult(null, "Missing subcommand for 'playlists'. Use 'playlists list', 'playlists tracks', or 'playlists --help'.");

        var sub = args[0].Trim();
        if (IsHelpToken(sub))
            return Success(CliCommandKind.Help);

        if (string.Equals(sub, "list", StringComparison.OrdinalIgnoreCase))
            return ParsePlaylistsList(args[1..]);

        if (string.Equals(sub, "tracks", StringComparison.OrdinalIgnoreCase))
            return ParsePlaylistsTracks(args[1..]);

        return new CliParseResult(null, $"Unknown playlists subcommand '{sub}'. Use 'playlists list', 'playlists tracks', or 'playlists --help'.");
    }

    private static CliParseResult ParsePlaylistsList(string[] args)
    {
        IReadOnlyList<string> sources = DefaultPlaylistSources;
        string? settingsPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                var parsed = ParsePlaylistSources(rawSources!);
                if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                sources = parsed.Sources!;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for playlists list.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.PlaylistsList,
                Sources: sources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false),
            null);
    }

    private static CliParseResult ParsePlaylistsTracks(string[] args)
    {
        string? url = null;
        string? source = null;
        string? id = null;
        string? name = null;
        string? settingsPath = null;
        var jsonLines = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--url", out var rawUrl, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                url = rawUrl;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--source", out var rawSource, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                source = rawSource;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--id", out var rawId, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                id = rawId;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--name", out var rawName, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                name = rawName;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (string.Equals(token, "--jsonl", StringComparison.OrdinalIgnoreCase))
            {
                jsonLines = true;
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for playlists tracks.");
        }

        if (url is not null && (source is not null || id is not null))
            return new CliParseResult(null, "Use either --url or --source with --id, not both.");

        if ((source is null) != (id is null))
            return new CliParseResult(null, "Both --source and --id are required together.");

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.PlaylistsTracks,
                Sources: DefaultPlaylistSources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                PlaylistUrl: url,
                PlaylistSource: source,
                PlaylistId: id,
                PlaylistName: name,
                JsonLines: jsonLines),
            null);
    }

    private static (IReadOnlyList<string>? Sources, string? Error) ParsePlaylistSources(string raw)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.ToLowerInvariant();
            if (!SupportedPlaylistSources.Contains(normalized))
                return (null, $"Unsupported playlist source '{part}'. Supported sources: spotify, tidal, qobuz, deezer.");
            if (seen.Add(normalized))
                list.Add(normalized);
        }

        if (list.Count == 0)
            return (null, "--sources requires at least one source (spotify, tidal, qobuz, deezer).");

        return (list, null);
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
