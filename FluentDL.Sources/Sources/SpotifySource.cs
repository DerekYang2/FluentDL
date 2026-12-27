using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.Services.CustomSpotify;
using FluentDL.Services.Matching;
using FluentDL.Services.Playlists;

namespace FluentDL.Services.Sources;

internal sealed partial class SpotifySource : ISourceSession, ISearchSource, ILinkSource, IConversionTarget, ICatalogSource, IPreviewSource, IIsrcSource, ITagSource, IPlaylistWriter, IPlaylistAuthorization
{
    private static readonly HttpClient httpClient = new();

    public SourceDescriptor Descriptor { get; } = SourceCatalog.Find(SourceIds.Spotify)!;

    private readonly ILocalSettingsService settings;
    // Web player mode clears spotifyWebService and spotifyISRCService and fills them again from these.
    private readonly ISpotifyWebService injectedWebService;
    private readonly ISpotifyISRCService injectedIsrcService;
    private readonly SpotifyPlaylistClient playlists;
    private readonly SpotifyUserSessionStore userSessions;
    private readonly ILlmTrackMatcher? llmMatcher;

    public SpotifySource(ILocalSettingsService settings, ISpotifyWebService webService, ISpotifyISRCService isrcService, ILlmTrackMatcher? llmMatcher = null)
    {
        this.settings = settings;
        userSessions = new(settings);
        injectedWebService = webService;
        injectedIsrcService = isrcService;
        this.llmMatcher = llmMatcher;
        playlists = new SpotifyPlaylistClient(() => userAuthorization is { CanWritePlaylists: true } auth && playlistUserId != null
            ? new(playlistUserId, auth, auth.GetAccessTokenAsync) : null);
    }

    public IReadOnlyList<PlaylistVisibility> SupportedPlaylistVisibilities => SpotifyPlaylistClient.Visibilities;
    public string PlaylistSignInHint => "Sign in at Settings > Authentication > Spotify to upload playlists. Anonymous web-player and developer app access alone cannot write playlists.";
    public int PlaylistNameMaxLength => 100;
    public string NormalizePlaylistTrackId(string id) => id;
    public async Task<bool> CanCreatePlaylistAsync(CancellationToken token)
    {
        var current = userAuthorization;
        try { return await playlists.CanCreateAsync(token); }
        catch (Exception error) when (error is PlaylistWriteRejected or System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized })
        {
            if (ReferenceEquals(current, userAuthorization)) await ClearUserAuthorizationAsync();
            return false;
        }
    }
    public Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken token) => playlists.GetOwnedAsync(token);
    internal Task<SpotifyOwnedDiagnostic> DiagnoseOwnedPlaylistsAsync(CancellationToken token) => playlists.DiagnoseOwnedAsync(token);
    public Task<IReadOnlyList<string>> GetPlaylistTrackIdsAsync(string id, CancellationToken token) => playlists.GetOwnedTrackIdsAsync(id, token);
    public Task<PlaylistCreationResult> CreatePlaylistAsync(PlaylistCreationRequest request, IProgress<int>? progress, CancellationToken token) => playlists.CreateAsync(request, progress, token);

    public bool IsConnected => IsInitialized;

    public string? StatusText => LoginString();

    public async Task<ConnectResult> ConnectAsync()
    {
        var clientId = await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientId);
        var clientSecret = await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientSecret);
        return await CallbackResults.Connect(callback => Initialize(clientId, clientSecret, callback), () => IsInitialized);
    }

    public Task SearchAsync(ICollection<SongSearchObject> results, string query, PageRequest page, bool albumMode, CancellationToken token) =>
        GeneralSearch(results, query, token, page.Offset, page.Limit, albumMode);

    public Task AdvancedSearchAsync(ICollection<SongSearchObject> results, AdvancedQuery query, PageRequest page, CancellationToken token) =>
        AdvancedSearch(results, query.Artist, query.Track, query.Album, token, page.Offset, page.Limit, clearResults: false);

    public bool CanHandle(string url) => url.StartsWith("https://open.spotify.com/");

    public async Task AddFromLinkAsync(ICollection<SongSearchObject> results, string url, LinkRequest request, UrlStatusUpdateCallback? status, CancellationToken token)
    {
        if (!request.IsFirstPage)
        {
            return;
        }
        await AddTracksFromLink(results, url, token, status, request.AlbumMode);
    }

    // GetSpotifyTrack reads song.Isrc itself and never used a looked-up ISRC, so the passed one is ignored.
    public async Task<MatchResult> FindEquivalentAsync(SongSearchObject song, string? isrc, CancellationToken token, bool isrcOnly = false)
    {
        var result = await CallbackResults.Match(callback => GetSpotifyTrack(song, token, callback));
        if (isrcOnly || !IsInitialized || result.Kind != MatchKind.NotFound || llmMatcher == null)
            return result;

        try
        {
            var matched = await llmMatcher.MatchAsync(
                song,
                Descriptor.Id,
                Descriptor.DisplayName,
                SearchPlayableCandidatesForLlmAsync,
                HydrateTrackForLlmAsync,
                token);
            return matched != null ? new MatchResult(matched, MatchKind.Close, UsedLlm: true) : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new MatchResult(null, MatchKind.NotReported);
        }
    }

    private async Task<IReadOnlyList<SongSearchObject>> SearchPlayableCandidatesForLlmAsync(string query, int limit, CancellationToken token)
    {
        var results = new List<SongSearchObject>(limit);
        await GeneralSearch(results, query, token, offset: 0, limit: limit, albumMode: false);
        return results;
    }

    private async Task<SongSearchObject?> HydrateTrackForLlmAsync(string trackId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return await GetTrack(trackId);
    }

    public Task<string?> GetIsrcAsync(string trackId) => GetIsrcFromId(trackId);

    // Each listed track is loaded in full. A track that can't be loaded keeps what the album listed for it, so it
    // still gets a queue row to retry instead of disappearing from the album.
    public async Task<List<SongSearchObject>> GetAlbumTracksAsync(AlbumSearchObject album)
    {
        List<SongSearchObject> albumTracks = [];
        foreach (var t in await ListAlbumTracksAsync(album))
        {
            albumTracks.Add(await GetTrack(t.Id) ?? t);
        }
        return albumTracks;
    }

    public async Task<PreviewInfo> GetPreviewAsync(SongSearchObject song)
    {
        if (song is AlbumSearchObject album)
        {
            return new PreviewInfo
            {
                CoverUrl = (string)(album.AdditionalFields?["cover_max"] ?? ""), // the largest
                RemoveAlbumRow = true,
                // Only albums from the official API carry a UPC.
                Rows = string.IsNullOrEmpty(album.Upc) ? [] : [("UPC", album.Upc!)],
                AlbumTracks = album.TrackList ?? [],
                AlbumTrackCount = album.TracksCount,
            };
        }

        var track = await GetTrack(song.Id);
        var rows = new List<(string, string)> { ("Track", track?.TrackPosition ?? song.TrackPosition) };
        if (track?.Rank != null && long.TryParse(track.Rank, out long plays) && plays > 0)
        {
            rows.Add(("Play Count", DisplayFormat.FormatLargeValue(plays)));
        }
        if (!string.IsNullOrEmpty(track?.Isrc))
        {
            rows.Add(("ISRC", track.Isrc!));
        }

        var hasPreviewUrl = track?.AdditionalFields?.ContainsKey("preview_url") ?? false;
        return new PreviewInfo
        {
            CoverUrl = track?.ImageLocation,
            ReleaseDate = track?.ReleaseDate ?? song.ReleaseDate,
            Rows = rows,
            AudioUrl = hasPreviewUrl ? track!.AdditionalFields["preview_url"]?.ToString() : null,
            LoadAudioSeparately = !hasPreviewUrl,
        };
    }

    // Reads the preview link from the track's embed page.
    public async Task<string?> GetPreviewAudioAsync(SongSearchObject track)
    {
        try
        {
            string htmlStr = await httpClient.GetStringAsync($"https://open.spotify.com/embed/track/{track.Id}");
            return GetSpotifyPreviewUrl(htmlStr);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("Failed to get spotify preview url: " + e.Message);
        }
        return null;
    }

    public Task<SongSearchObject?> GetTrackAsync(string id) => GetTrack(id);

    public Task<string?> GetLargestCoverUrlAsync(AlbumSearchObject album) =>
        Task.FromResult(!string.IsNullOrWhiteSpace(album.AdditionalFields?.GetValueOrDefault("cover_max") as string)
            ? album.AdditionalFields["cover_max"] as string
            : null);

    public Task WriteTagsAsync(string filePath, SongSearchObject track) => UpdateMetadata(filePath, track.Id);
}
