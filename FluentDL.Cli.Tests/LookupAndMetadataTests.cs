using FluentDL.Cli;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class LookupAndMetadataTests
{
    [Fact]
    public void CliArguments_ParsesSearchWithPositionalStructuredAndEndOfOptions()
    {
        var positional = CliArguments.Parse(["search", "劉若英", "後來", "--sources", "deezer,youtube", "--limit", "5"]);
        Assert.True(positional.IsSuccess, positional.Error);
        Assert.Equal(CliCommandKind.Search, positional.Options!.Command);
        Assert.Equal("劉若英 後來", positional.Options.Query);
        Assert.Equal([SourceIds.Deezer, SourceIds.YouTube], positional.Options.Sources);
        Assert.Equal(5, positional.Options.Limit);

        var dashQuery = CliArguments.Parse(["search", "--sources", "youtube", "--", "-M-"]);
        Assert.True(dashQuery.IsSuccess, dashQuery.Error);
        Assert.Equal("-M-", dashQuery.Options!.Query);

        var structured = CliArguments.Parse(["search", "--title", "後來", "--artist", "劉若英", "--album", "我等你", "--sources", "spotify,deezer"]);
        Assert.True(structured.IsSuccess, structured.Error);
        Assert.Equal("後來", structured.Options!.Title);
        Assert.Equal("劉若英", structured.Options.Artist);
        Assert.Equal("我等你", structured.Options.Album);
        Assert.Equal([SourceIds.Spotify, SourceIds.Deezer], structured.Options.Sources);

        Assert.False(CliArguments.Parse(["search"]).IsSuccess);
        Assert.False(CliArguments.Parse(["search", "test", "--limit", "0"]).IsSuccess);
        Assert.False(CliArguments.Parse(["search", "test", "--limit", "51"]).IsSuccess);
    }

    [Fact]
    public void CliArguments_ParsesMatchAndTagFromInput()
    {
        var match = CliArguments.Parse(["match", "--title", "後來", "--artist", "Rene Liu", "--isrc", "TWA459962502", "--duration-ms", "341000", "--sources", "deezer,youtube", "--strict-isrc"]);
        Assert.True(match.IsSuccess, match.Error);
        Assert.Equal(CliCommandKind.Match, match.Options!.Command);
        Assert.Equal("後來", match.Options.Title);
        Assert.Equal("Rene Liu", match.Options.Artist);
        Assert.Equal("TWA459962502", match.Options.Isrc);
        Assert.Equal(341000, match.Options.DurationMs);
        Assert.True(match.Options.StrictIsrc);
        Assert.Equal([SourceIds.Deezer, SourceIds.YouTube], match.Options.Sources);

        var download = CliArguments.Parse(["download", "--sources", "youtube", "--tag-from-input", "--allow-lossy"]);
        Assert.True(download.IsSuccess, download.Error);
        Assert.True(download.Options!.TagFromInput);
    }

    [Fact]
    public void MatchBatchRequest_ParsesSingleObjectItemsTracksAndArray()
    {
        var single = MatchBatchRequest.Parse("""{"title":"後來","artist":"Rene Liu","isrc":"TWA459962502"}""");
        Assert.Single(single.Items);
        Assert.Equal(["Rene Liu"], single.Items[0].EffectiveArtists());

        var wrapped = MatchBatchRequest.Parse("""{"items":[{"id":28,"title":"後來","artists":["Rene Liu"]}]}""");
        Assert.Single(wrapped.Items);
        Assert.Equal(28, wrapped.Items[0].Id);

        var tracks = MatchBatchRequest.Parse("""{"tracks":[{"title":"A","artists":["B"]},{"title":"C","artists":["D"]}]}""");
        Assert.Equal(2, tracks.Items.Count);

        var array = MatchBatchRequest.Parse("""[{"title":"A","artists":["B"]}]""");
        Assert.Single(array.Items);
    }

    [Theory]
    [InlineData("https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT?si=abc", SourceIds.Spotify, "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("https://open.spotify.com/intl-zh/track/4cOdK2wGLETKBW3PvgPWqT", SourceIds.Spotify, "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("spotify:track:4cOdK2wGLETKBW3PvgPWqT", SourceIds.Spotify, "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("https://tidal.com/browse/track/12345678", SourceIds.Tidal, "12345678")]
    [InlineData("https://tidal.com/track/12345678/u", SourceIds.Tidal, "12345678")]
    [InlineData("https://listen.tidal.com/track/87654321", SourceIds.Tidal, "87654321")]
    [InlineData("https://www.deezer.com/us/track/99887766", SourceIds.Deezer, "99887766")]
    [InlineData("https://open.qobuz.com/track/55443322", SourceIds.Qobuz, "55443322")]
    [InlineData("https://www.youtube.com/watch?v=LA6NautJv98&list=PL123", SourceIds.YouTube, "LA6NautJv98")]
    [InlineData("https://youtu.be/XT8JUAPQ7P0", SourceIds.YouTube, "XT8JUAPQ7P0")]
    [InlineData("https://www.youtube.com/shorts/LA6NautJv98", SourceIds.YouTube, "LA6NautJv98")]
    [InlineData("https://www.youtube.com/embed/XT8JUAPQ7P0", SourceIds.YouTube, "XT8JUAPQ7P0")]
    [InlineData("https://www.youtube.com/live/tTotj760NCA", SourceIds.YouTube, "tTotj760NCA")]
    public void SourceCatalog_TryParseTrackLink_ParsesSupportedTrackUrls(string url, string expectedSource, string expectedId)
    {
        Assert.True(SourceCatalog.TryParseTrackLink(url, out var source, out var id));
        Assert.Equal(expectedSource, source);
        Assert.Equal(expectedId, id);
    }

    [Theory]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/user/track/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://www.deezer.com/us/track/not-a-number")]
    [InlineData("https://youtu.be/playlist?list=PL123")]
    [InlineData("https://youtu.be/watch?v=LA6NautJv98")]
    [InlineData("https://www.youtube.com/playlist?list=PL123&v=LA6NautJv98")]
    [InlineData("https://example.com/track/123")]
    [InlineData("not a url")]
    public void SourceCatalog_TryParseTrackLink_RejectsUnsupportedUrls(string url)
    {
        Assert.False(SourceCatalog.TryParseTrackLink(url, out _, out _));
    }

    [Fact]
    public void WebDownloads_HostAndImageValidatorsBlockPrivateMappedIpv6UlaAndNonImages()
    {
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("localhost"));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("[::ffff:169.254.169.254]"));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("[::ffff:10.0.0.1]"));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("[fd00::1]"));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("0.1.2.3"));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("100.64.0.1"));
        Assert.False(FluentDL.Core.Helpers.WebDownloads.IsDisallowedRemoteHost("1.1.1.1"));

        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsSupportedCoverImageBytes([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.True(FluentDL.Core.Helpers.WebDownloads.IsSupportedCoverImageBytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.False(FluentDL.Core.Helpers.WebDownloads.IsSupportedCoverImageBytes("<svg></svg>"u8.ToArray()));
    }

    [Fact]
    public void FallbackMetadataTagger_ShouldOverrideMetadata_IgnoresInvalidMetadataUrlOnOfficialSources()
    {
        var diagnostics = new StringWriter();
        var tagger = new FallbackMetadataTagger(serviceProvider: null, diagnostics);

        // Unparseable metadataUrl on Qobuz must NOT trigger override or retag from TidalId.
        var badUrlItem = new DownloadTrackItem
        {
            Id = 1,
            Title = "Song",
            Artists = ["Artist"],
            TidalId = "12345",
            MetadataUrl = "https://www.youtube.com/watch?v=LA6NautJv98",
        };
        Assert.False(tagger.ShouldOverrideMetadata(SourceIds.Qobuz, badUrlItem, forceInputMetadata: false));
        Assert.Contains("Ignoring unrecognized metadataUrl", diagnostics.ToString());

        // Valid Spotify metadataUrl overrides even on Qobuz; YouTube with input metadata always overrides.
        var validUrlItem = badUrlItem with { MetadataUrl = "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT" };
        Assert.True(tagger.ShouldOverrideMetadata(SourceIds.Qobuz, validUrlItem, forceInputMetadata: false));
        Assert.True(tagger.ShouldOverrideMetadata(SourceIds.YouTube, new DownloadTrackItem { Title = "Song", Artists = ["Artist"] }, forceInputMetadata: false));
        Assert.False(tagger.ShouldOverrideMetadata(SourceIds.YouTube, new DownloadTrackItem { YoutubeId = "LA6NautJv98" }, forceInputMetadata: false));
    }

    [Fact]
    public void FallbackMetadataTagger_BuildPathTrack_FillsCatalogGapsWithoutBreakingEmptyTitleFallback()
    {
        var downloaded = new SongSearchObject
        {
            Id = "LA6NautJv98",
            Source = SourceIds.YouTube,
            Title = "Later",
            Artists = "劉若英",
            AlbumName = "我等你",
            Duration = "342",
        };
        var catalog = new SongSearchObject
        {
            Id = "2wzXhxWPX0aODraKNXoJYY",
            Source = SourceIds.Spotify,
            Title = "",
            Artists = "Rene Liu",
            AlbumName = "我等你",
            Isrc = "TWA459962502",
            TrackPosition = "2",
        };
        var item = new DownloadTrackItem
        {
            Title = "",
            Artists = ["Rene Liu"],
            Isrc = "twa459962502",
        };

        var result = FallbackMetadataTagger.BuildPathTrack(item, downloaded, catalog);
        Assert.Equal("Later", result.Title); // Falls through empty catalog + empty item title to downloaded title.
        Assert.Equal("TWA459962502", result.Isrc);
        Assert.Equal("2", result.TrackPosition);
    }

    [Fact]
    public void DownloadPipeline_FindExistingAudioFile_DetectsAnyKnownAudioExtensionAndIsYoutubeFallbackHandlesNonAudioSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hydrate-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var basePath = Path.Combine(tempDir, "1. Artist - Song");
            var mp3Path = basePath + ".mp3";
            File.WriteAllBytes(mp3Path, [1, 2, 3]);

            Assert.Equal(mp3Path, DownloadPipeline.FindExistingAudioFile(basePath));
            Assert.False(DownloadPipeline.IsYoutubeFallbackFile(mp3Path));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LookupPipeline_MatchQueriesEverySourceAndMapsNotReportedToUnverified()
    {
        var deezer = new FakeLookupBackend(SourceIds.Deezer, "Deezer")
        {
            EquivalentResult = new MatchResult(new SongSearchObject
            {
                Id = "dz1",
                Source = SourceIds.Deezer,
                Title = "Save Your Tears (Remix)",
                Artists = "The Weeknd, Ariana Grande",
                Duration = "191",
                Isrc = "USUG12101839",
            }, MatchKind.Exact),
        };
        var youtube = new FakeLookupBackend(SourceIds.YouTube, "YouTube")
        {
            EquivalentResult = new MatchResult(new SongSearchObject
            {
                Id = "yt123456789",
                Source = SourceIds.YouTube,
                Title = "Save Your Tears Remix",
                Artists = "The Weeknd",
                Duration = "193",
            }, MatchKind.NotReported),
        };
        var qobuz = new FakeLookupBackend(SourceIds.Qobuz, "Qobuz") { Connected = false, ConnectMessage = "Not signed in" };

        var pipeline = new LookupPipeline([qobuz, deezer, youtube], TextWriter.Null);
        var response = await pipeline.MatchAsync(
            new MatchBatchRequest
            {
                Items =
                [
                    new MatchTrackInput
                    {
                        Id = 27,
                        Title = "Save Your Tears (Remix)",
                        Artists = ["The Weeknd", "Ariana Grande"],
                        Isrc = "USUG12101839",
                        DurationMs = 191000,
                    },
                ],
            },
            strictIsrc: false,
            settingsHint: null,
            CancellationToken.None);

        Assert.True(response.Ok);
        var item = Assert.Single(response.Items);
        Assert.Equal(3, item.Matches.Count);

        Assert.Equal("skipped", item.Matches[0].MatchKind);
        Assert.False(item.Matches[0].Connected);

        Assert.Equal("exact", item.Matches[1].MatchKind);
        Assert.Equal("equivalent", item.Matches[1].MatchedBy);
        Assert.Equal(0, item.Matches[1].DurationDeltaMs);
        Assert.Equal("https://www.deezer.com/track/dz1", item.Matches[1].Track!.Url);

        Assert.Equal("unverified", item.Matches[2].MatchKind);
        Assert.Equal(2000, item.Matches[2].DurationDeltaMs);
        Assert.Equal("https://www.youtube.com/watch?v=yt123456789", item.Matches[2].Track!.Url);
    }

    [Fact]
    public async Task LookupPipeline_SearchDedupesAndRespectsLimit()
    {
        var youtube = new FakeLookupBackend(SourceIds.YouTube, "YouTube")
        {
            SearchResults =
            [
                new SongSearchObject { Id = "v1", Source = SourceIds.YouTube, Title = "Later", Artists = "劉若英", Duration = "341" },
                new SongSearchObject { Id = "v1", Source = SourceIds.YouTube, Title = "Later", Artists = "劉若英", Duration = "341" },
                new SongSearchObject { Id = "v2", Source = SourceIds.YouTube, Title = "後來", Artists = "劉若英", Duration = "341" },
                new SongSearchObject { Id = "v3", Source = SourceIds.YouTube, Title = "後來 Live", Artists = "劉若英", Duration = "360" },
            ],
        };

        var pipeline = new LookupPipeline([youtube], TextWriter.Null);
        var response = await pipeline.SearchAsync("劉若英 後來", null, null, null, limit: 2, settingsHint: null, CancellationToken.None);

        Assert.True(response.Ok);
        var report = Assert.Single(response.Sources);
        Assert.Equal(2, report.Count);
        Assert.Equal(["v1", "v2"], report.Results.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task DownloadPipeline_ResolvesMetadataUrlOnlyItemsAndUsesPinnedYoutubeIdWithCleanFilename()
    {
        var ytBackend = new FakeDownloadYoutubeBackend();
        var tagger = new FakeOverrideTagger
        {
            CatalogTrack = new SongSearchObject
            {
                Id = "7mP4bBFQgt6B3sJfqkIzt2",
                Source = SourceIds.Spotify,
                Title = "夜空中最亮的星",
                Artists = "逃跑计划EscapePlan",
                AlbumName = "世界",
                Isrc = "CNZ502001755",
                TrackPosition = "7",
                Duration = "252",
            },
        };
        var settings = new InMemorySettingsService();
        var output = new StringWriter();
        var protocol = new ProtocolWriter(output);

        var pipeline = new DownloadPipeline(
            [ytBackend],
            settings,
            protocol,
            TextWriter.Null,
            verifyDownloadedFileExists: false,
            metadataTagger: tagger);

        // Pass ONLY metadataUrl + youtubeId (no manual title/artist/ISRC!)
        var payload = new DownloadBatchPayload
        {
            Items =
            [
                new DownloadTrackItem
                {
                    Id = 25,
                    YoutubeId = "XT8JUAPQ7P0",
                    MetadataUrl = "https://open.spotify.com/track/7mP4bBFQgt6B3sJfqkIzt2",
                },
            ],
        };

        var options = new CliOptions(
            Command: CliCommandKind.Download,
            Sources: [SourceIds.YouTube],
            Quality: CliQuality.Lossless,
            OutputDirectory: @"C:\Music",
            SettingsPath: null,
            RemoveDone: false,
            StrictIsrc: false,
            DryRun: false,
            AllowLossy: true);

        var exit = await pipeline.ExecuteAsync(payload, options, @"C:\Music", null, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("XT8JUAPQ7P0", ytBackend.ResolvedNativeId);
        Assert.Equal(1, tagger.CatalogResolveCalls); // Resolved once and cached.
        Assert.False(ytBackend.WriteTagsCalled);
        Assert.True(tagger.WriteTagsCalled);
        Assert.Contains("7. 逃跑计划EscapePlan - 夜空中最亮的星 [CNZ502001755]", ytBackend.DownloadedPathWithoutExt);
    }

    private sealed class FakeLookupBackend(string id, string displayName) : ILookupBackend
    {
        public string Id => id;
        public string DisplayName => displayName;
        public bool Connected { get; init; } = true;
        public string? ConnectMessage { get; init; }
        public IReadOnlyList<SongSearchObject> SearchResults { get; init; } = [];
        public MatchResult EquivalentResult { get; init; } = new(null, MatchKind.NotFound);

        public Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct) =>
            Task.FromResult(new SourceConnectOutcome(Connected, ConnectMessage));

        public Task<IReadOnlyList<SongSearchObject>> SearchAsync(string? query, AdvancedQuery? advanced, int limit, CancellationToken ct) =>
            Task.FromResult(SearchResults);

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            Task.FromResult<SongSearchObject?>(null);

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            Task.FromResult(EquivalentResult);
    }

    private sealed class FakeDownloadYoutubeBackend : ISourceBackend
    {
        public string Id => SourceIds.YouTube;
        public string DisplayName => "YouTube";
        public string? ResolvedNativeId { get; private set; }
        public string? DownloadedPathWithoutExt { get; private set; }
        public bool WriteTagsCalled { get; private set; }

        public Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct) =>
            Task.FromResult(new SourceConnectOutcome(true));

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct)
        {
            ResolvedNativeId = nativeId;
            return Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = nativeId,
                Source = SourceIds.YouTube,
                Title = "ABChinese - dirty youtube title",
                Artists = "ABChinese",
                Duration = "252",
            });
        }

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            Task.FromResult(new MatchResult(null, MatchKind.NotFound));

        public Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct) =>
            Task.FromResult(track);

        public Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            DownloadedPathWithoutExt = pathWithoutExtension;
            return Task.FromResult(pathWithoutExtension + ".flac");
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct)
        {
            WriteTagsCalled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOverrideTagger : ITrackMetadataTagger
    {
        public SongSearchObject? CatalogTrack { get; init; }
        public int CatalogResolveCalls { get; private set; }
        public bool WriteTagsCalled { get; private set; }

        public bool ShouldOverrideMetadata(string backendId, DownloadTrackItem item, bool forceInputMetadata) =>
            backendId == SourceIds.YouTube;

        public Task<SongSearchObject?> ResolveCatalogTrackAsync(DownloadTrackItem item, CancellationToken ct)
        {
            CatalogResolveCalls++;
            return Task.FromResult(CatalogTrack);
        }

        public Task<ResolvedMetadataOverride> ResolveMetadataAsync(
            DownloadTrackItem item,
            SongSearchObject downloadedTrack,
            SongSearchObject? preResolvedCatalogTrack,
            bool catalogTrackChecked,
            CancellationToken ct)
        {
            var catalog = catalogTrackChecked ? preResolvedCatalogTrack : CatalogTrack;
            var pathTrack = FallbackMetadataTagger.BuildPathTrack(item, downloadedTrack, catalog);
            return Task.FromResult(new ResolvedMetadataOverride(pathTrack, catalog?.Source, catalog));
        }

        public Task<bool> TryWriteTagsAsync(
            string filePath,
            DownloadTrackItem item,
            SongSearchObject downloadedTrack,
            ResolvedMetadataOverride resolved,
            CancellationToken ct)
        {
            WriteTagsCalled = true;
            return Task.FromResult(true);
        }
    }

    private sealed class InMemorySettingsService : ILocalSettingsService
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);

        public Task<T?> ReadSettingAsync<T>(string key)
        {
            if (_values.TryGetValue(key, out var val) && val is T typed)
                return Task.FromResult<T?>(typed);
            return Task.FromResult(default(T?));
        }

        public Task SaveSettingAsync<T>(string key, T value)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task<string> ExportSettingsAsync() => Task.FromResult("{}");
        public Task<string?> ImportSettingsAsync(string json) => Task.FromResult<string?>(null);
        public Task ClearSettings() { _values.Clear(); return Task.CompletedTask; }
    }
}
