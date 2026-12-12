using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Protocol;

/// <summary>Compact JSON response written to stdout by <c>playlists list</c>.</summary>
public sealed record PlaylistListResponse
{
    internal static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public bool Ok { get; init; }
    public IReadOnlyList<PlaylistSourceStatusDto> Sources { get; init; } = [];
    public IReadOnlyList<PlaylistSummaryDto> Playlists { get; init; } = [];
    public string? Warning { get; init; }
    public string? Error { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);
}

public sealed record PlaylistSourceStatusDto(
    string Source,
    bool Connected,
    bool PlaylistAccess,
    int Count,
    string? Message = null);

public sealed record PlaylistSummaryDto(
    string Source,
    string Id,
    string Name,
    string Url);

/// <summary>Stdin JSON payload for <c>playlists tracks</c> when target flags are not supplied on the command line.</summary>
public sealed record PlaylistTracksRequest
{
    public int ProtocolVersion { get; init; } = 1;
    public string? Url { get; init; }
    public string? Source { get; init; }

    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string? Id { get; init; }

    public string? Name { get; init; }

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static PlaylistTracksRequest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Stdin JSON payload is empty.");

        return JsonSerializer.Deserialize<PlaylistTracksRequest>(json, ReadOptions)
            ?? throw new InvalidDataException("Stdin JSON payload could not be parsed.");
    }
}

/// <summary>Normalized playlist track emitted by <c>playlists tracks</c>.</summary>
public sealed record PlaylistTrackDto
{
    public int Index { get; init; }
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
    public string Source { get; init; } = string.Empty;
    public string? SourceId { get; init; }
    public string? SpotifyId { get; init; }
    public string? TidalId { get; init; }
    public string? DeezerId { get; init; }
    public string? QobuzId { get; init; }
    public string? YoutubeId { get; init; }

    public static PlaylistTrackDto FromSong(SongSearchObject song, int index, string fallbackSource)
    {
        ArgumentNullException.ThrowIfNull(song);

        var source = SongMappingHelper.NormalizeSource(song.Source, fallbackSource);
        var sourceId = SongMappingHelper.NullIfBlank(song.Id);

        return new PlaylistTrackDto
        {
            Index = index,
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
            Source = source,
            SourceId = sourceId,
            SpotifyId = source == SourceIds.Spotify ? sourceId : null,
            TidalId = source == SourceIds.Tidal ? sourceId : null,
            DeezerId = source == SourceIds.Deezer ? sourceId : null,
            QobuzId = source == SourceIds.Qobuz ? sourceId : null,
            YoutubeId = source == SourceIds.YouTube ? sourceId : null,
        };
    }
}

/// <summary>Single-JSON response written to stdout by <c>playlists tracks</c> in default mode.</summary>
public sealed record PlaylistTracksResponse
{
    public bool Ok { get; init; }
    public string? Source { get; init; }
    public string? Id { get; init; }
    public string? Url { get; init; }
    public string? Name { get; init; }
    public int Count { get; init; }
    public bool Incomplete { get; init; }
    public string? Warning { get; init; }
    public bool SignInRequired { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<PlaylistTrackDto> Tracks { get; init; } = [];

    public static PlaylistTracksResponse Failure(
        string error,
        bool signInRequired = false,
        string? source = null,
        string? id = null,
        string? url = null,
        string? name = null) =>
        new()
        {
            Ok = false,
            Source = source,
            Id = id,
            Url = url,
            Name = name,
            Count = 0,
            Incomplete = false,
            SignInRequired = signInRequired,
            Error = error,
            Tracks = [],
        };

    public string ToJson() => JsonSerializer.Serialize(this, PlaylistListResponse.WriteOptions);
}

/// <summary>Single-line JSONL event written to stdout by <c>playlists tracks --jsonl</c>.</summary>
public sealed record PlaylistTracksEvent
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("count")]
    public int? Count { get; init; }

    [JsonPropertyName("incomplete")]
    public bool? Incomplete { get; init; }

    [JsonPropertyName("warning")]
    public string? Warning { get; init; }

    [JsonPropertyName("signInRequired")]
    public bool? SignInRequired { get; init; }

    [JsonPropertyName("items")]
    public IReadOnlyList<PlaylistTrackDto>? Items { get; init; }
}

/// <summary>Thread-safe JSONL writer for <c>playlists tracks --jsonl</c>.</summary>
public sealed class PlaylistProtocolWriter
{
    private readonly TextWriter _output;
    private readonly object _gate = new();
    private bool _terminalWritten;

    public bool TerminalWritten
    {
        get { lock (_gate) return _terminalWritten; }
    }

    public PlaylistProtocolWriter(TextWriter output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public void Status(string message) =>
        Write(new PlaylistTracksEvent { Type = "status", Message = message });

    public void Playlist(string source, string? id, string url, string? name) =>
        Write(new PlaylistTracksEvent
        {
            Type = "playlist",
            Source = source,
            Id = id,
            Url = url,
            Name = name,
        });

    public void Tracks(IReadOnlyList<PlaylistTrackDto> items)
    {
        if (items.Count == 0)
            return;

        Write(new PlaylistTracksEvent
        {
            Type = "tracks",
            Items = items,
        });
    }

    public void Done(
        string source,
        string? id,
        string url,
        string? name,
        int count,
        bool incomplete,
        string? warning)
    {
        lock (_gate)
            _terminalWritten = true;
        Write(new PlaylistTracksEvent
        {
            Type = "done",
            Ok = true,
            Source = source,
            Id = id,
            Url = url,
            Name = name,
            Count = count,
            Incomplete = incomplete,
            Warning = warning,
        });
    }

    public void Error(
        string message,
        bool signInRequired = false,
        string? source = null,
        string? id = null,
        string? url = null)
    {
        lock (_gate)
        {
            if (_terminalWritten)
                return;
            _terminalWritten = true;
        }
        Write(new PlaylistTracksEvent
        {
            Type = "error",
            Ok = false,
            Message = message,
            SignInRequired = signInRequired,
            Source = source,
            Id = id,
            Url = url,
        });
    }

    public void Write(PlaylistTracksEvent evt)
    {
        var line = JsonSerializer.Serialize(evt, PlaylistListResponse.WriteOptions);
        lock (_gate)
        {
            _output.WriteLine(line);
            _output.Flush();
        }
    }
}
