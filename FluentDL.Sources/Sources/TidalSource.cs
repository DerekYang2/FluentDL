using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Matching;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services.Matching;
using FluentDL.Services.Tidal;
using static FluentDL.Services.Tidal.JsonApiDocument;

namespace FluentDL.Services.Sources;

/// <summary>
/// TIDAL catalog search, lookups and links through the official API. Prefers the download account's token,
/// with developer app credentials for signed-out users. Full audio downloads use TidalDownloadClient separately.
/// </summary>
internal sealed class TidalSource : ISourceSession, IAccountLogin, ISearchSource, ILinkSource, ICatalogSource, IPreviewSource, IConversionTarget, ITagSource, IAlbumUpcSource, IPlaylistWriter
{
    private const string TrackIncludes = "tracks,tracks.artists,tracks.albums.coverArt";
    private const string AlbumIncludes = "albums,albums.artists,albums.coverArt";
    private const string TrackDetailIncludes = "artists,albums,albums.coverArt";

    // tidal.com/track/1, tidal.com/browse/track/1, listen.tidal.com/track/1 (which redirects to tidal.com), for
    // tracks, albums and playlists (whose ids are UUIDs).
    private static readonly Regex LinkPattern = new(@"^https?://(?:www\.|listen\.)?tidal\.com/(?:browse/)?(track|album|playlist)/([A-Za-z0-9-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly TidalApi api;
    private readonly TidalPlaylistClient? playlists;
    private readonly ILlmTrackMatcher? llmMatcher;
    private readonly SemaphoreSlim searchLock = new(1, 1);
    private SearchCursor? lastSearch;

    public TidalSource(TidalApi api, TidalPlaylistClient? playlists = null, ILlmTrackMatcher? llmMatcher = null)
    {
        this.api = api;
        this.playlists = playlists;
        this.llmMatcher = llmMatcher;
    }

    public Task<bool> CanCreatePlaylistAsync(CancellationToken token) => playlists?.CanCreateAsync(token) ?? Task.FromResult(false);
    public IReadOnlyList<PlaylistVisibility> SupportedPlaylistVisibilities { get; } = [PlaylistVisibility.Unlisted, PlaylistVisibility.Public];
    public string PlaylistSignInHint => "Sign in at Settings > Authentication > TIDAL to upload playlists. This is the same account used for full downloads; API client credentials alone cannot write playlists.";
    public int PlaylistNameMaxLength => 250;
    public Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken token) => playlists?.GetOwnedAsync(token) ?? Task.FromResult<IReadOnlyList<OwnedPlaylist>>([]);
    public Task<IReadOnlyList<string>> GetPlaylistTrackIdsAsync(string playlistId, CancellationToken token) => playlists?.GetOwnedTrackIdsAsync(playlistId, token) ?? Task.FromResult<IReadOnlyList<string>>([]);

    public Task<PlaylistCreationResult> CreatePlaylistAsync(PlaylistCreationRequest request, IProgress<int>? progress, CancellationToken token) =>
        playlists?.CreateAsync(request, progress, token) ?? throw new InvalidOperationException("TIDAL playlist creation is not configured.");

    public SourceDescriptor Descriptor { get; } = SourceCatalog.Find(SourceIds.Tidal)!;

    public bool IsConnected => api.IsSignedIn;

    public string? StatusText => !IsConnected ? null : api.Access switch
    {
        TidalAccess.Account or TidalAccess.DownloadAccount => $"Signed in as {AccountName}\nCountry: {api.CountryCode}",
        TidalAccess.OwnApp => $"Using your client ID and secret\nCountry: {api.CountryCode}",
        _ => $"Using FluentDL's built-in access\nCountry: {api.CountryCode}",
    };

    public bool CanLogin => api.CanLogin;

    public string? AccountName => api.AccountEmail ?? api.AccountName;

    public async Task<ConnectResult> ConnectAsync()
    {
        // The log says which access is in use (never the ID or secret); the release launch check looks for BuiltIn.
        try
        {
            await api.SignInAsync();
            Serilog.Log.Information("TIDAL access {Access}", api.Access);
            return new ConnectResult(true, StatusLevel.Success, AccountName != null ? $"Signed in to TIDAL as {AccountName}" : "Signed in to TIDAL");
        }
        catch (InvalidOperationException e) // nothing set up, or the saved sign-in expired
        {
            Serilog.Log.Warning("TIDAL access {Access}: {Reason}", TidalAccess.None, e.Message);
            return new ConnectResult(false, StatusLevel.Warning, e.Message);
        }
        catch (Exception e)
        {
            Serilog.Log.Warning("TIDAL access {Access}: {Reason}", TidalAccess.None, e.Message);
            return new ConnectResult(false, StatusLevel.Error, $"Couldn't sign in to TIDAL: {e.Message}");
        }
    }

    public async Task<ConnectResult> LoginAsync(CancellationToken token)
    {
        try
        {
            await api.LoginAsync(token);
            return new ConnectResult(true, StatusLevel.Success, $"Signed in to TIDAL as {AccountName}");
        }
        catch (OperationCanceledException)
        {
            return new ConnectResult(IsConnected, StatusLevel.Warning, "TIDAL sign-in cancelled or timed out.");
        }
        catch (Exception e)
        {
            return new ConnectResult(IsConnected, StatusLevel.Error, $"Couldn't sign in to TIDAL: {e.Message}");
        }
    }

    // The user's client ID and secret, or the built-in access, take over.
    public async Task LogoutAsync()
    {
        await api.LogoutAsync();
        await ConnectAsync();
    }

    public async Task SearchAsync(ICollection<SongSearchObject> results, string query, PageRequest page, bool albumMode, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length == 0)
        {
            return;
        }
        foreach (var item in await SearchRangeAsync(query, albumMode, page.Offset, page.Limit, token))
        {
            results.Add(item);
        }
    }

    // TIDAL has no field search, so the fields are searched as plain words and the results filtered by artist, as for
    // Deezer. A page can hold fewer tracks than its limit.
    public async Task AdvancedSearchAsync(ICollection<SongSearchObject> results, AdvancedQuery query, PageRequest page, CancellationToken token)
    {
        var words = string.Join(" ", new[] { query.Artist, query.Track, query.Album }.Select(w => w.Trim()).Where(w => w.Length > 0));
        if (words.Length == 0)
        {
            return;
        }
        foreach (var item in await SearchRangeAsync(words, albumMode: false, page.Offset, page.Limit, token))
        {
            if (query.Artist.Trim().Length == 0 || FuzzyMatch.AnyArtistMatches(query.Artist.Trim(), item.Artists))
            {
                results.Add(item);
            }
        }
    }

    public bool CanHandle(string url) => LinkPattern.IsMatch(url.Trim());

    // Links load everything on the first page.
    public async Task AddFromLinkAsync(ICollection<SongSearchObject> results, string url, LinkRequest request, UrlStatusUpdateCallback? status, CancellationToken token)
    {
        var match = LinkPattern.Match(url.Trim());
        if (!request.IsFirstPage || !match.Success)
        {
            return;
        }
        var (kind, id) = (match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Value);
        var playlistItemsAdded = 0;

        try
        {
            switch (kind)
            {
                case "track":
                    if (await GetTrackAsync(id, token) is { } track)
                    {
                        results.Add(track);
                        status?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>TIDAL</b>   Loaded track <a href='{url}'>{track.Title}</a>"));
                    }
                    else
                    {
                        status?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>TIDAL</b>   No track found at <a href='{url}'>{url}</a>"));
                    }
                    break;

                case "album":
                    if (await GetAlbumAsync(id, token) is not { } album)
                    {
                        status?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>TIDAL</b>   No album found at <a href='{url}'>{url}</a>"));
                    }
                    else if (request.AlbumMode)
                    {
                        results.Add(album);
                        status?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>TIDAL</b>   Loaded album <a href='{url}'>{album.Title}</a>"));
                    }
                    else
                    {
                        status?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>TIDAL</b>   Loading album <a href='{url}'>{album.Title}</a>"), -1);
                        foreach (var albumTrack in await GetAlbumTracksAsync(album, token))
                        {
                            results.Add(albumTrack);
                        }
                        status?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>TIDAL</b>   Loaded album <a href='{url}'>{album.Title}</a>"));
                    }
                    break;

                case "playlist":
                    status?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>TIDAL</b>   Loading playlist <a href='{url}'>{url}</a>"), -1);
                    var name = id;
                    await foreach (var playlistTrack in ReadPlaylistTracksAsync(id, value => name = value, token))
                    {
                        results.Add(playlistTrack);
                        playlistItemsAdded++;
                    }
                    status?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>TIDAL</b>   Loaded playlist <a href='{url}'>{name}</a>"));
                    break;
            }
        }
        catch (Exception e) when (kind == "playlist" && playlistItemsAdded > 0 && e is not OperationCanceledException)
        {
            status?.Invoke(StatusLevel.Warning, $"<b>TIDAL</b>   Loaded {playlistItemsAdded:N0} tracks, but could not finish the playlist. Results are incomplete. Try loading the link again.", 10);
        }
        catch (Exception e) when (kind == "playlist" && api.Access is not (TidalAccess.Account or TidalAccess.DownloadAccount)
            && (e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                || e is InvalidOperationException))
        {
            throw new SourceSignInRequiredException(SourceIds.Tidal,
                "TIDAL could not read this playlist with public API access. If it is private, sign in through Settings and paste the link again.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            status?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>TIDAL</b>   Error loading <a href='{url}'>{url}</a>: {e.Message}"));
        }
    }

    public Task<SongSearchObject?> GetTrackAsync(string id) => GetTrackAsync(id, CancellationToken.None);

    /// <summary>
    /// A track with its artists, album, cover and track number, or null when TIDAL has no track with this id here.
    /// </summary>
    public async Task<SongSearchObject?> GetTrackAsync(string id, CancellationToken token)
    {
        var document = await GetOrNullAsync($"tracks/{Uri.EscapeDataString(id)}?include={TrackDetailIncludes}", token);
        if (document?.Data.FirstOrDefault() is not { ValueKind: JsonValueKind.Object } resource)
        {
            return null;
        }
        var track = ConvertTrack(document, resource);
        await SetTrackNumberAsync(track, token);
        return track;
    }

    // TIDAL's tracks don't carry their track number; their album's item list does, 20 a page.
    private async Task SetTrackNumberAsync(SongSearchObject track, CancellationToken token)
    {
        if (track.AdditionalFields?.GetValueOrDefault("album_id") is not string albumId)
        {
            return;
        }
        string? next = $"albums/{Uri.EscapeDataString(albumId)}/relationships/items";
        while (next != null)
        {
            var page = await api.GetAsync(next, token);
            foreach (var reference in page.Data)
            {
                if (IdOf(reference) == track.Id && reference.TryGetProperty("meta", out var meta) && meta.TryGetProperty("trackNumber", out var number))
                {
                    track.TrackPosition = number.GetRawText();
                    return;
                }
            }
            next = page.NextLink;
        }
    }

    /// <summary>An album with its artists and cover, or null when TIDAL has no album with this id here.</summary>
    public async Task<AlbumSearchObject?> GetAlbumAsync(string id, CancellationToken token)
    {
        var document = await GetOrNullAsync($"albums/{Uri.EscapeDataString(id)}?include=artists,coverArt", token);
        return document?.Data.FirstOrDefault() is { ValueKind: JsonValueKind.Object } album ? ConvertAlbum(document, album) : null;
    }

    public Task<List<SongSearchObject>> GetAlbumTracksAsync(AlbumSearchObject album) => GetAlbumTracksAsync(album, CancellationToken.None);

    /// <summary>
    /// Every track of an album, in order, with its track number. The album's tracks come 20 a page; each takes the
    /// album's name, date and cover from the album itself.
    /// </summary>
    public async Task<List<SongSearchObject>> GetAlbumTracksAsync(AlbumSearchObject album, CancellationToken token)
    {
        var document = await GetOrNullAsync($"albums/{Uri.EscapeDataString(album.Id)}?include=items,items.artists,artists,coverArt", token);
        if (document?.Data.FirstOrDefault() is not { ValueKind: JsonValueKind.Object } albumResource)
        {
            return [];
        }
        var albumObject = ConvertAlbum(document, albumResource);
        var tracks = new List<SongSearchObject>();
        foreach (var (itemDocument, reference, resource) in await AllRelatedAsync(document, albumResource, "items", "items,items.artists", token))
        {
            if (TypeOf(resource) != "tracks")
            {
                continue;
            }
            var track = ConvertTrack(itemDocument, resource);
            track.AlbumName = albumObject.Title;
            track.ReleaseDate = albumObject.ReleaseDate;
            track.ImageLocation = albumObject.ImageLocation;
            var fields = track.AdditionalFields ??= [];
            fields["cover_max"] = albumObject.AdditionalFields?.GetValueOrDefault("cover_max");
            fields["album_id"] = albumObject.Id;
            if (reference.TryGetProperty("meta", out var meta) && meta.TryGetProperty("trackNumber", out var number))
            {
                track.TrackPosition = number.GetRawText();
            }
            tracks.Add(track);
        }
        return tracks;
    }

    public async Task<PreviewInfo> GetPreviewAsync(SongSearchObject song)
    {
        var rows = new List<(string, string)>();
        if (song.AdditionalFields?.GetValueOrDefault("max_quality") is string quality)
        {
            rows.Add(("Max Quality", quality));
        }
        var popularity = double.TryParse(song.Rank, out var rank) ? rank / 100 : (double?)null;
        var cover = song.AdditionalFields?.GetValueOrDefault("cover_max") as string ?? song.ImageLocation;

        if (song is AlbumSearchObject album)
        {
            if (!string.IsNullOrEmpty(album.Upc))
            {
                rows.Add(("UPC", album.Upc!));
            }
            var tracks = await GetAlbumTracksAsync(album, CancellationToken.None);
            album.TrackList = tracks;
            return new PreviewInfo { CoverUrl = cover, Rows = rows, RemoveAlbumRow = true, Popularity = popularity, AlbumTracks = tracks, AlbumTrackCount = album.TracksCount };
        }

        if (!string.IsNullOrEmpty(song.Isrc))
        {
            rows.Add(("ISRC", song.Isrc!));
        }
        return new PreviewInfo { CoverUrl = cover, Rows = rows, Popularity = popularity, LoadAudioSeparately = true };
    }

    /// <summary>
    /// The track's 30 s preview, as the address of an HLS playlist (a list of short AAC chunks that Windows' media player
    /// streams). TIDAL gives a preview, not the full track, without a subscription login. The address expires, so it
    /// is fetched when the preview opens.
    /// </summary>
    public async Task<string?> GetPreviewAudioAsync(SongSearchObject track)
    {
        JsonApiDocument document;
        try { document = await api.GetPreviewManifestAsync(track.Id, CancellationToken.None); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
        if (document.Data.FirstOrDefault() is not { ValueKind: JsonValueKind.Object } manifest) return null;
        if (Attribute(manifest, "trackPresentation") != "PREVIEW")
        {
            Serilog.Log.Warning("TIDAL did not return a preview presentation; refusing full-track media in the preview player");
            return null;
        }
        return Attribute(manifest, "uri");
    }

    /// <summary>A public playlist's name and tracks, in order. Videos in the playlist are left out.</summary>
    public async Task<(string Name, List<SongSearchObject> Tracks)> GetPlaylistAsync(string id, CancellationToken token)
    {
        var name = id;
        var tracks = new List<SongSearchObject>();
        await foreach (var track in ReadPlaylistTracksAsync(id, value => name = value, token)) tracks.Add(track);
        return (name, tracks);
    }

    private async IAsyncEnumerable<SongSearchObject> ReadPlaylistTracksAsync(string id, Action<string> nameFound,
        [EnumeratorCancellation] CancellationToken token)
    {
        const string itemIncludes = "items,items.artists,items.albums.coverArt";
        var document = await GetOrNullAsync($"playlists/{Uri.EscapeDataString(id)}?include={itemIncludes}", token);
        if (document?.Data.FirstOrDefault() is not { ValueKind: JsonValueKind.Object } playlist)
        {
            throw new InvalidOperationException("TIDAL has no public playlist with this id.");
        }
        nameFound(Attribute(playlist, "name") ?? id);
        await foreach (var item in RelatedItemsAsync(document, playlist, "items", itemIncludes, token))
            if (TypeOf(item.Resource) == "tracks") yield return ConvertTrack(item.Document, item.Resource);
    }

    public async Task<string?> GetLargestCoverUrlAsync(AlbumSearchObject album) =>
        album.AdditionalFields?.GetValueOrDefault("cover_max") as string
        ?? (await GetAlbumAsync(album.Id, CancellationToken.None))?.AdditionalFields?.GetValueOrDefault("cover_max") as string;

    /// <summary>
    /// The same recording by ISRC (green badge). Otherwise one search for the first artist and the title; a result
    /// counts when one of its artists matches and its title matches once featuring credits and punctuation are
    /// removed. One on the same album wins, else TIDAL's first (yellow badge). These are the two steps of Spotify's
    /// matcher.
    /// </summary>
    public async Task<MatchResult> FindEquivalentAsync(SongSearchObject song, string? isrc, CancellationToken token, bool isrcOnly = false)
    {
        try
        {
            isrc = string.IsNullOrWhiteSpace(isrc) ? song.Isrc : isrc;
            if (!string.IsNullOrWhiteSpace(isrc) && await GetTrackByIsrcAsync(isrc, song.AlbumName, token, song) is { } byIsrc)
            {
                return new MatchResult(byIsrc, MatchKind.Exact);
            }
            if (isrcOnly)
            {
                return new MatchResult(null, MatchKind.NotFound);
            }

            var query = $"{song.Artists.Split(", ")[0]} {TitleNormalizer.ForSearchQuery(song.Title)}".Trim();
            var (results, _) = await SearchFirstPageAsync(query, albumMode: false, token);
            var title = TitleNormalizer.Compact(song.Title).Replace("radioedit", "");
            var match = results
                .Where(r => FuzzyMatch.AnyArtistMatches(song.Artists, r.Artists) && TitleNormalizer.Compact(r.Title).Replace("radioedit", "") == title)
                .OrderBy(r => AlbumNamesMatch(song.AlbumName, r.AlbumName) ? 0 : 1)
                .FirstOrDefault();
            if (match != null)
            {
                return new MatchResult(match, MatchKind.Close);
            }

            if (IsConnected && llmMatcher != null)
            {
                var llmMatch = await llmMatcher.MatchAsync(
                    song,
                    Descriptor.Id,
                    Descriptor.DisplayName,
                    SearchPlayableCandidatesForLlmAsync,
                    GetTrackAsync,
                    token);
                if (llmMatch != null)
                {
                    return new MatchResult(llmMatch, MatchKind.Close, UsedLlm: true);
                }
            }

            return new MatchResult(null, MatchKind.NotFound);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new MatchResult(null, MatchKind.NotReported);
        }
        catch (Exception e)
        {
            Serilog.Log.Warning(e, "Matching {Title} on TIDAL failed", song.Title);
            return new MatchResult(null, MatchKind.NotFound);
        }
    }

    private async Task<IReadOnlyList<SongSearchObject>> SearchPlayableCandidatesForLlmAsync(string query, int limit, CancellationToken token)
    {
        var (results, _) = await SearchFirstPageAsync(query, albumMode: false, token);
        return results.Take(limit).ToList();
    }

    /// <summary>
    /// Tags a file downloaded through an equivalent with TIDAL's metadata. The track comes from GetTrackAsync or an
    /// album, so it has its track number; the album adds album artists, track count, UPC and the 1280 px cover.
    /// </summary>
    public async Task WriteTagsAsync(string filePath, SongSearchObject track)
    {
        if (!File.Exists(filePath))
        {
            return;
        }
        var album = track.AdditionalFields?.GetValueOrDefault("album_id") is string albumId ? await GetAlbumAsync(albumId, CancellationToken.None) : null;
        var metadata = new MetadataObject(filePath)
        {
            Title = track.Title,
            Artists = track.Artists.Split(", "),
            AlbumName = track.AlbumName,
            AlbumArtists = (album?.Artists ?? track.Artists).Split(", "),
            Isrc = track.Isrc,
            ReleaseDate = DateTime.TryParse(track.ReleaseDate, System.Globalization.CultureInfo.InvariantCulture, out var date) ? date : null,
            AlbumArtPath = album?.AdditionalFields?.GetValueOrDefault("cover_max") as string
                ?? track.AdditionalFields?.GetValueOrDefault("cover_max") as string
                ?? track.ImageLocation,
            TrackNumber = int.TryParse(track.TrackPosition, out var number) ? number : null,
            TrackTotal = album?.TracksCount > 0 ? album.TracksCount : null,
            Upc = album?.Upc,
            Url = SourceCatalog.UrlOf(track),
        };
        await metadata.SaveAsync();
    }

    /// <summary>
    /// The track with this ISRC. TIDAL's ISRC filter lists compilations first, and the artist's own release can be
    /// hundreds of results in. A search for the song's first artist and title ranks the artist's releases first. If
    /// none of those is on the named album, the album itself is looked up. Then the search's first release with this
    /// ISRC that isn't credited to Various Artists is used, and finally the ISRC filter's first page. The search and
    /// album lookup only choose between releases, so if either fails the ISRC filter still runs.
    /// </summary>
    public async Task<SongSearchObject?> GetTrackByIsrcAsync(string isrc, string? albumName, CancellationToken token, SongSearchObject? song = null)
    {
        List<(SongSearchObject Track, bool Compilation)> searched = [];
        if (song != null && !string.IsNullOrWhiteSpace(song.Title))
        {
            searched = await OptionalAsync(() => SearchIsrcCandidatesAsync(song, token), [], token);
            var best = ChooseIsrcMatch(searched, isrc, albumName);
            if (best != null && (string.IsNullOrWhiteSpace(albumName) || AlbumNamesMatch(albumName, best.AlbumName))) return best;
            if (!string.IsNullOrWhiteSpace(albumName)
                && await OptionalAsync(() => FindOnAlbumAsync(song.Artists, albumName, isrc, token), null, token) is { } onAlbum) return onAlbum;
            if (best != null && searched.Any(c => c.Track == best && !c.Compilation)) return best;
        }
        var filtered = await api.GetAsync($"tracks?filter%5Bisrc%5D={Uri.EscapeDataString(isrc)}&include={TrackDetailIncludes},albums.artists", token);
        return ChooseIsrcMatch(filtered.Data.Select(track => (ConvertTrack(filtered, track), IsCompilation(filtered, track))).Concat(searched), isrc, albumName);
    }

    // The first page of a search for the song's first artist and title, with whether each release is a compilation.
    private async Task<List<(SongSearchObject Track, bool Compilation)>> SearchIsrcCandidatesAsync(SongSearchObject song, CancellationToken token)
    {
        var query = $"{song.Artists.Split(", ")[0]} {TitleNormalizer.ForSearchQuery(song.Title)}".Trim();
        var document = await api.GetAsync($"searchResults?filter%5Bquery%5D={Uri.EscapeDataString(query)}&include={TrackIncludes},tracks.albums.artists", token);
        return document.Data.FirstOrDefault() is { ValueKind: JsonValueKind.Object } results
            ? document.Related(results, "tracks").Select(track => (ConvertTrack(document, track), IsCompilation(document, track))).ToList()
            : [];
    }

    private static async Task<T> OptionalAsync<T>(Func<Task<T>> lookup, T fallback, CancellationToken token)
    {
        try { return await lookup(); }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Serilog.Log.Warning(e, "A TIDAL lookup for choosing a release failed; using the ISRC filter");
            return fallback;
        }
    }

    // The track with this ISRC on the artist's album with this name, from the first matching album search result.
    private async Task<SongSearchObject?> FindOnAlbumAsync(string artists, string albumName, string isrc, CancellationToken token)
    {
        var (albums, _) = await SearchFirstPageAsync($"{artists.Split(", ")[0]} {albumName}".Trim(), albumMode: true, token);
        var album = albums.OfType<AlbumSearchObject>()
            .FirstOrDefault(a => AlbumNamesMatch(albumName, a.Title) && FuzzyMatch.AnyArtistMatches(artists, a.Artists));
        if (album == null) return null;
        return (await GetAlbumTracksAsync(album, token)).FirstOrDefault(t => string.Equals(t.Isrc, isrc, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Among tracks with this ISRC: the artist's own release on the named album first, then any release not credited
    /// to Various Artists, then a compilation with the album's name, then TIDAL's order. Similarity between unrelated
    /// names is ignored.
    /// </summary>
    internal static SongSearchObject? ChooseIsrcMatch(IEnumerable<(SongSearchObject Track, bool Compilation)> candidates, string isrc, string? albumName) =>
        candidates.Where(c => string.Equals(c.Track.Isrc, isrc, StringComparison.OrdinalIgnoreCase))
            .Select((c, order) => (c.Track, Named: !string.IsNullOrWhiteSpace(albumName) && AlbumNamesMatch(albumName, c.Track.AlbumName), c.Compilation, order))
            .OrderBy(c => c.Compilation ? (c.Named ? 2 : 3) : (c.Named ? 0 : 1)).ThenBy(c => c.order)
            .Select(c => c.Track).FirstOrDefault();

    // Names match when one's words start the other's: Qobuz calls the radio edit's single "Get Lucky", which TIDAL
    // calls "Get Lucky (Radio Edit - feat. ...)", and editions add to the name. A name found further in doesn't
    // count, so the album "21" doesn't match the compilation "Top Hits 2021".
    internal static bool AlbumNamesMatch(string? wanted, string? candidate)
    {
        var (a, b) = (AlbumWords(wanted), AlbumWords(candidate));
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length > 0 && longer.Take(shorter.Length).SequenceEqual(shorter);
    }

    // Apostrophes join a word ("Don't", "Don’t" and "Dont" are all "dont"); any other punctuation separates words,
    // whether ASCII or not. Accents are removed from each word after splitting.
    private static string[] AlbumWords(string? name) =>
        Regex.Split(Regex.Replace(TextNormalization.TransliterateCyrillic((name ?? "").ToLowerInvariant()), @"['\u2018\u2019\u02BC`]", ""), @"[^\p{L}\p{M}\p{Nd}]+")
            .Select(TextNormalization.RemoveAccentsAndSymbols)
            .Where(word => word.Length > 0).ToArray();

    private static bool IsCompilation(JsonApiDocument document, JsonElement track) =>
        document.Related(track, "albums").FirstOrDefault() is { ValueKind: JsonValueKind.Object } album
        && document.Related(album, "artists").Select(artist => Attribute(artist, "name")).ToList() is [var only]
        && string.Equals(only, "Various Artists", StringComparison.OrdinalIgnoreCase);

    /// <summary>The album with this UPC (barcode), or null.</summary>
    public async Task<AlbumSearchObject?> GetAlbumByUpcAsync(string upc, CancellationToken token)
    {
        var document = await api.GetAsync($"albums?filter%5BbarcodeId%5D={Uri.EscapeDataString(upc)}&include=artists,coverArt", token);
        return document.Data.FirstOrDefault() is { ValueKind: JsonValueKind.Object } album ? ConvertAlbum(document, album) : null;
    }

    // A missing resource is a 404; anything else is an error.
    private async Task<JsonApiDocument?> GetOrNullAsync(string pathAndQuery, CancellationToken token)
    {
        try
        {
            return await api.GetAsync(pathAndQuery, token);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // The resources a to-many relationship points to, following its next links (20 a page). Each comes with its
    // reference, whose meta carries album track numbers, and the response it came in, which holds its artists.
    private async Task<List<(JsonApiDocument Document, JsonElement Reference, JsonElement Resource)>> AllRelatedAsync(
        JsonApiDocument first, JsonElement owner, string relationship, string pageIncludes, CancellationToken token)
    {
        var items = new List<(JsonApiDocument, JsonElement, JsonElement)>();
        await foreach (var item in RelatedItemsAsync(first, owner, relationship, pageIncludes, token)) items.Add(item);
        return items;
    }

    private async IAsyncEnumerable<(JsonApiDocument Document, JsonElement Reference, JsonElement Resource)> RelatedItemsAsync(
        JsonApiDocument first, JsonElement owner, string relationship, string pageIncludes, [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var reference in References(owner, relationship))
        {
            token.ThrowIfCancellationRequested();
            if (first.Find(reference) is { } resource)
            {
                yield return (first, reference, resource);
            }
        }
        var next = RelationshipNextLink(owner, relationship);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (next != null)
        {
            if (!seen.Add(next)) throw new InvalidOperationException("TIDAL repeated a playlist or album page.");
            await Task.Delay(1, token);
            var page = await api.GetAsync(next.Contains("include=") ? next : next + (next.Contains('?') ? "&" : "?") + "include=" + pageIncludes, token);
            foreach (var reference in page.Data)
            {
                token.ThrowIfCancellationRequested();
                if (page.Find(reference) is { } resource)
                {
                    yield return (page, reference, resource);
                }
            }
            next = page.NextLink;
        }
    }

    // The search the Search page is paging through. TIDAL pages by cursor, 20 results a page; the page asks by offset
    // and limit, in order. Offset 0 starts a new search; later offsets fetch pages forward until they are covered.
    private sealed class SearchCursor(string key)
    {
        public string Key { get; } = key;
        public List<SongSearchObject> Items { get; } = [];
        public string? Next { get; set; }
    }

    private async Task<IReadOnlyList<SongSearchObject>> SearchRangeAsync(string query, bool albumMode, int offset, int limit, CancellationToken token)
    {
        var kind = albumMode ? "albums" : "tracks";
        var include = albumMode ? AlbumIncludes : TrackIncludes;
        await searchLock.WaitAsync(token);
        try
        {
            var key = kind + ":" + query;
            if (offset == 0 || lastSearch?.Key != key)
            {
                var search = new SearchCursor(key);
                var (items, next) = await SearchFirstPageAsync(query, albumMode, token);
                search.Items.AddRange(items);
                search.Next = next;
                lastSearch = search;
            }

            while (lastSearch.Items.Count < offset + limit && lastSearch.Next is { } next)
            {
                var document = await api.GetAsync(next.Contains("include=") ? next : next + "&include=" + include, token);
                lastSearch.Items.AddRange(document.Data.Select(document.Find).OfType<JsonElement>().Select(r => Convert(document, r, albumMode)));
                lastSearch.Next = document.NextLink;
            }
            return lastSearch.Items.Skip(offset).Take(limit).ToList();
        }
        finally
        {
            searchLock.Release();
        }
    }

    // The first 20 results, in TIDAL's order, and the link to the next page.
    private async Task<(List<SongSearchObject> Items, string? Next)> SearchFirstPageAsync(string query, bool albumMode, CancellationToken token)
    {
        var kind = albumMode ? "albums" : "tracks";
        var document = await api.GetAsync($"searchResults?filter%5Bquery%5D={Uri.EscapeDataString(query)}&include={(albumMode ? AlbumIncludes : TrackIncludes)}", token);
        return document.Data.FirstOrDefault() is { ValueKind: JsonValueKind.Object } searchResults
            ? (document.Related(searchResults, kind).Select(r => Convert(document, r, albumMode)).ToList(), RelationshipNextLink(searchResults, kind))
            : ([], null);
    }

    private static SongSearchObject Convert(JsonApiDocument document, JsonElement resource, bool album) =>
        album ? ConvertAlbum(document, resource) : ConvertTrack(document, resource);

    internal static SongSearchObject ConvertTrack(JsonApiDocument document, JsonElement track)
    {
        var album = document.Related(track, "albums").FirstOrDefault();
        var song = new SongSearchObject
        {
            Source = SourceIds.Tidal,
            Id = IdOf(track),
            Title = FullTitle(track),
            Artists = ArtistNames(document, track),
            AlbumName = album.ValueKind == JsonValueKind.Object ? FullTitle(album) : "",
            ReleaseDate = album.ValueKind == JsonValueKind.Object ? Attribute(album, "releaseDate") ?? "" : "",
            Duration = Seconds(Attribute(track, "duration")),
            Explicit = Attribute(track, "explicit") == "true",
            Isrc = Attribute(track, "isrc"),
            Rank = Popularity(track),
        };
        if (album.ValueKind == JsonValueKind.Object)
        {
            SetCovers(song, document, album);
        }
        SetMaxQuality(song, track);
        if (References(track, "albums").FirstOrDefault() is { ValueKind: JsonValueKind.Object } albumReference)
        {
            (song.AdditionalFields ??= [])["album_id"] = IdOf(albumReference);
        }
        return song;
    }

    internal static AlbumSearchObject ConvertAlbum(JsonApiDocument document, JsonElement album)
    {
        var result = new AlbumSearchObject
        {
            Source = SourceIds.Tidal,
            Id = IdOf(album),
            Title = FullTitle(album),
            AlbumName = FullTitle(album),
            Artists = ArtistNames(document, album),
            ReleaseDate = Attribute(album, "releaseDate") ?? "",
            Duration = Seconds(Attribute(album, "duration")),
            Explicit = Attribute(album, "explicit") == "true",
            Rank = Popularity(album),
            TracksCount = int.TryParse(Attribute(album, "numberOfItems"), out var count) ? count : 0,
            Upc = Attribute(album, "barcodeId"),
        };
        SetCovers(result, document, album);
        SetMaxQuality(result, album);
        return result;
    }

    // TIDAL tags what a track or album is available in. Only shown in the preview: FluentDL doesn't download from TIDAL.
    private static void SetMaxQuality(SongSearchObject item, JsonElement resource)
    {
        if (AttributeElement(resource, "mediaTags") is not { ValueKind: JsonValueKind.Array } tags)
        {
            return;
        }
        var names = tags.EnumerateArray().Select(t => t.GetString()).ToHashSet();
        var quality = names.Contains("HIRES_LOSSLESS") ? "Hi-Res Lossless (up to 24-bit/192 kHz)"
            : names.Contains("LOSSLESS") ? "Lossless (16-bit/44.1 kHz)"
            : null;
        if (quality != null)
        {
            (item.AdditionalFields ??= [])["max_quality"] = quality;
        }
    }

    // TIDAL keeps a version apart from the title ("Get Lucky" + "feat. Pharrell Williams and Nile Rodgers"); the app
    // shows them together, as for Qobuz. Some titles already contain their version ("Random Access Memories (10th
    // Anniversary Edition)"), so it isn't added twice.
    private static string FullTitle(JsonElement resource)
    {
        var title = Attribute(resource, "title") ?? "";
        var version = Attribute(resource, "version");
        return string.IsNullOrWhiteSpace(version) || title.Contains(version, StringComparison.OrdinalIgnoreCase) ? title : $"{title} ({version})";
    }

    // In credit order.
    private static string ArtistNames(JsonApiDocument document, JsonElement resource) =>
        string.Join(", ", document.Related(resource, "artists").Select(a => Attribute(a, "name")).Where(n => !string.IsNullOrEmpty(n)));

    // Durations are ISO 8601 ("PT6M10S"); the app keeps whole seconds as text.
    internal static string Seconds(string? isoDuration)
    {
        if (string.IsNullOrEmpty(isoDuration))
        {
            return "0";
        }
        try
        {
            return ((int)Math.Round(XmlConvert.ToTimeSpan(isoDuration).TotalSeconds)).ToString();
        }
        catch (FormatException)
        {
            return "0";
        }
    }

    // TIDAL's popularity is 0 to 1; the app shows ranks as whole numbers.
    private static string Popularity(JsonElement resource) =>
        double.TryParse(Attribute(resource, "popularity"), System.Globalization.CultureInfo.InvariantCulture, out var popularity)
            ? ((int)Math.Round(popularity * 100)).ToString()
            : "0";

    // The cover comes in square sizes from 80 to 1280 px: 320 px for the lists, the largest for full-size use.
    private static void SetCovers(SongSearchObject item, JsonApiDocument document, JsonElement album)
    {
        var artwork = document.Related(album, "coverArt").FirstOrDefault();
        if (artwork.ValueKind != JsonValueKind.Object || AttributeElement(artwork, "files") is not { ValueKind: JsonValueKind.Array } files)
        {
            return;
        }
        var sizes = files.EnumerateArray()
            .Select(f => (Width: f.TryGetProperty("meta", out var meta) && meta.TryGetProperty("width", out var w) ? w.GetInt32() : 0,
                          Href: f.TryGetProperty("href", out var href) ? href.GetString() : null))
            .Where(f => f.Href != null)
            .OrderBy(f => f.Width)
            .ToList();
        if (sizes.Count == 0)
        {
            return;
        }
        item.ImageLocation = (sizes.FirstOrDefault(s => s.Width >= 320).Href ?? sizes[^1].Href)!;
        item.AdditionalFields = new Dictionary<string, object?> { ["cover_max"] = sizes[^1].Href };
    }
}
