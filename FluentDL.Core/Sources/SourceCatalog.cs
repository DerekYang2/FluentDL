#nullable enable
using System.Text.RegularExpressions;

namespace FluentDL.Core.Sources;

/// <summary>
/// Every source the app knows, in the order the UI lists them. Adding a source here adds it to the Search page's
/// source picker (if searchable) and to the queue's clear and conversion dialogs.
/// </summary>
public static partial class SourceCatalog
{
    public static IReadOnlyList<SourceDescriptor> All { get; } =
    [
        new(SourceIds.Deezer, "Deezer", 160, 55, 250, IsSearchable: true, InitialChunkSize: 20, SearchChunkSize: 10,
            "https://www.deezer.com/track/", "https://www.deezer.com/album/"),
        new(SourceIds.Qobuz, "Qobuz", 0, 0, 0, IsSearchable: true, InitialChunkSize: 20, SearchChunkSize: 10,
            "https://open.qobuz.com/track/", "https://open.qobuz.com/album/"),
        new(SourceIds.Spotify, "Spotify", 15, 213, 101, IsSearchable: true, InitialChunkSize: 20, SearchChunkSize: 10,
            "https://open.spotify.com/track/", "https://open.spotify.com/album/"),
        new(SourceIds.YouTube, "YouTube", 255, 0, 0, IsSearchable: true, InitialChunkSize: 10, SearchChunkSize: 5,
            "https://www.youtube.com/watch?v=", "https://music.youtube.com/playlist?list="),
        // TIDAL's brand color is black, which Qobuz already uses, so its badge is the teal of tidal.com's accents.
        new(SourceIds.Tidal, "TIDAL", 70, 205, 205, IsSearchable: true, InitialChunkSize: 20, SearchChunkSize: 10,
            "https://tidal.com/track/", "https://tidal.com/album/"),
        // Local files: the id is the file path, which is also the "link".
        new(SourceIds.Local, "Local", 255, 255, 255, IsSearchable: false, InitialChunkSize: 0, SearchChunkSize: 0,
            "", ""),
    ];

    public static IReadOnlyList<SourceDescriptor> Searchable { get; } = All.Where(s => s.IsSearchable).ToArray();

    /// <summary>The descriptor for a persisted id, or null for an unknown id.</summary>
    public static SourceDescriptor? Find(string? id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>The canonical link to a track on its source, or null when the source or id is blank/unknown.</summary>
    public static string? TrackUrlOf(string? sourceId, string? trackId)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(trackId))
            return null;

        var source = Find(sourceId.Trim().ToLowerInvariant());
        if (source is null || string.IsNullOrEmpty(source.TrackUrlPrefix))
            return null;

        return source.TrackUrl(Uri.EscapeDataString(trackId.Trim()));
    }

    /// <summary>The link to a track or album on its source, or an empty string for an unknown source.</summary>
    public static string UrlOf(FluentDL.Models.SongSearchObject song)
    {
        var source = Find(song.Source);
        if (source == null)
        {
            return string.Empty;
        }
        return song is FluentDL.Models.AlbumSearchObject ? source.AlbumUrl(song.Id) : source.TrackUrl(song.Id);
    }

    /// <summary>
    /// Parses a Spotify, TIDAL, Qobuz, Deezer, or YouTube track link (or <c>spotify:track:</c> URI) into a
    /// canonical <c>(sourceId, trackId)</c> pair. Inverse of <see cref="TrackUrlOf"/>.
    /// </summary>
    public static bool TryParseTrackLink(string? raw, out string sourceId, out string trackId)
    {
        sourceId = string.Empty;
        trackId = string.Empty;
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var spotifyUri = SpotifyTrackUriRegex().Match(trimmed);
        if (spotifyUri.Success)
        {
            sourceId = SourceIds.Spotify;
            trackId = spotifyUri.Groups["id"].Value;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (host is "open.spotify.com" or "play.spotify.com")
        {
            if (TryExtractTrackPathId(segments, ["embed"], allowLocalePrefix: true, out var id) && IsSpotifyId(id))
            {
                sourceId = SourceIds.Spotify;
                trackId = id;
                return true;
            }
        }
        else if (host is "tidal.com" or "www.tidal.com" or "listen.tidal.com")
        {
            var tidalSegments = segments.Length >= 3 && segments[^1].Equals("u", StringComparison.OrdinalIgnoreCase)
                ? segments[..^1]
                : segments;
            if (TryExtractTrackPathId(tidalSegments, ["browse"], allowLocalePrefix: false, out var id) && IsNumericId(id))
            {
                sourceId = SourceIds.Tidal;
                trackId = id;
                return true;
            }
        }
        else if (host is "deezer.com" or "www.deezer.com")
        {
            if (TryExtractTrackPathId(segments, [], allowLocalePrefix: true, out var id) && IsNumericId(id))
            {
                sourceId = SourceIds.Deezer;
                trackId = id;
                return true;
            }
        }
        else if (host is "open.qobuz.com" or "play.qobuz.com" or "www.qobuz.com")
        {
            if (TryExtractTrackPathId(segments, [], allowLocalePrefix: true, out var id) && IsNumericId(id))
            {
                sourceId = SourceIds.Qobuz;
                trackId = id;
                return true;
            }
        }
        else if (host is "youtu.be" or "www.youtu.be")
        {
            string? id = null;
            if (segments.Length == 1)
                id = Uri.UnescapeDataString(segments[0]).Trim();
            else if (segments.Length == 2 && segments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase))
                id = Uri.UnescapeDataString(segments[1]).Trim();

            if (IsYoutubeVideoId(id))
            {
                sourceId = SourceIds.YouTube;
                trackId = id!;
                return true;
            }
        }
        else if (host is "youtube.com" or "www.youtube.com" or "music.youtube.com" or "m.youtube.com")
        {
            string? id = null;
            if (segments.Length == 1 && segments[0].Equals("watch", StringComparison.OrdinalIgnoreCase))
            {
                id = QueryParam(uri.Query, "v");
            }
            else if (segments.Length >= 2
                && (segments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals("live", StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals("v", StringComparison.OrdinalIgnoreCase)))
            {
                id = Uri.UnescapeDataString(segments[1]).Trim();
            }

            if (IsYoutubeVideoId(id))
            {
                sourceId = SourceIds.YouTube;
                trackId = id!;
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractTrackPathId(
        string[] segments,
        string[] allowedSinglePrefixes,
        bool allowLocalePrefix,
        out string id)
    {
        id = string.Empty;
        if (segments.Length == 2 && segments[0].Equals("track", StringComparison.OrdinalIgnoreCase))
        {
            id = Uri.UnescapeDataString(segments[1]).Trim();
            return true;
        }

        if (segments.Length == 3 && segments[1].Equals("track", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = segments[0];
            var prefixAllowed = allowedSinglePrefixes.Any(p => prefix.Equals(p, StringComparison.OrdinalIgnoreCase))
                || (allowLocalePrefix && LocalePrefixRegex().IsMatch(prefix));
            if (prefixAllowed)
            {
                id = Uri.UnescapeDataString(segments[2]).Trim();
                return true;
            }
        }

        return false;
    }

    private static string? QueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query))
            return null;

        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;

            var name = Uri.UnescapeDataString(pair[..eq]);
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
        }
        return null;
    }

    private static bool IsNumericId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 32 && id.All(char.IsAsciiDigit);

    private static bool IsSpotifyId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length is >= 10 and <= 40 && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsYoutubeVideoId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length == 11
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    [GeneratedRegex(@"^spotify:track:(?<id>[A-Za-z0-9]{10,40})$", RegexOptions.IgnoreCase)]
    private static partial Regex SpotifyTrackUriRegex();

    [GeneratedRegex(@"^(?:intl-[a-z]{2}(?:-[a-z]{2})?|[a-z]{2}(?:-[a-z]{2})?)$", RegexOptions.IgnoreCase)]
    private static partial Regex LocalePrefixRegex();
}
