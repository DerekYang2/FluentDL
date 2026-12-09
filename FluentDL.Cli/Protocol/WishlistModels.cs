using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDL.Cli.Protocol;

/// <summary>Stdin JSON payload sent by Hydrate Player's Wishlist External Actions.</summary>
public sealed record WishlistInputPayload
{
    public int ProtocolVersion { get; init; } = 1;
    public string ActionId { get; init; } = string.Empty;
    public string ActionName { get; init; } = string.Empty;
    public string Scope { get; init; } = "all";
    public IReadOnlyList<string> MusicFolders { get; init; } = [];
    public IReadOnlyList<WishlistItem> Items { get; init; } = [];

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static WishlistInputPayload Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Stdin JSON payload is empty.");

        var payload = JsonSerializer.Deserialize<WishlistInputPayload>(json, ReadOptions)
            ?? throw new InvalidDataException("Stdin JSON payload could not be parsed.");

        return payload;
    }
}

/// <summary>A single Wishlist item inside the Hydrate stdin payload.</summary>
public sealed record WishlistItem
{
    public long Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public string? Isrc { get; init; }
    public string? TidalId { get; init; }
    public string? DeezerId { get; init; }
    public string? QobuzId { get; init; }
    public string? CoverUrl { get; init; }
    public int? DurationMs { get; init; }
    public bool Explicit { get; init; }
    public string Source { get; init; } = string.Empty;
    public long AddedUtc { get; init; }
    public string? Note { get; init; }
    public bool Owned { get; init; }
    public long? LocalTrackId { get; init; }
}

/// <summary>Single-line JSONL event written to stdout for Hydrate Player.</summary>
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
