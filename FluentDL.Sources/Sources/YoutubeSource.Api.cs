using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Core.Matching;
using FluentDL.Helpers;
using FluentDL.Models;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using VideoLibrary;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;
using YouTubeMusicAPI.Client;
using YouTubeMusicAPI.Models.Info;
using YouTubeMusicAPI.Models.Search;

namespace FluentDL.Services.Sources
{
    internal sealed partial class YoutubeSource
    {
        private readonly YoutubeClientProvider youtube;
        private readonly YouTubeMusicClient ytm;
        private readonly YtmSearchCaptureHandler? ytmSearchCapture;
        private YouTube youtubeAlt = YouTube.Default;

        // YouTube answers some song detail requests with a bot check and no details, at random (about half of them on
        // 2026-10-10, with YouTubeMusicAPI 3.0.11), and the library then throws ArgumentNullException("videoDetails.title").
        // The same request usually works on another try (bug 16).
        private Task<SongVideoInfo> GetSongVideoInfoAsync(string id, CancellationToken token = default) =>
            RetryBotCheckAsync(() => ytm.GetSongVideoInfoAsync(id, token));

        internal static async Task<T> RetryBotCheckAsync<T>(Func<Task<T>> call, int attempts = 3)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await call();
                }
                catch (ArgumentNullException e) when (e.ParamName == "videoDetails.title" && attempt < attempts)
                {
                }
            }
        }

        public async Task GeneralSearch(ICollection<SongSearchObject> itemSource, string query, CancellationToken token, int offset = 0, int limit = 25, bool albumMode = false)
        {
            token.ThrowIfCancellationRequested();
            query = query.Trim(); // Trim the query
            if (string.IsNullOrWhiteSpace(query))
            {
                return;
            }

            if (albumMode)
            {
                try
                {
                    var searchResults = ytm.SearchAsync(query, SearchCategory.Albums);
                    var bufferedResults = await searchResults.FetchItemsAsync(offset, limit, token);
                    foreach (var album in bufferedResults)
                    {
                        if (token.IsCancellationRequested)
                            break;
                        var browseId = await ytm.GetAlbumBrowseIdAsync(album.Id); // Get the browse id
                        itemSource.Add(ConvertAlbumSearchObject(await ytm.GetAlbumInfoAsync(browseId)));
                    }
                } catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    Debug.WriteLine("Failed to search for albums: " + e.ToString());
                }
            }
            else
            {
                using var songSearchScope = ytmSearchCapture?.BeginSongSearch();
                try
                {
                    var searchResults = ytm.SearchAsync(query, SearchCategory.Songs);
                    var bufferedResults = await searchResults.FetchItemsAsync(offset, limit, token);
                    var rows = new List<SongSearchObject>();
                    foreach (var song in bufferedResults)
                    {
                        if (token.IsCancellationRequested)
                            break;
                        // As in Melora's Music query search, use the returned song rather than refetching its ID.
                        if (song is SongSearchResult track)
                        {
                            rows.Add(ConvertSongSearchResult(track));
                        }
                    }
                    foreach (var row in rows)
                        itemSource.Add(row);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e1)
                {
                    // One official music video row in the Songs tab has only two flex columns and makes
                    // YouTubeMusicAPI 3.1.1 throw while parsing the whole page. Read the captured response
                    // ourselves so the rest of the songs stay available.
                    if (songSearchScope is not null &&
                        YtmSearchResponseParser.TryParseSongs(songSearchScope.GetResponses(), out var recovered))
                    {
                        var added = 0;
                        foreach (var row in recovered.Skip(offset).Take(limit))
                        {
                            if (token.IsCancellationRequested)
                                break;
                            itemSource.Add(row);
                            added++;
                        }

                        if (added > 0)
                        {
                            Debug.WriteLine($"Recovered YouTube Music search from raw response after: {e1.Message}");
                            Serilog.Log.Debug("Recovered YouTube Music search from raw response; added {Count} songs; error type {ErrorType}", added, e1.GetType().Name);
                            return;
                        }
                    }

                    Debug.WriteLine("Error searching YTM: " + e1.Message);
                    Serilog.Log.Warning("YouTube Music search failed; error type {ErrorType}; trying video search", e1.GetType().Name);
                    int ct = 0;
                    // Fall back to regular youtube
                    if (offset > 0) {  // Does not support pagination so disable incremental loading 
                        return;
                    }
                    try
                    {
                        await foreach (var result in youtube.SearchVideosAsync(query, token))
                        {
                            if (token.IsCancellationRequested || ct >= limit)
                                break;

                            var songObj = await GetTrack(result.Id);

                            if (songObj != null)
                            {
                                itemSource.Add(songObj);
                                ct++;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e2)
                    {
                        Debug.WriteLine("Error searching YouTube: " + e2.Message);
                        Serilog.Log.Warning("YouTube fallback search failed; error type {ErrorType}", e2.GetType().Name);
                    }
                    return;
                }
            }
        }

        public async Task AdvancedSearch(ICollection<SongSearchObject> itemSource, string artistName, string trackName, string albumName, CancellationToken token = default, int offset = 0, int limit = 25, bool clearResults = true)
        {
            // Youtube doesn't have an advanced search, must be done manually
            if (string.IsNullOrWhiteSpace(artistName) && string.IsNullOrWhiteSpace(trackName) && string.IsNullOrWhiteSpace(albumName))
            {
                return;
            }

            artistName = TextNormalization.RemoveAccentsAndSymbols(artistName.Trim());
            trackName = TextNormalization.RemoveAccentsAndSymbols(trackName.Trim());
            albumName = TextNormalization.RemoveAccentsAndSymbols(albumName.Trim());

            if (clearResults)
            {
                itemSource.Clear();
            }

            bool isArtistSpecified = !string.IsNullOrWhiteSpace(artistName);
            bool isTrackSpecified = !string.IsNullOrWhiteSpace(trackName);

            var trackIdList = new HashSet<string>();
            var remainingOffset = offset;

            if (!string.IsNullOrWhiteSpace(albumName)) // Album was specified
            {
                // Add any album matches
                await foreach (var searchResult in ytm.SearchAsync(albumName, SearchCategory.Albums))
                {
                    if (token.IsCancellationRequested) return; // Check if task is cancelled
                    var browseId = await ytm.GetAlbumBrowseIdAsync(searchResult.Id);
                    var album = await ytm.GetAlbumInfoAsync(browseId);

                    // Ensure album artist matches to quickly filter out results
                    var oneArtistMatch = false;
                    if (isArtistSpecified) // If artist is specified
                    {
                        foreach (var queryArtist in album.Artists)
                        {
                            if (FuzzyMatch.CloseMatch(queryArtist.Name, artistName))
                            {
                                oneArtistMatch = true;
                                break;
                            }
                        }
                    }
                    else // If artist is not specified
                    {
                        oneArtistMatch = true; // Assume true if artist not specified
                    }

                    if (oneArtistMatch && FuzzyMatch.CloseMatch(album.Name, albumName)) // This album result substring matches
                    {
                        // https://music.youtube.com/playlist?list={albumId}

                        var playlistUrl = $"https://music.youtube.com/playlist?list={album.Id}";

                        try
                        {
                            await foreach (var playlistVideo in youtube.GetPlaylistVideosAsync(playlistUrl, token))
                            {
                                if (token.IsCancellationRequested)
                                {
                                    break;
                                }

                                var song = await GetSongVideoInfoAsync(playlistVideo.Id);

                                bool valid = true; // True as default

                                if (isArtistSpecified) // Album and artist specified
                                {
                                    if (isTrackSpecified) // Album, artist, track specified
                                    {
                                        oneArtistMatch = false;
                                        foreach (var artist in song.Artists) // Check if at least one artist matches
                                        {
                                            if (FuzzyMatch.CloseMatch(artist.Name, artistName))
                                            {
                                                oneArtistMatch = true;
                                                break;
                                            }
                                        }

                                        valid = oneArtistMatch && FuzzyMatch.CloseMatch(trackName, song.Name);
                                    }
                                }
                                else if (isTrackSpecified) // Album and track specified
                                {
                                    if (isTrackSpecified) // Album and track specified
                                    {
                                        valid = FuzzyMatch.CloseMatch(trackName, song.Name);
                                    }
                                }

                                if (valid && !trackIdList.Contains(song.Id)) // If valid and not already added
                                {
                                    if (remainingOffset > 0)
                                    {
                                        remainingOffset--;
                                        continue;
                                    }

                                    itemSource.Add(await ConvertSongSearchObject(song));
                                    trackIdList.Add(song.Id);
                                    if (trackIdList.Count >= limit) break;
                                }
                            }
                        }
                        catch (Exception e) // Attempt other (worse) method if playlist method fails
                        {
                            // YTM api method, worse because uses videos rather than songs:
                            var albumInfo = await ytm.GetAlbumInfoAsync(await ytm.GetAlbumBrowseIdAsync(album.Id)); // Get full album info

                            foreach (var albumSongInfo in albumInfo.Songs) // Iterate through album tracks
                            {
                                if (token.IsCancellationRequested) return; // Check if task is cancelled
                                var song = await GetSongVideoInfoAsync(albumSongInfo.Id); // Get full track info

                                bool valid = true; // True as default

                                if (isArtistSpecified) // Album and artist specified
                                {
                                    if (isTrackSpecified) // Album, artist, track specified
                                    {
                                        oneArtistMatch = false;
                                        foreach (var artist in song.Artists) // Check if at least one artist matches
                                        {
                                            if (FuzzyMatch.CloseMatch(artist.Name, artistName))
                                            {
                                                oneArtistMatch = true;
                                                break;
                                            }
                                        }

                                        valid = oneArtistMatch && FuzzyMatch.CloseMatch(trackName, song.Name);
                                    }
                                }
                                else if (isTrackSpecified) // Album and track specified
                                {
                                    if (isTrackSpecified) // Album and track specified
                                    {
                                        valid = FuzzyMatch.CloseMatch(trackName, song.Name);
                                    }
                                }

                                if (valid && !trackIdList.Contains(song.Id)) // If valid and not already added
                                {
                                    if (remainingOffset > 0)
                                    {
                                        remainingOffset--;
                                        continue;
                                    }

                                    itemSource.Add(await ConvertSongSearchObject(song));
                                    trackIdList.Add(song.Id);
                                    if (trackIdList.Count >= limit) break;
                                }
                            }
                        }
                    }

                    if (trackIdList.Count >= limit) break;
                }
            }
            else // No album specified
            {
                if (isTrackSpecified) // If artist and track are specified
                {
                    var query = artistName + " " + trackName;

                    await foreach (var result in ytm.SearchAsync(query, SearchCategory.Songs))
                    {
                        if (token.IsCancellationRequested || trackIdList.Count >= limit) return; // Check if task is cancelled or limit reached
                        var song = await GetSongVideoInfoAsync(result.Id);

                        bool oneArtistMatch = false;
                        foreach (var artist in song.Artists) // Check if at least one artist matches
                        {
                            if (FuzzyMatch.CloseMatch(artist.Name, artistName))
                            {
                                oneArtistMatch = true;
                                break;
                            }
                        }

                        if (oneArtistMatch && FuzzyMatch.CloseMatch(song.Name, trackName)) // If at least one artist match and track name close match
                        {
                            if (!trackIdList.Contains(song.Id)) // If not already added
                            {
                                if (remainingOffset > 0)
                                {
                                    remainingOffset--;
                                    continue;
                                }

                                itemSource.Add(await ConvertSongSearchObject(song));
                                trackIdList.Add(song.Id);
                            }
                        }
                    }
                }
                else // If only artist is specified
                { 
                    try {
                        await foreach (var artistResult in ytm.SearchAsync(artistName, SearchCategory.Artists))
                        {
                            if (token.IsCancellationRequested || trackIdList.Count >= limit) return; // Check if task is cancelled or limit reached

                            var artistInfo = await ytm.GetArtistInfoAsync(artistResult.Id);

                            foreach (var song in artistInfo.Songs) // Iterate through artist tracks
                            {
                                if (token.IsCancellationRequested || trackIdList.Count >= limit) return; // Check if task is cancelled or limit reached

                                bool oneArtistMatch = false;
                                foreach (var artist in song.Artists) // Check if at least one artist matches
                                {
                                    if (FuzzyMatch.CloseMatch(artist.Name, artistName))
                                    {
                                        oneArtistMatch = true;
                                        break;
                                    }
                                }

                                if (oneArtistMatch && !trackIdList.Contains(song.Id)) // If not already added
                                {
                                    if (remainingOffset > 0)
                                    {
                                        remainingOffset--;
                                        continue;
                                    }

                                    var songObj = await GetTrack(song.Id);
                                    if (songObj != null)
                                    {
                                        itemSource.Add(songObj);
                                        trackIdList.Add(song.Id);
                                    }
                                }
                            }
                        }
                    } catch (Exception e)
                    {
                        Debug.WriteLine("YTM: error searching for artist: " + e.Message);
                    }
                }
            }
        }

        // A failed lookup (YouTube bot-checking this machine, a removed video) is reported as an error status instead of
        // thrown; the exception used to crash the app (bug 20).
        public async Task AddTracksFromLink(ICollection<SongSearchObject> itemSource, string url, CancellationToken token, UrlStatusUpdateCallback? statusUpdate, bool albumMode = false)
        {
            try
            {
                await AddTracksFromLinkUnguarded(itemSource, url, token, statusUpdate, albumMode);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Debug.WriteLine(e);
                statusUpdate?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>YouTube</b>   Error loading <a href='{url}'>{url}</a>: {e.Message}"));
            }
        }

        private async Task AddTracksFromLinkUnguarded(ICollection<SongSearchObject> itemSource, string url, CancellationToken token, UrlStatusUpdateCallback? statusUpdate, bool albumMode = false)
        {
            if (url.StartsWith("https://www.youtube.com/watch?") || url.StartsWith("https://youtube.com/watch?")) // Youtube video
            {
                var video = await youtube.GetVideoAsync(url);
                var songObj = await ConvertSongSearchObject(video);
                if (songObj == null)  // Some error occurred
                {
                    statusUpdate?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>YouTube</b>   Error loading track from <a href='{url}'>{url}</a>"));
                    return;
                }

                itemSource.Add(songObj);

                if (video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Song
                {
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>YouTube</b>   Loaded track <a href='{url}'>{songObj.Title}</a>"));
                }
                else // Video
                {
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>YouTube</b>   Loaded video <a href='{url}'>{songObj.Title}</a>"));
                }
            }

            if (url.StartsWith("https://music.youtube.com/watch?v=")) // Youtube music has both songs and videos
            {
                var video = await youtube.GetVideoAsync(url);
                var songObj = await ConvertSongSearchObject(video);
                if (songObj == null)  // Some error occurred
                {
                    statusUpdate?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>YouTube Music</b>   Error loading track from <a href='{url}'>{url}</a>"));
                    return;
                }

                itemSource.Add(songObj);

                if (video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Song
                {
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>YouTube Music</b>   Loaded track <a href='{url}'>{songObj.Title}</a>"));
                }
                else // Video
                {
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>YouTube Music</b>   Loaded video <a href='{url}'>{songObj.Title}</a>"));
                }
            }

            if (url.StartsWith("https://www.youtube.com/playlist?") || url.StartsWith("https://youtube.com/playlist?") || url.StartsWith("https://music.youtube.com/playlist?"))
            {
                // remove &si= and everything after in the url if it exists
                url = url.Split("&si=")[0];
                var playlistObj = await youtube.GetPlaylistAsync(url);
                var playlistName = playlistObj.Title;

                // If load album object
                if (albumMode)
                {
                    try
                    {
                        var browseId = await ytm.GetAlbumBrowseIdAsync(playlistObj.Id);  // Can throw exception if playlist url instead of album
                        itemSource.Add(ConvertAlbumSearchObject(await ytm.GetAlbumInfoAsync(browseId)));
                        return;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Error loading album: " + ex.ToString());
                    }
                }

                // Show a permanent, loading message
                statusUpdate?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>YouTube</b>   Loading playlist <a href='{url}'>{playlistName}</a>"), -1);

                var failCount = 0;
                try
                {
                    await foreach (var playlistVideo in youtube.GetPlaylistVideosAsync(url, token))
                    {
                        if (token.IsCancellationRequested)
                        {
                            statusUpdate?.Invoke(StatusLevel.Warning, StatusMarkup.Format($"<b>YouTube</b>   Cancelled loading playlist <a href='{url}'>{playlistName}</a>"));
                            return;
                        }

                        var video = await youtube.GetVideoAsync(playlistVideo.Id); // Get the full video object
                        var song = await ConvertSongSearchObject(video); // Convert to song object
                        if (song != null) // If not null
                        {
                            itemSource.Add(song); // Add to the item source
                        }
                        else
                        {
                            failCount++;
                        }
                    }
                }
                catch (Exception e)
                {
                    if (token.IsCancellationRequested) // Can crash on cancel
                    {
                        statusUpdate?.Invoke(StatusLevel.Warning, StatusMarkup.Format($"<b>YouTube</b>   Cancelled loading playlist <a href='{url}'>{playlistName}</a>"));
                        return;
                    }

                    Debug.WriteLine("Error loading playlist: " + e.Message);
                    statusUpdate?.Invoke(StatusLevel.Error, StatusMarkup.Format($"<b>YouTube</b>   Error loading playlist <a href='{url}'>{playlistName}</a>"));
                    return;
                }

                // Replace the loading message with a result message
                if (failCount > 0) // If some failed
                {
                    statusUpdate?.Invoke(StatusLevel.Warning, StatusMarkup.Format($"<b>YouTube</b>   Loaded playlist <a href='{url}'>{playlistName}</a> with {failCount} failed {(failCount == 1 ? "track" : "tracks")}"));
                }
                else // All loaded successfully
                {
                    statusUpdate?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>YouTube</b>   Loaded playlist <a href='{url}'>{playlistName}</a>"));
                }
            }
        }


        public Task<YoutubeExplode.Search.VideoSearchResult?> GetSearchResult(SongSearchObject song) =>
            GetSearchResult(song, channelMatchOnly: false, CancellationToken.None);

        internal async Task<YoutubeExplode.Search.VideoSearchResult?> GetSearchResult(
            SongSearchObject song,
            bool channelMatchOnly,
            CancellationToken token = default)
        {
            var artists = ParseArtistTokens(song.Artists);
            if (artists.Length == 0 || string.IsNullOrWhiteSpace(song.Title))
            {
                return null;
            }

            // Durations can be seconds or clock text such as "6:10"; double.Parse threw on the latter (bug 6).
            if (!DurationParser.TryParse(song.Duration, out var songDuration) || songDuration <= TimeSpan.Zero)
            {
                return null;
            }

            var query = artists[0] + " " + song.Title;
            var ct = 0;

            var results = new List<YoutubeExplode.Search.VideoSearchResult>();

            await foreach (var result in youtube.SearchVideosAsync(query, token))
            {
                if (result.Duration is not { } duration)
                {
                    continue;
                }

                if (Math.Abs(duration.TotalSeconds - songDuration.TotalSeconds) <= 1
                    && IsAcceptableYoutubeCandidate(song, result.Title, result.Author.ChannelTitle, string.Empty, duration))
                {
                    results.Add(result);
                }

                if (results.Count > 0 && (++ct >= 25 || results.Count >= 5))
                {
                    break;
                }
            }

            // Only accept passes that match BOTH title and artist so channel-only (label/curator channels),
            // title-only, or first-result fallbacks never return unrelated videos.
            // 1: channel contains artist name and video title matches song title
            // 2: video title contains song title, artist name, and "audio"
            // 3: video title contains song title and artist name
            return SelectBestVideoResult(results, song.Title, artists, channelMatchOnly);
        }

        internal static YoutubeExplode.Search.VideoSearchResult? SelectBestVideoResult(
            IReadOnlyList<YoutubeExplode.Search.VideoSearchResult> results,
            string sourceTitle,
            string[] artists,
            bool channelMatchOnly = false)
        {
            if (results.Count == 0 || artists.Length == 0)
            {
                return null;
            }

            // Pass 1: channel contains artist AND video title matches song title
            foreach (var result in results)
            {
                var videoAuthor = result.Author.ChannelTitle.ToLowerInvariant();
                if (!IsVideoTitleMatch(result.Title, sourceTitle))
                {
                    continue;
                }

                foreach (var artistName in artists)
                {
                    if (videoAuthor.Contains(artistName, StringComparison.Ordinal))
                    {
                        return result;
                    }
                }
            }

            if (channelMatchOnly)
            {
                return null;
            }

            // Pass 2: video title matches song title, contains an artist name, and mentions "audio"
            foreach (var result in results)
            {
                if (!IsVideoTitleMatch(result.Title, sourceTitle))
                {
                    continue;
                }

                var lowerTitle = result.Title.ToLowerInvariant();
                if (lowerTitle.Contains("audio", StringComparison.Ordinal)
                    && artists.Any(artist => lowerTitle.Contains(artist, StringComparison.Ordinal)))
                {
                    return result;
                }
            }

            // Pass 3: video title matches song title and contains an artist name
            foreach (var result in results)
            {
                if (!IsVideoTitleMatch(result.Title, sourceTitle))
                {
                    continue;
                }

                var lowerTitle = result.Title.ToLowerInvariant();
                if (artists.Any(artist => lowerTitle.Contains(artist, StringComparison.Ordinal)))
                {
                    return result;
                }
            }

            return null;
        }

        internal static string[] ParseArtistTokens(string? artistsCsv) =>
            string.IsNullOrWhiteSpace(artistsCsv)
                ? []
                : artistsCsv
                    .Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(a => a.ToLowerInvariant())
                    .Where(a => a.Length > 0)
                    .ToArray();

        internal static bool IsCompilationAlbumArtist(string? artistName)
        {
            if (string.IsNullOrWhiteSpace(artistName))
            {
                return false;
            }

            var normalized = artistName.Trim().ToLowerInvariant();
            return normalized is "various artists" or "various" or "群星" or "soundtrack" or "original soundtrack";
        }

        internal static bool IsYoutubeArtistMatch(string? candidateArtist, string? sourceArtist)
        {
            if (string.IsNullOrWhiteSpace(candidateArtist) || string.IsNullOrWhiteSpace(sourceArtist))
            {
                return false;
            }

            var candPruned = TextNormalization.PrunePunctuation(candidateArtist.ToLowerInvariant());
            var srcPruned = TextNormalization.PrunePunctuation(sourceArtist.ToLowerInvariant());
            if (candPruned.Length == 0 || srcPruned.Length == 0)
            {
                return false;
            }

            if (string.Equals(candPruned, srcPruned, StringComparison.Ordinal))
            {
                return true;
            }

            // Guard short ASCII artist names ("99", "AI", "V") from matching inside unrelated longer artist names
            // ("Nonexistent Indie Band 999", "The Chainsmokers"), while preserving bilingual/suffixed credits
            // such as "IZ*ONE (아이즈원)", "Way Ched (웨이체드)", and "摩登兄弟刘宇宁".
            var shorter = candPruned.Length <= srcPruned.Length ? candPruned : srcPruned;
            var hasNonAscii = shorter.Any(c => c > 127);
            if (!hasNonAscii && shorter.Length < 4)
            {
                return false;
            }
            if (hasNonAscii && shorter.Length < 2)
            {
                return false;
            }

            return FuzzyMatch.CloseMatch(candidateArtist, sourceArtist);
        }

        internal static bool IsYoutubeTitleMatch(string? candidateTitle, string? sourceTitle)
        {
            if (string.IsNullOrWhiteSpace(candidateTitle) || string.IsNullOrWhiteSpace(sourceTitle))
            {
                return false;
            }

            var candPruned = TextNormalization.PrunePunctuation(candidateTitle.ToLowerInvariant());
            var srcPruned = TextNormalization.PrunePunctuation(sourceTitle.ToLowerInvariant());
            if (candPruned.Length == 0 || srcPruned.Length == 0)
            {
                return false;
            }

            if (string.Equals(candPruned, srcPruned, StringComparison.Ordinal))
            {
                return true;
            }

            // Compare base titles before parentheticals/remaster tags ("Dreams (2004 Remaster)" <-> "Dreams",
            // "若梦 (《与君歌》电视剧主题曲)" <-> "若梦"). Version/live/remix safety is checked separately.
            var candMain = TitleNormalizer.Compact(TitleNormalizer.MainTitle(candidateTitle));
            var srcMain = TitleNormalizer.Compact(TitleNormalizer.MainTitle(sourceTitle));
            if (candMain.Length > 0 && srcMain.Length > 0 && string.Equals(candMain, srcMain, StringComparison.Ordinal))
            {
                return true;
            }

            // Allow bilingual/subtitled containment ("사랑을 했다 (LOVE SCENARIO)" <-> "LOVE SCENARIO")
            // while guarding very short Latin strings against matching inside unrelated words.
            var shorter = candPruned.Length <= srcPruned.Length ? candPruned : srcPruned;
            var hasNonAscii = shorter.Any(c => c > 127);
            if ((hasNonAscii && shorter.Length >= 2) || shorter.Length >= 4)
            {
                if (candPruned.Contains(srcPruned, StringComparison.Ordinal)
                    || srcPruned.Contains(candPruned, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsVideoTitleMatch(string? videoTitle, string? sourceTitle)
        {
            if (string.IsNullOrWhiteSpace(videoTitle) || string.IsNullOrWhiteSpace(sourceTitle))
            {
                return false;
            }

            var videoCompact = TitleNormalizer.Compact(videoTitle);
            var sourceCompact = TitleNormalizer.Compact(sourceTitle);
            if (sourceCompact.Length > 0 && videoCompact.Contains(sourceCompact, StringComparison.Ordinal))
            {
                return true;
            }

            var sourceMain = TitleNormalizer.Compact(TitleNormalizer.MainTitle(sourceTitle));
            var hasNonAscii = sourceMain.Any(c => c > 127);
            if ((hasNonAscii && sourceMain.Length >= 2) || sourceMain.Length >= 4)
            {
                return videoCompact.Contains(sourceMain, StringComparison.Ordinal);
            }

            return false;
        }

        internal static bool IsAcceptableYoutubeCandidate(
            SongSearchObject source,
            string? candidateTitle,
            string? candidateArtists,
            string? candidateAlbum,
            TimeSpan? candidateDuration)
        {
            var candidate = new SongSearchObject
            {
                Source = SourceIds.YouTube,
                Id = "candidate",
                Title = candidateTitle ?? string.Empty,
                Artists = candidateArtists ?? string.Empty,
                AlbumName = candidateAlbum ?? string.Empty,
                Duration = candidateDuration is { } d && d > TimeSpan.Zero
                    ? ((int)Math.Round(d.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
                    : string.Empty,
            };

            return Matching.LlmMatchGuardrails.IsAcceptableCandidate(source, candidate, out _);
        }

        public async Task<SongSearchObject?> GetYoutubeTrack(SongSearchObject songObj, CancellationToken token = default, ConversionUpdateCallback? callback = null)
        {
            var ytmTrack = await TryGetYoutubeMusicTrackAsync(songObj, token);
            if (ytmTrack != null)
            {
                callback?.Invoke(StatusLevel.Warning, ytmTrack); // Not found by ISRC
                return ytmTrack;
            }

            if (token.IsCancellationRequested)
            {
                return null;
            }

            var videoTrack = await TryGetYoutubeVideoTrackAsync(songObj, channelMatchOnly: false, token);
            if (videoTrack != null)
            {
                callback?.Invoke(StatusLevel.Warning, videoTrack); // Not found by ISRC
                return videoTrack;
            }

            if (!token.IsCancellationRequested)
            {
                callback?.Invoke(StatusLevel.Error, songObj);  // Show error badge with original object
            }
            return null;
        }

        internal async Task<SongSearchObject?> TryGetYoutubeMusicTrackAsync(SongSearchObject songObj, CancellationToken token = default)
        {
            var artists = ParseArtistTokens(songObj.Artists);
            if (artists.Length == 0 || string.IsNullOrWhiteSpace(songObj.Title))
            {
                return null;
            }

            var artistName = songObj.Artists.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
            var trackName = songObj.Title;
            var albumName = songObj.AlbumName;

            // A live or re-recorded version can contain the title ("夜に駆ける (From "THE FIRST TAKE")"), so when the
            // song's length is known, a title match within 3 s of it wins. A title match of another length is kept and
            // used only if the album and song searches find none of the same length: releases of the same recording can
            // differ by several seconds (the Yo-Yo Ma Prelude is 146 s on Deezer, 152 s on YouTube).
            var hasLength = DurationParser.TryParse(songObj.Duration, out var songLength) && songLength > TimeSpan.Zero;
            bool SameLength(TimeSpan candidate) => !hasLength || (candidate - songLength).Duration() <= TimeSpan.FromSeconds(3);
            SongVideoInfo? otherLength = null;

            int ct = 0;
            if (!string.IsNullOrWhiteSpace(albumName))
            {
                var albumQuery = $"{artistName} {albumName}";
                try
                {
                    // Start searching through albums
                    await foreach (var result in ytm.SearchAsync(albumQuery, SearchCategory.Albums))
                    {
                        if (token.IsCancellationRequested) return null; // Check if task is cancelled
                        if (ct++ >= 5) break;

                        var browseId = await ytm.GetAlbumBrowseIdAsync(result.Id); // Get the browse id
                        var album = await ytm.GetAlbumInfoAsync(browseId);

                        // Match album artist or soundtrack/compilation albums (individual track artists are checked below).
                        bool albumArtistOk = album.Artists.Any(queryArtist =>
                            IsCompilationAlbumArtist(queryArtist.Name)
                            || artists.Any(artist => IsYoutubeArtistMatch(queryArtist.Name, artist)));

                        if (albumArtistOk && FuzzyMatch.CloseMatch(album.Name, albumName))
                        {
                            var playlistUrl = $"https://music.youtube.com/playlist?list={album.Id}";

                            try
                            {
                                await foreach (var playlistVideo in youtube.GetPlaylistVideosAsync(playlistUrl, token))
                                {
                                    var song = await GetSongVideoInfoAsync(playlistVideo.Id, token);
                                    if (token.IsCancellationRequested)
                                    {
                                        return null;
                                    }

                                    var songArtistMatch = song.Artists.Any(queryArtist => artists.Any(artist => IsYoutubeArtistMatch(queryArtist.Name, artist)));
                                    var candidateArtists = string.Join(", ", song.Artists.Select(a => a.Name));

                                    if (!songArtistMatch
                                        || !IsYoutubeTitleMatch(song.Name, trackName)
                                        || !IsAcceptableYoutubeCandidate(songObj, song.Name, candidateArtists, song.Album?.Name ?? album.Name, song.Duration))
                                    {
                                        continue;
                                    }

                                    if (!SameLength(song.Duration))
                                    {
                                        otherLength ??= song;
                                    }
                                    else
                                    {
                                        var retObj = await ConvertSongSearchObject(song);
                                        if (retObj != null)
                                        {
                                            return retObj;
                                        }
                                    }
                                }
                            }
                            catch (Exception e) // Can crash on invalid playlist or token cancel (for some reason)
                            {
                                Debug.WriteLine("Error loading playlist: " + e.Message);
                                if (token.IsCancellationRequested) return null;
                                // Otherwise try the next album, then the song and video searches below (bug 5: a failed
                                // album used to end the whole match).
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.WriteLine("Error searching for album: " + e.ToString());
                }
            }

            // Try searching without album
            var query = $"{artistName} {trackName}";
            ct = 0;
            try
            {
                await foreach (var res in ytm.SearchAsync(query, SearchCategory.Songs))
                {
                    if (ct++ >= 20) break; // ct was never incremented, so this never stopped the search (bug 4)
                    if (token.IsCancellationRequested) return null; // Check if task is cancelled
                    if (IsYoutubeTitleMatch(res.Name, trackName))
                    {
                        var fullRes = await GetSongVideoInfoAsync(res.Id, token);
                        var candidateArtists = string.Join(", ", fullRes.Artists.Select(a => a.Name));
                        if (!IsAcceptableYoutubeCandidate(songObj, fullRes.Name, candidateArtists, fullRes.Album?.Name, fullRes.Duration))
                        {
                            continue;
                        }

                        var artistMatched = fullRes.Artists.Any(artistResult =>
                            artists.Any(artist => IsYoutubeArtistMatch(artistResult.Name, artist)));
                        if (!artistMatched)
                        {
                            continue;
                        }

                        if (!SameLength(fullRes.Duration))
                        {
                            otherLength ??= fullRes;
                            continue;
                        }

                        var retObj = await ConvertSongSearchObject(fullRes);
                        if (retObj != null)
                        {
                            return retObj;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine("Error searching without album: " + e.ToString());
            }

            // A title match of another length (still artist-, version-, and duration-bounded)
            if (otherLength != null && await ConvertSongSearchObject(otherLength) is { } otherLengthObj)
            {
                return otherLengthObj;
            }

            return null;
        }

        internal async Task<SongSearchObject?> TryGetYoutubeVideoTrackAsync(
            SongSearchObject songObj,
            bool channelMatchOnly,
            CancellationToken token = default)
        {
            var searchResult = await GetSearchResult(songObj, channelMatchOnly, token);
            if (searchResult == null || token.IsCancellationRequested)
            {
                return null;
            }

            return await GetTrack(searchResult.Id);
        }

        // Largest image ends in maxresdefault.webp
        // Use mqdefault.jpg for smaller image (no black borders)
            /*
                Image formats:
                https://i.ytimg.com/vi_webp/{id}/maxresdefault.webp
                OR
                https://i.ytimg.com/vi/{id}/maxresdefault.jpg
                https://i.ytimg.com/vi/{id}/maxresdefault.jpg?{string}

                https://img.youtube.com/vi/{id}/default.jpg
                https://img.youtube.com/vi/{id}/mqdefault.jpg
                https://img.youtube.com/vi/{id}/hqdefault.jpg

                Youtube music image format:
                https://lh3.googleusercontent.com/{string}=w60-h60-l90-rj
                https://lh3.googleusercontent.com/{string}=w120-h120-l90-rj
                https://lh3.googleusercontent.com/{string}=w544-h544-l90-rj (not returned by youtube music api, manually get)
             */
        public async Task<string?> GetMaxResThumbnail(SongSearchObject song)
        {
            if (song.ImageLocation == null)
                return null;

            var pattern = @"=w\d+-h\d+[^&]*";
            if (Regex.IsMatch(song.ImageLocation, pattern))
            {
                // Replace the matched size/modifier segment with the desired max-res suffix
                return Regex.Replace(song.ImageLocation, pattern, "=w544-h544-l90-rj");
            }

            try
            {
                var video = await youtube.GetVideoAsync(song.Id);
                if (video.Thumbnails.Count == 0)
                    return null;

                var idx = video.Thumbnails.ToList().FindIndex(x =>
                {
                    var url = x.Url;
                    // Remove query string
                    var i = url.LastIndexOf('?');
                    if (i != -1) url = url.Substring(0, i);
                    return url.EndsWith("maxresdefault.webp") || url.EndsWith("maxresdefault.jpg");
                });

                if (idx == -1) // If not found
                {
                    idx = 0; // Just take first
                }

                return video.Thumbnails[idx].Url;
            } catch
            {
                return song.ImageLocation;
            }
        }

        public string GetMaxResThumbnail(SongVideoInfo? ytmSong, YoutubeExplode.Videos.Video video)
        {
            if (ytmSong !=null && ytmSong.Thumbnails.Length > 0 && 
                video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Song
            {
                var urlMaxWidth = ytmSong.Thumbnails.MaxBy(x => x.Width)?.Url;
                if (urlMaxWidth != null)
                {
                    return urlMaxWidth;
                }
            }

            // Normal video
            var idx = video.Thumbnails.ToList().FindIndex(x =>
            {
                var url = x.Url;
                // Remove query string
                var i = url.LastIndexOf('?');
                if (i != -1) url = url.Substring(0, i);
                return url.EndsWith("maxresdefault.webp") || url.EndsWith("maxresdefault.jpg");
            });

            if (idx == -1) // If not found
            {
                idx = 0; // Just take first
            }

            return video.Thumbnails[idx].Url;
        }

        // Search has no video upload date or view count. Leave them unknown instead of making per-row requests.
        internal static SongSearchObject ConvertSongSearchResult(SongSearchResult song) => new()
        {
            Source = SourceIds.YouTube,
            Id = song.Id,
            Title = song.Name,
            Artists = string.Join(", ", song.Artists.Select(a => a.Name)),
            AlbumName = song.Album?.Name ?? "",
            Duration = song.Duration.TotalSeconds.ToString(CultureInfo.InvariantCulture),
            Explicit = song.IsExplicit,
            ImageLocation = song.Thumbnails.MaxBy(t => t.Width)?.Url ?? "",
            ReleaseDate = "",
            Rank = "",
        };

        public async Task<SongSearchObject> GetTrack(SongSearchResult ytmSong)
        {
            var artistString = string.Join(", ", ytmSong.Artists.Where(a => a.Id != null).Select(a => a.Name).ToList());

            var video = await youtube.GetVideoAsync(ytmSong.Id); // Get youtube explode video object, has more technical info like release date + views

            return new SongSearchObject()
            {
                AlbumName = ytmSong.Album.Name,
                Artists = artistString,
                Duration = ytmSong.Duration.TotalSeconds.ToString(),
                Source = SourceIds.YouTube,
                Explicit = ytmSong.IsExplicit,
                Id = ytmSong.Id,
                ImageLocation = ytmSong.Thumbnails.Last().Url,
                Isrc = null,
                Rank = FormatLargeValue(video.Engagement.ViewCount),
                TrackPosition = "1",
                ReleaseDate = DisplayFormat.FormatDateTimeOffset(video.UploadDate),
                Title = ytmSong.Name,
            };
        }

        public async Task<SongSearchObject?> GetTrack(string id)
        {
            var video = await youtube.GetVideoAsync(id);
            return await ConvertSongSearchObject(video);
        }

        public SongSearchObject GetTrack(SongVideoInfo? ytmSong, YoutubeExplode.Videos.Video video)
        {
            // Get artist csv
            string artistString;
            
            if (ytmSong == null)
            {
                artistString = video.Author.ChannelTitle; // Use video author as artist if ytmSong is null
            }
            else
            {
                artistString = string.Join(", ", ytmSong.Artists.Where(a => a.Id != null).Select(a => a.Name).ToList());
            }

            // These values vary between song or video
            string albumName;
            string imageLocation;

            if (video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Song
            {
                var lines = video.Description.Split("\n");
                albumName = lines[4].Trim(); // Fourth line of ytm description contains album name
            }
            else // Normal video
            {
                albumName = video.Title; // Use video title as album name
            }

            // Prefer ytm album image
            if (ytmSong != null && ytmSong.Thumbnails.Length > 0)
            {
                imageLocation = ytmSong.Thumbnails.Last().Url; // Use second youtube music image (larger, 120px)
            }
            else 
            {
                var idx = video.Thumbnails.ToList().FindIndex(x =>
                {
                    var url = x.Url;
                    // Remove query string
                    var i = url.LastIndexOf('?');
                    if (i != -1) url = url.Substring(0, i);
                    return url.EndsWith("mqdefault.webp") || url.EndsWith("mqdefault.jpg"); // Use mqdefault thumbnail
                });

                if (idx == -1) // If not found
                {
                    idx = 0; // Just take first
                }

                imageLocation = video.Thumbnails[idx].Url; // Use max res thumbnail
            }

            return new SongSearchObject()
            {
                AlbumName = albumName,
                Artists = artistString,
                Duration = ytmSong?.Duration.TotalSeconds.ToString() ?? video.Duration?.TotalSeconds.ToString() ?? "0",
                Source = SourceIds.YouTube,
                Explicit = !ytmSong?.IsFamiliyFriendly ?? false,
                Id = ytmSong?.Id ?? video.Id,
                ImageLocation = imageLocation,
                Isrc = null,
                Rank = FormatLargeValue(video.Engagement.ViewCount),
                TrackPosition = "1",
                ReleaseDate = DisplayFormat.FormatDateTimeOffset(video.UploadDate),
                Title = ytmSong?.Name ?? video.Title,
            };
        }

        public async Task<SongSearchObject> ConvertSongSearchObject(YoutubeExplode.Videos.Video video)
        {
            SongVideoInfo? ytmInfo = null;
            try
            {
                ytmInfo = await GetSongVideoInfoAsync(video.Id);
            }
            catch (Exception e)
            {
                Debug.WriteLine("Error converting song search object: " + e.Message);
            }
            return GetTrack(ytmInfo, video);
        }

        public async Task<SongSearchObject> ConvertSongSearchObject(SongVideoInfo ytmSong)
        {
            var video = await youtube.GetVideoAsync(ytmSong.Id); // Get youtube explode video object, has more technical info like release date + views
            return GetTrack(ytmSong, video);
        }

        public AlbumSearchObject ConvertAlbumSearchObject(AlbumInfo ytmAlbum) {
            var artistString = string.Join(',', ytmAlbum.Artists.Where(a => a.Id != null).Select(a => a.Name).ToList());

            string imageLocation = "";
            if (ytmAlbum.Thumbnails.Length > 0)
            {
                imageLocation = ytmAlbum.Thumbnails.Last().Url; // Use second youtube music image (larger, 120px)
            }

            return new AlbumSearchObject()
            {
                AlbumName = ytmAlbum.Name,
                Artists = artistString,
                Duration = ytmAlbum.Duration.TotalSeconds.ToString() ?? "0",
                Source = SourceIds.YouTube,
                Explicit = false,
                Id = ytmAlbum.Id,
                ImageLocation = imageLocation,
                Isrc = null,
                Rank = "",
                TrackPosition = "1",
                ReleaseDate = $"{ytmAlbum.ReleaseYear}-01-01",
                Title = ytmAlbum.Name,
                TracksCount = ytmAlbum.SongCount,
                TrackList = ytmAlbum.Songs.Select(song => ConvertSongSearchObject(song, ytmAlbum)).ToList()
            };
        }

        public SongSearchObject ConvertSongSearchObject(AlbumSong song, AlbumInfo album)
        {
            var artistString = string.Join(", ", album.Artists.Where(a => a.Id != null).Select(a => a.Name).ToList());

            string imageLocation = "";
            if (album.Thumbnails.Length > 0)
            {
                imageLocation = album.Thumbnails.Last().Url; // Use second youtube music image (larger, 120px)
            }

            return new SongSearchObject()
            {
                AlbumName = album.Name,
                Artists = artistString,
                Duration = song.Duration.TotalSeconds.ToString() ?? "0",
                Source = SourceIds.YouTube,
                Explicit = song.IsExplicit,
                Id = song.Id,
                ImageLocation = imageLocation,
                Isrc = null,
                Rank = song.PlaysInfo ?? "",
                TrackPosition = song.SongNumber?.ToString() ?? "1",
                ReleaseDate = $"{album.ReleaseYear}-01-01",
                Title = song.Name,
            };
        }

        /*
         Old code to parse fields from description, not fully needed anymore because ytm api:
            if (video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Youtube music
           {
               // Format is: "Song title" · Artist 1 · Artist 2 · etc

               var lines = video.Description.Split("\n");


               var fields = lines[2].Trim().Split(" · "); // third line

               title = fields[0];

               var artistsBuilder = new StringBuilder(); // Artists CSV
               for (int i = 1; i < fields.Length; i++)
               {
                   artistsBuilder.Append(fields[i]);
                   if (i < fields.Length - 1)
                   {
                       artistsBuilder.Append(", ");
                   }
               }

               artists = artistsBuilder.ToString();

               albumName = lines[4].Trim(); // Fourth line of ytm description contains album name
           }
         */

        // Billion -> B, Million -> M, Thousand -> K
        public string FormatLargeValue(long value) => FluentDL.Core.Helpers.DisplayFormat.FormatLargeValue(value);


        internal static IAudioStreamInfo SelectAudioStream(StreamManifest manifest, bool preferAac = false, bool worst = false)
        {
            var audioOnly = manifest.GetAudioOnlyStreams();
            var preferred = audioOnly.Where(stream => preferAac ? IsAac(stream.AudioCodec) : stream.AudioCodec == "opus");
            return (worst ? preferred.MinBy(stream => stream.Bitrate.BitsPerSecond) : preferred.MaxBy(stream => stream.Bitrate.BitsPerSecond))
                ?? audioOnly.MaxBy(stream => stream.Bitrate.BitsPerSecond)
                ?? manifest.GetAudioStreams().MaxBy(stream => stream.Bitrate.BitsPerSecond)
                ?? throw new InvalidOperationException("This YouTube video has no downloadable audio.");
        }

        private static bool IsAac(string codec) => codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase);

        private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }

        private static IProgress<double>? CreateAudioProgress(IProgress<ProgressData>? progress, long uniqueId, long totalBytes)
        {
            if (progress == null)
                return null;

            long lastBytes = 0;
            var stopwatch = Stopwatch.StartNew();
            var lastTime = stopwatch.Elapsed;
            object progressLock = new();

            return new InlineProgress<double>(percent =>
            {
                var currentBytes = (long)Math.Round(percent * totalBytes);
                double bps = 0;
                lock (progressLock)
                {
                    var elapsedTime = stopwatch.Elapsed - lastTime;
                    var deltaBytes = currentBytes - lastBytes;
                    if (elapsedTime.TotalSeconds > 0 && deltaBytes >= 0)
                        bps = deltaBytes / elapsedTime.TotalSeconds;
                    lastBytes = currentBytes;
                    lastTime = stopwatch.Elapsed;
                }
                progress.Report(new ProgressData()
                {
                    uniqueId = uniqueId,
                    totalBytes = totalBytes,
                    currentBytes = currentBytes,
                    bps = bps,
                });
            });
        }

        private async Task<(string FilePath, string Codec)> DownloadAudio(string fileStem, VideoId id, IProgress<ProgressData>? progress, bool preferAac = false)
        {
            var uniqueId = DateTime.Now.Ticks;
            long completedTotalBytes = 0;

            var result = await youtube.RunAsync(async client =>
            {
                var streamManifest = await client.Videos.Streams.GetManifestAsync(id).ConfigureAwait(false);
                var streamInfo = SelectAudioStream(streamManifest, preferAac);
                var filePath = $"{fileStem}.{streamInfo.Container.Name}";
                var progressInner = CreateAudioProgress(progress, uniqueId, streamInfo.Size.Bytes);

                try
                {
                    await client.Videos.Streams.DownloadAsync(streamInfo, filePath, progressInner).ConfigureAwait(false);
                }
                catch
                {
                    try { File.Delete(filePath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    throw;
                }

                completedTotalBytes = streamInfo.Size.Bytes;
                return (filePath, streamInfo.AudioCodec);
            }, CancellationToken.None).ConfigureAwait(false);

            progress?.Report(new ProgressData()
            {
                uniqueId = uniqueId,
                totalBytes = completedTotalBytes,
                currentBytes = completedTotalBytes,
                bps = 0
            });
            return result;
        }

        public async Task UpdateMetadata(string filePath, string id)
        {
            var video = await youtube.GetVideoAsync(id);
            var ytmSong = await GetSongVideoInfoAsync(id);

            var artists = new List<string>();
            foreach (var artist in ytmSong.Artists)
            {
                if (artist.Id == null) continue;
                artists.Add(artist.Name);
            }

            // These values vary between song or video
            string albumName;

            if (video.Description.StartsWith("Provided to YouTube by") && video.Description.Contains("\u2117")) // Song
            {
                var lines = video.Description.Split("\n");
                albumName = lines[4].Trim(); // Fourth line of ytm description contains album name
            }
            else // Normal video
            {
                albumName = video.Title; // Use video title as album name
            }

            try
            {
                var metadata = new MetadataObject(filePath)
                {
                    Title = ytmSong.Name,
                    Artists = artists?.ToArray(),
                    AlbumArtPath = GetMaxResThumbnail(ytmSong, video),
                    AlbumName = albumName,
                    AlbumArtists = [artists?.FirstOrDefault("") ?? ""],
                    ReleaseDate = video.UploadDate.Date,
                    TrackNumber = 1,
                    TrackTotal = 1,
                    Url = video.Url,
                };

                await metadata.SaveAsync();
            }
            catch (Exception e)
            {
                Debug.WriteLine("Error updating metadata: " + e.Message);
            }

            //Track atlTrack = new Track(filePath) // For metadata
            //{
            //    Title = ytmSong.Name,
            //    Album = albumName,
            //    AlbumArtist = ytmSong.Artists.First().Name,
            //    Artist = artistCSV.ToString(),
            //    AudioSourceUrl = video.Url,
            //    AdditionalFields = { { "YEAR", video.UploadDate.Year.ToString() } },
            //    Date = video.UploadDate.Date,
            //    TrackNumber = 1,
            //    TrackTotal = 1,
            //    Popularity = video.Engagement.ViewCount,
            //};

            //// Get image bytes for cover art
            //var imageBytes = await new HttpClient().GetByteArrayAsync(GetMaxResThumbnail(ytmSong, video));
            //PictureInfo newPicture = PictureInfo.fromBinaryData(imageBytes, PictureInfo.PIC_TYPE.Front);

            //// Append to front if pictures already exist
            //if (atlTrack.EmbeddedPictures.Count > 0)
            //{
            //    atlTrack.EmbeddedPictures.Insert(0, newPicture);
            //}
            //else
            //{
            //    atlTrack.EmbeddedPictures.Add(newPicture);
            //}

            //await atlTrack.SaveAsync();
        }

        public async Task<string> AudioStreamWorstUrl(string url)
        {
            var streamManifest = await youtube.RunAsync(
                client => client.Videos.Streams.GetManifestAsync(url).AsTask(),
                CancellationToken.None);
            return SelectAudioStream(streamManifest, worst: true).Url;
        }

    }
}
