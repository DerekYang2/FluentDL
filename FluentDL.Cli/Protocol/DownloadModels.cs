using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDL.Cli.Protocol;

/// <summary>Stdin JSON payload for batch track downloads.</summary>
public sealed record DownloadBatchPayload
{
    public int ProtocolVersion { get; init; } = 1;
    public string ActionId { get; init; } = string.Empty;
    public string ActionName { get; init; } = string.Empty;
    public string Scope { get; init; } = "all";
    public IReadOnlyList<string> MusicFolders { get; init; } = [];
    public IReadOnlyList<DownloadTrackItem> Items { get; init; } = [];

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static DownloadBatchPayload Parse(string json, string sourceLabel = "Stdin")
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException($"{sourceLabel} JSON payload is empty.");

        var payload = JsonSerializer.Deserialize<DownloadBatchPayload>(json, ReadOptions)
            ?? throw new InvalidDataException($"{sourceLabel} JSON payload could not be parsed.");

        return payload;
    }
}

/// <summary>A single track item inside the download stdin payload.</summary>
public sealed record DownloadTrackItem
{
    public long Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public string? Isrc { get; init; }
    public string? SpotifyId { get; init; }
    public string? TidalId { get; init; }
    public string? DeezerId { get; init; }
    public string? QobuzId { get; init; }
    public string? YoutubeId { get; init; }
    /// <summary>
    /// Optional catalog track URL or URI (Spotify, TIDAL, Qobuz, or Deezer) used as the metadata/tagging source
    /// when downloading audio from a fallback source such as YouTube or with <c>--tag-from-input</c>.
    /// </summary>
    public string? MetadataUrl { get; init; }
    public string? CoverUrl { get; init; }
    public string? ReleaseDate { get; init; }
    public int? TrackNumber { get; init; }
    public int? TrackTotal { get; init; }
    public IReadOnlyList<string>? Genres { get; init; }
    public int? DurationMs { get; init; }
    public bool Explicit { get; init; }
    public string Source { get; init; } = string.Empty;
    public long AddedUtc { get; init; }
    public string? Note { get; init; }
    public bool Owned { get; init; }
    public long? LocalTrackId { get; init; }

    /// <summary>
    /// Internal runtime marker set only for direct CLI URL arguments (never deserialized from JSON stdin or --input)
    /// so explicit YouTube URL downloads do not alter the lossless gate for stdin/plugin batches.
    /// </summary>
    [JsonIgnore]
    public bool IsDirectCliUrl { get; init; }
}

/// <summary>Single-line JSONL progress event written to stdout.</summary>
public sealed record ProtocolEvent
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    public long? Id { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("percent")]
    public int? Percent { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("remove")]
    public bool? Remove { get; init; }

    [JsonPropertyName("tone")]
    public string? Tone { get; init; }
}
