using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class DownloadInputTests : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "dl-input-" + Guid.NewGuid().ToString("N"));

    public DownloadInputTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ParseDownload_SupportsUrlsFlagsInputFileAndStdinDefault()
    {
        // Existing stdin mode (zero input args) is unchanged.
        var stdinMode = CliArguments.Parse(["download", "--out", _tempDir, "--dry-run"]);
        Assert.True(stdinMode.IsSuccess, stdinMode.Error);
        Assert.False(DownloadInputResolver.HasDirectInput(stdinMode.Options!));
        Assert.False(stdinMode.Options!.ExplicitSources);

        // Positional and --url targets.
        var urlMode = CliArguments.Parse([
            "download",
            "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT",
            "--url", "https://tidal.com/track/12345",
            "--sources", "qobuz,tidal",
            "--out", _tempDir,
        ]);
        Assert.True(urlMode.IsSuccess, urlMode.Error);
        Assert.True(DownloadInputResolver.HasDirectInput(urlMode.Options!));
        Assert.True(urlMode.Options!.ExplicitSources);
        Assert.Equal(
            ["https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT", "https://tidal.com/track/12345"],
            urlMode.Options.DownloadUrls);

        // Track metadata flags (including repeatable --artist).
        var flagMode = CliArguments.Parse([
            "download",
            "--title", "Rush Over Me",
            "--artist", "Seven Lions",
            "--artist", "Illenium",
            "--album", "Single",
            "--isrc", "tcacs1613932",
            "--duration-ms", "235000",
            "--out", _tempDir,
        ]);
        Assert.True(flagMode.IsSuccess, flagMode.Error);
        Assert.True(DownloadInputResolver.HasTrackMetadataFlags(flagMode.Options!));
        var built = DownloadInputResolver.BuildFromMetadataFlags(flagMode.Options!);
        var item = Assert.Single(built.Items);
        Assert.Equal("Rush Over Me", item.Title);
        Assert.Equal(["Seven Lions", "Illenium"], item.Artists);
        Assert.Equal("Single", item.Album);
        Assert.Equal("TCACS1613932", item.Isrc);
        Assert.Equal(235000, item.DurationMs);

        // --input JSON batch file.
        var inputMode = CliArguments.Parse(["download", "--input", "batch.json", "--out", _tempDir]);
        Assert.True(inputMode.IsSuccess, inputMode.Error);
        Assert.Equal("batch.json", inputMode.Options!.InputFile);
        Assert.True(DownloadInputResolver.HasDirectInput(inputMode.Options));
    }

    [Theory]
    [InlineData(new[] { "download", "--artist", "Seven Lions" }, "Provide --title or --isrc")]
    [InlineData(new[] { "download", "--duration-ms", "0", "--title", "Song" }, "Invalid --duration-ms")]
    [InlineData(new[] { "download", "https://tidal.com/track/123", "--out", "--dry-run" }, "requires a value")]
    [InlineData(new[] { "download", "--title", "--dry-run" }, "requires a value")]
    [InlineData(new[] { "config", "set", "subfolders", "true", "--settings", "--help" }, "requires a value")]
    [InlineData(new[] { "download", "--input", "a.json", "https://tidal.com/track/1" }, "only one input mode")]
    [InlineData(new[] { "download", "--input", "a.json", "--title", "Song" }, "only one input mode")]
    [InlineData(new[] { "download", "https://tidal.com/track/1", "--title", "Song" }, "only one input mode")]
    [InlineData(new[] { "download", "--not-a-real-flag" }, "Unknown option")]
    public void ParseDownload_RejectsConflictingOrInvalidOptions(string[] args, string expectedError)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.Contains(expectedError, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT", DownloadUrlKind.Track, SourceIds.Spotify, "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("spotify:track:4cOdK2wGLETKBW3PvgPWqT", DownloadUrlKind.Track, SourceIds.Spotify, "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("https://tidal.com/browse/track/12345678", DownloadUrlKind.Track, SourceIds.Tidal, "12345678")]
    [InlineData("https://open.qobuz.com/track/99887766", DownloadUrlKind.Track, SourceIds.Qobuz, "99887766")]
    [InlineData("https://www.deezer.com/us/track/55443322", DownloadUrlKind.Track, SourceIds.Deezer, "55443322")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", DownloadUrlKind.Track, SourceIds.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", DownloadUrlKind.Playlist, SourceIds.Spotify, "37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://tidal.com/playlist/11111111-2222-3333-4444-555555555555/u", DownloadUrlKind.Playlist, SourceIds.Tidal, "11111111-2222-3333-4444-555555555555")]
    [InlineData("https://www.youtube.com/playlist?list=PL1234567890", DownloadUrlKind.Playlist, SourceIds.YouTube, "PL1234567890")]
    [InlineData("https://open.spotify.com/album/4aawyAB9vmqN3uQ7FjRGTy", DownloadUrlKind.Album, SourceIds.Spotify, "4aawyAB9vmqN3uQ7FjRGTy")]
    [InlineData("spotify:album:4aawyAB9vmqN3uQ7FjRGTy", DownloadUrlKind.Album, SourceIds.Spotify, "4aawyAB9vmqN3uQ7FjRGTy")]
    [InlineData("https://tidal.com/album/98765432/u", DownloadUrlKind.Album, SourceIds.Tidal, "98765432")]
    [InlineData("https://www.deezer.com/en/album/11223344", DownloadUrlKind.Album, SourceIds.Deezer, "11223344")]
    [InlineData("https://open.qobuz.com/album/0060255734077", DownloadUrlKind.Album, SourceIds.Qobuz, "0060255734077")]
    [InlineData("https://www.qobuz.com/album/random-access-memories/0060255734077", DownloadUrlKind.Album, SourceIds.Qobuz, "0060255734077")]
    [InlineData("https://www.qobuz.com/us-en/album/random-access-memories/0060255734077", DownloadUrlKind.Album, SourceIds.Qobuz, "0060255734077")]
    public void TryParseUrl_ClassifiesTracksAlbumsAndPlaylists(
        string url,
        DownloadUrlKind expectedKind,
        string expectedSource,
        string expectedId)
    {
        Assert.True(DownloadInputResolver.TryParseUrl(url, out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal(expectedKind, parsed!.Kind);
        Assert.Equal(expectedSource, parsed.SourceId);
        Assert.Equal(expectedId, parsed.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("https://example.com/track/123")]
    [InlineData("https://www.qobuz.com/us-en/album/random-access-memories-daft-punk")]
    [InlineData("https://user:pass@open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT")]
    public void TryParseUrl_RejectsUnsupportedOrUnsafeUrls(string url)
    {
        Assert.False(DownloadInputResolver.TryParseUrl(url, out var parsed, out var error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task LoadFromInputFileAsync_ParsesValidBatchAndRejectsMissing()
    {
        var batchPath = Path.Combine(_tempDir, "batch.json");
        await File.WriteAllTextAsync(batchPath, """
            {
              "protocolVersion": 1,
              "items": [
                { "id": 7, "title": "Track Seven", "artists": ["Artist A"], "isrc": "USAAA0000001" }
              ]
            }
            """);

        var payload = await DownloadInputResolver.LoadFromInputFileAsync(batchPath, CancellationToken.None);
        var item = Assert.Single(payload.Items);
        Assert.Equal(7, item.Id);
        Assert.Equal("Track Seven", item.Title);
        Assert.Equal("USAAA0000001", item.Isrc);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            DownloadInputResolver.LoadFromInputFileAsync(Path.Combine(_tempDir, "missing.json"), CancellationToken.None));

        var emptyPath = Path.Combine(_tempDir, "empty.json");
        await File.WriteAllTextAsync(emptyPath, "   ");
        var emptyEx = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DownloadInputResolver.LoadFromInputFileAsync(emptyPath, CancellationToken.None));
        Assert.Contains("Input JSON payload is empty", emptyEx.Message);
        Assert.DoesNotContain("Stdin", emptyEx.Message);
    }

    [Fact]
    public async Task ExpandUrlsAsync_CombinesTrackAlbumAndPlaylistUrls()
    {
        var stubBackend = new StubLinkBackend(
            SourceIds.Deezer,
            "Deezer",
            new Dictionary<string, IReadOnlyList<SongSearchObject>>(StringComparer.OrdinalIgnoreCase)
            {
                ["https://www.deezer.com/album/112233"] =
                [
                    new SongSearchObject { Source = SourceIds.Deezer, Id = "101", Title = "Album Track 1", Artists = "Artist One", AlbumName = "The Album", Isrc = "FRAAA1100001" },
                    new SongSearchObject { Source = SourceIds.Deezer, Id = "102", Title = "Album Track 2", Artists = "Artist One", AlbumName = "The Album", Isrc = "FRAAA1100002" },
                ],
                ["https://www.deezer.com/playlist/445566"] =
                [
                    new SongSearchObject { Source = SourceIds.Deezer, Id = "201", Title = "Playlist Track 1", Artists = "Artist Two", AlbumName = "Mix", Isrc = "FRAAA2200001" },
                ],
            });

        var backends = new Dictionary<string, IPlaylistSourceBackend>(StringComparer.OrdinalIgnoreCase)
        {
            [SourceIds.Deezer] = stubBackend,
        };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var protocol = new ProtocolWriter(stdout);
        var playlistPipeline = new PlaylistPipeline(backends, stderr);

        Assert.True(DownloadInputResolver.TryParseUrl("https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT", out var trackUrl, out _));
        Assert.True(DownloadInputResolver.TryParseUrl("https://www.deezer.com/album/112233", out var albumUrl, out _));
        Assert.True(DownloadInputResolver.TryParseUrl("https://www.deezer.com/playlist/445566", out var playlistUrl, out _));

        var (payload, error) = await DownloadInputResolver.ExpandUrlsAsync(
            [trackUrl!, albumUrl!, playlistUrl!],
            backends,
            playlistPipeline,
            protocol,
            stderr,
            CancellationToken.None);

        Assert.Null(error);
        Assert.NotNull(payload);
        Assert.Equal(4, payload!.Items.Count);

        Assert.Equal("4cOdK2wGLETKBW3PvgPWqT", payload.Items[0].SpotifyId);
        Assert.Null(payload.Items[0].MetadataUrl);
        Assert.Equal("Album Track 1", payload.Items[1].Title);
        Assert.Equal("101", payload.Items[1].DeezerId);
        Assert.Null(payload.Items[1].MetadataUrl);
        Assert.Equal("Album Track 2", payload.Items[2].Title);
        Assert.Equal("Playlist Track 1", payload.Items[3].Title);
        Assert.Equal("201", payload.Items[3].DeezerId);

        // Empty playlist returns an error instead of silently succeeding with 0 tracks.
        Assert.True(DownloadInputResolver.TryParseUrl("https://www.deezer.com/playlist/999999", out var emptyPl, out _));
        var (emptyPayload, emptyErr) = await DownloadInputResolver.ExpandUrlsAsync(
            [emptyPl!],
            backends,
            playlistPipeline,
            protocol,
            stderr,
            CancellationToken.None);
        Assert.Null(emptyPayload);
        Assert.Contains("No tracks found", emptyErr);

        // HTML StatusMarkup in album error callbacks is stripped to plain text.
        var htmlErrBackend = new StubLinkBackend(
            SourceIds.Qobuz,
            "Qobuz",
            new Dictionary<string, IReadOnlyList<SongSearchObject>>(),
            errorStatusMarkup: "<b>Qobuz</b>   Album &amp; tracks unavailable.");
        var errBackends = new Dictionary<string, IPlaylistSourceBackend>(StringComparer.OrdinalIgnoreCase)
        {
            [SourceIds.Qobuz] = htmlErrBackend,
        };
        Assert.True(DownloadInputResolver.TryParseUrl("https://open.qobuz.com/album/0060255734077", out var errAlbum, out _));
        var (errPayload, errMsg) = await DownloadInputResolver.ExpandUrlsAsync(
            [errAlbum!],
            errBackends,
            new PlaylistPipeline(errBackends, stderr),
            protocol,
            stderr,
            CancellationToken.None);
        Assert.Null(errPayload);
        Assert.Equal("Qobuz Album & tracks unavailable.", errMsg);
    }

    [Fact]
    public void ResolveEffectiveSources_SelectsYoutubeForYoutubeOnlyAndAppendsForMixed()
    {
        Assert.True(DownloadInputResolver.TryParseUrl("https://youtu.be/dQw4w9WgXcQ", out var ytUrl, out _));
        Assert.True(DownloadInputResolver.TryParseUrl("https://tidal.com/track/12345", out var tidalUrl, out _));

        var ytOnlyOpts = CliArguments.Parse(["download", "https://youtu.be/dQw4w9WgXcQ"]).Options!;
        var resolvedYtOnly = DownloadInputResolver.ResolveEffectiveSources(ytOnlyOpts, [ytUrl!]);
        Assert.Equal([SourceIds.YouTube], resolvedYtOnly);

        var mixedOpts = CliArguments.Parse(["download", "https://tidal.com/track/12345", "https://youtu.be/dQw4w9WgXcQ"]).Options!;
        var resolvedMixed = DownloadInputResolver.ResolveEffectiveSources(mixedOpts, [tidalUrl!, ytUrl!]);
        Assert.Contains(SourceIds.YouTube, resolvedMixed);
        Assert.Contains(SourceIds.Qobuz, resolvedMixed);

        var explicitOpts = CliArguments.Parse(["download", "https://youtu.be/dQw4w9WgXcQ", "--sources", "qobuz,tidal"]).Options!;
        var resolvedExplicit = DownloadInputResolver.ResolveEffectiveSources(explicitOpts, [ytUrl!]);
        Assert.DoesNotContain(SourceIds.YouTube, resolvedExplicit);
    }

    [Fact]
    public async Task EndToEnd_DownloadInputFileAndUnsupportedUrlWorkWithoutStdin()
    {
        var settingsFile = Path.Combine(_tempDir, "empty-settings.json");
        await File.WriteAllTextAsync(settingsFile, "{}");

        var batchFile = Path.Combine(_tempDir, "batch.json");
        await File.WriteAllTextAsync(batchFile, """
            {
              "protocolVersion": 1,
              "items": [
                { "id": 10, "title": "Already Owned", "artists": ["Test"], "owned": true }
              ]
            }
            """);

        // --input executes without reading stdin at all.
        var (exitCode, stdoutBytes, _) = await RunCliAsync([
            "download",
            "--input", batchFile,
            "--sources", "youtube",
            "--quality", "mp3",
            "--dry-run",
            "--out", _tempDir,
            "--settings", settingsFile,
        ]);
        Assert.Equal(0, exitCode);
        var lines = StrictUtf8NoBom.GetString(stdoutBytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains(lines, l => l.Contains("\"type\":\"done\"") && l.Contains("\"id\":10"));

        // Unsupported URL fails fast with exit code 2 and a run-error JSONL event.
        var (badExit, badStdout, _) = await RunCliAsync([
            "download",
            "https://example.com/not-a-music-link",
            "--settings", settingsFile,
        ]);
        Assert.Equal(2, badExit);
        var badText = StrictUtf8NoBom.GetString(badStdout);
        Assert.Contains("\"type\":\"error\"", badText);
        Assert.Contains("Unsupported URL", badText);

        // Direct YouTube URL with explicit non-YouTube --sources fails fast with exit code 2.
        var (ytMismatchExit, ytMismatchStdout, _) = await RunCliAsync([
            "download",
            "https://youtu.be/dQw4w9WgXcQ",
            "--sources", "qobuz,tidal",
            "--settings", settingsFile,
        ]);
        Assert.Equal(2, ytMismatchExit);
        Assert.Contains("excludes youtube", StrictUtf8NoBom.GetString(ytMismatchStdout), StringComparison.OrdinalIgnoreCase);

        // Stdin/JSON deserialized youtubeId-only item never sets IsDirectCliUrl.
        var parsedJsonBatch = DownloadBatchPayload.Parse("""{"items":[{"id":1,"youtubeId":"dQw4w9WgXcQ","isDirectCliUrl":true}]}""");
        Assert.False(Assert.Single(parsedJsonBatch.Items).IsDirectCliUrl);

        // --out expands '~' home shorthand and Unix UTF-8 byte budget caps long CJK filenames while preserving [ISRC].
        var expandedOut = await TrackPathBuilder.ResolveOutputDirectoryAsync("~/Music", null, Settings.CliSettingsService.CreateInMemory());
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music"), expandedOut);

        var longCjk = new string('音', 90) + " [USAAA1234567]";
        var truncatedCjk = TrackPathBuilder.TruncateWithPreservedIsrc(longCjk, 200, useUtf8Bytes: true);
        Assert.True(Encoding.UTF8.GetByteCount(truncatedCjk) <= 200);
        Assert.EndsWith(" [USAAA1234567]", truncatedCjk);
    }

    private static async Task<(int ExitCode, byte[] StdoutBytes, byte[] StderrBytes)> RunCliAsync(string[] args)
    {
        var startInfo = new ProcessStartInfo(TestPlatform.ResolveCliExecutable())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        foreach (var name in startInfo.Environment.Keys.Where(k => k.StartsWith("FLUENTDL_", StringComparison.OrdinalIgnoreCase)).ToList())
            startInfo.Environment.Remove(name);

        using var proc = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start fluentdl-cli.");
        using var stdoutMs = new MemoryStream();
        using var stderrMs = new MemoryStream();
        await Task.WhenAll(
            proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs),
            proc.StandardError.BaseStream.CopyToAsync(stderrMs),
            proc.WaitForExitAsync());
        return (proc.ExitCode, stdoutMs.ToArray(), stderrMs.ToArray());
    }

    private sealed class StubLinkBackend(
        string id,
        string displayName,
        IReadOnlyDictionary<string, IReadOnlyList<SongSearchObject>> tracksByUrl,
        string? errorStatusMarkup = null) : IPlaylistSourceBackend
    {
        public string Id => id;
        public string DisplayName => displayName;
        public bool SupportsOwnedListing => false;

        public Task<(bool HasCredentials, string? MissingReason)> CheckOwnedCredentialsAsync(CancellationToken ct) =>
            Task.FromResult((false, (string?)"stub"));

        public Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct) =>
            Task.FromResult(new SourceConnectOutcome(true));

        public Task<bool> CanListOwnedAsync(CancellationToken ct) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OwnedPlaylist>>([]);

        public Task AddTracksFromUrlAsync(
            ICollection<SongSearchObject> results,
            string url,
            UrlStatusUpdateCallback? status,
            CancellationToken ct)
        {
            if (errorStatusMarkup is not null)
            {
                status?.Invoke(StatusLevel.Error, errorStatusMarkup);
                return Task.CompletedTask;
            }
            if (tracksByUrl.TryGetValue(url, out var songs))
            {
                foreach (var s in songs)
                    results.Add(s);
            }
            return Task.CompletedTask;
        }
    }
}
