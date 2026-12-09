using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDL.Cli.Protocol;

/// <summary>
/// Deserializes a JSON string or JSON number (for example <c>"12345"</c> or <c>12345</c>) as a nullable string.
/// </summary>
public sealed class FlexibleStringJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                using (var doc = JsonDocument.ParseValue(ref reader))
                    return doc.RootElement.GetRawText();
            default:
                throw new JsonException($"Expected string, number, or null, got {reader.TokenType}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}

/// <summary>Stdin JSON payload sent by Hydrate Player's <c>streamProviders</c> v1 protocol.</summary>
public sealed record StreamRequest
{
    public int ProtocolVersion { get; init; } = 1;
    public string Mode { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public int? DurationMs { get; init; }
    public string? Isrc { get; init; }

    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string? TidalId { get; init; }

    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string? DeezerId { get; init; }

    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string? QobuzId { get; init; }

    public string? VideoId { get; init; }
    public bool WebmPlayable { get; init; }
    public long MaxBytes { get; init; }
    public string? StagingDirectory { get; init; }

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static StreamRequest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Stdin JSON payload is empty.");

        return JsonSerializer.Deserialize<StreamRequest>(json, ReadOptions)
            ?? throw new InvalidDataException("Stdin JSON payload could not be parsed.");
    }
}

/// <summary>
/// Single-line compact JSON response written to stdout for Hydrate Player's <c>streamProviders</c> v1 protocol.
/// </summary>
public sealed record StreamResponse
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public bool Found { get; init; }

    // Preview hit fields
    public string? Url { get; init; }
    public string? ContentType { get; init; }
    public bool? IsFullTrack { get; init; }

    // SmartShuffle hit fields
    public string? Path { get; init; }
    public string? Source { get; init; }
    public string? Codec { get; init; }
    public int? BitrateKbps { get; init; }
    public int? BitDepth { get; init; }
    public int? SampleRate { get; init; }
    public string? VideoId { get; init; }

    public static StreamResponse Miss() => new() { Found = false };

    public static StreamResponse PreviewHit(string url, string contentType, string source = "YouTube", bool isFullTrack = true) =>
        new()
        {
            Found = true,
            Url = url,
            ContentType = contentType,
            Source = source,
            IsFullTrack = isFullTrack,
        };

    public static StreamResponse SmartShuffleHit(
        string path,
        string source,
        string codec,
        int bitrateKbps,
        int bitDepth,
        int sampleRate,
        string? videoId = null) =>
        new()
        {
            Found = true,
            Path = path,
            Source = source,
            Codec = codec,
            BitrateKbps = bitrateKbps,
            BitDepth = bitDepth,
            SampleRate = sampleRate,
            VideoId = videoId,
        };

    /// <summary>
    /// Serializes to the exact single-line JSON shape expected by Hydrate Player.
    /// </summary>
    public string ToJson()
    {
        if (!Found)
            return JsonSerializer.Serialize(new MissDto(false), WriteOptions);

        if (!string.IsNullOrWhiteSpace(Url))
        {
            return JsonSerializer.Serialize(
                new PreviewHitDto(
                    Found: true,
                    Url: Url,
                    ContentType: ContentType ?? "audio/mp4",
                    Source: Source ?? "YouTube",
                    IsFullTrack: IsFullTrack ?? true),
                WriteOptions);
        }

        return JsonSerializer.Serialize(
            new SmartShuffleHitDto(
                Found: true,
                Path: Path ?? string.Empty,
                Source: Source ?? string.Empty,
                Codec: Codec ?? string.Empty,
                BitrateKbps: BitrateKbps ?? 0,
                BitDepth: BitDepth ?? 0,
                SampleRate: SampleRate ?? 0,
                VideoId: VideoId),
            WriteOptions);
    }

    private sealed record MissDto(
        [property: JsonPropertyName("found")] bool Found);

    private sealed record PreviewHitDto(
        [property: JsonPropertyName("found")] bool Found,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("contentType")] string ContentType,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("isFullTrack")] bool IsFullTrack);

    private sealed record SmartShuffleHitDto(
        [property: JsonPropertyName("found")] bool Found,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("codec")] string Codec,
        [property: JsonPropertyName("bitrateKbps")] int BitrateKbps,
        [property: JsonPropertyName("bitDepth")] int BitDepth,
        [property: JsonPropertyName("sampleRate")] int SampleRate,
        [property: JsonPropertyName("videoId")] string? VideoId);
}

/// <summary>JSON report emitted by <c>fluentdl-cli update-ytdlp</c>.</summary>
public sealed record UpdateYtdlpReport(
    [property: JsonPropertyName("updated")] bool Updated,
    [property: JsonPropertyName("alreadyLatest")] bool AlreadyLatest,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("output")] string Output,
    [property: JsonPropertyName("error")] string? Error = null)
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);
}
