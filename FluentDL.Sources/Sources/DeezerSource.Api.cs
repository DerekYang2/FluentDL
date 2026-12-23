using FluentDL.Core.Helpers;
using DeezNET;
using DeezNET.Data;
using FluentDL.Core.Sources;
using FluentDL.Core.Matching;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services.Playlists;
using RestSharp;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentDL.Services.Sources;

// TODO: Handle null warnings and catch network errors

internal sealed partial class DeezerSource
{
    private const int IsrcTrackDetailLimit = 5;
    private static readonly TimeSpan MetadataDurationTolerance = TimeSpan.FromSeconds(5);
    private static readonly Regex SoundtrackSubtitle = new(
        @"\s*(?:[-–—]\s*|[(（]\s*)(?=[^()（）]*(?:電視劇|电视剧|影視劇|影视剧))[^()（）]*[)）]?\s*$");
    private static readonly Regex VersionMarker = new(
        @"\b(?:live|instrumental|karaoke|acoustic|remix|radio edit|remaster(?:ed)?|demo|sped up|slowed)\b|伴奏|現場|现场|演唱會|演唱会",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static readonly string baseURL = "https://api.deezer.com";
    private DeezerClient deezerClient = new DeezerClient();
    public RestHelper restClient = new RestHelper(baseURL, 30); // Catalog retries use a 30-second attempt timeout.
    public bool IsInitialized = false;
    private string? loginString = null;
    public bool IsPremium = false;

    public async Task InitDeezerClient(string? ARL, AuthenticationCallback? authCallback = null)
    {
        IsInitialized = false;
        loginString = null;
        IsPremium = false;
        deezerClient = new DeezerClient(); // A blank ARL signs out too (bug 10: it kept the old signed-in client)

        if (!string.IsNullOrWhiteSpace(ARL))
        {
            try
            {
                await deezerClient.SetARL(ARL);
                var data = await deezerClient.GWApi.GetUserData();
    
                var userId = data?["USER"]?["USER_ID"]?.ToString() ?? "0";

                if (userId != "0")
                {
                    IsInitialized = true;

                    loginString = $"Account ID: {userId}\n" + (data?["OFFER_NAME"]?.ToString() ?? "Unknown Offer");

                    // Sound quality (is lossless/320kbps available)
                    var soundQualityOptions = data?["USER"]?["OPTIONS"]?["web_sound_quality"];

                    if (soundQualityOptions?.Value<bool>("lossless") ?? false)
                    {
                        authCallback?.Invoke(StatusLevel.Success, "Log in success: premium account");
                        loginString += "\nLossless supported";
                        IsPremium = true;
                    }
                    else
                    {
                        authCallback?.Invoke(StatusLevel.Success, "Log in success: free account");
                        loginString += "\nOnly 128 kbps MP3 supported";
                        IsPremium = false;
                    }
                    loginString += "\nCOUNTRY: " + data?["COUNTRY"]?.ToString() ?? "Unknown";
                }
                else
                {
                    authCallback?.Invoke(StatusLevel.Error, "Log in failure: ARL invalid");
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
                authCallback?.Invoke(StatusLevel.Error, "Log in failure: " +  e.Message);
            }
        }
        if (IsInitialized)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await playlists.CheckReadAccessAsync(timeout.Token); }
            catch (OperationCanceledException) { }
        }
    }

    public string? LoginString()
    {
        return loginString;
    }

    public async Task AddTracksFromLink(ICollection<SongSearchObject> list, string url, CancellationToken token, UrlStatusUpdateCallback? statusUpdate, bool albumMode = false)
    {
        if (url.StartsWith("https://deezer.page.link/") || url.StartsWith("https://dzr.page.link/") || url.StartsWith("https://link.deezer.com/"))
        {
            url = (await WebDownloads.GetRedirectedUrlAsync(new Uri(url)))?.AbsoluteUri ?? "";
            if (string.IsNullOrEmpty(url))
            {
                statusUpdate?.Invoke(StatusLevel.Error, "Invalid Deezer URL");
                return;
            }
        }

        if (TryGetPlaylistId(url, out var playlistId) && playlists.CanRead)
        {
            try
            {
                var contents = await playlists.ReadPlaylistAsync(playlistId, token);
                statusUpdate?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>Deezer</b>   Loading playlist <a href='{url}'>{contents.Name}</a>"), -1);
                var missingTracks = 0;
                await foreach (var track in LoadPlaylistMetadataAsync(contents, token))
                {
                    if (track != null) list.Add(track);
                    else missingTracks++;
                }
                statusUpdate?.Invoke(missingTracks == 0 ? StatusLevel.Success : StatusLevel.Warning,
                    StatusMarkup.Format($"<b>Deezer</b>   Loaded playlist <a href='{url}'>{contents.Name}</a>")
                    + (missingTracks == 0 ? "" : $". Could not load metadata for {missingTracks} tracks."));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or PlaylistWriteRejected)
            {
                statusUpdate?.Invoke(StatusLevel.Error, "Deezer could not load this playlist with your signed-in account. Check that the playlist still exists and your account can open it, then try signing in again in Settings.");
            }
            return;
        }

        if (Regex.IsMatch(url, @"https://www\.deezer\.com(/[^/]+)?/track/.*"))
        {
            var firstQuestion = url.IndexOf('?');
            if (firstQuestion != -1)
            {
                url = url.Substring(0, firstQuestion);
            }

            if (url.Last() == '/') // Remove any trailing slash
            {
                url = url.Remove(url.Length - 1);
            }

            var trackId = url.Split('/').Last(); // Get the last part of the url
            var songObj = await GetTrack(trackId, token);
            if (songObj != null)
            {
                list.Add(songObj);
                // Send message to infobar
                statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>Deezer</b>   Loaded track <a href='{url}'>{songObj.Title}</a>"));
            }
        }

        if (Regex.IsMatch(url, @"https://www\.deezer\.com(/[^/]+)?/(album|playlist)/.*"))
        {
            if (albumMode && url.Contains("/album/"))
            {
                var firstQuestion = url.IndexOf('?');
                if (firstQuestion != -1)
                {
                    url = url.Substring(0, firstQuestion);
                }

                if (url.Last() == '/') // Remove any trailing slash
                {
                    url = url.Remove(url.Length - 1);
                }

                var albumId = url.Split('/').Last(); // Get the last part of the url
                var albumObj = await GetAlbum(albumId);
                if (albumObj != null)
                {
                    list.Add(albumObj);
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>Deezer</b>   Loaded album <a href='{url}'>{albumObj.Title}</a>"));
                }
            } else if (DeezerURL.TryParse(url, out var urlData))
            {
                List<long> tracksInAlbum;
                try { tracksInAlbum = (await urlData.GetAssociatedTracks(deezerClient, 1000, token)).ToList(); }
                catch (DeezNET.Exceptions.PermissionException) when (url.Contains("/playlist/"))
                {
                    statusUpdate?.Invoke(StatusLevel.Error, "Deezer could not read this playlist through its public API. For private playlists, sign in with your ARL in Settings and try again.");
                    return;
                }

                // Send message to infobar
                var listName = await urlData.GetTitle(deezerClient);
                statusUpdate?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>Deezer</b>   Loading {(url.Contains("/album/") ? "album" : "playlist")} <a href='{url}'>{listName}</a>"), -1);

                foreach (var trackId in tracksInAlbum)
                {
                    if (token.IsCancellationRequested) // Stop the search
                    {
                        statusUpdate?.Invoke(StatusLevel.Warning, StatusMarkup.Format($"<b>Deezer</b>   Cancelled loading {(url.Contains("/album/") ? "album" : "playlist")} <a href='{url}'>{listName}</a>"));
                        return;
                    }

                    var songObj = await GetTrack(trackId.ToString(), token);
                    if (songObj != null)
                    {
                        list.Add(songObj);
                    }
                }

                statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>Deezer</b>   Loaded {(url.Contains("/album/") ? "album" : "playlist")} <a href='{url}'>{listName}</a>"));
            }
        }
    }

    internal static bool TryGetPlaylistId(string url, out string id)
    {
        id = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("www.deezer.com", StringComparison.OrdinalIgnoreCase)) return false;
        var match = Regex.Match(uri.AbsolutePath, @"^/(?:[a-zA-Z-]+/)?playlist/([0-9]+)/?$");
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var number) || number <= 0) return false;
        id = match.Groups[1].Value;
        return true;
    }

    // Moved to FluentDL.Core.Matching.TitleNormalizer. These wrappers keep existing callers unchanged.
    public string PruneTitle(string title) => TitleNormalizer.Compact(title);

    public string PruneTitleSearch(string title) => TitleNormalizer.ForSearchQuery(title);

    public async Task GeneralSearch(ICollection<SongSearchObject> itemSource, string query, CancellationToken token, int offset = 0, int limit = 25, bool albumMode = false)
    {
        query = query.Trim(); // Trim the query
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        var req = (albumMode ? "search/album?q=" : "search?q=") + WebUtility.UrlEncode(query);
        req += $"%20&limit={limit}&index={offset}"; // Added limit and offset to the query 
        req = req.Replace("%28", "").Replace("%29", ""); // Remove brackets, causes issues occasionally for some reason

        var jsonObject = await restClient.FetchJsonElement(req, token);

        if (!albumMode)
        {
            var ids = jsonObject.GetProperty("data").EnumerateArray().Select(track => track.GetProperty("id").ToString()).ToArray();
            await foreach (var track in LoadTrackMetadataAsync(ids, playlists.ReadSessionIdentity, token))
                if (track != null) itemSource.Add(track);
            return;
        }

        foreach (var trackJson in jsonObject.GetProperty("data").EnumerateArray())
        {
            if (token.IsCancellationRequested) // Stop the search
            {
                return;
            }

            var trackId = trackJson.GetProperty("id").ToString();
            var songObj = await GetAlbum(trackId, token);
            if (songObj != null)
            {
                itemSource.Add(songObj);
            }
        }
    }

    public async Task<SongSearchObject?> GeneralSearch(SongSearchObject song)
    {
        var title = PruneTitleSearch(song.Title);
        var artists = song.Artists.Split(", ").ToList();
        var req = "search?q=" + WebUtility.UrlEncode(artists[0] + " " + title); // Search for the first artist and title

        var jsonObject = await restClient.FetchJsonElement(req);

        // Create list of SongSearchObject results
        var searchResults = new List<SongSearchObject>();

        foreach (var track in jsonObject.GetProperty("data").EnumerateArray()) // Check if at least one artist matches
        {
            var trackId = track.GetProperty("id").ToString();
            var songObj = await GetTrack(trackId); // Return the first result

            if (songObj == null)
                continue;

            List<string> songObjArtists = songObj.Artists.Split(", ").ToList();

            // Check if at least one artist matches to add to list
            foreach (var artist in artists)
            {
                foreach (var songObjArtist in songObjArtists)
                {
                    if (songObjArtist.ToLower().Contains(artist.ToLower()) || artist.ToLower().Contains(songObjArtist.ToLower())) // If artist names contain each other (sometimes inconsistency in artist name, The Black Eyed Peas vs Black Eyed Peas)
                    {
                        searchResults.Add(songObj);
                    }
                }
            }
        }

        // Loop through exact matches and get one with minimum album edit distance
        SongSearchObject? closest = null;
        int minDist = int.MaxValue;
        foreach (var songObj in searchResults)
        {
            // Due to inconsistency of brackets and hyphens, delete them, all spaces, and compare
            var titlePruned = PruneTitle(title);
            var songObjTitlePruned = PruneTitle(songObj.Title); // Remove periods due to inconsistency with Jr. and Jr

            if (titlePruned.Equals(songObjTitlePruned)) // If pruned titles are equal
            {
                var editDist = FuzzyMatch.LevenshteinDistance(PruneTitle(song.AlbumName), PruneTitle(songObj.AlbumName)); // Calculate and update min edit dist
                if (editDist < minDist)
                {
                    minDist = editDist;
                    closest = songObj;
                }
            }
        }

        return closest;
    }

    /// <param name="isrc">The ISRC to match by first. ConversionService looks it up for songs that don't carry one.</param>
    public async Task<SongSearchObject?> GetDeezerTrack(SongSearchObject song, string? isrc, CancellationToken token = default, ConversionUpdateCallback? callback = null, bool onlyISRC = false)
    {
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            // Deezer's ISRC lookup can return a compilation or a withdrawn copy. Use it directly only when it's
            // streamable and from the song's album; otherwise search for the artist's own release.
            var direct = await GetTrackFromISRC(isrc, token, requireReadable: true);
            var songObj = direct != null && ReleaseMatch.IsNamedAlbum(song.AlbumName, direct.AlbumName)
                ? direct
                : await SearchIsrcCandidatesAsync(song, isrc, token) ?? direct;
            token.ThrowIfCancellationRequested();

            if (songObj != null)
            {
                callback?.Invoke(StatusLevel.Success, songObj);
                return songObj;
            }
        }

        if (onlyISRC) // If only ISRC search
        {
            callback?.Invoke(StatusLevel.Error, song);
            return null;
        }

        var artists = song.Artists.Split(", ").ToList();
        var sourceTitle = SoundtrackSubtitle.Replace(song.Title, "");
        var trackName = PruneTitleSearch(sourceTitle);
        var titleKey = PruneTitle(sourceTitle);
        var albumName = song.AlbumName ?? "";
        var albumKey = PruneTitle(albumName);

        if (artists.Count == 0 && trackName.Length == 0 && albumName.Length == 0) // If no search query
        {
            callback?.Invoke(StatusLevel.Error, song);
            return null;
        }

        var songObjList = new List<SongSearchObject>(); // List of SongSearchObject results
        HashSet<string> idSet = new HashSet<string>(); // Set of track ids

        // Adds the results by one of the song's artists. False when cancelled.
        async Task<bool> AddCandidates(string req)
        {
            var jsonObject = await restClient.FetchJsonElement(req, token); // Create json object from the response
            if (jsonObject.ValueKind != JsonValueKind.Object
                || !jsonObject.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.Array)
            {
                return true;
            }

            foreach (var track in dataElement.EnumerateArray())
            {
                if (token.IsCancellationRequested) // Cancel requested, terminate this method
                {
                    return false;
                }

                if (!IsReadableTrack(track)) continue;
                var songObj = GetTrackPreview(track);
                if (songObj.Id.Length > 0 && ArtistsMatch(song.Artists, songObj.Artists) && IsComparableDuration(song, songObj)
                    && idSet.Add(songObj.Id))
                {
                    songObjList.Add(songObj);
                }
            }
            return true;
        }

        // With album, then without
        if (!await AddCandidates(PlainSearchRequest(song.Artists, trackName, albumName))) return null;
        if (!await AddCandidates(PlainSearchRequest(song.Artists, trackName))) return null;

        // Deezer finds nothing for long queries such as a title with a bracketed subtitle in another script
        // ("光年之外 (電影 《Passengers》 中國區主題曲)"), so try the first artist and the main title alone.
        if (!songObjList.Any(candidate => MatchRank(candidate) > 0)
            && !await AddCandidates(PlainSearchRequest(artists[0], PruneTitleSearch(TitleNormalizer.MainTitle(sourceTitle)))))
        {
            return null;
        }

        // Prefer an exact title, then the closest album. Check the full record before accepting a search result.
        var ranked = songObjList.Select(candidate => (Track: candidate, Rank: MatchRank(candidate)))
            .Where(candidate => candidate.Rank > 0)
            .OrderByDescending(candidate => candidate.Rank)
            .ThenBy(candidate => FuzzyMatch.LevenshteinDistance(albumKey, PruneTitle(candidate.Track.AlbumName)));
        foreach (var candidate in ranked.Take(IsrcTrackDetailLimit))
        {
            token.ThrowIfCancellationRequested();
            var fullTrack = await GetReadableTrackAsync(candidate.Track.Id, token);
            if (fullTrack == null || !ArtistsMatch(song.Artists, fullTrack.Artists)
                || !IsComparableDuration(song, fullTrack) || MatchRank(fullTrack) == 0) continue;

            callback?.Invoke(StatusLevel.Warning, fullTrack);
            return fullTrack;
        }

        callback?.Invoke(StatusLevel.Error, song); // No match found
        return null;

        int MatchRank(SongSearchObject candidate)
        {
            var candidateTitle = SoundtrackSubtitle.Replace(candidate.Title, "");
            if (titleKey.Length == 0) return 0;
            if (titleKey == PruneTitle(candidateTitle)) return 2;

            return albumKey.Length > 0 && albumKey == PruneTitle(candidate.AlbumName)
                && !VersionMarker.IsMatch(sourceTitle) && !VersionMarker.IsMatch(candidateTitle)
                && FuzzyMatch.CloseMatch(sourceTitle, candidateTitle) ? 1 : 0;
        }
    }

    private static bool IsComparableDuration(SongSearchObject song, SongSearchObject candidate) =>
        !DurationParser.TryParse(song.Duration, out var expected) || expected <= TimeSpan.Zero
        || !DurationParser.TryParse(candidate.Duration, out var actual) || actual <= TimeSpan.Zero
        || (expected - actual).Duration() <= MetadataDurationTolerance;

    private static bool ArtistsMatch(string artists, string otherArtists)
    {
        if (FuzzyMatch.AnyArtistMatches(artists, otherArtists)) return true;

        // Punctuation pruning leaves symbol-only artist names such as ¥$ empty.
        var otherNames = otherArtists.Split(", ", StringSplitOptions.TrimEntries);
        return artists.Split(", ", StringSplitOptions.TrimEntries).Any(artist => artist.Any(char.IsSymbol)
            && otherNames.Contains(artist, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<SongSearchObject?> SearchIsrcCandidatesAsync(SongSearchObject song, string isrc, CancellationToken token)
    {
        var firstArtist = song.Artists.Split(", ")[0];
        var title = PruneTitle(song.Title).Replace("radioedit", "");
        if (string.IsNullOrWhiteSpace(firstArtist) || title.Length == 0) return null;

        var results = await restClient.FetchJsonElement(PlainSearchRequest(firstArtist, PruneTitleSearch(song.Title)), token);
        if (results.ValueKind != JsonValueKind.Object
            || !results.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;

        var matches = data.EnumerateArray()
            .Where(IsReadableTrack)
            .Select(GetTrackPreview)
            .Where(track => track.Id.Length > 0 && ArtistsMatch(song.Artists, track.Artists)
                && PruneTitle(track.Title).Replace("radioedit", "") == title)
            .OrderByDescending(track => ReleaseMatch.IsNamedAlbum(song.AlbumName, track.AlbumName))
            .DistinctBy(track => track.Id)
            .Take(IsrcTrackDetailLimit);

        var verified = new List<JsonElement>();
        foreach (var track in matches)
        {
            token.ThrowIfCancellationRequested();
            var detail = await restClient.FetchJsonElement("track/" + track.Id, token);
            if (IsReadableTrack(detail) && string.Equals(detail.SafeGetString("isrc"), isrc, StringComparison.OrdinalIgnoreCase))
            {
                verified.Add(detail);
            }
        }

        if (verified.Count == 1) return GetTrackFromJsonElement(verified[0]);

        // Deezer's track payloads omit the album artist and release type. Check each verified release's album once.
        var albumDetails = new Dictionary<string, (string? Artist, string? ReleaseType)>();
        var candidates = new List<IsrcCandidate>();
        foreach (var detail in verified)
        {
            token.ThrowIfCancellationRequested();
            detail.TryGetProperty("album", out var trackAlbum);
            var albumId = trackAlbum.ValueKind == JsonValueKind.Object ? trackAlbum.SafeGetString("id") : null;
            var albumArtist = GetArtistName(trackAlbum);
            var releaseType = trackAlbum.ValueKind == JsonValueKind.Object ? trackAlbum.SafeGetString("record_type") : null;
            if ((string.IsNullOrWhiteSpace(albumArtist) || releaseType == null) && !string.IsNullOrEmpty(albumId))
            {
                if (!albumDetails.TryGetValue(albumId, out var details))
                {
                    var album = await restClient.FetchJsonElement("album/" + albumId, token);
                    details = (GetArtistName(album), album.SafeGetString("record_type"));
                    albumDetails[albumId] = details;
                }
                albumArtist ??= details.Artist;
                releaseType ??= details.ReleaseType;
            }
            candidates.Add(new IsrcCandidate(GetTrackFromJsonElement(detail)!, albumArtist ?? GetArtistName(detail), releaseType));
        }

        return ChooseIsrcMatch(candidates, song.AlbumName, song.Artists);
    }

    internal sealed record IsrcCandidate(SongSearchObject Track, string? AlbumArtist, string? ReleaseType, bool? Official = null);

    internal static SongSearchObject? ChooseIsrcMatch(IEnumerable<IsrcCandidate> candidates, string? albumName, string? sourceArtists = null) =>
        candidates
            .OrderBy(c => ReleaseMatch.Key(albumName, c.Track.AlbumName, c.AlbumArtist, c.Track.Artists, c.ReleaseType, c.Official, sourceArtists))
            .ThenByDescending(c => long.TryParse(c.Track.Rank, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank) ? rank : 0)
            .Select(c => c.Track)
            .FirstOrDefault();

    public async Task AdvancedSearch(ICollection<SongSearchObject> itemSource, string artistName, string trackName, string albumName, CancellationToken token, int offset = 0, int limit = 25, bool clearResults = true)
    {
        // Trim
        artistName = artistName.Trim();
        trackName = trackName.Trim();
        albumName = albumName.Trim();

        if (artistName.Length == 0 && trackName.Length == 0 && albumName.Length == 0) // If no search query
        {
            return;
        }

        if (clearResults)
        {
            itemSource.Clear();
        }

        var req = PlainSearchRequest(artistName, trackName, albumName) + $"&limit={limit}&index={offset}";
        var jsonObject = await restClient.FetchJsonElement(req, token); // Create json object from the response

        foreach (var track in jsonObject.GetProperty("data").EnumerateArray())
        {
            if (token.IsCancellationRequested) // Cancel requested, terminate this method
            {
                return;
            }

            var trackId = track.GetProperty("id").ToString();
            var songObj = await GetTrack(trackId, token);
            // The artist is only a search word, so results by other artists are dropped here. A page can come back
            // with fewer than `limit` tracks.
            if (songObj != null && (artistName.Length == 0 || FuzzyMatch.AnyArtistMatches(artistName, songObj.Artists)))
            {
                itemSource.Add(songObj);
            }
        }
    }

    // Deezer's search ignores its artist:"..." field: any query with it returns nothing (checked 2026-10-10), while a
    // plain "artist title" search ranks the right track at or near the top. So every term goes in as plain words, and
    // callers filter the results by artist (bug 15).
    private static string PlainSearchRequest(params string[] terms) =>
        "search?q=" + Uri.EscapeDataString(string.Join(" ", terms.Where(term => term.Length > 0)));

    private SongSearchObject GetTrackPreview(JsonElement jsonObj)
    {
        return new SongSearchObject()
        {
            AlbumName = jsonObj.SafeGetString("album", "title") ?? "Unknown",
            Artists = jsonObj.SafeGetString("artist", "name") ?? "Unknown",
            Duration = jsonObj.SafeGetString("duration") ?? "0",
            Explicit = jsonObj.SafeGetBool("explicit_lyrics"),
            Id = jsonObj.SafeGetString("id") ?? "",
            ImageLocation = jsonObj.SafeGetString("album", "cover"),
            Rank = jsonObj.SafeGetString("rank") ?? "0",
            Source = SourceIds.Deezer,
            Title = jsonObj.SafeGetString("title") ?? "Unknown",
        };
    }

    // Problem: Deezer search album objects don't have duration
    private AlbumSearchObject GetAlbumPreview(JsonElement jsonObj)
    {
        
        return new AlbumSearchObject()
        {
            AlbumName = jsonObj.SafeGetString("title") ?? "Unknown",
            Artists = jsonObj.SafeGetString("artist", "name") ?? "Unknown",
            Duration = "0",
            Explicit = jsonObj.SafeGetBool("explicit_lyrics"),
            Id = jsonObj.SafeGetString("id") ?? "",
            ImageLocation = jsonObj.SafeGetString("cover"),
            Rank = jsonObj.SafeGetString("rank") ?? "0",
            Source = SourceIds.Deezer,
            Title = jsonObj.SafeGetString("title") ?? "Unknown",
            Isrc = jsonObj.SafeGetString("upc"),
            TracksCount = jsonObj.SafeGetInt32("nb_tracks") ?? 0,
        };
    }

    private SongSearchObject? GetTrackFromJsonElement(JsonElement jsonObject)
    {
        if (string.IsNullOrWhiteSpace(jsonObject.ToString()))
        {
            return null;
        }

        // Get the contributors of the track
        var contributors = new List<string>();
        if (jsonObject.TryGetProperty("contributors", out var contribElement))
        {
            foreach (var contribObject in contribElement.EnumerateArray())
            {
                var name = contribObject.SafeGetString("name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    if (name.Contains(','))
                    {
                        foreach (var n in name.Split(", "))
                        {
                            if (!contributors.Contains(n))
                                contributors.Add(n);
                        }
                    }
                    else
                    {
                        contributors.Add(name);
                    }
                }
            }
        }

        if (contributors.Count == 0)
        {
            contributors.Add(jsonObject.SafeGetString("artist", "name") ?? "");
        }

        Dictionary<string, object> additionalFields = [];
        additionalFields["preview"] = jsonObject.SafeGetString("preview") ?? "";

        return new SongSearchObject
        {
            Source = SourceIds.Deezer,
            Title = jsonObject.SafeGetString("title") ?? "Unknown",
            ImageLocation = jsonObject.SafeGetString("album", "cover"),
            Id = jsonObject.SafeGetString("id") ?? "",
            ReleaseDate = jsonObject.SafeGetString("release_date") ?? "",
            Artists = string.Join(", ", contributors),
            Duration = jsonObject.SafeGetString("duration") ?? "0",
            Rank = jsonObject.SafeGetString("rank") ?? "0",
            AlbumName = jsonObject.SafeGetString("album", "title") ?? "Unknown",
            Explicit = jsonObject.SafeGetBool("explicit_lyrics"),
            TrackPosition = jsonObject.SafeGetString("track_position") ?? "",
            Isrc = jsonObject.SafeGetString("isrc"),
            AdditionalFields = additionalFields
        };
    }

    public AlbumSearchObject? GetAlbumFromJsonElement(JsonElement jsonObject)
    {
        if (string.IsNullOrWhiteSpace(jsonObject.ToString()))
        {
            return null;
        }
        // Get the contributors of the album
        var contributors = new List<string>();
        if (jsonObject.TryGetProperty("contributors", out var contribElement))
        {
            foreach (var contribObject in contribElement.EnumerateArray())
            {
                var name = contribObject.SafeGetString("name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    if (name.Contains(','))
                    {
                        foreach (var n in name.Split(", "))
                        {
                            if (!contributors.Contains(n))
                                contributors.Add(n);
                        }
                    }
                    else
                    {
                        contributors.Add(name);
                    }
                }
            }
        }

        List<SongSearchObject> trackList = [];
        if (jsonObject.TryGetProperty("tracks", out var tracksElement) && tracksElement.TryGetProperty("data", out var dataElement))
        {
            foreach (JsonElement jsonTrack in dataElement.EnumerateArray())
            {
                var trackObj = GetTrackFromJsonElement(jsonTrack);
                if (trackObj != null)
                {
                    trackList.Add(trackObj);
                }
            }
        }

        Dictionary<string, object> additionalFields = [];
        additionalFields["preview"] = jsonObject.SafeGetString("preview") ?? "";

        return new AlbumSearchObject
        {
            Source = SourceIds.Deezer,
            Title = jsonObject.SafeGetString("title") ?? "Unknown",
            ImageLocation = jsonObject.SafeGetString("cover"),
            Id = jsonObject.SafeGetString("id") ?? "",
            ReleaseDate = jsonObject.SafeGetString("release_date") ?? "",
            Artists = string.Join(", ", contributors),
            Duration = jsonObject.SafeGetString("duration") ?? "0",
            Rank = jsonObject.SafeGetString("fans") ?? "0",
            AlbumName = jsonObject.SafeGetString("title") ?? "Unknown",
            Explicit = jsonObject.SafeGetBool("explicit_lyrics"),
            TrackPosition = "1",
            Isrc = jsonObject.SafeGetString("upc"),
            TrackList = trackList,
            TracksCount = jsonObject.SafeGetInt32("nb_tracks") ?? 0,
            AdditionalFields = additionalFields
        };
    }

    public async Task<SongSearchObject?> GetTrack(string trackId, CancellationToken token = default)
    {
        var jsonObject = await restClient.FetchJsonElement("track/" + trackId, token);
        return GetTrackFromJsonElement(jsonObject);
    }

    private static bool IsReadableTrack(JsonElement track) =>
        track.ValueKind == JsonValueKind.Object && track.SafeGetBool("readable");

    private static string? GetArtistName(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.Object
            ? artist.SafeGetString("name") : null;

    internal async Task<SongSearchObject?> GetReadableTrackAsync(string trackId, CancellationToken token)
    {
        var track = await restClient.FetchJsonElement("track/" + trackId, token);
        return IsReadableTrack(track) ? GetTrackFromJsonElement(track) : null;
    }

    private async Task<IReadOnlyList<SongSearchObject>> SearchPlayableCandidatesForLlmAsync(string query, int limit, CancellationToken token)
    {
        var fetchLimit = Math.Min(Math.Max(limit * 3, limit), 25);
        var jsonObject = await restClient.FetchJsonElement(PlainSearchRequest(query) + $"&limit={fetchLimit}", token);
        if (jsonObject.ValueKind != JsonValueKind.Object
            || !jsonObject.TryGetProperty("data", out var dataElement)
            || dataElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<SongSearchObject>(limit);
        foreach (var track in dataElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (!IsReadableTrack(track)) continue;
            var preview = GetTrackPreview(track);
            if (preview.Id.Length > 0)
            {
                results.Add(preview);
                if (results.Count >= limit) break;
            }
        }
        return results;
    }

    public async Task<AlbumSearchObject?> GetAlbum(string albumId, CancellationToken token = default)
    {
        var jsonObject = await restClient.FetchJsonElement("album/" + albumId, token);
        return GetAlbumFromJsonElement(jsonObject);
    }

    public async Task<SongSearchObject?> GetTrackFromISRC(string ISRC, CancellationToken token = default, bool requireReadable = false)
    {
        var jsonObject = await restClient.FetchJsonElement("track/isrc:" + Uri.EscapeDataString(ISRC), token);
        if (jsonObject.ValueKind != JsonValueKind.Object) return null;
        if (jsonObject.TryGetProperty("error", out var errorObj)) // Has an error field
        {
            Debug.WriteLine($"Error getting track {ISRC}: {errorObj}");
            return null;
        }

        return requireReadable && !IsReadableTrack(jsonObject) ? null : GetTrackFromJsonElement(jsonObject);
    }

    public async Task<AlbumSearchObject?> GetAlbumFromUPC(string UPC, CancellationToken token = default)
    {
        var jsonObject = await restClient.FetchJsonElement("album/upc:" + UPC, token);
        if (jsonObject.TryGetProperty("error", out var errorObj)) // Has an error field
        {
            Debug.WriteLine($"Error getting album {UPC}: {errorObj}");
            return null;
        }
        return GetAlbumFromJsonElement(jsonObject);
    }

    public Task<AlbumSearchObject?> GetAlbumByUpcAsync(string upc, CancellationToken token) => GetAlbumFromUPC(upc, token);

    public async Task<string> DownloadTrack(string filePath, SongSearchObject? song, DeezNET.Data.Bitrate? bitrateEnum = null, bool use128Fallback = false, IProgress<ProgressData>? progress = null)
    {
        // Remove extension if it exists
        filePath = AudioFiles.RemoveExtension(filePath);

        if (song == null || song.Source != SourceIds.Deezer || !Path.IsPathRooted(filePath))
        {
            throw new Exception("Invalid song");
        }


        var id = long.Parse(song.Id);

        if (bitrateEnum == null)
        {
            // Get quality based on setting
            var settingIdx = await settings.ReadSettingAsync<int?>(SettingKeys.DeezerQuality) ?? 0;
            bitrateEnum = settingIdx switch
            {
                0 => DeezNET.Data.Bitrate.MP3_128,
                1 => DeezNET.Data.Bitrate.MP3_320,
                _ => DeezNET.Data.Bitrate.FLAC // 2 or anything else
            };
        }

        // If user is on free account, force 128 kbps
        if (!IsPremium)
        {
            bitrateEnum = DeezNET.Data.Bitrate.MP3_128;
        }

        // Add the extension according to bitrateEnum
        filePath += bitrateEnum switch
        {
            DeezNET.Data.Bitrate.MP3_128 => ".mp3",
            DeezNET.Data.Bitrate.MP3_320 => ".mp3",
            DeezNET.Data.Bitrate.FLAC => ".flac",
            _ => throw new ArgumentOutOfRangeException("Invalid bitrate enum")
        };

        if (File.Exists(filePath) && await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite) == false)
        {
            throw new Exception("File already exists");
        }
        // Progress identifier
        var uniqueId = DateTime.Now.Ticks;
        var stopwatch = Stopwatch.StartNew();

        byte[]? trackBytes = null;
        try
        {
            trackBytes = await deezerClient.Downloader.GetRawTrackBytes(id, (DeezNET.Data.Bitrate)bitrateEnum);
            if (trackBytes == null || trackBytes.Length == 0)
            {
                throw new Exception("Failed to download track");
            }
        } catch (Exception e)
        {
            if (!use128Fallback || (!audioConverter.IsInitialized && bitrateEnum == DeezNET.Data.Bitrate.FLAC))  // Rethrow if not using fallback
            {
                throw;
            }
            Debug.WriteLine($"Error downloading track {id}: {e.Message}");
            // Fallback to 128 kbps
            filePath = AudioFiles.RemoveExtension(filePath) + ".mp3";
            trackBytes = await deezerClient.Downloader.GetRawTrackBytes(id, DeezNET.Data.Bitrate.MP3_128);
            if (trackBytes == null || trackBytes.Length == 0)
            {
                throw new Exception("Failed to download track even with fallback");
            }
        } finally
        {
            var arbitraryLength = (long)1e6;
            progress?.Report(new ProgressData
            {
                uniqueId = uniqueId,
                currentBytes = trackBytes?.Length ?? arbitraryLength,
                totalBytes = trackBytes?.Length ?? arbitraryLength,
                bps = trackBytes != null ? trackBytes.Length / stopwatch.Elapsed.TotalSeconds : 0
            });
        }

        //trackBytes = await deezerClient.Downloader.ApplyMetadataToTrackBytes(id, trackBytes);
        await File.WriteAllBytesAsync(filePath, trackBytes);

        // Convert to flac if needed
        if (bitrateEnum == DeezNET.Data.Bitrate.FLAC && filePath.EndsWith(".mp3"))
        {
            try
            {
                await audioConverter.ConvertToFlacAsync(filePath, 44100);
            } catch (Exception e)
            {
                throw new Exception("Failed to convert to FLAC: " + e.Message);
            }
            filePath = AudioFiles.RemoveExtension(filePath) + ".flac";
        }
        return filePath;
    }

    public async Task<string> GetGenreStr(int albumId)
    {
        var albumJson = await restClient.FetchJsonElement("album/" + albumId);
        return GetGenreStr(albumJson);
    }

    public string GetGenreStr(JsonElement jsonElement)
    {
        // Get Genres
        var genreList = new List<string>();
        if (jsonElement.TryGetProperty("genres", out var genresProperty) && genresProperty.TryGetProperty("data", out var dataProperty))
        {
            foreach (var genreData in dataProperty.EnumerateArray())
            {
                genreList.Add(genreData.SafeGetString("name") ?? "Unknown Genre");
            }
        }
        return string.Join(", ", genreList);
    }

    public async Task UpdateMetadata(string filePath, string trackId)
    {
        var jsonObject = await restClient.FetchJsonElement("track/" + trackId);
        var albumJson = await restClient.FetchJsonElement("album/" + jsonObject.SafeGetString("album", "id"));
        if (string.IsNullOrWhiteSpace(jsonObject.ToString()))
        {
            return;
        }

        // Get the contributors of the track
        var contributors = new List<string>();
        if (jsonObject.TryGetProperty("contributors", out var contribElement))
        {
            foreach (var contribObject in contribElement.EnumerateArray())
            {
                var name = contribObject.SafeGetString("name");
                if (!string.IsNullOrWhiteSpace(name))
                    contributors.Add(name);
            }
        }

        var albumContribs = new List<string>();
        if (albumJson.TryGetProperty("contributors", out var albumContribElement))
        {
            foreach (var contribObject in albumContribElement.EnumerateArray())
            {
                var name = contribObject.SafeGetString("name");
                if (!string.IsNullOrWhiteSpace(name))
                    albumContribs.Add(name);
            }
        }

        // Get Genres
        var genreList = new List<string>();
        if (albumJson.TryGetProperty("genres", out var genresElement) &&
            genresElement.TryGetProperty("data", out var dataElement))
        {
            foreach (var genreData in dataElement.EnumerateArray())
            {
                genreList.Add(genreData.SafeGetString("name") ?? "Unknown Genre");
            }
        }

        var metadata = new MetadataObject(filePath)
        {
            Title = jsonObject.SafeGetString("title"),
            Artists = contributors.ToArray(),
            AlbumName = albumJson.SafeGetString("title"),
            AlbumArtists = albumContribs.ToArray(),
            Isrc = jsonObject.SafeGetString("isrc"),
            ReleaseDate = DateTime.TryParseExact(jsonObject.SafeGetString("release_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null,
            TrackNumber = jsonObject.SafeGetInt32("track_position"),
            AlbumArtPath = albumJson.SafeGetString("cover_big"),
            Genres = genreList.ToArray(),
            TrackTotal = albumJson.SafeGetInt32("nb_tracks"),
            Upc = albumJson.SafeGetString("upc"),
            Url = jsonObject.SafeGetString("link"),
        };

        await metadata.SaveAsync();
    }
}
