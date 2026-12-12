using System.Text;
using System.Text.RegularExpressions;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Pipeline;

public enum DownloadUrlKind
{
    Track,
    Album,
    Playlist,
}

public sealed record ParsedDownloadUrl(
    DownloadUrlKind Kind,
    string SourceId,
    string Id,
    string CanonicalUrl);

/// <summary>
/// Builds a <see cref="DownloadBatchPayload"/> from direct CLI arguments (<c>&lt;url&gt;</c>, <c>--title</c>/<c>--artist</c>/<c>--isrc</c>,
/// or <c>--input &lt;file&gt;</c>) while leaving stdin JSON piping untouched when no direct arguments are passed.
/// </summary>
public static partial class DownloadInputResolver
{
    private const int MaxUrlLength = 2048;
    private const long MaxInputFileBytes = 16 * 1024 * 1024;

    [GeneratedRegex(@"^spotify:album:(?<id>[A-Za-z0-9]{22})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpotifyAlbumUriRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex SpotifyIdRegex();

    [GeneratedRegex(@"^[0-9]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]{2,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex QobuzAlbumIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex LocaleSegmentRegex();

    public static bool HasDirectInput(CliOptions options) =>
        (options.DownloadUrls is { Count: > 0 })
        || !string.IsNullOrWhiteSpace(options.InputFile)
        || HasTrackMetadataFlags(options);

    public static bool HasTrackMetadataFlags(CliOptions options) =>
        !string.IsNullOrWhiteSpace(options.Title)
        || !string.IsNullOrWhiteSpace(options.Artist)
        || !string.IsNullOrWhiteSpace(options.Album)
        || !string.IsNullOrWhiteSpace(options.Isrc)
        || options.DurationMs is not null;

    /// <summary>Parses a Spotify, TIDAL, Qobuz, Deezer, or YouTube track, album, or playlist URL/URI.</summary>
    public static bool TryParseUrl(string? rawUrl, out ParsedDownloadUrl? parsed, out string? error)
    {
        parsed = null;
        error = null;

        var trimmed = rawUrl?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "URL is empty.";
            return false;
        }

        if (trimmed.Length > MaxUrlLength || trimmed.Any(char.IsControl))
        {
            error = "URL is too long or contains invalid control characters.";
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var checkUri) && !string.IsNullOrEmpty(checkUri.UserInfo))
        {
            error = "URL must not contain embedded credentials.";
            return false;
        }

        if (SourceCatalog.TryParseTrackLink(trimmed, out var trackSource, out var trackId))
        {
            var canonical = SourceCatalog.TrackUrlOf(trackSource, trackId) ?? trimmed;
            parsed = new ParsedDownloadUrl(DownloadUrlKind.Track, trackSource, trackId, canonical);
            return true;
        }

        var playlist = PlaylistTargetResolver.ResolveUrl(trimmed);
        if (playlist.IsSuccess && playlist.Target is not null)
        {
            parsed = new ParsedDownloadUrl(
                DownloadUrlKind.Playlist,
                playlist.Target.Source,
                playlist.Target.Id ?? string.Empty,
                playlist.Target.CanonicalUrl);
            return true;
        }

        if (TryParseAlbumLink(trimmed, out var albumSource, out var albumId, out var albumCanonical))
        {
            parsed = new ParsedDownloadUrl(DownloadUrlKind.Album, albumSource, albumId, albumCanonical);
            return true;
        }

        error = $"Unsupported URL '{trimmed}'. Expected a Spotify, TIDAL, Qobuz, Deezer, or YouTube track, album, or playlist URL.";
        return false;
    }

    public static bool TryParseAlbumLink(string rawUrl, out string sourceId, out string albumId, out string canonicalUrl)
    {
        sourceId = string.Empty;
        albumId = string.Empty;
        canonicalUrl = string.Empty;

        var trimmed = rawUrl.Trim();
        var spotifyUri = SpotifyAlbumUriRegex().Match(trimmed);
        if (spotifyUri.Success)
        {
            sourceId = SourceIds.Spotify;
            albumId = spotifyUri.Groups["id"].Value;
            canonicalUrl = $"https://open.spotify.com/album/{albumId}";
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (host is "open.spotify.com" or "play.spotify.com")
        {
            string? id = null;
            if (segments.Length == 2 && segments[0].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[1];
            else if (segments.Length == 3
                && (segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)
                    || segments[0].StartsWith("intl-", StringComparison.OrdinalIgnoreCase))
                && segments[1].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[2];

            if (!string.IsNullOrEmpty(id) && SpotifyIdRegex().IsMatch(id))
            {
                sourceId = SourceIds.Spotify;
                albumId = id;
                canonicalUrl = $"https://open.spotify.com/album/{id}";
                return true;
            }
        }
        else if (host is "tidal.com" or "www.tidal.com" or "listen.tidal.com")
        {
            var tidalSegments = segments.Length >= 3 && segments[^1].Equals("u", StringComparison.OrdinalIgnoreCase)
                ? segments[..^1]
                : segments;
            string? id = null;
            if (tidalSegments.Length == 2 && tidalSegments[0].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = tidalSegments[1];
            else if (tidalSegments.Length == 3
                && tidalSegments[0].Equals("browse", StringComparison.OrdinalIgnoreCase)
                && tidalSegments[1].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = tidalSegments[2];

            if (!string.IsNullOrEmpty(id) && NumericIdRegex().IsMatch(id))
            {
                sourceId = SourceIds.Tidal;
                albumId = id;
                canonicalUrl = $"https://tidal.com/browse/album/{id}";
                return true;
            }
        }
        else if (host is "deezer.com" or "www.deezer.com")
        {
            string? id = null;
            if (segments.Length == 2 && segments[0].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[1];
            else if (segments.Length == 3
                && LocaleSegmentRegex().IsMatch(segments[0])
                && segments[1].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[2];

            if (!string.IsNullOrEmpty(id) && NumericIdRegex().IsMatch(id))
            {
                sourceId = SourceIds.Deezer;
                albumId = id;
                canonicalUrl = $"https://www.deezer.com/album/{id}";
                return true;
            }
        }
        else if (host is "open.qobuz.com" or "play.qobuz.com" or "www.qobuz.com")
        {
            string? id = null;
            if (segments.Length == 2 && segments[0].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[1];
            else if (segments.Length == 3 && segments[0].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[2];
            else if (segments.Length == 3
                && LocaleSegmentRegex().IsMatch(segments[0])
                && segments[1].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[2];
            else if (segments.Length == 4
                && LocaleSegmentRegex().IsMatch(segments[0])
                && segments[1].Equals("album", StringComparison.OrdinalIgnoreCase))
                id = segments[3];

            if (!string.IsNullOrEmpty(id) && QobuzAlbumIdRegex().IsMatch(id))
            {
                sourceId = SourceIds.Qobuz;
                albumId = id;
                canonicalUrl = $"https://play.qobuz.com/album/{id}";
                return true;
            }
        }

        return false;
    }

    public static DownloadBatchPayload BuildFromMetadataFlags(CliOptions options)
    {
        var artists = string.IsNullOrWhiteSpace(options.Artist)
            ? Array.Empty<string>()
            : options.Artist.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new DownloadBatchPayload
        {
            ProtocolVersion = 1,
            ActionId = "cli-flags",
            ActionName = "CLI download",
            Scope = "all",
            Items =
            [
                new DownloadTrackItem
                {
                    Id = 1,
                    Title = options.Title?.Trim() ?? string.Empty,
                    Artists = artists,
                    Album = string.IsNullOrWhiteSpace(options.Album) ? null : options.Album.Trim(),
                    Isrc = string.IsNullOrWhiteSpace(options.Isrc) ? null : options.Isrc.Trim().ToUpperInvariant(),
                    DurationMs = options.DurationMs,
                    Source = "cli",
                },
            ],
        };
    }

    public static async Task<DownloadBatchPayload> LoadFromInputFileAsync(string rawPath, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(CliConfigStore.ExpandHome(rawPath.Trim()));
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Input file not found: '{fullPath}'.", fullPath);

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.CanSeek && stream.Length > MaxInputFileBytes)
            throw new InvalidDataException($"Input file '{fullPath}' exceeds the {MaxInputFileBytes / (1024 * 1024)} MB limit.");

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long totalRead = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
                break;
            totalRead += read;
            if (totalRead > MaxInputFileBytes)
                throw new InvalidDataException($"Input file '{fullPath}' exceeds the {MaxInputFileBytes / (1024 * 1024)} MB limit.");
            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var json = await reader.ReadToEndAsync(ct);
        return DownloadBatchPayload.Parse(json, sourceLabel: "Input");
    }

    public static DownloadTrackItem BuildTrackItemFromUrl(ParsedDownloadUrl parsed, long id)
    {
        return new DownloadTrackItem
        {
            Id = id,
            SpotifyId = parsed.SourceId == SourceIds.Spotify ? parsed.Id : null,
            TidalId = parsed.SourceId == SourceIds.Tidal ? parsed.Id : null,
            DeezerId = parsed.SourceId == SourceIds.Deezer ? parsed.Id : null,
            QobuzId = parsed.SourceId == SourceIds.Qobuz ? parsed.Id : null,
            YoutubeId = parsed.SourceId == SourceIds.YouTube ? parsed.Id : null,
            Source = parsed.SourceId,
            IsDirectCliUrl = true,
        };
    }

    public static DownloadTrackItem BuildTrackItemFromPlaylistTrack(PlaylistTrackDto track, long id)
    {
        var artists = track.Artists is { Count: > 0 }
            ? track.Artists
            : string.IsNullOrWhiteSpace(track.Artist)
                ? []
                : track.Artist.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new DownloadTrackItem
        {
            Id = id,
            Title = track.Title,
            Artists = artists,
            Album = track.Album,
            Isrc = track.Isrc,
            SpotifyId = track.SpotifyId,
            TidalId = track.TidalId,
            DeezerId = track.DeezerId,
            QobuzId = track.QobuzId,
            YoutubeId = track.YoutubeId,
            CoverUrl = track.CoverUrl,
            ReleaseDate = track.ReleaseDate,
            TrackNumber = track.TrackNumber,
            DurationMs = track.DurationMs,
            Explicit = track.Explicit,
            Source = track.Source,
        };
    }

    /// <summary>
    /// Resolves parsed track, album, and playlist URLs into a single <see cref="DownloadBatchPayload"/>.
    /// </summary>
    public static async Task<(DownloadBatchPayload? Payload, string? Error)> ExpandUrlsAsync(
        IReadOnlyList<ParsedDownloadUrl> parsedUrls,
        IReadOnlyDictionary<string, IPlaylistSourceBackend> linkBackends,
        PlaylistPipeline playlistPipeline,
        ProtocolWriter protocol,
        TextWriter stderr,
        CancellationToken ct)
    {
        var items = new List<DownloadTrackItem>();
        long nextId = 1;

        foreach (var parsed in parsedUrls)
        {
            ct.ThrowIfCancellationRequested();
            switch (parsed.Kind)
            {
                case DownloadUrlKind.Track:
                    items.Add(BuildTrackItemFromUrl(parsed, nextId++));
                    break;

                case DownloadUrlKind.Playlist:
                {
                    protocol.Status($"Loading playlist ({parsed.SourceId}): {parsed.CanonicalUrl}");
                    var target = new ResolvedPlaylistTarget(parsed.SourceId, parsed.Id, parsed.CanonicalUrl, NameHint: null);
                    var result = await playlistPipeline.ReadTracksAsync(target, jsonlWriter: null, ct);
                    if (!result.Response.Ok)
                        return (null, result.Response.Error ?? $"Failed to read playlist '{parsed.CanonicalUrl}'.");
                    if (result.Response.Tracks.Count == 0)
                        return (null, result.Response.Warning ?? $"No tracks found for playlist '{parsed.CanonicalUrl}'.");

                    foreach (var track in result.Response.Tracks)
                        items.Add(BuildTrackItemFromPlaylistTrack(track, nextId++));
                    break;
                }

                case DownloadUrlKind.Album:
                {
                    protocol.Status($"Loading album ({parsed.SourceId}): {parsed.CanonicalUrl}");
                    if (!linkBackends.TryGetValue(parsed.SourceId, out var backend))
                        return (null, $"Source '{parsed.SourceId}' is not available for album links.");

                    try
                    {
                        var connect = await backend.ConnectAsync(ct);
                        if (!connect.Connected && !string.IsNullOrWhiteSpace(connect.DiagnosticMessage))
                            stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} connect note: {connect.DiagnosticMessage}");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} connect warning: {ex.Message}");
                    }

                    string? lastError = null;
                    var songs = new List<SongSearchObject>();
                    try
                    {
                        await backend.AddTracksFromUrlAsync(
                            songs,
                            parsed.CanonicalUrl,
                            (level, message, _) =>
                            {
                                var plain = PlaylistPipeline.ExtractPlainStatus(message);
                                if (level == StatusLevel.Error && !string.IsNullOrWhiteSpace(plain))
                                    lastError = plain;
                            },
                            ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        return (null, $"Failed to load album '{parsed.CanonicalUrl}': {ex.Message}");
                    }

                    if (songs.Count == 0)
                        return (null, lastError ?? $"No tracks found for album '{parsed.CanonicalUrl}'.");

                    for (var idx = 0; idx < songs.Count; idx++)
                    {
                        var dto = PlaylistTrackDto.FromSong(songs[idx], idx, parsed.SourceId);
                        items.Add(BuildTrackItemFromPlaylistTrack(dto, nextId++));
                    }
                    break;
                }
            }
        }

        return (new DownloadBatchPayload
        {
            ProtocolVersion = 1,
            ActionId = "cli-urls",
            ActionName = "CLI download",
            Scope = "all",
            Items = items,
        }, null);
    }

    /// <summary>
    /// Selects YouTube directly when every passed URL is a YouTube link (without explicit <c>--sources</c>), or
    /// appends YouTube for mixed batches containing YouTube links.
    /// </summary>
    public static IReadOnlyList<string> ResolveEffectiveSources(
        CliOptions options,
        IReadOnlyList<ParsedDownloadUrl>? parsedUrls)
    {
        if (options.ExplicitSources || parsedUrls is null || parsedUrls.Count == 0)
            return options.Sources;

        if (parsedUrls.All(u => string.Equals(u.SourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase)))
            return [SourceIds.YouTube];

        var hasYoutubeUrl = parsedUrls.Any(u => string.Equals(u.SourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase));
        if (!hasYoutubeUrl || options.Sources.Contains(SourceIds.YouTube, StringComparer.OrdinalIgnoreCase))
            return options.Sources;

        return [.. options.Sources, SourceIds.YouTube];
    }
}
