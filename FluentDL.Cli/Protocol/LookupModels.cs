using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Protocol;

/// <summary>Structured catalog track DTO returned by <c>search</c> and <c>match</c>.</summary>
public sealed record CatalogTrackDto
{
    public string Source { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string? Url { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Artist { get; init; }
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public int? DurationMs { get; init; }
    public string? Isrc { get; init; }
    public bool Explicit { get; init; }
    public string? ReleaseDate { get; init; }
    public int? TrackNumber { get; init; }
    public string? CoverUrl { get; init; }
    public string? Rank { get; init; }

    public static CatalogTrackDto FromSong(SongSearchObject song, string fallbackSource)
    {
        ArgumentNullException.ThrowIfNull(song);

        var source = SongMappingHelper.NormalizeSource(song.Source, fallbackSource);
        var id = SongMappingHelper.NullIfBlank(song.Id) ?? string.Empty;

        return new CatalogTrackDto
        {
            Source = source,
            Id = id,
            Url = SourceCatalog.TrackUrlOf(source, id),
            Title = song.Title?.Trim() ?? string.Empty,
            Artist = SongMappingHelper.NullIfBlank(song.Artists),
            Artists = SongMappingHelper.SplitArtists(song.Artists),
            Album = SongMappingHelper.NullIfBlank(song.AlbumName),
            DurationMs = SongMappingHelper.ParseDurationMs(song.Duration),
            Isrc = SongMappingHelper.NullIfBlank(song.Isrc),
            Explicit = song.Explicit,
            ReleaseDate = SongMappingHelper.NullIfBlank(song.ReleaseDate),
            TrackNumber = SongMappingHelper.ParseTrackNumber(song.TrackPosition),
            CoverUrl = SongMappingHelper.NormalizeCoverUrl(song.ImageLocation),
            Rank = SongMappingHelper.NullIfBlank(song.Rank),
        };
    }
}

/// <summary>Per-source result block returned by <c>fluentdl-cli search</c>.</summary>
public sealed record SearchSourceReport
{
    public string Source { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Connected { get; init; }
    public int Count { get; init; }
    public string? Message { get; init; }
    public IReadOnlyList<CatalogTrackDto> Results { get; init; } = [];
}

/// <summary>Top-level JSON output of <c>fluentdl-cli search</c>.</summary>
public sealed record SearchResponse
{
    public bool Ok { get; init; } = true;
    public string? Query { get; init; }
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public IReadOnlyList<SearchSourceReport> Sources { get; init; } = [];
    public string? Warning { get; init; }
    public string? Error { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, SongMappingHelper.PrettyJsonOptions);

    public static SearchResponse Failure(string message) => new()
    {
        Ok = false,
        Error = message,
    };
}

/// <summary>One track to match across sources via <c>fluentdl-cli match</c>.</summary>
public sealed record MatchTrackInput
{
    public long? Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Artist { get; init; }
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public string? Isrc { get; init; }
    public int? DurationMs { get; init; }
    public bool Explicit { get; init; }
    public string? SpotifyId { get; init; }
    public string? TidalId { get; init; }
    public string? DeezerId { get; init; }
    public string? QobuzId { get; init; }
    public string? YoutubeId { get; init; }

    public IReadOnlyList<string> EffectiveArtists()
    {
        var list = Artists
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToList();
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(Artist))
        {
            list.AddRange(Artist
                .Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(a => !string.IsNullOrWhiteSpace(a)));
        }
        return list;
    }
}

/// <summary>Parsed batch or single-track input for <c>fluentdl-cli match</c>.</summary>
public sealed record MatchBatchRequest
{
    public IReadOnlyList<MatchTrackInput> Items { get; init; } = [];

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static MatchBatchRequest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Stdin JSON payload is empty.");

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            var items = JsonSerializer.Deserialize<List<MatchTrackInput>>(json, ReadOptions) ?? [];
            return new MatchBatchRequest { Items = items };
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                var items = JsonSerializer.Deserialize<List<MatchTrackInput>>(itemsEl.GetRawText(), ReadOptions) ?? [];
                return new MatchBatchRequest { Items = items };
            }

            if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                var items = JsonSerializer.Deserialize<List<MatchTrackInput>>(tracksEl.GetRawText(), ReadOptions) ?? [];
                return new MatchBatchRequest { Items = items };
            }

            var single = JsonSerializer.Deserialize<MatchTrackInput>(json, ReadOptions)
                ?? throw new InvalidDataException("Stdin JSON track object could not be parsed.");
            return new MatchBatchRequest { Items = [single] };
        }

        throw new InvalidDataException("Expected a JSON object or array of tracks on stdin.");
    }
}

/// <summary>Connection summary for one source queried by <c>fluentdl-cli match</c>.</summary>
public sealed record MatchSourceSummary
{
    public string Source { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Connected { get; init; }
    public string? Message { get; init; }
}

/// <summary>Per-source match outcome for a single requested track.</summary>
public sealed record MatchSourceOutcome
{
    public string Source { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Connected { get; init; }
    public bool Matched { get; init; }
    /// <summary>One of: exact, close, unverified, notFound, skipped, error.</summary>
    public string MatchKind { get; init; } = "notFound";
    /// <summary>One of: nativeId, equivalent, none.</summary>
    public string MatchedBy { get; init; } = "none";
    public int? DurationDeltaMs { get; init; }
    public string? Message { get; init; }
    public CatalogTrackDto? Track { get; init; }
}

/// <summary>Query echo + per-source outcomes for one requested track.</summary>
public sealed record MatchItemReport
{
    public int Index { get; init; }
    public long? Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public string? Isrc { get; init; }
    public int? DurationMs { get; init; }
    public IReadOnlyList<MatchSourceOutcome> Matches { get; init; } = [];
}

/// <summary>Top-level JSON output of <c>fluentdl-cli match</c>.</summary>
public sealed record MatchResponse
{
    public bool Ok { get; init; } = true;
    public bool StrictIsrc { get; init; }
    public IReadOnlyList<MatchSourceSummary> Sources { get; init; } = [];
    public IReadOnlyList<MatchItemReport> Items { get; init; } = [];
    public string? Warning { get; init; }
    public string? Error { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, SongMappingHelper.PrettyJsonOptions);

    public static MatchResponse Failure(string message) => new()
    {
        Ok = false,
        Error = message,
    };
}
