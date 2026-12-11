using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.Services.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace FluentDL.Cli.Pipeline;

/// <summary>Read-only catalog search and cross-source match adapter over a single FluentDL source.</summary>
public interface ILookupBackend
{
    string Id { get; }
    string DisplayName { get; }

    Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct);
    Task<IReadOnlyList<SongSearchObject>> SearchAsync(string? query, AdvancedQuery? advanced, int limit, CancellationToken ct);
    Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct);
    Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct);
}

/// <summary>
/// Wraps <see cref="FluentDLBackendFactory"/> (<see cref="ISourceBackend"/>) and <see cref="ISearchSource"/>
/// so download dry-runs, <c>match</c>, and <c>search</c> share the exact same connect/match/resolve code with zero drift.
/// </summary>
public static class FluentDLLookupBackendFactory
{
    public static IReadOnlyList<ILookupBackend> CreateBackends(
        IServiceProvider provider,
        IReadOnlyList<string> requestedSourceIds)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(requestedSourceIds);

        var registry = provider.GetRequiredService<SourceRegistry>();
        var result = new List<ILookupBackend>(requestedSourceIds.Count);

        foreach (var id in requestedSourceIds)
        {
            if (string.Equals(id, SourceIds.Spotify, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new SpotifyLookupBackend(provider.GetRequiredService<SpotifySource>()));
                continue;
            }

            if (!registry.TryGet<ISearchSource>(id, out var searchSource) || searchSource is null)
                throw new ArgumentException($"Unknown lookup source '{id}'.", nameof(requestedSourceIds));

            var sourceBackend = FluentDLBackendFactory.CreateBackends(provider, [id])[0];
            result.Add(new SourceBackendLookupAdapter(sourceBackend, searchSource));
        }

        return result;
    }

    private static async Task<IReadOnlyList<SongSearchObject>> RunSearchAsync(
        ISearchSource source,
        string? query,
        AdvancedQuery? advanced,
        int limit,
        CancellationToken ct)
    {
        var results = new List<SongSearchObject>(limit);
        var page = new PageRequest(0, limit);
        if (advanced is not null)
            await source.AdvancedSearchAsync(results, advanced, page, ct);
        else
            await source.SearchAsync(results, query ?? string.Empty, page, albumMode: false, ct);
        return results;
    }

    private sealed class SourceBackendLookupAdapter(
        ISourceBackend backend,
        ISearchSource searchSource) : ILookupBackend
    {
        public string Id => backend.Id;
        public string DisplayName => backend.DisplayName;

        public Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct) =>
            backend.ConnectAsync(dryRun: true, ct);

        public Task<IReadOnlyList<SongSearchObject>> SearchAsync(string? query, AdvancedQuery? advanced, int limit, CancellationToken ct) =>
            RunSearchAsync(searchSource, query, advanced, limit, ct);

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            backend.ResolveNativeIdAsync(nativeId, ct);

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            backend.FindEquivalentAsync(seed, isrc, strictIsrc, ct);
    }

    private sealed class SpotifyLookupBackend(SpotifySource source) : ILookupBackend
    {
        public string Id => SourceIds.Spotify;
        public string DisplayName => source.Descriptor.DisplayName;

        public async Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var res = await source.ConnectAsync();
            return new SourceConnectOutcome(res.Connected && source.IsConnected, res.Message);
        }

        public Task<IReadOnlyList<SongSearchObject>> SearchAsync(string? query, AdvancedQuery? advanced, int limit, CancellationToken ct) =>
            RunSearchAsync(source, query, advanced, limit, ct);

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            source.GetTrackAsync(nativeId);

        public async Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct)
        {
            var effectiveIsrc = (SongMappingHelper.NullIfBlank(isrc) ?? SongMappingHelper.NullIfBlank(seed.Isrc))?.ToUpperInvariant();
            if (strictIsrc && effectiveIsrc is null)
                return new MatchResult(null, MatchKind.NotFound);

            var querySeed = effectiveIsrc is not null && !string.Equals(seed.Isrc, effectiveIsrc, StringComparison.Ordinal)
                ? new SongSearchObject
                {
                    Title = seed.Title,
                    Artists = seed.Artists,
                    AlbumName = seed.AlbumName,
                    Isrc = effectiveIsrc,
                    Duration = seed.Duration,
                    Explicit = seed.Explicit,
                    Source = seed.Source,
                    Id = seed.Id,
                }
                : seed;

            var result = await source.FindEquivalentAsync(querySeed, effectiveIsrc, ct, isrcOnly: strictIsrc);
            if (!strictIsrc || result.Track is null)
                return result;

            // SpotifySource ignores isrcOnly (especially in web-player mode), so enforce exact ISRC equality here.
            var matchedIsrc = SongMappingHelper.NullIfBlank(result.Track.Isrc);
            if (matchedIsrc is null && !string.IsNullOrWhiteSpace(result.Track.Id))
            {
                try { matchedIsrc = SongMappingHelper.NullIfBlank(await source.GetIsrcAsync(result.Track.Id)); } catch { }
                if (matchedIsrc is not null)
                    result.Track.Isrc = matchedIsrc;
            }

            return matchedIsrc is not null && string.Equals(matchedIsrc, effectiveIsrc, StringComparison.OrdinalIgnoreCase)
                ? new MatchResult(result.Track, MatchKind.Exact)
                : new MatchResult(null, MatchKind.NotFound);
        }
    }
}

/// <summary>Headless catalog search and per-source track matching pipeline for CLI and agent lookups.</summary>
public sealed class LookupPipeline
{
    public const int DefaultSearchLimit = 10;
    public const int MaxSearchLimit = 50;

    private readonly IReadOnlyList<ILookupBackend> _backends;
    private readonly TextWriter _diagnostics;

    public LookupPipeline(IReadOnlyList<ILookupBackend> backends, TextWriter diagnostics)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
    }

    public async Task<SearchResponse> SearchAsync(
        string? query,
        string? title,
        string? artist,
        string? album,
        int limit,
        string? settingsHint,
        CancellationToken ct)
    {
        var clampedLimit = Math.Clamp(limit, 1, MaxSearchLimit);
        var hasStructured = !string.IsNullOrWhiteSpace(title)
            || !string.IsNullOrWhiteSpace(artist)
            || !string.IsNullOrWhiteSpace(album);
        var trimmedQuery = SongMappingHelper.NullIfBlank(query);

        if (!hasStructured && trimmedQuery is null)
            return SearchResponse.Failure("Provide a search query or at least one of --title, --artist, or --album.");

        var advanced = hasStructured
            ? new AdvancedQuery(artist?.Trim() ?? string.Empty, title?.Trim() ?? string.Empty, album?.Trim() ?? string.Empty)
            : null;

        var reports = new List<SearchSourceReport>(_backends.Count);
        var anyConnected = false;

        foreach (var backend in _backends)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await SafeConnectAsync(backend, ct);
            if (!outcome.Connected)
            {
                reports.Add(new SearchSourceReport
                {
                    Source = backend.Id,
                    DisplayName = backend.DisplayName,
                    Connected = false,
                    Count = 0,
                    Message = outcome.DiagnosticMessage ?? "Not configured or unavailable.",
                    Results = [],
                });
                continue;
            }

            anyConnected = true;
            try
            {
                var raw = await backend.SearchAsync(trimmedQuery, advanced, clampedLimit, ct);
                var deduped = new List<CatalogTrackDto>(Math.Min(raw.Count, clampedLimit));
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var song in raw)
                {
                    if (song is null)
                        continue;

                    var dto = CatalogTrackDto.FromSong(song, backend.Id);
                    var key = !string.IsNullOrWhiteSpace(dto.Id)
                        ? $"{dto.Source}:{dto.Id}"
                        : $"{dto.Title}|{dto.Artist}|{dto.DurationMs}";
                    if (!seen.Add(key))
                        continue;

                    deduped.Add(dto);
                    if (deduped.Count >= clampedLimit)
                        break;
                }

                reports.Add(new SearchSourceReport
                {
                    Source = backend.Id,
                    DisplayName = backend.DisplayName,
                    Connected = true,
                    Count = deduped.Count,
                    Message = outcome.DiagnosticMessage,
                    Results = deduped,
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiag($"Search failed on {backend.DisplayName}: {ex.Message}");
                reports.Add(new SearchSourceReport
                {
                    Source = backend.Id,
                    DisplayName = backend.DisplayName,
                    Connected = true,
                    Count = 0,
                    Message = $"Search failed: {ex.Message}",
                    Results = [],
                });
            }
        }

        return new SearchResponse
        {
            Ok = anyConnected,
            Query = trimmedQuery,
            Title = hasStructured ? SongMappingHelper.NullIfBlank(title) : null,
            Artist = hasStructured ? SongMappingHelper.NullIfBlank(artist) : null,
            Album = hasStructured ? SongMappingHelper.NullIfBlank(album) : null,
            Sources = reports,
            Warning = settingsHint,
            Error = anyConnected ? null : "No requested sources could connect.",
        };
    }

    public async Task<MatchResponse> MatchAsync(
        MatchBatchRequest request,
        bool strictIsrc,
        string? settingsHint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sourceStates = new List<(ILookupBackend Backend, SourceConnectOutcome Outcome)>(_backends.Count);
        var summaries = new List<MatchSourceSummary>(_backends.Count);
        var anyConnected = false;

        foreach (var backend in _backends)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await SafeConnectAsync(backend, ct);
            sourceStates.Add((backend, outcome));
            summaries.Add(new MatchSourceSummary
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = outcome.Connected,
                Message = outcome.DiagnosticMessage,
            });
            if (outcome.Connected)
                anyConnected = true;
        }

        var reports = new List<MatchItemReport>(request.Items.Count);

        for (var i = 0; i < request.Items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = request.Items[i];
            var artists = item.EffectiveArtists();
            var seed = SongMappingHelper.BuildSeed(item.Title, artists, item.Album, item.Isrc, item.DurationMs, item.Explicit);
            var outcomes = new List<MatchSourceOutcome>(sourceStates.Count);

            foreach (var (backend, connectOutcome) in sourceStates)
            {
                ct.ThrowIfCancellationRequested();
                if (!connectOutcome.Connected)
                {
                    outcomes.Add(new MatchSourceOutcome
                    {
                        Source = backend.Id,
                        DisplayName = backend.DisplayName,
                        Connected = false,
                        Matched = false,
                        MatchKind = "skipped",
                        MatchedBy = "none",
                        Message = connectOutcome.DiagnosticMessage ?? "Not configured or unavailable.",
                    });
                    continue;
                }

                outcomes.Add(await MatchSingleSourceAsync(backend, item, seed, strictIsrc, ct));
            }

            reports.Add(new MatchItemReport
            {
                Index = i,
                Id = item.Id,
                Title = item.Title?.Trim() ?? string.Empty,
                Artists = artists,
                Album = SongMappingHelper.NullIfBlank(item.Album),
                Isrc = SongMappingHelper.NullIfBlank(item.Isrc),
                DurationMs = item.DurationMs,
                Matches = outcomes,
            });
        }

        return new MatchResponse
        {
            Ok = anyConnected || request.Items.Count == 0,
            StrictIsrc = strictIsrc,
            Sources = summaries,
            Items = reports,
            Warning = settingsHint,
            Error = anyConnected || request.Items.Count == 0 ? null : "No requested sources could connect.",
        };
    }

    private async Task<MatchSourceOutcome> MatchSingleSourceAsync(
        ILookupBackend backend,
        MatchTrackInput item,
        SongSearchObject seed,
        bool strictIsrc,
        CancellationToken ct)
    {
        var rawNativeId = SongMappingHelper.SelectNativeId(
            backend.Id,
            item.QobuzId,
            item.TidalId,
            item.DeezerId,
            item.SpotifyId,
            item.YoutubeId);

        if (!string.IsNullOrWhiteSpace(rawNativeId) && DownloadPipeline.TrySanitizeNativeId(rawNativeId, out var nativeId))
        {
            try
            {
                var direct = await backend.ResolveNativeIdAsync(nativeId, ct);
                if (direct is not null)
                {
                    var dto = CatalogTrackDto.FromSong(direct, backend.Id);
                    return new MatchSourceOutcome
                    {
                        Source = backend.Id,
                        DisplayName = backend.DisplayName,
                        Connected = true,
                        Matched = true,
                        MatchKind = "exact",
                        MatchedBy = "nativeId",
                        DurationDeltaMs = ComputeDurationDelta(item.DurationMs, dto.DurationMs),
                        Track = dto,
                    };
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiag($"Native ID lookup failed on {backend.DisplayName} ({nativeId}): {ex.Message}");
            }
        }

        if (strictIsrc && string.Equals(backend.Id, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase))
        {
            return new MatchSourceOutcome
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = true,
                Matched = false,
                MatchKind = "skipped",
                MatchedBy = "none",
                Message = "YouTube does not support ISRC-only matching (--strict-isrc).",
            };
        }

        if (strictIsrc && string.IsNullOrWhiteSpace(seed.Isrc))
        {
            return new MatchSourceOutcome
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = true,
                Matched = false,
                MatchKind = "skipped",
                MatchedBy = "none",
                Message = "Track has no ISRC (--strict-isrc).",
            };
        }

        if (string.IsNullOrWhiteSpace(seed.Title) && string.IsNullOrWhiteSpace(seed.Isrc))
        {
            return new MatchSourceOutcome
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = true,
                Matched = false,
                MatchKind = "skipped",
                MatchedBy = "none",
                Message = "Track has no title, ISRC, or native ID.",
            };
        }

        try
        {
            var match = await backend.FindEquivalentAsync(seed, seed.Isrc, strictIsrc, ct);
            if (match.Track is null)
            {
                return new MatchSourceOutcome
                {
                    Source = backend.Id,
                    DisplayName = backend.DisplayName,
                    Connected = true,
                    Matched = false,
                    MatchKind = "notFound",
                    MatchedBy = "none",
                };
            }

            var dto = CatalogTrackDto.FromSong(match.Track, backend.Id);
            return new MatchSourceOutcome
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = true,
                Matched = true,
                MatchKind = MapMatchKind(match.Kind),
                MatchedBy = "equivalent",
                DurationDeltaMs = ComputeDurationDelta(item.DurationMs, dto.DurationMs),
                Track = dto,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Match failed on {backend.DisplayName}: {ex.Message}");
            return new MatchSourceOutcome
            {
                Source = backend.Id,
                DisplayName = backend.DisplayName,
                Connected = true,
                Matched = false,
                MatchKind = "error",
                MatchedBy = "none",
                Message = ex.Message,
            };
        }
    }

    internal static string MapMatchKind(MatchKind kind) => kind switch
    {
        MatchKind.Exact => "exact",
        MatchKind.Close => "close",
        MatchKind.NotReported => "unverified",
        _ => "notFound",
    };

    private async Task<SourceConnectOutcome> SafeConnectAsync(ILookupBackend backend, CancellationToken ct)
    {
        try
        {
            return await backend.ConnectAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Source {backend.DisplayName} connect error: {ex.Message}");
            return new SourceConnectOutcome(false, ex.Message);
        }
    }

    private static int? ComputeDurationDelta(int? requestedMs, int? matchedMs) =>
        requestedMs is > 0 && matchedMs is > 0 ? matchedMs.Value - requestedMs.Value : null;

    private void LogDiag(string message) =>
        _diagnostics.WriteLine($"[fluentdl-cli] {message}");
}
