using FluentDL.Cli.Output;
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
    PlaylistsDebug,
    Search,
    Match,
    ConfigPath,
    ConfigSet,
    ConfigUnset,
    ConfigShow,
    ConfigModels,
    AuthLogin,
    AuthLogout,
    AuthStatus,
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
    int Limit = 10,
    string? ConfigKey = null,
    string? ConfigValue = null,
    bool ConfigFromStdin = false,
    IReadOnlyList<string>? DownloadUrls = null,
    string? InputFile = null,
    bool ExplicitSources = false,
    string? AuthProvider = null,
    bool NoBrowser = false,
    bool ConfigFallback = false,
    CliOutputFormat OutputFormat = CliOutputFormat.Auto);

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
        fluentdl - Headless command-line interface for FluentDL

        Usage:
          fluentdl download [<url>...] [options]
          fluentdl stream [options]
          fluentdl search [<query>] [options]
          fluentdl match [options]
          fluentdl playlists list [options]
          fluentdl playlists tracks [options]
          fluentdl check-settings [--settings <path>]
          fluentdl update-ytdlp [--ytdlp <path>] [--settings <path>]
          fluentdl config path [--settings <path>]
          fluentdl config set <key> [<value>] [--stdin] [--settings <path>]
          fluentdl config unset <key> [--settings <path>]
          fluentdl config show [--settings <path>]
          fluentdl config models [--fallback] [--settings <path>]
          fluentdl auth login <tidal|spotify> [--no-browser] [--settings <path>]
          fluentdl auth logout <tidal|spotify> [--settings <path>]
          fluentdl auth status [--settings <path>]
          fluentdl --help

        Commands:
          download            Download one or more tracks, albums, or playlists by URL, track flags
                              (--title/--artist/--isrc), --input <file>, or a JSON batch on stdin,
                              streaming JSONL progress events to stdout.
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
          update-ytdlp        Locate yt-dlp and run self-update (-U), emitting a JSON report.
          config path         Print the CLI settings file path and whether it exists.
          config set          Save a setting in the CLI settings file. Pass the value as an argument
                              or with --stdin (keeps secrets out of shell history). Never prints values.
          config unset        Remove a setting from the CLI settings file.
          config show         Print the CLI settings. Secret keys are shown only as true/false.
          config models       Query the configured LLM fallback endpoint's /models list as JSON.
          auth login          Sign in interactively to TIDAL (PKCE + pasted redirect URL) or Spotify
                              (local loopback OAuth) and save the session to the CLI settings file.
          auth logout         Remove a saved TIDAL or Spotify session from the CLI settings file.
          auth status         Show which sources have active credentials configured (booleans only).

        Options for download:
          <url>... | --url    One or more Spotify, TIDAL, Qobuz, Deezer, or YouTube track, album, or playlist URLs.
          --title <t>         Download a single track by title (optionally with --artist, --album, --duration-ms).
          --artist <a>        Artist name (or comma-separated artists; recommended with --title, required by TIDAL/Deezer).
          --album <al>        Optional album name for --title/--isrc downloads.
          --isrc <isrc>       Download a single track by ISRC (with or without --title).
          --duration-ms <ms>  Optional duration in milliseconds for --title/--isrc downloads.
          --input <file>      Read a JSON batch file instead of piping JSON on stdin.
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
          (If no URL, track flags, or --input file is passed, reads a JSON batch from stdin.)

        Options for stream:
          --sources <list>    Comma-separated source order (default: tidal,deezer,qobuz, or youtube
                              when --prefer-ytdlp is passed without --sources).
                              Supported: qobuz, tidal, deezer, youtube
          --quality <mode>    Download quality: lossless or mp3 (default: lossless).
          --allow-lossy       Allow lossy fallback when --quality lossless is requested.
          --prefer-ytdlp      Prefer yt-dlp for YouTube preview/smartShuffle streaming.
          --ytdlp <path>      Explicit path to yt-dlp (or a directory containing it).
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
          --ytdlp <path>      Explicit path to yt-dlp (or a directory containing it).
          --settings <path>   Explicit FluentDL LocalSettings.json or Settings Export JSON path.
          -h, --help          Show this help text.

        Options for config:
          --settings <path>   Use this settings file instead of the default CLI settings file.
          --stdin             (set) Read the value from stdin instead of the command line.
          --fallback          (models) Query the configured backup LLM fallback endpoint instead of primary.
          Keys: deezer-arl, qobuz-user-id, qobuz-auth-token, qobuz-app-id, qobuz-app-secret,
                spotify-client-id, spotify-client-secret, tidal-client-id, tidal-client-secret,
                download-dir, ffmpeg-path, ytdlp-path, file-wildcard, subfolders, replaygain, output,
                llm-match-enabled, llm-match-endpoint, llm-match-model, llm-match-api-key,
                llm-match-fallback-endpoint, llm-match-fallback-model, llm-match-fallback-api-key
          Endpoint presets: groq, gemini, openrouter, xai, openai, ollama

        Options for auth:
          --no-browser        (login) Print the authorize URL without launching a browser automatically.
          --settings <path>   Use this settings file instead of the default CLI settings file.

        Output:
          By default (auto), commands print formatted tables and progress when stdout is an interactive
          terminal (TTY), and JSON/JSONL whenever stdout is piped or redirected.
          --json              Force JSON/JSONL output even on an interactive terminal (recommended for scripts and AI agents).
          --pretty            Force human-readable output even when stdout is piped (not valid with stream or --jsonl).
          FLUENTDL_OUTPUT     Set default output mode for one run: auto, json, or pretty (or save with 'config set output <mode>').
          NO_COLOR            Disable ANSI color codes when set to any non-empty value.

        Settings:
          Without --settings, fluentdl reads the file named by FLUENTDL_SETTINGS_PATH, or else the
          CLI settings file and, on Windows, FluentDL's own settings (whichever has the most sign-ins):
            Windows   %APPDATA%\fluentdl-cli\settings.json
            macOS     ~/Library/Application Support/fluentdl-cli/settings.json
            Linux     $XDG_CONFIG_HOME/fluentdl-cli/settings.json (default ~/.config/fluentdl-cli)
          These environment variables override the loaded settings for one run without saving them:
            FLUENTDL_DEEZER_ARL, FLUENTDL_QOBUZ_USER_ID, FLUENTDL_QOBUZ_AUTH_TOKEN, FLUENTDL_QOBUZ_APP_ID,
            FLUENTDL_QOBUZ_APP_SECRET, FLUENTDL_SPOTIFY_CLIENT_ID, FLUENTDL_SPOTIFY_CLIENT_SECRET,
            FLUENTDL_TIDAL_CLIENT_ID, FLUENTDL_TIDAL_CLIENT_SECRET, FLUENTDL_FFMPEG_PATH,
            FLUENTDL_YTDLP_PATH, FLUENTDL_DOWNLOAD_DIR, FLUENTDL_OUTPUT, FLUENTDL_LLM_MATCH_ENABLED,
            FLUENTDL_LLM_MATCH_ENDPOINT, FLUENTDL_LLM_MATCH_MODEL, FLUENTDL_LLM_MATCH_API_KEY,
            FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT, FLUENTDL_LLM_MATCH_FALLBACK_MODEL,
            FLUENTDL_LLM_MATCH_FALLBACK_API_KEY
        """;

    public static CliParseResult Parse(string[] args)
    {
        var leadingFormat = CliOutputFormat.Auto;
        var offset = 0;
        while (offset < args.Length)
        {
            var token = args[offset].Trim();
            if (TryReadOutputFormatFlag(token, ref leadingFormat, out var leadingError))
            {
                if (leadingError is not null)
                    return new CliParseResult(null, leadingError);
                offset++;
                continue;
            }
            break;
        }

        if (offset >= args.Length)
            return new CliParseResult(null, "Missing command. Use 'download', 'stream', 'search', 'match', 'playlists', 'check-settings', 'update-ytdlp', 'config', 'auth', or '--help'.");

        var first = args[offset].Trim();
        var rest = args[(offset + 1)..];

        CliParseResult result;
        if (IsHelpToken(first))
            result = Success(CliCommandKind.Help);
        else if (string.Equals(first, "check-settings", StringComparison.OrdinalIgnoreCase))
            result = ParseCheckSettings(rest);
        else if (string.Equals(first, "download", StringComparison.OrdinalIgnoreCase))
            result = ParseDownload(rest);
        else if (string.Equals(first, "stream", StringComparison.OrdinalIgnoreCase))
            result = ParseStream(rest);
        else if (string.Equals(first, "search", StringComparison.OrdinalIgnoreCase))
            result = ParseSearch(rest);
        else if (string.Equals(first, "match", StringComparison.OrdinalIgnoreCase))
            result = ParseMatch(rest);
        else if (string.Equals(first, "playlists", StringComparison.OrdinalIgnoreCase))
            result = ParsePlaylists(rest);
        else if (string.Equals(first, "update-ytdlp", StringComparison.OrdinalIgnoreCase))
            result = ParseUpdateYtdlp(rest);
        else if (string.Equals(first, "config", StringComparison.OrdinalIgnoreCase))
            result = ParseConfig(rest);
        else if (string.Equals(first, "auth", StringComparison.OrdinalIgnoreCase))
            result = ParseAuth(rest);
        else
            return new CliParseResult(null, $"Unknown command '{first}'. Use 'download', 'stream', 'search', 'match', 'playlists', 'check-settings', 'update-ytdlp', 'config', 'auth', or '--help'.");

        return ApplyLeadingOutputFormat(result, leadingFormat);
    }

    private static CliParseResult ApplyLeadingOutputFormat(CliParseResult result, CliOutputFormat leadingFormat)
    {
        if (!result.IsSuccess || leadingFormat == CliOutputFormat.Auto || result.Options!.Command == CliCommandKind.Help)
            return result;

        var opt = result.Options;
        if (opt.OutputFormat != CliOutputFormat.Auto && opt.OutputFormat != leadingFormat)
            return new CliParseResult(null, "Cannot combine --json and --pretty.");

        if (leadingFormat == CliOutputFormat.Pretty)
        {
            if (opt.Command == CliCommandKind.Stream)
                return new CliParseResult(null, "The 'stream' command emits strict JSON only and does not support --pretty.");
            if (opt.Command == CliCommandKind.PlaylistsTracks && opt.JsonLines)
                return new CliParseResult(null, "Cannot combine --pretty with --jsonl.");
        }

        return new CliParseResult(opt with { OutputFormat = leadingFormat }, null);
    }

    private static bool TryReadOutputFormatFlag(string token, ref CliOutputFormat format, out string? error)
    {
        error = null;
        if (string.Equals(token, "--json", StringComparison.OrdinalIgnoreCase))
        {
            if (format == CliOutputFormat.Pretty)
            {
                error = "Cannot combine --json and --pretty.";
                return true;
            }
            format = CliOutputFormat.Json;
            return true;
        }

        if (string.Equals(token, "--pretty", StringComparison.OrdinalIgnoreCase))
        {
            if (format == CliOutputFormat.Json)
            {
                error = "Cannot combine --json and --pretty.";
                return true;
            }
            format = CliOutputFormat.Pretty;
            return true;
        }

        return false;
    }

    private static CliParseResult ParseAuth(string[] args)
    {
        if (args.Length == 0)
            return new CliParseResult(null, "Missing subcommand for 'auth'. Use 'auth login', 'auth logout', 'auth status', or 'auth --help'.");

        var sub = args[0].Trim();
        if (IsHelpToken(sub))
            return Success(CliCommandKind.Help);

        CliCommandKind kind;
        int expectedPositionals;
        if (string.Equals(sub, "login", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.AuthLogin;
            expectedPositionals = 1;
        }
        else if (string.Equals(sub, "logout", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.AuthLogout;
            expectedPositionals = 1;
        }
        else if (string.Equals(sub, "status", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.AuthStatus;
            expectedPositionals = 0;
        }
        else
        {
            return new CliParseResult(null, "Unknown auth subcommand. Use 'auth login', 'auth logout', or 'auth status'.");
        }

        var rest = args[1..];
        string? settingsPath = null;
        var noBrowser = false;
        var outputFormat = CliOutputFormat.Auto;
        var positionals = new List<string>();

        for (var i = 0; i < rest.Length; i++)
        {
            var token = rest[i];
            var isHelpFlag = string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase);
            if (isHelpFlag || (positionals.Count == 0 && IsHelpToken(token)))
                return Success(CliCommandKind.Help);

            if (string.Equals(token, "--settings", StringComparison.OrdinalIgnoreCase)
                && i + 1 < rest.Length
                && (string.Equals(rest[i + 1], "-h", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rest[i + 1], "--help", StringComparison.OrdinalIgnoreCase)))
            {
                return Success(CliCommandKind.Help);
            }

            if (TryReadValueOption(rest, ref i, "--settings", out var rawSettings, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
                continue;
            }

            if (kind == CliCommandKind.AuthLogin && string.Equals(token, "--no-browser", StringComparison.OrdinalIgnoreCase))
            {
                noBrowser = true;
                continue;
            }

            if (token.StartsWith('-'))
            {
                var eq = token.IndexOf('=');
                var flagName = eq > 0 ? token[..eq] : token;
                return new CliParseResult(null, $"Unknown option '{flagName}' for auth {sub.ToLowerInvariant()}.");
            }

            positionals.Add(token);
        }

        string? provider = null;
        if (kind is CliCommandKind.AuthLogin or CliCommandKind.AuthLogout)
        {
            if (positionals.Count == 0)
                return new CliParseResult(null, $"Missing provider for 'auth {sub.ToLowerInvariant()}'. Supported: tidal, spotify.");

            var rawProvider = positionals[0].Trim().ToLowerInvariant();
            if (rawProvider is not (SourceIds.Tidal or SourceIds.Spotify))
                return new CliParseResult(null, $"Unsupported auth provider for 'auth {sub.ToLowerInvariant()}'. Supported: tidal, spotify.");
            provider = rawProvider;
        }

        if (positionals.Count > expectedPositionals)
            return new CliParseResult(null, $"Unexpected argument for auth {sub.ToLowerInvariant()}.");

        return new CliParseResult(
            new CliOptions(
                Command: kind,
                Sources: DefaultSources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                AuthProvider: provider,
                NoBrowser: noBrowser,
                OutputFormat: outputFormat),
            null);
    }

    private static CliParseResult ParseConfig(string[] args)
    {
        if (args.Length == 0)
            return new CliParseResult(null, "Missing subcommand for 'config'. Use 'config path', 'config set', 'config unset', 'config show', or 'config --help'.");

        var sub = args[0].Trim();
        if (IsHelpToken(sub))
            return Success(CliCommandKind.Help);

        CliCommandKind kind;
        int expectedPositionals;
        if (string.Equals(sub, "path", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.ConfigPath;
            expectedPositionals = 0;
        }
        else if (string.Equals(sub, "show", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.ConfigShow;
            expectedPositionals = 0;
        }
        else if (string.Equals(sub, "set", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.ConfigSet;
            expectedPositionals = 2;
        }
        else if (string.Equals(sub, "unset", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.ConfigUnset;
            expectedPositionals = 1;
        }
        else if (string.Equals(sub, "models", StringComparison.OrdinalIgnoreCase))
        {
            kind = CliCommandKind.ConfigModels;
            expectedPositionals = 0;
        }
        else
        {
            return new CliParseResult(null, $"Unknown config subcommand '{sub}'. Use 'config path', 'config set', 'config unset', 'config show', or 'config models'.");
        }

        var rest = args[1..];
        string? settingsPath = null;
        var fromStdin = false;
        var configFallback = false;
        var endOfOptions = false;
        var outputFormat = CliOutputFormat.Auto;
        var positionals = new List<string>();

        bool IsSecretValueContext() =>
            kind == CliCommandKind.ConfigSet
            && positionals.Count >= 1
            && Settings.CliConfigStore.TryGetKey(positionals[0], out var secretKey)
            && secretKey.IsSecret;

        for (var i = 0; i < rest.Length; i++)
        {
            var token = rest[i];
            if (!endOfOptions)
            {
                if (token == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                var isHelpFlag = string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase);
                if (isHelpFlag || (positionals.Count == 0 && IsHelpToken(token)))
                    return Success(CliCommandKind.Help);

                if (TryReadValueOption(rest, ref i, "--settings", out var rawSettings, out var error))
                {
                    if (error is not null) return new CliParseResult(null, error);
                    settingsPath = rawSettings;
                    continue;
                }

                if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
                {
                    if (formatError is not null) return new CliParseResult(null, formatError);
                    continue;
                }

                if (kind == CliCommandKind.ConfigSet && string.Equals(token, "--stdin", StringComparison.OrdinalIgnoreCase))
                {
                    fromStdin = true;
                    continue;
                }

                if (kind == CliCommandKind.ConfigModels && string.Equals(token, "--fallback", StringComparison.OrdinalIgnoreCase))
                {
                    configFallback = true;
                    continue;
                }

                if (token.StartsWith('-') && token.Length > 1)
                {
                    if (IsSecretValueContext())
                        return new CliParseResult(null, "Unknown option for config set. If the value starts with '-', pass '--' before it or use '--stdin'.");
                    return new CliParseResult(null, $"Unknown option '{token}' for config {sub.ToLowerInvariant()}.");
                }
            }

            positionals.Add(token);
        }

        string? key = null;
        string? value = null;
        if (kind is CliCommandKind.ConfigSet or CliCommandKind.ConfigUnset)
        {
            if (positionals.Count == 0)
                return new CliParseResult(null, $"Missing key for 'config {sub.ToLowerInvariant()}'. Supported keys: {Settings.CliConfigStore.KeyNames}.");

            if (!Settings.CliConfigStore.TryGetKey(positionals[0], out var configKey))
                return new CliParseResult(null, $"Unknown config key '{positionals[0]}'. Supported keys: {Settings.CliConfigStore.KeyNames}.");
            key = configKey.Name;

            if (kind == CliCommandKind.ConfigSet)
            {
                if (positionals.Count > 1)
                    value = positionals[1];

                if (fromStdin && value is not null)
                    return new CliParseResult(null, "Pass the value either as an argument or with --stdin, not both.");
                if (!fromStdin && value is null)
                    return new CliParseResult(null, $"Missing value for 'config set {key}'. Pass it as an argument or use --stdin.");
            }
        }

        if (positionals.Count > expectedPositionals)
        {
            if (IsSecretValueContext())
                return new CliParseResult(null, "Unexpected argument for config set.");
            return new CliParseResult(null, $"Unexpected argument '{positionals[expectedPositionals]}' for config {sub.ToLowerInvariant()}.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: kind,
                Sources: DefaultSources,
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                ConfigKey: key,
                ConfigValue: value,
                ConfigFromStdin: fromStdin,
                ConfigFallback: configFallback,
                OutputFormat: outputFormat),
            null);
    }

    private static CliParseResult ParseCheckSettings(string[] args)
    {
        string? settingsPath = null;
        var outputFormat = CliOutputFormat.Auto;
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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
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
                DryRun: false,
                OutputFormat: outputFormat),
            null);
    }

    private static CliParseResult ParseDownload(string[] args)
    {
        IReadOnlyList<string> sources = DefaultSources;
        var explicitSources = false;
        var quality = CliQuality.Lossless;
        string? outputDirectory = null;
        string? settingsPath = null;
        string? inputFile = null;
        string? title = null;
        string? artist = null;
        string? album = null;
        string? isrc = null;
        int? durationMs = null;
        var urls = new List<string>();
        var removeDone = false;
        var strictIsrc = false;
        var dryRun = false;
        var allowLossy = false;
        var includeOwned = false;
        var tagFromInput = false;
        var endOfOptions = false;
        var outputFormat = CliOutputFormat.Auto;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!endOfOptions)
            {
                if (token == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                if (IsHelpToken(token))
                    return Success(CliCommandKind.Help);

                if (TryReadValueOption(args, ref i, "--sources", out var rawSources, out var error))
                {
                    if (error is not null) return new CliParseResult(null, error);
                    var parsed = ParseSources(rawSources!);
                    if (parsed.Error is not null) return new CliParseResult(null, parsed.Error);
                    sources = parsed.Sources!;
                    explicitSources = true;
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

                if (TryReadValueOption(args, ref i, "--input", out var rawInput, out error))
                {
                    if (error is not null) return new CliParseResult(null, error);
                    inputFile = rawInput;
                    continue;
                }

                if (TryReadValueOption(args, ref i, "--url", out var rawUrl, out error))
                {
                    if (error is not null) return new CliParseResult(null, error);
                    urls.Add(rawUrl!);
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
                    artist = string.IsNullOrWhiteSpace(artist) ? rawArtist : $"{artist}, {rawArtist}";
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

                if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
                {
                    if (formatError is not null) return new CliParseResult(null, formatError);
                    continue;
                }

                if (token.StartsWith('-'))
                    return new CliParseResult(null, $"Unknown option '{token}' for download.");
            }

            urls.Add(token);
        }

        var hasInputFile = !string.IsNullOrWhiteSpace(inputFile);
        var hasUrls = urls.Count > 0;
        var hasMetadata = !string.IsNullOrWhiteSpace(title)
            || !string.IsNullOrWhiteSpace(artist)
            || !string.IsNullOrWhiteSpace(album)
            || !string.IsNullOrWhiteSpace(isrc)
            || durationMs is not null;

        var modeCount = (hasInputFile ? 1 : 0) + (hasUrls ? 1 : 0) + (hasMetadata ? 1 : 0);
        if (modeCount > 1)
            return new CliParseResult(null, "Specify only one input mode for download: URLs, track flags (--title/--artist/--isrc), --input <file>, or stdin JSON.");

        if (hasMetadata && string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(isrc))
            return new CliParseResult(null, "Provide --title or --isrc when downloading by track metadata.");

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
                TagFromInput: tagFromInput,
                Title: title,
                Artist: artist,
                Album: album,
                Isrc: isrc,
                DurationMs: durationMs,
                DownloadUrls: urls.Count > 0 ? urls : null,
                InputFile: inputFile,
                ExplicitSources: explicitSources,
                OutputFormat: outputFormat),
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
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
                if (outputFormat == CliOutputFormat.Pretty)
                    return new CliParseResult(null, "The 'stream' command emits strict JSON only and does not support --pretty.");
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
                YtdlpPath: ytdlpPath,
                OutputFormat: outputFormat),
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
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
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
                Limit: limit,
                OutputFormat: outputFormat),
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
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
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
                DurationMs: durationMs,
                OutputFormat: outputFormat),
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

        if (string.Equals(sub, "debug", StringComparison.OrdinalIgnoreCase) || string.Equals(sub, "diagnose", StringComparison.OrdinalIgnoreCase))
            return ParsePlaylistsDebug(args[1..]);

        return new CliParseResult(null, $"Unknown playlists subcommand '{sub}'. Use 'playlists list', 'playlists tracks', 'playlists debug', or 'playlists --help'.");
    }

    private static CliParseResult ParsePlaylistsList(string[] args)
    {
        IReadOnlyList<string> sources = DefaultPlaylistSources;
        string? settingsPath = null;
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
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
                DryRun: false,
                OutputFormat: outputFormat),
            null);
    }

    private static CliParseResult ParsePlaylistsDebug(string[] args)
    {
        string? settingsPath = null;
        var outputFormat = CliOutputFormat.Auto;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
                return Success(CliCommandKind.Help);

            if (TryReadValueOption(args, ref i, "--settings", out var rawSettings, out var error))
            {
                if (error is not null) return new CliParseResult(null, error);
                settingsPath = rawSettings;
                continue;
            }

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for playlists debug.");
        }

        return new CliParseResult(
            new CliOptions(
                Command: CliCommandKind.PlaylistsDebug,
                Sources: [SourceIds.Spotify],
                Quality: CliQuality.Lossless,
                OutputDirectory: null,
                SettingsPath: settingsPath,
                RemoveDone: false,
                StrictIsrc: false,
                DryRun: false,
                OutputFormat: outputFormat),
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
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
                continue;
            }

            return new CliParseResult(null, $"Unknown option '{token}' for playlists tracks.");
        }

        if (jsonLines && outputFormat == CliOutputFormat.Pretty)
            return new CliParseResult(null, "Cannot combine --pretty with --jsonl.");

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
                JsonLines: jsonLines,
                OutputFormat: outputFormat),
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
        var outputFormat = CliOutputFormat.Auto;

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

            if (TryReadOutputFormatFlag(token, ref outputFormat, out var formatError))
            {
                if (formatError is not null) return new CliParseResult(null, formatError);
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
                YtdlpPath: ytdlpPath,
                OutputFormat: outputFormat),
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

    private static readonly HashSet<string> KnownOptionFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "-h", "--help", "--",
        "--sources", "--quality", "--allow-lossy", "--out", "--settings",
        "--remove-done", "--strict-isrc", "--include-owned", "--dry-run", "--tag-from-input",
        "--input", "--url", "--title", "--artist", "--album", "--isrc", "--duration-ms",
        "--prefer-ytdlp", "--ytdlp", "--source", "--id", "--name", "--jsonl",
        "--query", "--limit", "--stdin", "--no-browser", "--json", "--pretty",
    };

    private static bool IsKnownOptionToken(string token)
    {
        var eq = token.IndexOf('=');
        var name = eq > 0 ? token[..eq] : token;
        return KnownOptionFlags.Contains(name);
    }

    private static bool TryReadValueOption(string[] args, ref int index, string optionName, out string? value, out string? error)
    {
        value = null;
        error = null;
        var token = args[index];

        if (string.Equals(token, optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length || IsKnownOptionToken(args[index + 1]))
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
