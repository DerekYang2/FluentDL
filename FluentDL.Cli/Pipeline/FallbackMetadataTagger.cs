using System.Globalization;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace FluentDL.Cli.Pipeline;

/// <summary>Resolved metadata target used for both filename construction and post-download tagging.</summary>
public sealed record ResolvedMetadataOverride(
    SongSearchObject PathTrack,
    string? CatalogSourceId,
    SongSearchObject? CatalogTrack);

/// <summary>
/// Overrides track filename metadata and embedded audio tags when falling back to lossy/unofficial sources
/// such as YouTube (or when <c>--tag-from-input</c> / valid <c>metadataUrl</c> is set), treating the output
/// file as if it came from Spotify, Deezer, TIDAL, Qobuz, or the caller's custom metadata while taking only
/// the audio from YouTube (and keeping the YouTube provenance URL in the tag).
/// </summary>
public interface ITrackMetadataTagger
{
    bool ShouldOverrideMetadata(string backendId, DownloadTrackItem item, bool forceInputMetadata);

    Task<SongSearchObject?> ResolveCatalogTrackAsync(DownloadTrackItem item, CancellationToken ct);

    Task<ResolvedMetadataOverride> ResolveMetadataAsync(
        DownloadTrackItem item,
        SongSearchObject downloadedTrack,
        SongSearchObject? preResolvedCatalogTrack,
        bool catalogTrackChecked,
        CancellationToken ct);

    Task<bool> TryWriteTagsAsync(
        string filePath,
        DownloadTrackItem item,
        SongSearchObject downloadedTrack,
        ResolvedMetadataOverride resolved,
        CancellationToken ct);
}

public sealed class FallbackMetadataTagger : ITrackMetadataTagger
{
    private readonly SourceRegistry? _registry;
    private readonly TextWriter _diagnostics;
    private readonly Dictionary<string, bool> _catalogConnectCache = new(StringComparer.OrdinalIgnoreCase);

    public FallbackMetadataTagger(IServiceProvider? serviceProvider, TextWriter diagnostics)
    {
        _registry = serviceProvider?.GetService<SourceRegistry>();
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
    }

    public bool ShouldOverrideMetadata(string backendId, DownloadTrackItem item, bool forceInputMetadata)
    {
        ArgumentNullException.ThrowIfNull(item);

        var hasValidMetadataUrl = TryParseCatalogMetadataUrl(item.MetadataUrl, out _, out _);
        if (!string.IsNullOrWhiteSpace(item.MetadataUrl) && !hasValidMetadataUrl)
            LogDiag($"[item {item.Id}] Ignoring unrecognized metadataUrl '{item.MetadataUrl}'.");

        var isYoutube = string.Equals(backendId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase);
        if (!isYoutube && !forceInputMetadata && !hasValidMetadataUrl)
            return false;

        return HasCatalogReference(item) || HasInputMetadata(item);
    }

    public async Task<SongSearchObject?> ResolveCatalogTrackAsync(DownloadTrackItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_registry is null)
            return null;

        foreach (var (sourceId, rawId) in EnumerateCatalogRefs(item))
        {
            if (!DownloadPipeline.TrySanitizeNativeId(rawId, out var cleanId))
                continue;

            var fetched = await TryFetchCatalogTrackAsync(sourceId, cleanId, ct);
            if (fetched is null)
                continue;

            if (string.IsNullOrWhiteSpace(fetched.Isrc)
                && _registry.TryGet<IIsrcSource>(sourceId, out var isrcSource)
                && isrcSource is not null)
            {
                try
                {
                    var lookedUpIsrc = await isrcSource.GetIsrcAsync(cleanId);
                    if (!string.IsNullOrWhiteSpace(lookedUpIsrc))
                        fetched.Isrc = lookedUpIsrc.Trim().ToUpperInvariant();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(fetched.Isrc) && !string.IsNullOrWhiteSpace(item.Isrc))
                fetched.Isrc = item.Isrc.Trim().ToUpperInvariant();

            return fetched;
        }

        return null;
    }

    public async Task<ResolvedMetadataOverride> ResolveMetadataAsync(
        DownloadTrackItem item,
        SongSearchObject downloadedTrack,
        SongSearchObject? preResolvedCatalogTrack,
        bool catalogTrackChecked,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(downloadedTrack);

        var catalogTrack = catalogTrackChecked ? preResolvedCatalogTrack : await ResolveCatalogTrackAsync(item, ct);
        var catalogSourceId = catalogTrack is not null && !string.IsNullOrWhiteSpace(catalogTrack.Source)
            ? catalogTrack.Source.Trim().ToLowerInvariant()
            : null;

        var pathTrack = BuildPathTrack(item, downloadedTrack, catalogTrack);
        return new ResolvedMetadataOverride(pathTrack, catalogSourceId, catalogTrack);
    }

    public async Task<bool> TryWriteTagsAsync(
        string filePath,
        DownloadTrackItem item,
        SongSearchObject downloadedTrack,
        ResolvedMetadataOverride resolved,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(downloadedTrack);
        ArgumentNullException.ThrowIfNull(resolved);

        var isYoutubeAudio = string.Equals(downloadedTrack.Source, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase);
        var youtubeProvenanceUrl = isYoutubeAudio
            ? SourceCatalog.TrackUrlOf(SourceIds.YouTube, downloadedTrack.Id)
            : null;

        // 1. Prefer official catalog tagger when a catalog track was resolved (matching FluentDL Desktop's Spotify -> YouTube flow).
        if (_registry is not null
            && !string.IsNullOrWhiteSpace(resolved.CatalogSourceId)
            && resolved.CatalogTrack is not null)
        {
            if (await TryTagFromCatalogSourceAsync(filePath, resolved.CatalogSourceId, resolved.CatalogTrack, ct))
            {
                await PatchPostCatalogTagsAsync(filePath, resolved.PathTrack.Isrc, youtubeProvenanceUrl);
                LogDiag($"[item {item.Id}] Tagged audio using official {resolved.CatalogSourceId} metadata ({resolved.CatalogTrack.Id}).");
                return true;
            }
        }

        // 2. Write from resolved.PathTrack so filename and embedded tags always agree (catalog wins, caller input fills gaps).
        var target = resolved.PathTrack;
        var artists = SongMappingHelper.SplitArtists(target.Artists);
        if (string.IsNullOrWhiteSpace(target.Title) || artists.Length == 0)
            return false;

        try
        {
            var albumArtists = !string.IsNullOrWhiteSpace(item.AlbumArtist)
                ? [item.AlbumArtist.Trim()]
                : new[] { artists[0] };
            var genres = item.Genres?
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var trackNo = SongMappingHelper.ParseTrackNumber(target.TrackPosition) ?? item.TrackNumber;
            var trackTotal = item.TrackTotal is > 0 ? item.TrackTotal : null;

            var metadata = new MetadataObject(filePath)
            {
                Title = target.Title.Trim(),
                Artists = artists,
                AlbumArtists = albumArtists,
                AlbumName = SongMappingHelper.NullIfBlank(target.AlbumName),
                Isrc = string.IsNullOrWhiteSpace(target.Isrc) ? null : target.Isrc.Trim().ToUpperInvariant(),
                TrackNumber = trackNo is > 0 ? trackNo : null,
                TrackTotal = trackTotal,
                ReleaseDate = TryParseReleaseDate(target.ReleaseDate),
                Genres = genres is { Length: > 0 } ? genres : null,
                AlbumArtPath = SongMappingHelper.NormalizeCoverUrl(target.ImageLocation),
                Url = youtubeProvenanceUrl ?? SourceCatalog.TrackUrlOf(target.Source, target.Id),
            };

            await metadata.SaveAsync();

            var verified = new MetadataObject(filePath);
            if (!string.Equals(verified.Title?.Trim(), target.Title.Trim(), StringComparison.Ordinal))
            {
                LogDiag($"[item {item.Id}] Metadata verification failed for '{Path.GetFileName(filePath)}'; falling back to source tagger.");
                return false;
            }

            var isrcLabel = string.IsNullOrWhiteSpace(metadata.Isrc) ? "no ISRC" : $"ISRC {metadata.Isrc}";
            LogDiag($"[item {item.Id}] Tagged audio with clean metadata ({isrcLabel}).");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"[item {item.Id}] Failed writing clean metadata ({ex.Message}); falling back to source tagger.");
            return false;
        }
    }

    /// <summary>
    /// Precedence rule: resolved catalog track provides the official fields, caller input fills any gaps
    /// (and provides all fields when no catalog track exists), and downloadedTrack fills any remaining blanks.
    /// </summary>
    internal static SongSearchObject BuildPathTrack(
        DownloadTrackItem item,
        SongSearchObject downloadedTrack,
        SongSearchObject? catalogTrack)
    {
        var inputArtists = CleanArtists(item);
        var inputArtistJoined = inputArtists.Length > 0 ? string.Join(", ", inputArtists) : null;
        var inputTrackNo = item.TrackNumber is > 0
            ? item.TrackNumber.Value.ToString(CultureInfo.InvariantCulture)
            : null;

        if (catalogTrack is not null)
        {
            var mergedIsrc = FirstNonBlank(catalogTrack.Isrc, item.Isrc, downloadedTrack.Isrc)?.ToUpperInvariant();
            return new SongSearchObject
            {
                Title = FirstNonBlank(catalogTrack.Title, item.Title, downloadedTrack.Title) ?? string.Empty,
                Artists = FirstNonBlank(catalogTrack.Artists, inputArtistJoined, downloadedTrack.Artists) ?? string.Empty,
                AlbumName = FirstNonBlank(catalogTrack.AlbumName, item.Album, downloadedTrack.AlbumName) ?? string.Empty,
                Isrc = mergedIsrc,
                ReleaseDate = FirstNonBlank(catalogTrack.ReleaseDate, item.ReleaseDate, downloadedTrack.ReleaseDate) ?? string.Empty,
                TrackPosition = FirstNonBlank(catalogTrack.TrackPosition, inputTrackNo, "1") ?? "1",
                Duration = FirstNonBlank(catalogTrack.Duration, downloadedTrack.Duration) ?? "0",
                Explicit = catalogTrack.Explicit || item.Explicit,
                Source = catalogTrack.Source,
                Id = catalogTrack.Id,
                ImageLocation = FirstNonBlank(catalogTrack.ImageLocation, item.CoverUrl, downloadedTrack.ImageLocation) ?? string.Empty,
                Rank = catalogTrack.Rank,
            };
        }

        return new SongSearchObject
        {
            Title = FirstNonBlank(item.Title, downloadedTrack.Title) ?? string.Empty,
            Artists = FirstNonBlank(inputArtistJoined, downloadedTrack.Artists) ?? string.Empty,
            AlbumName = FirstNonBlank(item.Album, downloadedTrack.AlbumName) ?? string.Empty,
            Isrc = FirstNonBlank(item.Isrc, downloadedTrack.Isrc)?.ToUpperInvariant(),
            ReleaseDate = FirstNonBlank(item.ReleaseDate, downloadedTrack.ReleaseDate) ?? string.Empty,
            TrackPosition = FirstNonBlank(inputTrackNo, downloadedTrack.TrackPosition, "1") ?? "1",
            Duration = downloadedTrack.Duration,
            Explicit = item.Explicit || downloadedTrack.Explicit,
            Source = downloadedTrack.Source,
            Id = downloadedTrack.Id,
            ImageLocation = FirstNonBlank(item.CoverUrl, downloadedTrack.ImageLocation) ?? string.Empty,
            Rank = downloadedTrack.Rank,
        };
    }

    private async Task PatchPostCatalogTagsAsync(string filePath, string? expectedIsrc, string? youtubeProvenanceUrl)
    {
        try
        {
            var embeddedIsrc = MetadataObject.ReadEmbeddedIsrc(filePath);
            var isrcToSet = string.IsNullOrWhiteSpace(embeddedIsrc) && !string.IsNullOrWhiteSpace(expectedIsrc)
                ? expectedIsrc.Trim().ToUpperInvariant()
                : null;

            await MetadataObject.PatchTagsDirectAsync(filePath, isrcToSet, youtubeProvenanceUrl);
        }
        catch (Exception ex)
        {
            LogDiag($"Post-catalog tag patch skipped: {ex.Message}");
        }
    }

    private async Task<SongSearchObject?> TryFetchCatalogTrackAsync(string sourceId, string trackId, CancellationToken ct)
    {
        if (_registry is null || !_registry.TryGet<ICatalogSource>(sourceId, out var catalog) || catalog is null)
            return null;

        if (!await EnsureCatalogConnectedAsync(sourceId, ct))
            return null;

        try
        {
            ct.ThrowIfCancellationRequested();
            return await catalog.GetTrackAsync(trackId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Catalog metadata lookup failed on {sourceId} ({trackId}): {ex.Message}");
            return null;
        }
    }

    private async Task<bool> TryTagFromCatalogSourceAsync(string filePath, string sourceId, SongSearchObject song, CancellationToken ct)
    {
        if (_registry is null || !_registry.TryGet<ITagSource>(sourceId, out var tagger) || tagger is null)
            return false;

        if (!await EnsureCatalogConnectedAsync(sourceId, ct))
            return false;

        try
        {
            await tagger.WriteTagsAsync(filePath, song);
            var verified = new MetadataObject(filePath);
            if (string.IsNullOrWhiteSpace(verified.Title))
                return false;

            if (!string.IsNullOrWhiteSpace(song.Title)
                && !string.Equals(verified.Title.Trim(), song.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Catalog tagger {sourceId} ({song.Id}) failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> EnsureCatalogConnectedAsync(string sourceId, CancellationToken ct)
    {
        if (_catalogConnectCache.TryGetValue(sourceId, out var cached))
            return cached;

        if (_registry is null)
            return false;

        if (!_registry.TryGet<ISourceSession>(sourceId, out var session) || session is null)
        {
            _catalogConnectCache[sourceId] = true;
            return true;
        }

        if (session.IsConnected)
        {
            _catalogConnectCache[sourceId] = true;
            return true;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await session.ConnectAsync();
            var ok = outcome.Connected && session.IsConnected;
            // Deezer public catalog endpoints work without an ARL.
            if (!ok && string.Equals(sourceId, SourceIds.Deezer, StringComparison.OrdinalIgnoreCase))
                ok = true;
            _catalogConnectCache[sourceId] = ok;
            return ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _catalogConnectCache[sourceId] = false;
            return false;
        }
    }

    private static bool TryParseCatalogMetadataUrl(string? raw, out string sourceId, out string trackId)
    {
        if (SourceCatalog.TryParseTrackLink(raw, out sourceId, out trackId)
            && !string.Equals(sourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        sourceId = string.Empty;
        trackId = string.Empty;
        return false;
    }

    private static bool HasCatalogReference(DownloadTrackItem item) =>
        EnumerateCatalogRefs(item).Any(pair => DownloadPipeline.TrySanitizeNativeId(pair.Id, out _));

    private static IEnumerable<(string SourceId, string? Id)> EnumerateCatalogRefs(DownloadTrackItem item)
    {
        if (TryParseCatalogMetadataUrl(item.MetadataUrl, out var urlSource, out var urlId))
            yield return (urlSource, urlId);

        yield return (SourceIds.Spotify, item.SpotifyId);
        yield return (SourceIds.Tidal, item.TidalId);
        yield return (SourceIds.Qobuz, item.QobuzId);
        yield return (SourceIds.Deezer, item.DeezerId);
    }

    private static bool HasInputMetadata(DownloadTrackItem item) =>
        !string.IsNullOrWhiteSpace(item.Title) && CleanArtists(item).Length > 0;

    private static string[] CleanArtists(DownloadTrackItem item) =>
        (item.Artists ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToArray();

    private static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            var trimmed = c?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                return trimmed;
        }
        return null;
    }

    internal static DateTime? TryParseReleaseDate(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (trimmed.Length == 4 && int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year is >= 1900 and <= 2100)
        {
            return new DateTime(year, 1, 1);
        }

        if (DateTime.TryParseExact(
            trimmed,
            ["yyyy-MM-dd", "yyyy-MM", "yyyy/MM/dd"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var exact))
        {
            return exact;
        }

        if (DateTime.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            && parsed.Year is >= 1900 and <= 2100)
        {
            return parsed.Date;
        }

        return null;
    }

    private void LogDiag(string message) =>
        _diagnostics.WriteLine($"[fluentdl-cli] {message}");
}
