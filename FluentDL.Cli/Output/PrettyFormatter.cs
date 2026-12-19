using System.Globalization;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;

namespace FluentDL.Cli.Output;

/// <summary>
/// Renders human-readable terminal views for every non-streaming <c>fluentdl-cli</c> command.
/// All remote catalog fields are sanitized through <see cref="TerminalText.Sanitize"/> before writing.
/// </summary>
internal static class PrettyFormatter
{
    public static void WriteError(TextWriter output, string message, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        output.WriteLine($"{s.BoldRed("Error:")} {TerminalText.Sanitize(message)}");
    }

    public static void WriteCheckSettings(TextWriter output, CheckSettingsReport report, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);

        output.WriteLine(s.Bold("Settings"));
        if (report.Loaded)
        {
            var pathDetail = string.IsNullOrWhiteSpace(report.Path)
                ? string.Empty
                : $"  {s.Dim($"({TerminalText.Sanitize(report.Path)})")}";
            output.WriteLine($"  {s.Dim("Source")}       {TerminalText.Sanitize(report.Source)}{pathDetail}");
            if (!string.IsNullOrWhiteSpace(report.OverlayPath))
                output.WriteLine($"  {s.Dim("CLI overlay")}  {TerminalText.Sanitize(report.OverlayPath)}");
        }
        else
        {
            output.WriteLine($"  {s.Yellow("!")} Not loaded ({TerminalText.Sanitize(report.Source)})");
        }

        output.WriteLine();
        output.WriteLine(s.Bold("Sources"));
        WriteStatusRow(output, s, report.Sources.Qobuz, "Qobuz", report.Sources.Qobuz ? "signed in" : "not signed in");

        if (report.Sources.Tidal)
            WriteStatusRow(output, s, true, "TIDAL", "signed in (downloads + catalog)");
        else if (report.Sources.TidalCatalog)
            WriteWarningRow(output, s, "TIDAL", "catalog only (run 'fluentdl-cli auth login tidal' for downloads)");
        else
            WriteStatusRow(output, s, false, "TIDAL", "not signed in");

        WriteStatusRow(output, s, report.Sources.Deezer, "Deezer", report.Sources.Deezer ? "signed in" : "not signed in");

        if (report.Sources.Spotify && report.Sources.SpotifyUser)
            WriteStatusRow(output, s, true, "Spotify", "signed in (catalog + user playlists)");
        else if (report.Sources.SpotifyUser)
            WriteStatusRow(output, s, true, "Spotify", "user playlists signed in");
        else if (report.Sources.Spotify)
            WriteWarningRow(output, s, "Spotify", "catalog only (run 'fluentdl-cli auth login spotify' for private playlists)");
        else
            WriteStatusRow(output, s, false, "Spotify", "not signed in");

        WriteStatusRow(
            output,
            s,
            report.YoutubeAvailable,
            "YouTube",
            report.YoutubeAvailable ? "available (no account required)" : "requires FFmpeg or yt-dlp");

        output.WriteLine();
        output.WriteLine(s.Bold("Tools & folders"));
        WriteStatusRow(output, s, report.FfmpegAvailable, "FFmpeg", report.FfmpegAvailable ? "available" : "not found");
        WriteStatusRow(output, s, report.HasDownloadDirectory, "Download dir", report.HasDownloadDirectory ? "configured" : "not set (use --out or 'config set download-dir <dir>')");

        if (report.EnvironmentOverrides is { Count: > 0 })
        {
            output.WriteLine();
            output.WriteLine($"{s.Dim("Environment overrides:")} {string.Join(", ", report.EnvironmentOverrides.Select(TerminalText.Sanitize))}");
        }

        if (!string.IsNullOrWhiteSpace(report.Hint))
        {
            output.WriteLine();
            output.WriteLine($"{s.Yellow("Note:")} {TerminalText.Sanitize(report.Hint)}");
        }
    }

    public static void WriteSearch(TextWriter output, SearchResponse response, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);

        if (!response.Ok && response.Sources.Count == 0)
        {
            WriteError(output, response.Error ?? "Search failed.", context);
            return;
        }

        var headerParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(response.Query))
            headerParts.Add($"\"{TerminalText.Sanitize(response.Query)}\"");
        if (!string.IsNullOrWhiteSpace(response.Title))
            headerParts.Add($"title=\"{TerminalText.Sanitize(response.Title)}\"");
        if (!string.IsNullOrWhiteSpace(response.Artist))
            headerParts.Add($"artist=\"{TerminalText.Sanitize(response.Artist)}\"");
        if (!string.IsNullOrWhiteSpace(response.Album))
            headerParts.Add($"album=\"{TerminalText.Sanitize(response.Album)}\"");

        if (headerParts.Count > 0)
            output.WriteLine($"{s.Bold("Search:")} {string.Join("  ", headerParts)}");

        TableColumn[] columns =
        [
            new("#", MinWidth: 2, MaxWidth: 3, AlignRight: true),
            new("Title", MinWidth: 18, MaxWidth: 44, ShrinkWeight: 1),
            new("Artist", MinWidth: 10, MaxWidth: 24, ShrinkWeight: 3),
            new("Album", MinWidth: 10, MaxWidth: 24, ShrinkWeight: 4),
            new("Time", MinWidth: 4, MaxWidth: 7, AlignRight: true),
            new("ID", MinWidth: 8, MaxWidth: 24, ShrinkWeight: 1),
        ];

        foreach (var source in response.Sources)
        {
            output.WriteLine();
            var name = TerminalText.Sanitize(string.IsNullOrWhiteSpace(source.DisplayName)
                ? TerminalText.FormatSourceName(source.Source)
                : source.DisplayName);

            if (!source.Connected)
            {
                var detail = string.IsNullOrWhiteSpace(source.Message) ? "not connected" : TerminalText.Sanitize(source.Message);
                output.WriteLine($"{s.BoldCyan(name)} {s.Dim($"({detail})")}");
                continue;
            }

            var countLabel = source.Count == 1 ? "1 result" : $"{source.Count} results";
            var suffix = source.Results.Count == 0 && !string.IsNullOrWhiteSpace(source.Message)
                ? $"  {s.Dim(TerminalText.Sanitize(source.Message))}"
                : string.Empty;
            output.WriteLine($"{s.BoldCyan(name)} {s.Dim($"({countLabel})")}{suffix}");

            if (source.Results.Count == 0)
                continue;

            var rows = new List<IReadOnlyList<TableCell>>(source.Results.Count);
            for (var i = 0; i < source.Results.Count; i++)
            {
                var track = source.Results[i];
                var title = TerminalText.Sanitize(track.Title);
                if (track.Explicit)
                    title += " [E]";
                var artist = !string.IsNullOrWhiteSpace(track.Artist)
                    ? track.Artist
                    : string.Join(", ", track.Artists);

                rows.Add(
                [
                    new TableCell((i + 1).ToString(CultureInfo.InvariantCulture), s.Dim),
                    new TableCell(title),
                    new TableCell(artist),
                    new TableCell(track.Album ?? "-"),
                    new TableCell(TerminalText.FormatDuration(track.DurationMs), s.Dim),
                    new TableCell(track.Id, s.Dim),
                ]);
            }

            TerminalTable.Write(output, columns, rows, s, context.Width);
        }

        if (!string.IsNullOrWhiteSpace(response.Warning))
        {
            output.WriteLine();
            output.WriteLine($"{s.Yellow("Warning:")} {TerminalText.Sanitize(response.Warning)}");
        }

        if (!response.Ok && !string.IsNullOrWhiteSpace(response.Error))
        {
            output.WriteLine();
            WriteError(output, response.Error, context);
        }
    }

    public static void WriteMatch(TextWriter output, MatchResponse response, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);

        if (!response.Ok && response.Items.Count == 0)
        {
            WriteError(output, response.Error ?? "Match failed.", context);
            return;
        }

        TableColumn[] columns =
        [
            new("Source", MinWidth: 7, MaxWidth: 10),
            new("Status", MinWidth: 10, MaxWidth: 13),
            new("Matched track", MinWidth: 18, MaxWidth: 48, ShrinkWeight: 3),
            new("Time", MinWidth: 4, MaxWidth: 7, AlignRight: true),
            new("Delta", MinWidth: 5, MaxWidth: 8, AlignRight: true),
            new("ID", MinWidth: 8, MaxWidth: 24, ShrinkWeight: 1),
        ];

        var matchedItems = 0;
        for (var i = 0; i < response.Items.Count; i++)
        {
            if (i > 0)
                output.WriteLine();

            var item = response.Items[i];
            if (item.Matches.Any(m => m.Matched))
                matchedItems++;

            var labelParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(item.Title))
                labelParts.Add(TerminalText.Sanitize(item.Title));
            if (item.Artists.Count > 0)
                labelParts.Add(string.Join(", ", item.Artists.Select(TerminalText.Sanitize)));
            var trackHeading = labelParts.Count > 0 ? string.Join(" - ", labelParts) : "(untitled)";

            var meta = new List<string>();
            if (!string.IsNullOrWhiteSpace(item.Isrc))
                meta.Add($"ISRC {TerminalText.Sanitize(item.Isrc)}");
            if (item.DurationMs is > 0)
                meta.Add(TerminalText.FormatDuration(item.DurationMs));
            if (response.StrictIsrc)
                meta.Add("strict ISRC");

            var prefix = response.Items.Count > 1
                ? $"{s.Dim($"[{i + 1}/{response.Items.Count}]")} "
                : $"{s.Bold("Match:")} ";
            var metaSuffix = meta.Count > 0 ? $"  {s.Dim($"({string.Join(" · ", meta)})")}" : string.Empty;
            output.WriteLine($"{prefix}{s.Bold(trackHeading)}{metaSuffix}");

            var rows = new List<IReadOnlyList<TableCell>>(item.Matches.Count);
            foreach (var outcome in item.Matches)
            {
                var sourceName = TerminalText.Sanitize(string.IsNullOrWhiteSpace(outcome.DisplayName)
                    ? TerminalText.FormatSourceName(outcome.Source)
                    : outcome.DisplayName);

                var (statusText, statusStyler) = FormatMatchStatus(outcome.MatchKind, s);

                string detail;
                Func<string, string>? detailStyler = null;
                if (outcome.Matched && outcome.Track is not null)
                {
                    var artist = !string.IsNullOrWhiteSpace(outcome.Track.Artist)
                        ? outcome.Track.Artist
                        : string.Join(", ", outcome.Track.Artists);
                    detail = string.IsNullOrWhiteSpace(artist)
                        ? outcome.Track.Title
                        : $"{outcome.Track.Title} - {artist}";
                }
                else
                {
                    detail = string.IsNullOrWhiteSpace(outcome.Message)
                        ? (outcome.Connected ? "No match found" : "Not connected")
                        : outcome.Message;
                    detailStyler = outcome.MatchKind.Equals("error", StringComparison.OrdinalIgnoreCase)
                        ? s.Red
                        : s.Dim;
                }

                rows.Add(
                [
                    new TableCell(sourceName, s.Cyan),
                    new TableCell(statusText, statusStyler),
                    new TableCell(detail, detailStyler),
                    new TableCell(outcome.Track is not null ? TerminalText.FormatDuration(outcome.Track.DurationMs) : "-", s.Dim),
                    new TableCell(outcome.Matched ? TerminalText.FormatDurationDelta(outcome.DurationDeltaMs) : "-", s.Dim),
                    new TableCell(outcome.Track?.Id ?? "-", s.Dim),
                ]);
            }

            TerminalTable.Write(output, columns, rows, s, context.Width);
        }

        if (response.Items.Count > 1)
        {
            output.WriteLine();
            output.WriteLine(s.Dim($"Matched {matchedItems}/{response.Items.Count} tracks on at least one source."));
        }

        if (!string.IsNullOrWhiteSpace(response.Warning))
        {
            output.WriteLine();
            output.WriteLine($"{s.Yellow("Warning:")} {TerminalText.Sanitize(response.Warning)}");
        }

        if (!response.Ok && !string.IsNullOrWhiteSpace(response.Error))
        {
            output.WriteLine();
            WriteError(output, response.Error, context);
        }
    }

    public static void WritePlaylistsList(TextWriter output, PlaylistListResponse response, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);

        if (!response.Ok && response.Sources.Count == 0 && response.Playlists.Count == 0)
        {
            WriteError(output, response.Error ?? "Could not list playlists.", context);
            return;
        }

        var countLabel = response.Playlists.Count == 1 ? "1 playlist" : $"{response.Playlists.Count} playlists";
        output.WriteLine($"{s.Bold("Playlists")} {s.Dim($"({countLabel})")}");

        if (response.Playlists.Count > 0)
        {
            output.WriteLine();
            var includeUrl = context.Width >= 96;
            TableColumn[] columns = includeUrl
                ? [
                    new("Source", MinWidth: 7, MaxWidth: 10),
                    new("Name", MinWidth: 16, MaxWidth: 36, ShrinkWeight: 1),
                    new("ID", MinWidth: 10, MaxWidth: 28, ShrinkWeight: 2),
                    new("URL", MinWidth: 18, MaxWidth: 54, ShrinkWeight: 4),
                ]
                : [
                    new("Source", MinWidth: 7, MaxWidth: 10),
                    new("Name", MinWidth: 16, MaxWidth: 40, ShrinkWeight: 1),
                    new("ID", MinWidth: 10, MaxWidth: 32, ShrinkWeight: 3),
                ];

            var rows = response.Playlists.Select(p =>
            {
                var cells = new List<TableCell>
                {
                    new(TerminalText.FormatSourceName(p.Source), s.Cyan),
                    new(p.Name),
                    new(p.Id, s.Dim),
                };
                if (includeUrl)
                    cells.Add(new(p.Url, s.Dim));
                return (IReadOnlyList<TableCell>)cells;
            }).ToList();

            TerminalTable.Write(output, columns, rows, s, context.Width);
        }

        if (response.Sources.Count > 0)
        {
            output.WriteLine();
            var parts = response.Sources.Select(src =>
            {
                var name = TerminalText.FormatSourceName(src.Source);
                if (!src.Connected)
                    return $"{name}: {s.Dim("not connected")}";
                if (!src.PlaylistAccess)
                    return $"{name}: {s.Yellow("no playlist access")}";
                return $"{name}: {src.Count}";
            });
            output.WriteLine($"{s.Dim("Sources:")} {string.Join("  ·  ", parts)}");
        }

        if (!string.IsNullOrWhiteSpace(response.Warning))
        {
            output.WriteLine();
            output.WriteLine($"{s.Yellow("Warning:")} {TerminalText.Sanitize(response.Warning)}");
        }

        if (!response.Ok && !string.IsNullOrWhiteSpace(response.Error))
        {
            output.WriteLine();
            WriteError(output, response.Error, context);
        }
    }

    public static void WritePlaylistsTracks(TextWriter output, PlaylistTracksResponse response, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);

        if (!response.Ok)
        {
            WriteError(output, response.Error ?? "Could not read playlist tracks.", context);
            if (response.SignInRequired)
            {
                var src = string.IsNullOrWhiteSpace(response.Source) ? "the playlist source" : TerminalText.FormatSourceName(response.Source);
                output.WriteLine(s.Dim($"Sign in to {src} (for example 'fluentdl-cli auth login {TerminalText.Sanitize(response.Source ?? "spotify")}') to access private playlists."));
            }
            return;
        }

        var name = string.IsNullOrWhiteSpace(response.Name) ? "Playlist" : TerminalText.Sanitize(response.Name);
        var sourceName = TerminalText.FormatSourceName(response.Source);
        var trackCount = response.Count == 1 ? "1 track" : $"{response.Count} tracks";
        output.WriteLine($"{s.Bold(name)}  {s.Dim($"({sourceName} · {trackCount})")}");
        if (!string.IsNullOrWhiteSpace(response.Url))
            output.WriteLine(s.Dim(TerminalText.Sanitize(response.Url)));

        if (response.Tracks.Count > 0)
        {
            output.WriteLine();
            var includeIsrc = context.Width >= 90;
            TableColumn[] columns = includeIsrc
                ? [
                    new("#", MinWidth: 2, MaxWidth: 4, AlignRight: true),
                    new("Title", MinWidth: 18, MaxWidth: 36, ShrinkWeight: 2),
                    new("Artist", MinWidth: 14, MaxWidth: 24, ShrinkWeight: 2),
                    new("Album", MinWidth: 10, MaxWidth: 24, ShrinkWeight: 4),
                    new("Time", MinWidth: 4, MaxWidth: 7, AlignRight: true),
                    new("ISRC", MinWidth: 12, MaxWidth: 12),
                ]
                : [
                    new("#", MinWidth: 2, MaxWidth: 4, AlignRight: true),
                    new("Title", MinWidth: 18, MaxWidth: 38, ShrinkWeight: 2),
                    new("Artist", MinWidth: 14, MaxWidth: 24, ShrinkWeight: 2),
                    new("Album", MinWidth: 10, MaxWidth: 24, ShrinkWeight: 4),
                    new("Time", MinWidth: 4, MaxWidth: 7, AlignRight: true),
                ];

            var rows = response.Tracks.Select((t, idx) =>
            {
                var title = TerminalText.Sanitize(t.Title);
                if (t.Explicit)
                    title += " [E]";
                var artist = !string.IsNullOrWhiteSpace(t.Artist)
                    ? t.Artist
                    : string.Join(", ", t.Artists);
                var num = (idx + 1).ToString(CultureInfo.InvariantCulture);

                var cells = new List<TableCell>
                {
                    new(num, s.Dim),
                    new(title),
                    new(artist),
                    new(t.Album ?? "-"),
                    new(TerminalText.FormatDuration(t.DurationMs), s.Dim),
                };
                if (includeIsrc)
                    cells.Add(new(t.Isrc ?? "-", s.Dim));
                return (IReadOnlyList<TableCell>)cells;
            }).ToList();

            TerminalTable.Write(output, columns, rows, s, context.Width);
        }

        if (response.Incomplete || !string.IsNullOrWhiteSpace(response.Warning))
        {
            output.WriteLine();
            var warn = string.IsNullOrWhiteSpace(response.Warning)
                ? "Playlist track list may be incomplete."
                : TerminalText.Sanitize(response.Warning);
            output.WriteLine($"{s.Yellow("Warning:")} {warn}");
        }
    }

    public static void WriteUpdateYtdlp(TextWriter output, UpdateYtdlpReport report, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var version = string.IsNullOrWhiteSpace(report.Version) ? null : TerminalText.Sanitize(report.Version);
        var path = string.IsNullOrWhiteSpace(report.Path) ? null : TerminalText.Sanitize(report.Path);

        if (!string.IsNullOrWhiteSpace(report.Error))
        {
            WriteError(output, report.Error, context);
            return;
        }

        var detail = (version, path) switch
        {
            (not null, not null) => $" ({version}, {path})",
            (not null, null) => $" ({version})",
            (null, not null) => $" ({path})",
            _ => string.Empty,
        };

        if (report.Updated)
            output.WriteLine($"{s.BoldGreen("✓")} Updated yt-dlp{s.Dim(detail)}");
        else if (report.AlreadyLatest)
            output.WriteLine($"{s.Green("✓")} yt-dlp is already up to date{s.Dim(detail)}");
        else
            output.WriteLine($"{s.Cyan("•")} yt-dlp check completed{s.Dim(detail)}");
    }

    public static void WriteConfigPath(TextWriter output, string path, bool exists, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var state = exists ? s.Green("exists") : s.Dim("not created yet");
        output.WriteLine($"{TerminalText.Sanitize(path)}  ({state})");
    }

    public static void WriteConfigSet(TextWriter output, string key, string path, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        output.WriteLine($"{s.BoldGreen("✓")} Saved {s.Bold(TerminalText.Sanitize(key))} in {s.Dim(TerminalText.Sanitize(path))}");
    }

    public static void WriteConfigUnset(TextWriter output, string key, string path, bool removed, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var cleanKey = TerminalText.Sanitize(key);
        var cleanPath = TerminalText.Sanitize(path);
        if (removed)
            output.WriteLine($"{s.BoldGreen("✓")} Removed {s.Bold(cleanKey)} from {s.Dim(cleanPath)}");
        else
            output.WriteLine($"{s.Dim("·")} {cleanKey} was not set in {s.Dim(cleanPath)}");
    }

    public static void WriteConfigShow(
        TextWriter output,
        string path,
        bool exists,
        IReadOnlyList<(string Name, string? DisplayValue)> settings,
        IReadOnlyList<(string Name, bool IsSet)> secrets,
        IReadOnlyList<string> environmentOverrides,
        CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var state = exists ? "exists" : "not created yet";
        output.WriteLine($"{s.Bold("CLI config")}  {s.Dim($"{TerminalText.Sanitize(path)} ({state})")}");

        output.WriteLine();
        output.WriteLine(s.Bold("Settings"));
        var keyWidth = Math.Max(14, settings.Concat(secrets.Select(x => (x.Name, (string?)null))).Max(x => x.Name.Length));
        foreach (var (name, value) in settings)
        {
            var padded = TerminalText.PadRightCells(name, keyWidth);
            var formatted = value is null ? s.Dim("(not set)") : TerminalText.Sanitize(value);
            output.WriteLine($"  {s.Cyan(padded)}  {formatted}");
        }

        output.WriteLine();
        output.WriteLine(s.Bold("Credentials") + " " + s.Dim("(values hidden)"));
        foreach (var (name, isSet) in secrets)
        {
            var padded = TerminalText.PadRightCells(name, keyWidth);
            var indicator = isSet ? s.Green("✓ set") : s.Dim("· not set");
            output.WriteLine($"  {s.Dim(padded)}  {indicator}");
        }

        if (environmentOverrides.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"{s.Dim("Active environment overrides:")} {string.Join(", ", environmentOverrides.Select(TerminalText.Sanitize))}");
        }
    }

    public static void WriteAuthLogin(
        TextWriter output,
        string provider,
        string path,
        string? accountLabel,
        CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var name = TerminalText.FormatSourceName(provider);
        var account = string.IsNullOrWhiteSpace(accountLabel)
            ? string.Empty
            : $" as {s.Bold(TerminalText.Sanitize(accountLabel))}";
        output.WriteLine($"{s.BoldGreen("✓")} Signed in to {s.Bold(name)}{account}");
        output.WriteLine($"  {s.Dim($"Saved to {TerminalText.Sanitize(path)}")}");
    }

    public static void WriteAuthLogout(TextWriter output, string provider, string path, bool removed, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        var name = TerminalText.FormatSourceName(provider);
        if (removed)
            output.WriteLine($"{s.BoldGreen("✓")} Signed out of {s.Bold(name)} {s.Dim($"({TerminalText.Sanitize(path)})")}");
        else
            output.WriteLine($"{s.Dim("·")} No saved {name} session in {s.Dim(TerminalText.Sanitize(path))}");
    }

    public static void WriteAuthStatus(TextWriter output, CheckSettingsReport report, CliOutputContext context)
    {
        var s = new AnsiStyle(context.UseColor);
        output.WriteLine(s.Bold("Authentication status"));
        if (report.Loaded)
        {
            var pathDetail = string.IsNullOrWhiteSpace(report.Path)
                ? string.Empty
                : $" ({TerminalText.Sanitize(report.Path)})";
            output.WriteLine($"  {s.Dim($"Loaded from {TerminalText.Sanitize(report.Source)}{pathDetail}")}");
            if (!string.IsNullOrWhiteSpace(report.OverlayPath))
                output.WriteLine($"  {s.Dim($"CLI overlay: {TerminalText.Sanitize(report.OverlayPath)}")}");
        }

        output.WriteLine();
        if (report.Sources.Tidal)
            WriteStatusRow(output, s, true, "TIDAL", "signed in (downloads + catalog)");
        else if (report.Sources.TidalCatalog)
            WriteWarningRow(output, s, "TIDAL", "catalog only");
        else
            WriteStatusRow(output, s, false, "TIDAL", "not signed in");

        if (report.Sources.SpotifyUser)
            WriteStatusRow(output, s, true, "Spotify", report.Sources.Spotify ? "signed in (catalog + user playlists)" : "user playlists signed in");
        else if (report.Sources.Spotify)
            WriteWarningRow(output, s, "Spotify", "catalog only");
        else
            WriteStatusRow(output, s, false, "Spotify", "not signed in");

        WriteStatusRow(output, s, report.Sources.Deezer, "Deezer", report.Sources.Deezer ? "signed in" : "not signed in");
        WriteStatusRow(output, s, report.Sources.Qobuz, "Qobuz", report.Sources.Qobuz ? "signed in" : "not signed in");

        if (report.EnvironmentOverrides is { Count: > 0 })
        {
            output.WriteLine();
            output.WriteLine($"{s.Dim("Environment overrides:")} {string.Join(", ", report.EnvironmentOverrides.Select(TerminalText.Sanitize))}");
        }

        if (!string.IsNullOrWhiteSpace(report.Hint))
        {
            output.WriteLine();
            output.WriteLine($"{s.Yellow("Note:")} {TerminalText.Sanitize(report.Hint)}");
        }
    }

    private static void WriteStatusRow(TextWriter output, AnsiStyle s, bool ok, string label, string detail)
    {
        var icon = ok ? s.Green("✓") : s.Dim("✕");
        var padded = TerminalText.PadRightCells(label, 12);
        var formattedDetail = ok ? detail : s.Dim(detail);
        output.WriteLine($"  {icon} {padded}  {formattedDetail}");
    }

    private static void WriteWarningRow(TextWriter output, AnsiStyle s, string label, string detail)
    {
        var icon = s.Yellow("~");
        var padded = TerminalText.PadRightCells(label, 12);
        output.WriteLine($"  {icon} {padded}  {s.Yellow(detail)}");
    }

    private static (string Text, Func<string, string> Styler) FormatMatchStatus(string matchKind, AnsiStyle s) =>
        matchKind.Trim().ToLowerInvariant() switch
        {
            "exact" => ("✓ exact", s.Green),
            "close" => ("~ close", s.Yellow),
            "unverified" => ("? unverified", s.Yellow),
            "skipped" => ("- skipped", s.Dim),
            "error" => ("! error", s.Red),
            _ => ("✕ not found", s.Dim),
        };
}
