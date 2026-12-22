#nullable enable
using System.Text.RegularExpressions;

namespace FluentDL.Core.Matching;

public enum ReleaseMatchTier
{
    OwnNamedAlbum = 0,
    OwnOtherAlbum = 1,
    CompilationNamedAlbum = 2,
    CompilationOtherAlbum = 3,
}

/// <summary>
/// Sort key for choosing a release among tracks with the same ISRC. The artist's own release on the named album wins,
/// then the artist's other release, then a compilation with the album's name, then any other compilation. Within a
/// tier a release with the source artist's credit wins, then an official release, then a standard release type.
/// </summary>
public readonly record struct ReleaseMatchKey(ReleaseMatchTier Tier, int ArtistRank, int OfficialRank, int ReleaseTypeRank)
    : IComparable<ReleaseMatchKey>
{
    public int CompareTo(ReleaseMatchKey other)
    {
        var tier = Tier.CompareTo(other.Tier);
        if (tier != 0) return tier;
        var artist = ArtistRank.CompareTo(other.ArtistRank);
        if (artist != 0) return artist;
        var official = OfficialRank.CompareTo(other.OfficialRank);
        return official != 0 ? official : ReleaseTypeRank.CompareTo(other.ReleaseTypeRank);
    }
}

/// <summary>
/// Compares releases that carry the same recording on different services. Services repeat one ISRC on singles,
/// studio albums and various-artists compilations, so the release choice uses album names, album artist identity,
/// release type and official status.
/// </summary>
public static class ReleaseMatch
{
    private static readonly HashSet<string> CompilationAlbumArtists = new(StringComparer.Ordinal)
    {
        "various", "various artist", "various artists", "群星", "soundtrack", "original soundtrack", "原声带",
    };

    private static readonly HashSet<string> CompilationReleaseTypes = new(StringComparer.Ordinal)
    {
        "compilation", "compilations", "compile",
    };

    private static readonly HashSet<string> LessCanonicalReleaseTypes = new(StringComparer.Ordinal)
    {
        "live", "other", "soundtrack", "remix", "demo",
    };

    public static ReleaseMatchKey Key(
        string? wantedAlbum,
        string? candidateAlbum,
        string? albumArtists,
        string? trackArtists,
        string? releaseType = null,
        bool? official = null,
        string? sourceArtists = null)
    {
        var named = IsNamedAlbum(wantedAlbum, candidateAlbum);
        var compilation = IsCompilation(albumArtists, trackArtists, releaseType);
        var tier = compilation
            ? named ? ReleaseMatchTier.CompilationNamedAlbum : ReleaseMatchTier.CompilationOtherAlbum
            : named ? ReleaseMatchTier.OwnNamedAlbum : ReleaseMatchTier.OwnOtherAlbum;
        return new ReleaseMatchKey(tier, TrackArtistRank(sourceArtists, trackArtists), official == false ? 1 : 0, ReleaseTypeRank(releaseType));
    }

    public static bool IsNamedAlbum(string? wanted, string? candidate) =>
        !string.IsNullOrWhiteSpace(wanted) && AlbumNamesMatch(wanted, candidate);

    /// <summary>
    /// True when one album name's leading words are the other's leading words. "The Lumineers" matches
    /// "The Lumineers (Deluxe Edition)" and "Random Access Memories" matches its anniversary edition. A name found
    /// later in another name does not count, so "21" does not match "Top Hits 2021".
    /// </summary>
    public static bool AlbumNamesMatch(string? wanted, string? candidate)
    {
        var (a, b) = (AlbumWords(wanted), AlbumWords(candidate));
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length > 0 && longer.Take(shorter.Length).SequenceEqual(shorter);
    }

    /// <summary>
    /// True when the release is credited to various artists, its album artist does not include the track's artists,
    /// or its release type says compilation. A missing album artist or release type is not treated as a compilation.
    /// </summary>
    public static bool IsCompilation(string? albumArtists, string? trackArtists, string? releaseType = null)
    {
        if (IsCompilationReleaseType(releaseType) || IsCompilationAlbumArtist(albumArtists)) return true;
        if (string.IsNullOrWhiteSpace(albumArtists) || string.IsNullOrWhiteSpace(trackArtists)) return false;
        return !ArtistsOverlap(albumArtists, trackArtists);
    }

    public static bool IsCompilationReleaseType(string? releaseType) =>
        !string.IsNullOrWhiteSpace(releaseType)
        && TypeTokens(releaseType).Any(token => CompilationReleaseTypes.Contains(token) || token.Contains("compilation", StringComparison.Ordinal));

    public static bool IsCompilationAlbumArtist(string? albumArtists) =>
        SplitArtists(albumArtists).Any(artist => CompilationAlbumArtists.Contains(NormalizeArtist(artist)));

    public static int ReleaseTypeRank(string? releaseType)
    {
        if (string.IsNullOrWhiteSpace(releaseType)) return 0;
        return TypeTokens(releaseType).Any(token => CompilationReleaseTypes.Contains(token)
            || token.Contains("compilation", StringComparison.Ordinal) || LessCanonicalReleaseTypes.Contains(token)) ? 1 : 0;
    }

    public static int TrackArtistRank(string? sourceArtists, string? trackArtists)
    {
        if (string.IsNullOrWhiteSpace(sourceArtists) || string.IsNullOrWhiteSpace(trackArtists)) return 0;
        return ArtistsOverlap(sourceArtists, trackArtists) ? 0 : 1;
    }

    private static bool ArtistsOverlap(string artists, string otherArtists) =>
        SplitArtists(artists).Any(artist => SplitArtists(otherArtists).Any(other => FuzzyMatch.CloseMatch(artist, other)));

    private static string[] SplitArtists(string? artists) =>
        (artists ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string NormalizeArtist(string artist) =>
        Regex.Replace(TextNormalization.RemoveDiacritics(artist).Trim().ToLowerInvariant(), @"\s+", " ");

    private static string[] TypeTokens(string releaseType) =>
        Regex.Split(releaseType.Trim().ToLowerInvariant(), @"[^\p{L}\p{Nd}]+").Where(token => token.Length > 0).ToArray();

    // Apostrophes join a word ("Don't", "Don’t" and "Dont" are all "dont"); any other punctuation separates words.
    // Accents are removed from each word after splitting.
    private static string[] AlbumWords(string? name) =>
        Regex.Split(Regex.Replace(TextNormalization.TransliterateCyrillic((name ?? "").ToLowerInvariant()), @"['\u2018\u2019\u02BC`]", ""), @"[^\p{L}\p{M}\p{Nd}]+")
            .Select(TextNormalization.RemoveAccentsAndSymbols)
            .Where(word => word.Length > 0).ToArray();
}
