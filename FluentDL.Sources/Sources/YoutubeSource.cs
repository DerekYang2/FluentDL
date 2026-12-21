using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.Services.Matching;
using System.Text.RegularExpressions;
using YoutubeExplode;
using YouTubeMusicAPI.Client;

namespace FluentDL.Services.Sources;

/// <summary>YouTube needs no sign-in, so it has no session.</summary>
internal sealed partial class YoutubeSource : ISearchSource, ILinkSource, IConversionTarget, ICatalogSource, IPreviewSource, IDownloadSource, ITagSource
{
    public SourceDescriptor Descriptor { get; } = SourceCatalog.Find(SourceIds.YouTube)!;

    private readonly ILocalSettingsService settings;
    private readonly IAudioConverter audioConverter;
    private readonly ILlmTrackMatcher? llmMatcher;

    public YoutubeSource(ILocalSettingsService settings, IAudioConverter audioConverter, ILlmTrackMatcher? llmMatcher = null)
        : this(settings, audioConverter, CreateMusicClient(), new YoutubeClientProvider(() => new YoutubeClient()), llmMatcher)
    {
    }

    private static (YouTubeMusicClient Client, YtmSearchCaptureHandler Capture) CreateMusicClient()
    {
        var capture = new YtmSearchCaptureHandler();
        return (new YouTubeMusicClient(httpClient: new HttpClient(capture)), capture);
    }

    private YoutubeSource(ILocalSettingsService settings, IAudioConverter audioConverter,
        (YouTubeMusicClient Client, YtmSearchCaptureHandler Capture) music, YoutubeClientProvider videos, ILlmTrackMatcher? llmMatcher)
        : this(settings, audioConverter, music.Client, videos, llmMatcher, music.Capture)
    {
    }

    internal YoutubeSource(ILocalSettingsService settings, IAudioConverter audioConverter,
        YouTubeMusicClient music, YoutubeClientProvider videos, ILlmTrackMatcher? llmMatcher = null,
        YtmSearchCaptureHandler? ytmSearchCapture = null)
    {
        this.settings = settings;
        this.audioConverter = audioConverter;
        this.llmMatcher = llmMatcher;
        ytm = music;
        youtube = videos;
        this.ytmSearchCapture = ytmSearchCapture;
    }

    public Task SearchAsync(ICollection<SongSearchObject> results, string query, PageRequest page, bool albumMode, CancellationToken token) =>
        GeneralSearch(results, query, token, page.Offset, page.Limit, albumMode);

    public Task AdvancedSearchAsync(ICollection<SongSearchObject> results, AdvancedQuery query, PageRequest page, CancellationToken token) =>
        AdvancedSearch(results, query.Artist, query.Track, query.Album, token, page.Offset, page.Limit, clearResults: false);

    public bool CanHandle(string url) =>
        url.StartsWith("https://www.youtube.com/") || url.StartsWith("https://youtube.com/") || url.StartsWith("https://music.youtube.com/");

    public Task AddFromLinkAsync(ICollection<SongSearchObject> results, string url, LinkRequest request, UrlStatusUpdateCallback? status, CancellationToken token) =>
        request.IsFirstPage ? AddTracksFromLink(results, url, token, status, request.AlbumMode) : Task.CompletedTask;

    // YouTube matches by title and artist only, so the ISRC is not used.
    public async Task<MatchResult> FindEquivalentAsync(SongSearchObject song, string? isrc, CancellationToken token, bool isrcOnly = false)
    {
        try
        {
            // 1. Confident official YouTube Music passes (album, song, and bounded other-length match).
            var ytmTrack = await TryGetYoutubeMusicTrackAsync(song, token);
            if (ytmTrack != null)
                return new MatchResult(ytmTrack, MatchKind.Close);

            if (token.IsCancellationRequested)
                return new MatchResult(null, MatchKind.NotReported);

            // 2. When LLM fallback is enabled, run it BEFORE lower-confidence regular-YouTube fan video passes
            //    so cross-script or remaster misses (e.g. Della -> 丁噹, Zhou Shen -> 周深) recover official
            //    YouTube Music studio audio instead of falling down to fan reuploads or mashups.
            if (!isrcOnly && llmMatcher != null && await llmMatcher.IsEnabledAsync())
            {
                var llmMatched = await llmMatcher.MatchAsync(
                    song,
                    Descriptor.Id,
                    Descriptor.DisplayName,
                    SearchPlayableCandidatesForLlmAsync,
                    HydrateTrackForLlmAsync,
                    token);
                if (llmMatched != null)
                    return new MatchResult(llmMatched, MatchKind.Close, UsedLlm: true);

                if (token.IsCancellationRequested)
                    return new MatchResult(null, MatchKind.NotReported);

                // Still allow an artist's own channel upload (Pass 1) if the LLM missed or was temporarily unavailable,
                // without letting unofficial third-party fan video passes override an LLM rejection.
                var officialChannelVideo = await TryGetYoutubeVideoTrackAsync(song, channelMatchOnly: true, token);
                return officialChannelVideo != null
                    ? new MatchResult(officialChannelVideo, MatchKind.Close)
                    : new MatchResult(null, MatchKind.NotFound);
            }

            // 3. Deterministic fallback when AI matching is disabled: artist+title verified regular YouTube videos.
            var videoTrack = await TryGetYoutubeVideoTrackAsync(song, channelMatchOnly: false, token);
            return videoTrack != null
                ? new MatchResult(videoTrack, MatchKind.Close)
                : new MatchResult(null, MatchKind.NotFound);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new MatchResult(null, MatchKind.NotReported);
        }
    }

    private async Task<IReadOnlyList<SongSearchObject>> SearchPlayableCandidatesForLlmAsync(string query, int limit, CancellationToken token)
    {
        var results = new List<SongSearchObject>(limit);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // Prefer official YouTube Music studio tracks first, keeping room for regular YouTube video fallbacks
        // (for uploads that only exist on regular YouTube, such as indie or label channels).
        var ytmLimit = Math.Max(1, limit - 2);
        try
        {
            await GeneralSearch(results, query, token, offset: 0, limit: ytmLimit, albumMode: false);
            foreach (var item in results)
            {
                if (!string.IsNullOrWhiteSpace(item.Id))
                    seenIds.Add(item.Id);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Continue to regular YouTube video search if YouTube Music search fails transiently.
        }

        if (results.Count < limit)
        {
            var scanned = 0;
            try
            {
                await foreach (var video in youtube.SearchVideosAsync(query, token))
                {
                    if (++scanned > 8 || results.Count >= limit)
                        break;

                    if (video.Duration is not { } duration || duration <= TimeSpan.Zero)
                        continue;

                    var id = video.Id.Value;
                    if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                        continue;

                    results.Add(new SongSearchObject
                    {
                        Source = SourceIds.YouTube,
                        Id = id,
                        Title = video.Title,
                        Artists = video.Author.ChannelTitle,
                        AlbumName = string.Empty,
                        Duration = ((int)Math.Round(duration.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return results;
    }

    private async Task<SongSearchObject?> HydrateTrackForLlmAsync(string trackId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return await GetTrackAsync(trackId);
    }

    // AsServed uses the built-in downloader. Otherwise youtube_quality picks Opus, FLAC or M4A.
    public async Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, DownloadRequest request, IProgress<ProgressData>? progress)
    {
        var asServed = request.Quality == DownloadQuality.AsServed;
        var converter = audioConverter;
        var flacLocation = pathWithoutExtension + ".flac";
        var opusLocation = pathWithoutExtension + ".opus";
        var m4aLocation = pathWithoutExtension + ".m4a";

        // 0 - opus
        // 1 - flac (opus)
        // 2 - m4a (aac)
        var settingIdx = asServed ? 0 : await settings.ReadSettingAsync<int?>(SettingKeys.YoutubeQuality) ?? 0;
        var useYtdlp = !asServed && await settings.ReadSettingAsync<bool>(SettingKeys.UseYtdlp);
        var ytdlpPath = useYtdlp ? await settings.ReadSettingAsync<string?>(SettingKeys.YtdlpPath) : null;
        var youtubeUrl = $"https://www.youtube.com/watch?v={track.Id}";

        // Ensure the base FluentDL temp directory exists
        var tempBaseDir = Path.Combine(Path.GetTempPath(), "FluentDL");
        Directory.CreateDirectory(tempBaseDir);

        // --- AAC / M4A PATH ---
        if (settingIdx == 2)
        {
            if (File.Exists(m4aLocation) && await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite) == false)
            {
                throw new Exception("File already exists.");
            }

            var tempStem = Path.Combine(tempBaseDir, $"download-{Guid.NewGuid():N}");
            string? tempLocation = null;

            try
            {
                if (useYtdlp)
                {
                    tempLocation = await YtDlp.DownloadAudioAACYTDLP(tempStem, youtubeUrl, ytdlpPath, converter.FfmpegDirectory);
                    File.Move(tempLocation, m4aLocation, overwrite: true);
                }
                else
                {
                    if (!converter.IsInitialized) throw new Exception("FFmpeg is not initialized.");
                    var download = await DownloadAudio(tempStem, track.Id, progress: null, preferAac: true);
                    tempLocation = download.FilePath;
                    if (IsAac(download.Codec))
                    {
                        await converter.ConvertMp4ToM4aAsync(tempLocation, m4aLocation);
                    }
                    else
                    {
                        await converter.ConvertToAacAsync(tempLocation, m4aLocation);
                    }
                }
                return m4aLocation;
            }
            finally
            {
                if (File.Exists(tempLocation)) File.Delete(tempLocation);
            }
        }

        // --- OPUS / FLAC PATH ---
        var finalLocation = settingIdx == 1 ? flacLocation : opusLocation;

        if (!asServed && File.Exists(finalLocation) && await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite) == false)
        {
            throw new Exception("File already exists.");
        }

        var audioStem = Path.Combine(tempBaseDir, $"download-{Guid.NewGuid():N}");
        string? audioLocation = null;

        try
        {
            bool isOpus;
            if (useYtdlp)
            {
                (audioLocation, isOpus) = await YtDlp.DownloadAudioYTDLP(audioStem, youtubeUrl, ytdlpPath, converter.FfmpegDirectory);
            }
            else
            {
                var download = await DownloadAudio(audioStem, track.Id, progress);
                audioLocation = download.FilePath;
                isOpus = download.Codec == "opus";
            }

            if (!converter.IsInitialized) throw new Exception("FFmpeg is not initialized.");

            if (settingIdx == 1) // FLAC
            {
                await converter.ConvertToFlacAsync(audioLocation, flacLocation);
            }
            else if (isOpus)
            {
                await converter.RemuxOpusAsync(audioLocation, opusLocation);
            }
            else
            {
                await converter.ConvertToOpusAsync(audioLocation, opusLocation);
            }
            return finalLocation;
        }
        finally
        {
            if (File.Exists(audioLocation))
            {
                File.Delete(audioLocation);
            }
        }
    }

    public Task<SongSearchObject?> GetTrackAsync(string id) => GetTrack(id);

    public async Task<string?> GetLargestCoverUrlAsync(AlbumSearchObject album) => await GetMaxResThumbnail(album);

    public Task WriteTagsAsync(string filePath, SongSearchObject track) => UpdateMetadata(filePath, track.Id);

    // YouTube album results already hold full tracks.
    public Task<List<SongSearchObject>> GetAlbumTracksAsync(AlbumSearchObject album) => Task.FromResult(album.TrackList ?? []);

    // The preview pane loads YouTube audio itself, because it may use yt-dlp (an app setting) and shows progress.
    public async Task<PreviewInfo> GetPreviewAsync(SongSearchObject song)
    {
        if (song is AlbumSearchObject album)
        {
            var cover = await GetMaxResThumbnail(song) ?? "";
            album.TrackList ??= [];
            return new PreviewInfo { CoverUrl = cover, AlbumTracks = album.TrackList, AlbumTrackCount = album.TracksCount };
        }
        var releaseDate = song.ReleaseDate;
        var views = song.Rank;
        string? trackCover;
        if (string.IsNullOrWhiteSpace(releaseDate))
        {
            // Search rows already have Music metadata. Only the selected row needs video views and upload date.
            try
            {
                var video = await youtube.GetVideoAsync(song.Id);
                releaseDate = DisplayFormat.FormatDateTimeOffset(video.UploadDate);
                views = FormatLargeValue(video.Engagement.ViewCount);
                trackCover = Regex.IsMatch(song.ImageLocation, @"=w\d+-h\d+[^&]*")
                    ? Regex.Replace(song.ImageLocation, @"=w\d+-h\d+[^&]*", "=w544-h544-l90-rj")
                    : GetMaxResThumbnail(null, video);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Serilog.Log.Warning("YouTube preview metadata unavailable; error type {ErrorType}", e.GetType().Name);
                trackCover = song.ImageLocation;
            }
        }
        else trackCover = await GetMaxResThumbnail(song);
        // The audio loads after the details: through yt-dlp when that setting is on (the pane does that), otherwise
        // through GetPreviewAudioAsync.
        return new PreviewInfo { CoverUrl = trackCover, ReleaseDate = releaseDate, Rows = [("Views", views)], LoadAudioSeparately = true };
    }

    // Used when yt-dlp is off.
    public async Task<string?> GetPreviewAudioAsync(SongSearchObject track) =>
        await AudioStreamWorstUrl("https://www.youtube.com/watch?v=" + track.Id);
}
