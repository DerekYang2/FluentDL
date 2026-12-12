using System.Text.Json;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class PlaylistPipelineTests
{
    [Theory]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M?si=abc123", SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/intl-en/playlist/37i9dQZF1DXcBWIGoYBM5M?si=xyz", SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/user/spotify/playlist/37i9dQZF1DXcBWIGoYBM5M", SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://tidal.com/playlist/12345678-1234-1234-1234-1234567890ab", SourceIds.Tidal, "12345678-1234-1234-1234-1234567890ab", "https://tidal.com/browse/playlist/12345678-1234-1234-1234-1234567890ab")]
    [InlineData("https://listen.tidal.com/browse/playlist/12345678-1234-1234-1234-1234567890AB?u", SourceIds.Tidal, "12345678-1234-1234-1234-1234567890ab", "https://tidal.com/browse/playlist/12345678-1234-1234-1234-1234567890ab")]
    [InlineData("https://play.qobuz.com/playlist/43471397", SourceIds.Qobuz, "43471397", "https://play.qobuz.com/playlist/43471397")]
    [InlineData("https://www.qobuz.com/us-en/playlist/43471397?foo=bar", SourceIds.Qobuz, "43471397", "https://play.qobuz.com/playlist/43471397")]
    [InlineData("https://www.deezer.com/us/playlist/15920055883", SourceIds.Deezer, "15920055883", "https://www.deezer.com/playlist/15920055883")]
    [InlineData("http://deezer.page.link/abc123", SourceIds.Deezer, null, "https://deezer.page.link/abc123")]
    [InlineData("https://www.youtube.com/playlist?list=PL12345_abc-XYZ&si=secret", SourceIds.YouTube, "PL12345_abc-XYZ", "https://www.youtube.com/playlist?list=PL12345_abc-XYZ")]
    [InlineData("https://music.youtube.com/playlist?list=OLAK5uy_abc123", SourceIds.YouTube, "OLAK5uy_abc123", "https://music.youtube.com/playlist?list=OLAK5uy_abc123")]
    public void TargetResolver_NormalizesSupportedPlaylistUrls(string rawUrl, string expectedSource, string? expectedId, string expectedUrl)
    {
        var result = PlaylistTargetResolver.ResolveUrl(rawUrl, "My Hint");

        Assert.True(result.IsSuccess, result.Error);
        var target = result.Target!;
        Assert.Equal(expectedSource, target.Source);
        Assert.Equal(expectedId, target.Id);
        Assert.Equal(expectedUrl, target.CanonicalUrl);
        Assert.Equal("My Hint", target.NameHint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("file:///C:/music/list.m3u")]
    [InlineData("https://user:pass@open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/track/3n3Ppam7vgaVa1iaRUc9Lp")]
    [InlineData("https://open.spotify.com/playlist/short")]
    [InlineData("https://tidal.com/album/12345")]
    [InlineData("https://tidal.com/playlist/not-a-guid")]
    [InlineData("https://play.qobuz.com/track/12345")]
    [InlineData("https://www.deezer.com/album/12345")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://example.com/playlist/12345")]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M\n")]
    public void TargetResolver_RejectsInvalidOrNonPlaylistUrls(string rawUrl)
    {
        var result = PlaylistTargetResolver.ResolveUrl(rawUrl);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [InlineData("spotify", "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("tidal", "12345678-1234-1234-1234-1234567890AB", "https://tidal.com/browse/playlist/12345678-1234-1234-1234-1234567890ab")]
    [InlineData("qobuz", "43471397", "https://play.qobuz.com/playlist/43471397")]
    [InlineData("deezer", "15920055883", "https://www.deezer.com/playlist/15920055883")]
    [InlineData("youtube", "PL_test-123", "https://www.youtube.com/playlist?list=PL_test-123")]
    public void TargetResolver_BuildsCanonicalUrlFromSourceAndId(string source, string id, string expectedUrl)
    {
        var result = PlaylistTargetResolver.ResolveSourceAndId(source, id);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(expectedUrl, result.Target!.CanonicalUrl);
    }

    [Theory]
    [InlineData("spotify", "../evil")]
    [InlineData("tidal", "not-a-uuid")]
    [InlineData("qobuz", "abc")]
    [InlineData("deezer", "0")]
    [InlineData("youtube", "bad/id?x=1")]
    [InlineData("unknown", "123")]
    public void TargetResolver_RejectsInvalidSourceAndId(string source, string id)
    {
        var result = PlaylistTargetResolver.ResolveSourceAndId(source, id);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void PlaylistTrackDto_MapsSongFieldsAndFiltersNonHttpCovers()
    {
        var song = new SongSearchObject
        {
            Source = SourceIds.Spotify,
            Id = "3n3Ppam7vgaVa1iaRUc9Lp",
            Title = "  Rush Over Me ",
            Artists = "Seven Lions, Illenium, Said The Sky",
            AlbumName = "Rush Over Me",
            Duration = "3:45",
            Isrc = " TCACS1613932 ",
            Explicit = true,
            ReleaseDate = "2016-10-11",
            TrackPosition = "2",
            ImageLocation = "ms-appx:///Assets/Unloaded.jpg",
        };

        var dto = PlaylistTrackDto.FromSong(song, index: 4, fallbackSource: SourceIds.Qobuz);

        Assert.Equal(4, dto.Index);
        Assert.Equal("Rush Over Me", dto.Title);
        Assert.Equal(["Seven Lions", "Illenium", "Said The Sky"], dto.Artists);
        Assert.Equal("Rush Over Me", dto.Album);
        Assert.Equal(225_000, dto.DurationMs);
        Assert.Equal("TCACS1613932", dto.Isrc);
        Assert.True(dto.Explicit);
        Assert.Equal("2016-10-11", dto.ReleaseDate);
        Assert.Equal(2, dto.TrackNumber);
        Assert.Null(dto.CoverUrl);
        Assert.Equal(SourceIds.Spotify, dto.Source);
        Assert.Equal("3n3Ppam7vgaVa1iaRUc9Lp", dto.SpotifyId);
        Assert.Null(dto.TidalId);
        Assert.Null(dto.DeezerId);
        Assert.Null(dto.QobuzId);
        Assert.Null(dto.YoutubeId);

        song.Source = SourceIds.Qobuz;
        song.Id = "998877";
        song.Duration = "212";
        song.ImageLocation = "https://static.qobuz.com/cover.jpg";

        var qobuzDto = PlaylistTrackDto.FromSong(song, index: 0, fallbackSource: SourceIds.Qobuz);
        Assert.Equal(212_000, qobuzDto.DurationMs);
        Assert.Equal("https://static.qobuz.com/cover.jpg", qobuzDto.CoverUrl);
        Assert.Equal("998877", qobuzDto.QobuzId);
        Assert.Null(qobuzDto.SpotifyId);
    }

    [Fact]
    public async Task ListOwnedAsync_FastSkipsUnconfiguredSourcesAndIsolatesFailures()
    {
        var spotify = new FakePlaylistBackend(SourceIds.Spotify, "Spotify")
        {
            HasCredentials = true,
            Owned = [new OwnedPlaylist("sp1", "Gym EDM", new Uri("https://open.spotify.com/playlist/sp1"))],
        };
        var tidal = new FakePlaylistBackend(SourceIds.Tidal, "TIDAL")
        {
            HasCredentials = false,
            MissingReason = "TIDAL account sign-in is not configured in FluentDL settings.",
        };
        var qobuz = new FakePlaylistBackend(SourceIds.Qobuz, "Qobuz")
        {
            HasCredentials = true,
            OnListOwned = _ => throw new InvalidOperationException("Session expired"),
        };
        var deezer = new FakePlaylistBackend(SourceIds.Deezer, "Deezer")
        {
            HasCredentials = true,
            Owned = [new OwnedPlaylist("dz1", "Chill", new Uri("https://www.deezer.com/playlist/dz1"))],
        };

        using var stderr = new StringWriter();
        var pipeline = new PlaylistPipeline(
            new Dictionary<string, IPlaylistSourceBackend>
            {
                [SourceIds.Spotify] = spotify,
                [SourceIds.Tidal] = tidal,
                [SourceIds.Qobuz] = qobuz,
                [SourceIds.Deezer] = deezer,
            },
            stderr);

        var response = await pipeline.ListOwnedAsync(
            [SourceIds.Spotify, SourceIds.Tidal, SourceIds.Qobuz, SourceIds.Deezer],
            settingsHint: null,
            CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal(0, tidal.ConnectCalls); // Unconfigured source skipped without network call.
        Assert.Equal([SourceIds.Spotify, SourceIds.Tidal, SourceIds.Qobuz, SourceIds.Deezer], response.Sources.Select(s => s.Source).ToArray());

        Assert.True(response.Sources[0].PlaylistAccess);
        Assert.Equal(1, response.Sources[0].Count);
        Assert.False(response.Sources[1].Connected);
        Assert.False(response.Sources[2].PlaylistAccess);
        Assert.Contains("Session expired", response.Sources[2].Message);
        Assert.True(response.Sources[3].PlaylistAccess);

        Assert.Equal(2, response.Playlists.Count);
        Assert.Equal("Gym EDM", response.Playlists[0].Name);
        Assert.Equal("Chill", response.Playlists[1].Name);
    }

    [Fact]
    public async Task ReadTracksAsync_StreamsJsonlChunksExtractsTitleAndMarksIncompleteWarnings()
    {
        var qobuz = new FakePlaylistBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnAddTracks = (results, url, status, _) =>
            {
                status?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>Qobuz</b>   Loading playlist <a href='{url}'>43471397</a>"), -1);
                for (var i = 0; i < 30; i++)
                {
                    results.Add(new SongSearchObject
                    {
                        Source = SourceIds.Qobuz,
                        Id = (1000 + i).ToString(),
                        Title = $"Track {i}",
                        Artists = "Artist A",
                        Duration = "180",
                        Isrc = $"USQX924000{i:00}",
                    });
                }
                status?.Invoke(StatusLevel.Warning, StatusMarkup.Format($"<b>Qobuz</b>   Loaded playlist <a href='{url}'>Road Trip</a>. 2 tracks could not be loaded."), 10);
                return Task.CompletedTask;
            },
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var writer = new PlaylistProtocolWriter(stdout);
        var pipeline = new PlaylistPipeline(new Dictionary<string, IPlaylistSourceBackend> { [SourceIds.Qobuz] = qobuz }, stderr);
        var target = PlaylistTargetResolver.ResolveSourceAndId(SourceIds.Qobuz, "43471397").Target!;

        var execution = await pipeline.ReadTracksAsync(target, writer, CancellationToken.None);

        Assert.Equal(0, execution.ExitCode);
        Assert.True(execution.Response.Ok);
        Assert.Equal("Road Trip", execution.Response.Name);
        Assert.Equal(30, execution.Response.Count);
        Assert.True(execution.Response.Incomplete);
        Assert.Contains("2 tracks could not be loaded", execution.Response.Warning);

        var lines = stdout.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var trackEvents = lines
            .Select(line => JsonDocument.Parse(line))
            .Where(doc => doc.RootElement.GetProperty("type").GetString() == "tracks")
            .ToList();

        // 30 tracks with chunk size 25 -> two track events (25 + 5).
        Assert.Equal(2, trackEvents.Count);
        Assert.Equal(25, trackEvents[0].RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(5, trackEvents[1].RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(25, trackEvents[1].RootElement.GetProperty("items")[0].GetProperty("index").GetInt32());

        using var last = JsonDocument.Parse(lines[^1]);
        Assert.Equal("done", last.RootElement.GetProperty("type").GetString());
        Assert.Equal("Road Trip", last.RootElement.GetProperty("name").GetString());
        Assert.Equal(30, last.RootElement.GetProperty("count").GetInt32());
        Assert.True(last.RootElement.GetProperty("incomplete").GetBoolean());

        foreach (var doc in trackEvents)
            doc.Dispose();
    }

    [Fact]
    public async Task ReadTracksAsync_UsesSpotifyOEmbedFallbackWhenAnonymousPlaylistOmitsName()
    {
        var spotify = new FakePlaylistBackend(SourceIds.Spotify, "Spotify")
        {
            OnAddTracks = (results, url, status, _) =>
            {
                status?.Invoke(StatusLevel.Informational, StatusMarkup.Format($"<b>Spotify</b>   Loading <a href='{url}'>playlist</a>"), -1);
                results.Add(new SongSearchObject
                {
                    Source = SourceIds.Spotify,
                    Id = "7AOkpU5j0tyqohxMTwy2G1",
                    Title = "Intro",
                    Artists = "Alan Walker",
                    Duration = "76",
                });
                status?.Invoke(StatusLevel.Success, StatusMarkup.Format($"<b>Spotify</b>   Loaded <a href='{url}'>playlist</a>"));
                return Task.CompletedTask;
            },
        };

        var oembedCalls = 0;
        using var stderr = new StringWriter();
        var pipeline = new PlaylistPipeline(
            new Dictionary<string, IPlaylistSourceBackend> { [SourceIds.Spotify] = spotify },
            stderr,
            resolveSpotifyTitleAsync: (_, _) =>
            {
                oembedCalls++;
                return Task.FromResult<string?>("Today's Top Hits");
            });

        var target = PlaylistTargetResolver.ResolveUrl("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M").Target!;
        var execution = await pipeline.ReadTracksAsync(target, jsonlWriter: null, CancellationToken.None);

        Assert.Equal(0, execution.ExitCode);
        Assert.Equal(1, oembedCalls);
        Assert.Equal("Today's Top Hits", execution.Response.Name);
        Assert.Single(execution.Response.Tracks);
    }

    [Fact]
    public async Task ReadTracksAsync_HandlesSignInRequiredAndErrorStatuses()
    {
        var spotify = new FakePlaylistBackend(SourceIds.Spotify, "Spotify")
        {
            OnAddTracks = (_, _, _, _) => throw new SourceSignInRequiredException(SourceIds.Spotify, "Private playlist requires sign-in."),
        };
        var deezer = new FakePlaylistBackend(SourceIds.Deezer, "Deezer")
        {
            OnAddTracks = (_, _, status, _) =>
            {
                status?.Invoke(StatusLevel.Error, "Deezer could not read this playlist through its public API. For private playlists, sign in with your ARL in Settings and try again.");
                return Task.CompletedTask;
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new PlaylistPipeline(
            new Dictionary<string, IPlaylistSourceBackend>
            {
                [SourceIds.Spotify] = spotify,
                [SourceIds.Deezer] = deezer,
            },
            stderr);

        var spTarget = PlaylistTargetResolver.ResolveSourceAndId(SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M").Target!;
        var spResult = await pipeline.ReadTracksAsync(spTarget, jsonlWriter: null, CancellationToken.None);
        Assert.Equal(1, spResult.ExitCode);
        Assert.False(spResult.Response.Ok);
        Assert.True(spResult.Response.SignInRequired);
        Assert.Contains("Private playlist", spResult.Response.Error);

        var dzTarget = PlaylistTargetResolver.ResolveSourceAndId(SourceIds.Deezer, "15920055883").Target!;
        var dzResult = await pipeline.ReadTracksAsync(dzTarget, jsonlWriter: null, CancellationToken.None);
        Assert.Equal(1, dzResult.ExitCode);
        Assert.False(dzResult.Response.Ok);
        Assert.True(dzResult.Response.SignInRequired);
        Assert.Contains("ARL", dzResult.Response.Error);
    }

    private sealed class FakePlaylistBackend(string id, string displayName) : IPlaylistSourceBackend
    {
        public string Id { get; } = id;
        public string DisplayName { get; } = displayName;
        public bool SupportsOwnedListing { get; init; } = true;
        public bool HasCredentials { get; init; } = true;
        public string? MissingReason { get; init; }
        public bool ConnectSucceeds { get; init; } = true;
        public bool CanListOwned { get; init; } = true;
        public IReadOnlyList<OwnedPlaylist> Owned { get; init; } = [];
        public Func<CancellationToken, Task<IReadOnlyList<OwnedPlaylist>>>? OnListOwned { get; init; }
        public Func<ICollection<SongSearchObject>, string, UrlStatusUpdateCallback?, CancellationToken, Task>? OnAddTracks { get; init; }
        public int ConnectCalls { get; private set; }

        public Task<(bool HasCredentials, string? MissingReason)> CheckOwnedCredentialsAsync(CancellationToken ct) =>
            Task.FromResult((HasCredentials, MissingReason));

        public Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct)
        {
            ConnectCalls++;
            return Task.FromResult(new SourceConnectOutcome(ConnectSucceeds, ConnectSucceeds ? null : "Connect failed"));
        }

        public Task<bool> CanListOwnedAsync(CancellationToken ct) => Task.FromResult(CanListOwned);

        public Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct) =>
            OnListOwned is not null ? OnListOwned(ct) : Task.FromResult(Owned);

        public Task AddTracksFromUrlAsync(ICollection<SongSearchObject> results, string url, UrlStatusUpdateCallback? status, CancellationToken ct) =>
            OnAddTracks is not null ? OnAddTracks(results, url, status, ct) : Task.CompletedTask;
    }
}
