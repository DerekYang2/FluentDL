using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Protocol;

/// <summary>Shared song-to-DTO mapping and seed-building helpers reused across playlist, lookup, and download commands.</summary>
internal static class SongMappingHelper
{
    public static readonly JsonSerializerOptions PrettyJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string NormalizeSource(string? raw, string fallback)
    {
        var value = raw?.Trim();
        return string.IsNullOrEmpty(value) ? fallback.Trim().ToLowerInvariant() : value.ToLowerInvariant();
    }

    public static int? ParseDurationMs(string? rawDuration)
    {
        if (DurationParser.TryParse(rawDuration, out var duration) && duration > TimeSpan.Zero)
        {
            var ms = Math.Round(duration.TotalMilliseconds);
            if (ms > 0 && ms <= int.MaxValue)
                return (int)ms;
        }
        return null;
    }

    public static int? ParseTrackNumber(string? rawPosition) =>
        int.TryParse(rawPosition?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    public static string[] SplitArtists(string? rawArtists) =>
        string.IsNullOrWhiteSpace(rawArtists)
            ? []
            : rawArtists
                .Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .ToArray();

    public static string? NormalizeCoverUrl(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;

        return uri.Scheme is "https" or "http" ? uri.AbsoluteUri : null;
    }

    public static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static SongSearchObject BuildSeed(
        string? title,
        IEnumerable<string>? artists,
        string? album,
        string? isrc,
        int? durationMs,
        bool isExplicit)
    {
        var joinedArtists = artists is null
            ? string.Empty
            : string.Join(", ", artists.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));

        var durationSeconds = durationMs is > 0
            ? ((int)Math.Round(durationMs.Value / 1000.0)).ToString(CultureInfo.InvariantCulture)
            : "0";

        return new SongSearchObject
        {
            Title = title?.Trim() ?? string.Empty,
            Artists = joinedArtists,
            AlbumName = album?.Trim() ?? string.Empty,
            Isrc = NullIfBlank(isrc),
            Duration = durationSeconds,
            Explicit = isExplicit,
            Source = string.Empty,
            Id = string.Empty,
        };
    }

    public static string? SelectNativeId(
        string sourceId,
        string? qobuzId,
        string? tidalId,
        string? deezerId,
        string? spotifyId,
        string? youtubeId) => sourceId switch
        {
            SourceIds.Qobuz => qobuzId,
            SourceIds.Tidal => tidalId,
            SourceIds.Deezer => deezerId,
            SourceIds.Spotify => spotifyId,
            SourceIds.YouTube => youtubeId,
            _ => null,
        };
}
