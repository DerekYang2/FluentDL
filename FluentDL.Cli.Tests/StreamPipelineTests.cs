using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentDL.Cli;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class StreamPipelineTests : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "stream-" + Guid.NewGuid().ToString("N"));

    public StreamPipelineTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static CliOptions MakeStreamOptions(
        IReadOnlyList<string>? sources = null,
        CliQuality quality = CliQuality.Lossless,
        bool allowLossy = false,
        bool preferYtdlp = false,
        string? ytdlpPath = null,
        bool strictIsrc = false) =>
        new(
            Command: CliCommandKind.Stream,
            Sources: sources ?? CliArguments.DefaultStreamSources,
            Quality: quality,
            OutputDirectory: null,
            SettingsPath: null,
            RemoveDone: false,
            StrictIsrc: strictIsrc,
            DryRun: false,
            AllowLossy: allowLossy,
            IncludeOwned: false,
            PreferYtdlp: preferYtdlp,
            YtdlpPath: ytdlpPath);

    /// <summary>
    /// Builds a minimal syntactically valid FLAC file (fLaC magic + 34-byte STREAMINFO metadata block + audio bytes)
    /// so TagLibSharp reads real SampleRate, BitDepth, and Codec.
    /// </summary>
    private static byte[] BuildMinimalFlacBytes(int sampleRate = 44100, int channels = 2, int bitsPerSample = 16, long totalSamples = 44100 * 10)
    {
        var bytes = new byte[4 + 4 + 34 + 64];
        // "fLaC"
        bytes[0] = (byte)'f';
        bytes[1] = (byte)'L';
        bytes[2] = (byte)'a';
        bytes[3] = (byte)'C';
        // Metadata block header: last block (0x80) | STREAMINFO (0), length = 34 (0x000022)
        bytes[4] = 0x80;
        bytes[5] = 0x00;
        bytes[6] = 0x00;
        bytes[7] = 34;
        // Min/max block size (4096)
        bytes[8] = 0x10; bytes[9] = 0x00;
        bytes[10] = 0x10; bytes[11] = 0x00;
        // Min/max frame size (0)
        // Bytes 18..25: 20 bits sampleRate | 3 bits (channels-1) | 5 bits (bitsPerSample-1) | 36 bits totalSamples
        ulong packed =
            ((ulong)(sampleRate & 0xFFFFF) << 44)
            | ((ulong)((channels - 1) & 0x7) << 41)
            | ((ulong)((bitsPerSample - 1) & 0x1F) << 36)
            | ((ulong)totalSamples & 0xFFFFFFFFFUL);
        for (var i = 0; i < 8; i++)
            bytes[18 + i] = (byte)((packed >> (56 - i * 8)) & 0xFF);

        return bytes;
    }

    // -------------------------------------------------------------------------
    // CLI argument parsing tests
    // -------------------------------------------------------------------------

    [Fact]
    public void StreamArgs_DefaultsToTidalDeezerQobuzLossless()
    {
        var result = CliArguments.Parse(["stream"]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal(CliCommandKind.Stream, opt.Command);
        Assert.Equal([SourceIds.Tidal, SourceIds.Deezer, SourceIds.Qobuz], opt.Sources);
        Assert.Equal(CliQuality.Lossless, opt.Quality);
        Assert.False(opt.AllowLossy);
        Assert.False(opt.PreferYtdlp);
        Assert.Null(opt.YtdlpPath);
        Assert.Null(opt.SettingsPath);
        Assert.False(opt.StrictIsrc);
    }

    [Fact]
    public void StreamArgs_PreferYtdlpWithoutExplicitSources_DefaultsToYoutube()
    {
        var result = CliArguments.Parse(["stream", "--prefer-ytdlp"]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal(CliCommandKind.Stream, opt.Command);
        Assert.Equal([SourceIds.YouTube], opt.Sources);
        Assert.True(opt.PreferYtdlp);
    }

    [Fact]
    public void StreamArgs_ParsesAllFlagsAndEqualsSyntax()
    {
        var result = CliArguments.Parse([
            "stream",
            "--sources", "qobuz,tidal,youtube,qobuz",
            "--quality=mp3",
            "--allow-lossy",
            "--prefer-ytdlp",
            @"--ytdlp=C:\Tools\yt-dlp.exe",
            "--settings", @"C:\Settings\LocalSettings.json",
            "--strict-isrc",
        ]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal(CliCommandKind.Stream, opt.Command);
        Assert.Equal([SourceIds.Qobuz, SourceIds.Tidal, SourceIds.YouTube], opt.Sources);
        Assert.Equal(CliQuality.Mp3, opt.Quality);
        Assert.True(opt.AllowLossy);
        Assert.True(opt.PreferYtdlp);
        Assert.Equal(@"C:\Tools\yt-dlp.exe", opt.YtdlpPath);
        Assert.Equal(@"C:\Settings\LocalSettings.json", opt.SettingsPath);
        Assert.True(opt.StrictIsrc);
    }

    [Fact]
    public void UpdateYtdlpArgs_ParsesOptionalFlagsAndHelp()
    {
        var bare = CliArguments.Parse(["update-ytdlp"]);
        Assert.True(bare.IsSuccess);
        Assert.Equal(CliCommandKind.UpdateYtdlp, bare.Options!.Command);
        Assert.Null(bare.Options.YtdlpPath);
        Assert.Null(bare.Options.SettingsPath);

        var full = CliArguments.Parse([
            "update-ytdlp",
            "--ytdlp", @"C:\Tools\yt-dlp.exe",
            @"--settings=C:\Settings\LocalSettings.json",
        ]);
        Assert.True(full.IsSuccess);
        Assert.Equal(CliCommandKind.UpdateYtdlp, full.Options!.Command);
        Assert.Equal(@"C:\Tools\yt-dlp.exe", full.Options.YtdlpPath);
        Assert.Equal(@"C:\Settings\LocalSettings.json", full.Options.SettingsPath);

        var help1 = CliArguments.Parse(["stream", "--help"]);
        Assert.True(help1.IsSuccess);
        Assert.Equal(CliCommandKind.Help, help1.Options!.Command);

        var help2 = CliArguments.Parse(["update-ytdlp", "-h"]);
        Assert.True(help2.IsSuccess);
        Assert.Equal(CliCommandKind.Help, help2.Options!.Command);
    }

    [Theory]
    [MemberData(nameof(InvalidStreamAndUpdateArgCases))]
    public void StreamAndUpdateYtdlp_RejectInvalidArguments(string[] args)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    public static IEnumerable<object[]> InvalidStreamAndUpdateArgCases =>
    [
        [new[] { "stream", "--sources", "spotify" }],
        [new[] { "stream", "--quality", "flac" }],
        [new[] { "stream", "--ytdlp" }],
        [new[] { "stream", "--out", @"C:\Music" }],
        [new[] { "stream", "--dry-run" }],
        [new[] { "update-ytdlp", "--ytdlp" }],
        [new[] { "update-ytdlp", "--prefer-ytdlp" }],
    ];

    [Fact]
    public void HelpText_DocumentsStreamAndUpdateYtdlp()
    {
        Assert.Contains("fluentdl-cli stream", CliArguments.HelpText);
        Assert.Contains("fluentdl-cli update-ytdlp", CliArguments.HelpText);
        Assert.Contains("--prefer-ytdlp", CliArguments.HelpText);
        Assert.Contains("--ytdlp", CliArguments.HelpText);
    }

    // -------------------------------------------------------------------------
    // StreamRequest / StreamResponse JSON protocol tests
    // -------------------------------------------------------------------------

    [Fact]
    public void StreamRequest_DeserializesHydrateV1PayloadIncludingNumericAndStringIds()
    {
        const string json = """
            {
              "protocolVersion": 1,
              "mode": "smartShuffle",
              "title": "Never Gonna Give You Up",
              "artists": ["Rick Astley"],
              "album": "Whenever You Need Somebody",
              "durationMs": 213000,
              "isrc": "GBARL9300135",
              "tidalId": "12345678",
              "deezerId": 12345,
              "videoId": "dQw4w9WgXcQ",
              "webmPlayable": true,
              "maxBytes": 157286400,
              "stagingDirectory": "C:\\Users\\test\\Temp\\hydrate-stream-abc"
            }
            """;

        var req = StreamRequest.Parse(json);

        Assert.Equal(1, req.ProtocolVersion);
        Assert.Equal("smartShuffle", req.Mode);
        Assert.Equal("Never Gonna Give You Up", req.Title);
        Assert.Equal(["Rick Astley"], req.Artists);
        Assert.Equal("Whenever You Need Somebody", req.Album);
        Assert.Equal(213000, req.DurationMs);
        Assert.Equal("GBARL9300135", req.Isrc);
        Assert.Equal("12345678", req.TidalId);
        Assert.Equal("12345", req.DeezerId);
        Assert.Equal("dQw4w9WgXcQ", req.VideoId);
        Assert.True(req.WebmPlayable);
        Assert.Equal(157286400, req.MaxBytes);
        Assert.Equal(@"C:\Users\test\Temp\hydrate-stream-abc", req.StagingDirectory);

        // Also verify string deezerId and numeric tidalId both deserialize cleanly.
        const string jsonStrings = """{"mode":"preview","tidalId":98765,"deezerId":"54321"}""";
        var req2 = StreamRequest.Parse(jsonStrings);
        Assert.Equal("98765", req2.TidalId);
        Assert.Equal("54321", req2.DeezerId);
    }

    [Fact]
    public void StreamResponse_SerializesExactSingleLineHydrateJson()
    {
        // Miss
        var missJson = StreamResponse.Miss().ToJson();
        Assert.Equal("""{"found":false}""", missJson);
        Assert.DoesNotContain("\n", missJson);
        Assert.DoesNotContain("\r", missJson);

        // Preview hit
        var previewJson = StreamResponse.PreviewHit(
            url: "https://rr1---sn.googlevideo.com/videoplayback?id=1&mime=audio%2Fwebm",
            contentType: "audio/webm",
            source: "YouTube",
            isFullTrack: true).ToJson();
        Assert.DoesNotContain("\n", previewJson);
        Assert.DoesNotContain("\r", previewJson);
        using (var doc = JsonDocument.Parse(previewJson))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.Equal("https://rr1---sn.googlevideo.com/videoplayback?id=1&mime=audio%2Fwebm", root.GetProperty("url").GetString());
            Assert.Equal("audio/webm", root.GetProperty("contentType").GetString());
            Assert.Equal("YouTube", root.GetProperty("source").GetString());
            Assert.True(root.GetProperty("isFullTrack").GetBoolean());
            Assert.False(root.TryGetProperty("path", out _));
        }

        // SmartShuffle hit (non-YouTube with explicit null videoId)
        var smartJson = StreamResponse.SmartShuffleHit(
            path: @"C:\Temp\hydrate-stream-1\track.flac",
            source: "tidal",
            codec: "FLAC",
            bitrateKbps: 950,
            bitDepth: 16,
            sampleRate: 44100,
            videoId: null).ToJson();
        Assert.DoesNotContain("\n", smartJson);
        Assert.DoesNotContain("\r", smartJson);
        using (var doc = JsonDocument.Parse(smartJson))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.Equal(@"C:\Temp\hydrate-stream-1\track.flac", root.GetProperty("path").GetString());
            Assert.Equal("tidal", root.GetProperty("source").GetString());
            Assert.Equal("FLAC", root.GetProperty("codec").GetString());
            Assert.Equal(950, root.GetProperty("bitrateKbps").GetInt32());
            Assert.Equal(16, root.GetProperty("bitDepth").GetInt32());
            Assert.Equal(44100, root.GetProperty("sampleRate").GetInt32());
            Assert.True(root.TryGetProperty("videoId", out var vidProp));
            Assert.Equal(JsonValueKind.Null, vidProp.ValueKind);
        }
    }

    // -------------------------------------------------------------------------
    // YtDlpStreamHelper & AudioMetadataReader unit tests
    // -------------------------------------------------------------------------

    [Fact]
    public void YtDlpHelper_LocateExecutable_FollowsPrecedenceAndIgnoresRelativePathEntries()
    {
        var explicitDir = Path.Combine(_tempDir, "explicit");
        var settingDir = Path.Combine(_tempDir, "setting");
        var baseDir = Path.Combine(_tempDir, "base");
        var bundledDir = Path.Combine(baseDir, "Assets", "yt-dlp");
        var pathDir = Path.Combine(_tempDir, "pathbin");

        Directory.CreateDirectory(explicitDir);
        Directory.CreateDirectory(settingDir);
        Directory.CreateDirectory(bundledDir);
        Directory.CreateDirectory(pathDir);

        var exe = TestPlatform.YtDlpName;
        var explicitExe = Path.Combine(explicitDir, exe);
        var settingExe = Path.Combine(settingDir, exe);
        var bundledExe = Path.Combine(bundledDir, exe);
        var pathExe = Path.Combine(pathDir, exe);

        TestPlatform.WriteStubExecutable(explicitExe);
        TestPlatform.WriteStubExecutable(settingExe);
        TestPlatform.WriteStubExecutable(bundledExe);
        TestPlatform.WriteStubExecutable(pathExe);

        // 1. Explicit --ytdlp wins over everything
        Assert.Equal(explicitExe, YtDlpStreamHelper.LocateYtDlpExecutable(explicitExe, settingExe, baseDir, pathDir));

        // Explicit --ytdlp missing returns null (never silently falls back to PATH)
        Assert.Null(YtDlpStreamHelper.LocateYtDlpExecutable(Path.Combine(_tempDir, "missing.exe"), settingExe, baseDir, pathDir));

        // 2. Setting wins when --ytdlp not passed
        Assert.Equal(settingExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, settingExe, baseDir, pathDir));

        // 3. Bundled Assets/yt-dlp/<exe> wins when setting is empty/missing
        Assert.Equal(bundledExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, baseDir, pathDir));

        // 4. Fully-qualified PATH entry wins when bundled missing
        var sep = Path.PathSeparator;
        var emptyBase = Path.Combine(_tempDir, "emptybase");
        Directory.CreateDirectory(emptyBase);
        Assert.Equal(pathExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, emptyBase, $".{sep}{Path.Combine("relative", "bin")}{sep}\"{pathDir}\""));

        // Relative PATH entries alone are ignored
        Assert.Null(YtDlpStreamHelper.LocateYtDlpExecutable(null, null, emptyBase, $".{sep}{Path.Combine("relative", "bin")}"));

        // 5. A copy beside the CLI wins over PATH when nothing is bundled
        var besideExe = Path.Combine(emptyBase, exe);
        TestPlatform.WriteStubExecutable(besideExe);
        Assert.Equal(besideExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, emptyBase, pathDir));
    }

    [Fact]
    public void YtDlpHelper_VideoIdValidation_AndTargetConstruction()
    {
        Assert.True(YtDlpStreamHelper.TrySanitizeVideoId("dQw4w9WgXcQ", out var vid));
        Assert.Equal("dQw4w9WgXcQ", vid);

        // VideoId must be exact 11-character YouTube ID
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("short", out _));
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("1234567890", out _)); // 10 chars
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("123456789012", out _)); // 12 chars
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId(new string('a', 33), out _));
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("../evil123", out _));
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("--exec=calc", out _));
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("dQw4w9WgXcQ\nextra", out _));
        Assert.False(YtDlpStreamHelper.TrySanitizeVideoId("dQw4w9WgXcQ\n", out _));

        // Valid videoId -> watch URL
        var watchTarget = YtDlpStreamHelper.BuildTarget(
            new StreamRequest { VideoId = "dQw4w9WgXcQ", Title = "Song", Artists = ["Artist"] },
            out var resolvedId);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", watchTarget);
        Assert.Equal("dQw4w9WgXcQ", resolvedId);

        // Missing videoId without durationMs -> ytsearch1:
        var searchTarget = YtDlpStreamHelper.BuildTarget(
            new StreamRequest { Title = "Digital Love", Artists = ["Daft Punk", "Other"] },
            out var searchId);
        Assert.Equal("ytsearch1:Daft Punk - Digital Love", searchTarget);
        Assert.Null(searchId);

        // Missing videoId with durationMs -> ytsearch5:
        var durationSearchTarget = YtDlpStreamHelper.BuildTarget(
            new StreamRequest { Title = "Digital Love", Artists = ["Daft Punk"], DurationMs = 298000 },
            out var durationSearchId);
        Assert.Equal("ytsearch5:Daft Punk - Digital Love", durationSearchTarget);
        Assert.Null(durationSearchId);

        // Missing artist OR title -> null (must not run garbage ytsearch1:)
        Assert.Null(YtDlpStreamHelper.BuildTarget(new StreamRequest { Title = "Only Title", Artists = [] }, out _));
        Assert.Null(YtDlpStreamHelper.BuildTarget(new StreamRequest { Title = "", Artists = ["Only Artist"] }, out _));

        // Download format selectors (strict: no Opus fallback when webmPlayable=false)
        Assert.Equal(
            "bestaudio[acodec=opus]/bestaudio[acodec^=opus]/bestaudio[acodec^=mp4a]",
            YtDlpStreamHelper.BuildFormatSelector(webmPlayable: true, forPreview: false));
        Assert.Equal(
            "bestaudio[acodec^=mp4a]",
            YtDlpStreamHelper.BuildFormatSelector(webmPlayable: false, forPreview: false));

        // Preview format selectors require direct [protocol=https]
        Assert.Equal(
            "bestaudio[protocol=https][acodec=opus]/bestaudio[protocol=https][acodec^=opus]/bestaudio[protocol=https][acodec^=mp4a]",
            YtDlpStreamHelper.BuildFormatSelector(webmPlayable: true, forPreview: true));
        Assert.Equal(
            "bestaudio[protocol=https][acodec^=mp4a]",
            YtDlpStreamHelper.BuildFormatSelector(webmPlayable: false, forPreview: true));
    }

    [Fact]
    public void YtDlpHelper_ParsePreviewAndSmartShuffleOutputs()
    {
        var opus = YtDlpStreamHelper.ParsePreviewOutput("opus\twebm\thttps://rr1.googlevideo.com/audio?id=1\n");
        Assert.NotNull(opus);
        Assert.Equal("https://rr1.googlevideo.com/audio?id=1", opus.Url);
        Assert.Equal("audio/webm", opus.ContentType);

        var aac = YtDlpStreamHelper.ParsePreviewOutput("mp4a.40.2\tm4a\thttps://rr1.googlevideo.com/audio?id=2\r\n");
        Assert.NotNull(aac);
        Assert.Equal("audio/mp4", aac.ContentType);

        // Leading empty acodec field must not collapse tab-separated columns
        var emptyAcodec = YtDlpStreamHelper.ParsePreviewOutput("\twebm\thttps://rr1.googlevideo.com/audio?id=3\n");
        Assert.NotNull(emptyAcodec);
        Assert.Equal("audio/webm", emptyAcodec.ContentType);

        // Reject non-HTTPS URLs
        Assert.Null(YtDlpStreamHelper.ParsePreviewOutput("opus\twebm\thttp://insecure.example/audio\n"));
        Assert.Null(YtDlpStreamHelper.ParsePreviewOutput("opus\twebm\tfile:///C:/Windows/win.ini\n"));

        // SmartShuffle 3-column and 2-column parsing
        var threeCol = YtDlpStreamHelper.ParseSmartShuffleOutput("opus\tdQw4w9WgXcQ\tC:\\Temp\\stream.webm\n");
        Assert.NotNull(threeCol);
        Assert.Equal("opus", threeCol.Value.Acodec);
        Assert.Equal("dQw4w9WgXcQ", threeCol.Value.VideoId);
        Assert.Equal(@"C:\Temp\stream.webm", threeCol.Value.FilePath);

        var twoCol = YtDlpStreamHelper.ParseSmartShuffleOutput("mp4a.40.2\tC:\\Temp\\stream.m4a\n");
        Assert.NotNull(twoCol);
        Assert.Equal("mp4a.40.2", twoCol.Value.Acodec);
        Assert.Null(twoCol.Value.VideoId);
        Assert.Equal(@"C:\Temp\stream.m4a", twoCol.Value.FilePath);
    }

    [Fact]
    public void AudioMetadataReader_ReadsFlacViaTagLibAndFallsBackForWebm()
    {
        var flacPath = Path.Combine(_tempDir, "sample.flac");
        File.WriteAllBytes(flacPath, BuildMinimalFlacBytes(sampleRate: 44100, channels: 2, bitsPerSample: 16));

        var flacMeta = AudioMetadataReader.Read(flacPath, codecHint: null, fallbackDurationMs: 10_000);
        Assert.Equal("FLAC", flacMeta.Codec);
        Assert.Equal(16, flacMeta.BitDepth);
        Assert.Equal(44100, flacMeta.SampleRate);

        var webmPath = Path.Combine(_tempDir, "sample.webm");
        File.WriteAllBytes(webmPath, new byte[16000]); // 16 KB over 1 second -> ~128 kbps fallback
        var webmMeta = AudioMetadataReader.Read(webmPath, codecHint: "opus", fallbackDurationMs: 1000);
        Assert.Equal("Opus", webmMeta.Codec);
        Assert.Equal(48000, webmMeta.SampleRate);
        Assert.Equal(128, webmMeta.BitrateKbps);
    }

    private static (string FileName, string[] Arguments) LongRunningCommand() =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/c", "ping", "-n", "15", "127.0.0.1"])
            : ("/bin/sh", ["-c", "sleep 15"]);

    [Fact]
    public async Task YtDlpHelper_RunProcessAsync_HandlesTimeoutAndExternalCancellationCleanly()
    {
        var (fileName, arguments) = LongRunningCommand();

        // Internal timeout kills process tree without cancelling caller's CancellationToken.
        using var callerCts = new CancellationTokenSource();
        var timedOut = await YtDlpStreamHelper.RunProcessAsync(
            fileName,
            arguments,
            timeout: TimeSpan.FromMilliseconds(250),
            ct: callerCts.Token);

        Assert.True(timedOut.TimedOut);
        Assert.False(callerCts.IsCancellationRequested);

        // External caller cancellation propagates OperationCanceledException.
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            YtDlpStreamHelper.RunProcessAsync(
                fileName,
                arguments,
                timeout: TimeSpan.FromSeconds(30),
                ct: cancelCts.Token));
    }

    // -------------------------------------------------------------------------
    // StreamPipeline smartShuffle tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SmartShuffle_NativeIdFallbackToSameSourceThenCrossSource_AndDeduplicatesFailedId()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-fallback");
        Directory.CreateDirectory(stagingDir);

        // Case 1: TIDAL native ID download fails -> same-source FindEquivalent finds reissue -> succeeds on TIDAL!
        var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Tidal,
                Title = "Reissued",
                Artists = "Artist",
            }),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "tidal-reissue-2",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (track, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                if (track.Id == "tidal-dead-1")
                {
                    File.WriteAllBytes(p, [1, 2, 3]);
                    throw new IOException("Original TIDAL track region locked");
                }

                File.WriteAllBytes(p, BuildMinimalFlacBytes(sampleRate: 44100, bitsPerSample: 16));
                return Task.FromResult(p);
            },
        };

        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-1",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes(sampleRate: 44100, bitsPerSample: 16));
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([tidal, deezer], ytdlp: null, stderr);

        var request = new StreamRequest
        {
            Mode = "smartShuffle",
            Title = "Reissued",
            Artists = ["Artist"],
            TidalId = "tidal-dead-1",
            MaxBytes = 10 * 1024 * 1024,
            StagingDirectory = stagingDir,
        };

        var res1 = await pipeline.ExecuteAsync(request, MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]), CancellationToken.None);

        Assert.True(res1.Found);
        Assert.Equal(SourceIds.Tidal, res1.Source);
        Assert.Equal("FLAC", res1.Codec);
        Assert.Equal(16, res1.BitDepth);
        Assert.Equal(44100, res1.SampleRate);
        Assert.Null(res1.VideoId);
        Assert.StartsWith(stagingDir, res1.Path!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(res1.Path));
        // Only the winning file should remain in stagingDir (failed partial file cleaned up)
        Assert.Single(Directory.GetFiles(stagingDir));
        Assert.Equal(["tidal-dead-1", "tidal-reissue-2"], tidal.DownloadTrackIds);
        Assert.Empty(deezer.FindEquivalentCalls);

        // Case 2: TIDAL FindEquivalent returns the SAME failed ID -> must NOT retry TIDAL; crosses over to Deezer!
        var stagingDir2 = Path.Combine(_tempDir, "stage-cross");
        Directory.CreateDirectory(stagingDir2);

        var tidalDup = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Tidal,
                Title = "Dup",
                Artists = "Artist",
            }),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "tidal-same-id",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new IOException("Stream failed"),
        };

        var pipeline2 = new StreamPipeline([tidalDup, deezer], ytdlp: null, stderr);
        var res2 = await pipeline2.ExecuteAsync(
            request with { TidalId = "tidal-same-id", StagingDirectory = stagingDir2 },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);

        Assert.True(res2.Found);
        Assert.Equal(SourceIds.Deezer, res2.Source);
        Assert.Equal(["tidal-same-id"], tidalDup.DownloadTrackIds); // Not retried!
        Assert.Single(deezer.FindEquivalentCalls);
    }

    [Fact]
    public async Task SmartShuffle_LosslessEnforcement_RejectsLossyAndFallsBack_AllowLossyAccepts()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-lossless");
        Directory.CreateDirectory(stagingDir);

        var deezerMp3 = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-mp3",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".mp3";
                File.WriteAllBytes(p, [0x49, 0x44, 0x33, 0x03, 0x00, 0x00]);
                return Task.FromResult(p);
            },
        };

        var qobuzFlac = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-flac",
                Source = SourceIds.Qobuz,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes(sampleRate: 96000, bitsPerSample: 24));
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([deezerMp3, qobuzFlac], ytdlp: null, stderr);

        var req = new StreamRequest
        {
            Mode = "smartShuffle",
            Title = "Hi-Fi",
            Artists = ["Artist"],
            MaxBytes = 10 * 1024 * 1024,
            StagingDirectory = stagingDir,
        };

        var res = await pipeline.ExecuteAsync(
            req,
            MakeStreamOptions(sources: [SourceIds.Deezer, SourceIds.Qobuz], quality: CliQuality.Lossless, allowLossy: false),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.Qobuz, res.Source);
        Assert.Equal("FLAC", res.Codec);
        Assert.Equal(24, res.BitDepth);
        Assert.Equal(96000, res.SampleRate);
        // Rejected MP3 was deleted; only the FLAC remains
        Assert.Single(Directory.GetFiles(stagingDir));
        Assert.EndsWith(".flac", res.Path!);

        // With --allow-lossy, Deezer MP3 is accepted
        var stagingDir2 = Path.Combine(_tempDir, "stage-allow-lossy");
        Directory.CreateDirectory(stagingDir2);
        var pipelineLossyOnly = new StreamPipeline([deezerMp3], ytdlp: null, stderr);
        var resLossy = await pipelineLossyOnly.ExecuteAsync(
            req with { StagingDirectory = stagingDir2 },
            MakeStreamOptions(sources: [SourceIds.Deezer], quality: CliQuality.Lossless, allowLossy: true),
            CancellationToken.None);

        Assert.True(resLossy.Found);
        Assert.Equal(SourceIds.Deezer, resLossy.Source);
        Assert.Equal("MP3", resLossy.Codec);
        Assert.EndsWith(".mp3", resLossy.Path!);
    }

    [Fact]
    public async Task SmartShuffle_MaxBytesEnforcement_RejectsOversizedFileCleansUpAndFallsBack()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-maxbytes");
        Directory.CreateDirectory(stagingDir);

        var qobuzHuge = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-huge",
                Source = SourceIds.Qobuz,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, new byte[4096]);
                return Task.FromResult(p);
            },
        };

        var tidalCompact = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-small",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([qobuzHuge, tidalCompact], ytdlp: null, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Budget Song",
                Artists = ["Artist"],
                MaxBytes = 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Qobuz, SourceIds.Tidal]),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.Tidal, res.Source);
        Assert.Single(Directory.GetFiles(stagingDir));
        Assert.Contains("exceeded maxBytes", stderr.ToString());
    }

    [Fact]
    public async Task SmartShuffle_AllSourcesMiss_ReturnsFoundFalseAndLeavesStagingClean()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-miss");
        Directory.CreateDirectory(stagingDir);

        var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL");
        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer") { Connected = false, ConnectDiagnostic = "No ARL" };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([tidal, deezer], ytdlp: null, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Nonexistent Track",
                Artists = ["Nobody"],
                MaxBytes = 10 * 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);

        Assert.False(res.Found);
        Assert.Equal("""{"found":false}""", res.ToJson());
        Assert.Empty(Directory.GetFiles(stagingDir));
    }

    [Fact]
    public async Task SmartShuffle_TimeoutTaskCanceledExceptionWhenCtNotCancelled_FallsThroughToNextSource()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-timeout");
        Directory.CreateDirectory(stagingDir);

        var timedOutQobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnConnect = (_, _) => throw new TaskCanceledException("Connect timed out."),
        };

        var timedOutTidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnResolveNativeId = (_, _) => throw new TaskCanceledException("Native lookup timed out."),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-timeout",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new OperationCanceledException("Per-request download deadline elapsed."),
        };

        var workingDeezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-ok",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([timedOutQobuz, timedOutTidal, workingDeezer], ytdlp: null, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Resilient Track",
                Artists = ["Artist"],
                TidalId = "999",
                MaxBytes = 10 * 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Qobuz, SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.Deezer, res.Source);

        // When caller's ct IS cancelled, OperationCanceledException must propagate.
        using var cts = new CancellationTokenSource();
        var cancellingSource = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = (_, _, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new MatchResult(null, MatchKind.NotFound));
            },
        };

        var pipelineCancel = new StreamPipeline([cancellingSource], ytdlp: null, stderr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipelineCancel.ExecuteAsync(
                new StreamRequest
                {
                    Mode = "smartShuffle",
                    Title = "Cancel Me",
                    Artists = ["Artist"],
                    StagingDirectory = stagingDir,
                },
                MakeStreamOptions(sources: [SourceIds.Tidal]),
                cts.Token));
    }

    [Fact]
    public async Task SmartShuffle_ValidatesStagingDirectoryAndRejectsEscapingDownloadPaths()
    {
        using var stderr = new StringWriter();
        var workingSource = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-1",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        var pipeline = new StreamPipeline([workingSource], ytdlp: null, stderr);

        // Relative staging directory is rejected
        var relativeRes = await pipeline.ExecuteAsync(
            new StreamRequest { Mode = "smartShuffle", Title = "Song", Artists = ["Artist"], StagingDirectory = "relative\\dir" },
            MakeStreamOptions(sources: [SourceIds.Tidal]),
            CancellationToken.None);
        Assert.False(relativeRes.Found);

        // Nonexistent directory inside system temp is created automatically
        var autoTempStaging = Path.Combine(_tempDir, "auto-created-stage");
        Assert.False(Directory.Exists(autoTempStaging));
        var createdRes = await pipeline.ExecuteAsync(
            new StreamRequest { Mode = "smartShuffle", Title = "Song", Artists = ["Artist"], StagingDirectory = autoTempStaging },
            MakeStreamOptions(sources: [SourceIds.Tidal]),
            CancellationToken.None);
        Assert.True(createdRes.Found);
        Assert.True(Directory.Exists(autoTempStaging));

        // Escaping download path outside stagingDirectory is rejected without deleting the external file
        var externalFile = Path.Combine(_tempDir, "external-keep.flac");
        File.WriteAllBytes(externalFile, BuildMinimalFlacBytes());
        var escapingSource = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-escape",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => Task.FromResult(externalFile),
        };
        var isolatedStaging = Path.Combine(_tempDir, "isolated-stage");
        Directory.CreateDirectory(isolatedStaging);
        var escapePipeline = new StreamPipeline([escapingSource], ytdlp: null, stderr);
        var escapeRes = await escapePipeline.ExecuteAsync(
            new StreamRequest { Mode = "smartShuffle", Title = "Song", Artists = ["Artist"], StagingDirectory = isolatedStaging },
            MakeStreamOptions(sources: [SourceIds.Tidal]),
            CancellationToken.None);

        Assert.False(escapeRes.Found);
        Assert.True(File.Exists(externalFile));
    }

    [Fact]
    public async Task SmartShuffle_YoutubeUsesYtDlpWhenAvailableAndFallsBackToYoutubeBackendWhenMissing()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-yt");
        Directory.CreateDirectory(stagingDir);

        // 1. yt-dlp available -> downloads directly into stagingDirectory with videoId
        var ytStub = new StubYtDlpStreamClient
        {
            IsAvailable = true,
            OnDownload = (req, dir, _) =>
            {
                Assert.Equal("dQw4w9WgXcQ", req.VideoId);
                var p = Path.Combine(dir, "stream.webm");
                File.WriteAllBytes(p, new byte[2048]);
                return Task.FromResult<YtDlpDownloadResult?>(new YtDlpDownloadResult(p, "Opus", 160, 0, 48000, "dQw4w9WgXcQ"));
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([], ytStub, stderr);
        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Never Gonna Give You Up",
                Artists = ["Rick Astley"],
                VideoId = "dQw4w9WgXcQ",
                WebmPlayable = true,
                MaxBytes = 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.YouTube, res.Source);
        Assert.Equal("Opus", res.Codec);
        Assert.Equal(160, res.BitrateKbps);
        Assert.Equal(48000, res.SampleRate);
        Assert.Equal("dQw4w9WgXcQ", res.VideoId);

        // 2. yt-dlp unavailable -> falls back to YoutubeSource backend
        var stagingDir2 = Path.Combine(_tempDir, "stage-yt-fallback");
        Directory.CreateDirectory(stagingDir2);
        var ytBackend = new StubSourceBackend(SourceIds.YouTube, "YouTube")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "abcDEF12345",
                Source = SourceIds.YouTube,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Close)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".opus";
                File.WriteAllBytes(p, new byte[1024]);
                return Task.FromResult(p);
            },
        };

        var pipelineFallback = new StreamPipeline([ytBackend], new StubYtDlpStreamClient { IsAvailable = false }, stderr);
        var resFallback = await pipelineFallback.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Fallback Song",
                Artists = ["Artist"],
                WebmPlayable = true,
                MaxBytes = 1024 * 1024,
                StagingDirectory = stagingDir2,
            },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.True(resFallback.Found);
        Assert.Equal(SourceIds.YouTube, resFallback.Source);
        Assert.Equal("Opus", resFallback.Codec);
        Assert.Equal("abcDEF12345", resFallback.VideoId);
    }

    // -------------------------------------------------------------------------
    // StreamPipeline preview tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PreviewMode_WithAndWithoutVideoId_ResolvesViaYtDlp()
    {
        var seenRequests = new List<StreamRequest>();
        var ytStub = new StubYtDlpStreamClient
        {
            IsAvailable = true,
            OnPreview = (req, _) =>
            {
                seenRequests.Add(req);
                var ct = req.WebmPlayable ? "audio/webm" : "audio/mp4";
                return Task.FromResult<YtDlpPreviewResult?>(new YtDlpPreviewResult("https://rr2.googlevideo.com/videoplayback?id=ok", ct));
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([], ytStub, stderr);

        // With videoId + webmPlayable=true
        var res1 = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "preview",
                Title = "Track",
                Artists = ["Artist"],
                VideoId = "dQw4w9WgXcQ",
                WebmPlayable = true,
            },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.True(res1.Found);
        Assert.Equal("https://rr2.googlevideo.com/videoplayback?id=ok", res1.Url);
        Assert.Equal("audio/webm", res1.ContentType);
        Assert.Equal("YouTube", res1.Source);
        Assert.True(res1.IsFullTrack);

        // Without videoId + webmPlayable=false
        var res2 = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "preview",
                Title = "Track Without VideoId",
                Artists = ["Artist"],
                VideoId = null,
                WebmPlayable = false,
            },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.True(res2.Found);
        Assert.Equal("audio/mp4", res2.ContentType);
        Assert.Equal(2, seenRequests.Count);
        Assert.Equal("dQw4w9WgXcQ", seenRequests[0].VideoId);
        Assert.Null(seenRequests[1].VideoId);
    }

    [Theory]
    [InlineData("http://insecure.googlevideo.com/audio")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public async Task PreviewMode_RejectsNonHttpsUrls(string badUrl)
    {
        var ytStub = new StubYtDlpStreamClient
        {
            IsAvailable = true,
            OnPreview = (_, _) => Task.FromResult<YtDlpPreviewResult?>(new YtDlpPreviewResult(badUrl, "audio/webm")),
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([], ytStub, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest { Mode = "preview", VideoId = "dQw4w9WgXcQ", WebmPlayable = true },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.False(res.Found);
        Assert.Equal("""{"found":false}""", res.ToJson());
    }

    [Fact]
    public async Task PreviewMode_WithoutYoutubeOrPreferYtdlp_ReturnsMissWithoutConnectingMusicSources()
    {
        var connectCalled = false;
        var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnConnect = (_, _) =>
            {
                connectCalled = true;
                return Task.FromResult(new SourceConnectOutcome(true));
            },
        };

        var ytStub = new StubYtDlpStreamClient
        {
            IsAvailable = true,
            OnPreview = (_, _) => throw new InvalidOperationException("Should not invoke yt-dlp when youtube is not requested"),
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([tidal], ytStub, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest { Mode = "preview", Title = "Song", Artists = ["Artist"] },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer, SourceIds.Qobuz], preferYtdlp: false),
            CancellationToken.None);

        Assert.False(res.Found);
        Assert.False(connectCalled);
    }

    // -------------------------------------------------------------------------
    // hydrate-plugin.json manifest validation
    // -------------------------------------------------------------------------

    [Fact]
    public void HydratePluginManifest_IsValidJsonWithWishlistActionsAndStreamProviders()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "hydrate-plugin.json");
        Assert.True(File.Exists(manifestPath), $"Expected hydrate-plugin.json at '{manifestPath}'.");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("manifestVersion").GetInt32());

        // Wishlist action with declarative options
        var wishlistActions = root.GetProperty("wishlistActions").EnumerateArray().ToList();
        var dlAction = Assert.Single(wishlistActions, a => a.GetProperty("id").GetString() == "fluentdl-lossless");
        Assert.Equal("./fluentdl-cli.exe", dlAction.GetProperty("command").GetString());
        var dlOptions = dlAction.GetProperty("options").EnumerateArray().ToList();
        Assert.Contains(dlOptions, o => o.GetProperty("key").GetString() == "sources" && o.GetProperty("type").GetString() == "orderedSelect");
        Assert.Contains(dlOptions, o => o.GetProperty("key").GetString() == "quality" && o.GetProperty("type").GetString() == "select");
        Assert.Contains(dlOptions, o => o.GetProperty("key").GetString() == "out" && o.GetProperty("type").GetString() == "folder");
        Assert.Contains(dlOptions, o => o.GetProperty("key").GetString() == "strictIsrc" && o.GetProperty("type").GetString() == "boolean");
        Assert.Contains(dlOptions, o => o.GetProperty("key").GetString() == "dryRun" && o.GetProperty("type").GetString() == "boolean");

        // Stream providers present and valid
        var streamProviders = root.GetProperty("streamProviders").EnumerateArray().ToList();
        Assert.Equal(2, streamProviders.Count);

        var lossless = Assert.Single(streamProviders, p => p.GetProperty("id").GetString() == "fluentdl-lossless-stream");
        Assert.Equal("./fluentdl-cli.exe", lossless.GetProperty("command").GetString());
        Assert.Equal("beforeYoutube", lossless.GetProperty("placement").GetString());
        Assert.Equal(90, lossless.GetProperty("timeoutSeconds").GetInt32());
        Assert.True(lossless.GetProperty("enabled").GetBoolean());
        Assert.Equal(["smartShuffle"], lossless.GetProperty("modes").EnumerateArray().Select(m => m.GetString()!).ToArray());
        Assert.Contains(lossless.GetProperty("options").EnumerateArray(), o => o.GetProperty("key").GetString() == "sources");

        var ytdlp = Assert.Single(streamProviders, p => p.GetProperty("id").GetString() == "fluentdl-ytdlp-fallback");
        Assert.Equal("./fluentdl-cli.exe", ytdlp.GetProperty("command").GetString());
        Assert.Equal("fallback", ytdlp.GetProperty("placement").GetString());
        Assert.Equal(60, ytdlp.GetProperty("timeoutSeconds").GetInt32());
        Assert.False(ytdlp.GetProperty("enabled").GetBoolean());
        Assert.Equal(["preview", "smartShuffle"], ytdlp.GetProperty("modes").EnumerateArray().Select(m => m.GetString()!).ToArray());

        // Verify every action/provider base args + default option args parse cleanly through CliArguments.Parse
        foreach (var entry in wishlistActions.Concat(streamProviders))
        {
            var args = entry.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
            if (entry.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optsEl.EnumerateArray())
                {
                    var flag = opt.GetProperty("flag").GetString()!;
                    var type = opt.GetProperty("type").GetString()!;
                    if (!opt.TryGetProperty("default", out var def)) continue;
                    if (type == "boolean" && def.ValueKind == JsonValueKind.True)
                        args.Add(flag);
                    else if ((type == "select" || type == "folder" || type == "text") && def.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(def.GetString()))
                        args.AddRange([flag, def.GetString()!]);
                    else if ((type == "orderedSelect" || type == "multiSelect") && def.ValueKind == JsonValueKind.Array)
                    {
                        var join = opt.TryGetProperty("join", out var j) && j.ValueKind == JsonValueKind.String ? j.GetString()! : ",";
                        var vals = def.EnumerateArray().Select(v => v.GetString()!).Where(s => !string.IsNullOrEmpty(s)).ToArray();
                        if (vals.Length > 0) args.AddRange([flag, string.Join(join, vals)]);
                    }
                }
            }
            var parsed = CliArguments.Parse([.. args]);
            Assert.True(parsed.IsSuccess, $"Manifest args [{string.Join(", ", args)}] failed to parse: {parsed.Error}");
        }
    }

    // -------------------------------------------------------------------------
    // End-to-end subprocess checks (UTF-8 without BOM, single-line stdout)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EndToEnd_StreamMissAndUpdateYtdlpMissing_EmitPureUtf8NoBomJson()
    {
        var cliExe = TestPlatform.ResolveCliExecutable();

        var emptySettings = Path.Combine(_tempDir, "EmptySettings.json");
        await File.WriteAllTextAsync(emptySettings, "{}");

        // 1. stream preview without youtube source -> exit 0, exact {"found":false}, pure UTF-8 without BOM
        var streamRun = await RunExeAsync(
            cliExe,
            ["stream", "--sources", "tidal,deezer,qobuz", "--settings", emptySettings],
            stdinText: """{"protocolVersion":1,"mode":"preview","title":"Test","artists":["Artist"]}""");

        Assert.Equal(0, streamRun.ExitCode);
        AssertNoUtf8Bom(streamRun.StdoutBytes);
        var streamLines = StrictUtf8NoBom.GetString(streamRun.StdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("""{"found":false}""", Assert.Single(streamLines));

        // 2. update-ytdlp with missing explicit --ytdlp -> exit 1, JSON report with updated=false, pure UTF-8 without BOM
        var missingYtdlp = Path.Combine(_tempDir, "missing-yt-dlp.exe");
        var updateRun = await RunExeAsync(
            cliExe,
            ["update-ytdlp", "--ytdlp", missingYtdlp, "--settings", emptySettings]);

        Assert.Equal(1, updateRun.ExitCode);
        AssertNoUtf8Bom(updateRun.StdoutBytes);
        using var doc = JsonDocument.Parse(StrictUtf8NoBom.GetString(updateRun.StdoutBytes));
        Assert.False(doc.RootElement.GetProperty("updated").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("alreadyLatest").GetBoolean());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("path").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    // -------------------------------------------------------------------------
    // Review regression tests (H1, M1-M6, and Low cleanups)
    // -------------------------------------------------------------------------

    [Fact]
    public void YtDlpHelper_AllInvocationsIncludeIgnoreConfigAndNoPluginDirs_AndSaneTimeouts()
    {
        // M1: Internal timeouts comfortably below Hydrate's 45s provider timeout.
        Assert.Equal(TimeSpan.FromSeconds(15), YtDlpStreamHelper.DefaultPreviewTimeout);
        Assert.Equal(TimeSpan.FromSeconds(35), YtDlpStreamHelper.DefaultDownloadTimeout);
        Assert.Equal(TimeSpan.FromSeconds(25), StreamPipeline.DefaultPerSourceTimeout);

        // H1: All 4 yt-dlp invocations include --ignore-config and --no-plugin-dirs.
        var previewArgs = YtDlpStreamHelper.BuildPreviewArgs(
            new StreamRequest { Mode = "preview", VideoId = "dQw4w9WgXcQ", WebmPlayable = true },
            out _);
        Assert.NotNull(previewArgs);
        Assert.Contains("--ignore-config", previewArgs);
        Assert.Contains("--no-plugin-dirs", previewArgs);

        var downloadArgs = YtDlpStreamHelper.BuildDownloadArgs(
            new StreamRequest { Mode = "smartShuffle", VideoId = "dQw4w9WgXcQ", WebmPlayable = false },
            @"C:\Temp\stream.%(ext)s",
            ffmpegDirectory: null,
            out _,
            out var usedMaxDownloads);
        Assert.NotNull(downloadArgs);
        Assert.Contains("--ignore-config", downloadArgs);
        Assert.Contains("--no-plugin-dirs", downloadArgs);
        Assert.False(usedMaxDownloads);

        var updateArgs = YtDlpStreamHelper.BuildUpdateArgs();
        Assert.Contains("--ignore-config", updateArgs);
        Assert.Contains("--no-plugin-dirs", updateArgs);
        Assert.Contains("-U", updateArgs);

        var versionArgs = YtDlpStreamHelper.BuildVersionArgs();
        Assert.Contains("--ignore-config", versionArgs);
        Assert.Contains("--no-plugin-dirs", versionArgs);
        Assert.Contains("--version", versionArgs);
    }

    [Fact]
    public void YtDlpHelper_FormatSelectorsAndSearchDurationFilters_AndQuerySanitization()
    {
        // M3: Preview includes [protocol=https] and webmPlayable=false drops Opus fallback completely.
        var previewWebmArgs = YtDlpStreamHelper.BuildPreviewArgs(
            new StreamRequest { Mode = "preview", Title = "Song", Artists = ["Artist"], DurationMs = 213_000, WebmPlayable = true },
            out var previewVid)!;
        Assert.Null(previewVid);
        Assert.Equal(
            "bestaudio[protocol=https][acodec=opus]/bestaudio[protocol=https][acodec^=opus]/bestaudio[protocol=https][acodec^=mp4a]",
            previewWebmArgs[previewWebmArgs.IndexOf("-f") + 1]);
        Assert.Equal("duration>=203 & duration<=223", previewWebmArgs[previewWebmArgs.IndexOf("--match-filter") + 1]);
        Assert.Equal("1", previewWebmArgs[previewWebmArgs.IndexOf("--max-downloads") + 1]);
        Assert.Equal("ytsearch5:Artist - Song", previewWebmArgs[^1]);

        var previewMp4Args = YtDlpStreamHelper.BuildPreviewArgs(
            new StreamRequest { Mode = "preview", VideoId = "dQw4w9WgXcQ", DurationMs = 213_000, WebmPlayable = false },
            out var directVid)!;
        Assert.Equal("dQw4w9WgXcQ", directVid);
        Assert.Equal("bestaudio[protocol=https][acodec^=mp4a]", previewMp4Args[previewMp4Args.IndexOf("-f") + 1]);
        Assert.DoesNotContain("--match-filter", previewMp4Args);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", previewMp4Args[^1]);

        // M4: SmartShuffle search uses +/- 6s tolerance + --max-downloads 1 + ytsearch5:
        var dlArgs = YtDlpStreamHelper.BuildDownloadArgs(
            new StreamRequest { Mode = "smartShuffle", Title = "Song", Artists = ["Artist"], DurationMs = 213_000, WebmPlayable = false },
            @"C:\Temp\stream.%(ext)s",
            ffmpegDirectory: null,
            out _,
            out var usedMaxDownloads)!;
        Assert.True(usedMaxDownloads);
        Assert.Equal("bestaudio[acodec^=mp4a]", dlArgs[dlArgs.IndexOf("-f") + 1]);
        Assert.Equal("duration>=207 & duration<=219", dlArgs[dlArgs.IndexOf("--match-filter") + 1]);
        Assert.Equal("1", dlArgs[dlArgs.IndexOf("--max-downloads") + 1]);
        Assert.Equal("ytsearch5:Artist - Song", dlArgs[^1]);

        // Duration lower bound floored at 1s for very short tracks
        Assert.Equal("duration>=1 & duration<=13", YtDlpStreamHelper.BuildDurationMatchFilter(3_000, forPreview: true));
        Assert.Equal("duration>=1 & duration<=9", YtDlpStreamHelper.BuildDurationMatchFilter(3_000, forPreview: false));
        Assert.Null(YtDlpStreamHelper.BuildDurationMatchFilter(null, forPreview: true));
        Assert.Null(YtDlpStreamHelper.BuildDurationMatchFilter(0, forPreview: false));

        // Search query sanitization strips leading '-' on terms and double quotes while keeping internal hyphens
        var sanitizedTarget = YtDlpStreamHelper.BuildTarget(
            new StreamRequest { Title = "\"- Intro\" -Remix", Artists = ["\"Blink-182\""] },
            out _);
        Assert.Equal("ytsearch1:Blink-182 - Intro Remix", sanitizedTarget);
        Assert.Null(YtDlpStreamHelper.BuildTarget(new StreamRequest { Title = "--- \"\"", Artists = ["Artist"] }, out _));

        // ParsePreviewOutput scans forward so ytsearch5: returns the first valid match
        const string multiPreviewOutput =
            "[download] skipping candidate\n" +
            "opus\twebm\thttp://insecure.example/ignored\n" +
            "opus\twebm\thttps://rr1.googlevideo.com/first-match\n" +
            "mp4a.40.2\tm4a\thttps://rr2.googlevideo.com/second-match\n";
        var firstMatch = YtDlpStreamHelper.ParsePreviewOutput(multiPreviewOutput);
        Assert.NotNull(firstMatch);
        Assert.Equal("https://rr1.googlevideo.com/first-match", firstMatch.Url);
        Assert.Equal("audio/webm", firstMatch.ContentType);
    }

    [Fact]
    public async Task YtDlpHelper_DownloadExitCode101AcceptedWhenFileReported_RejectedWhenNoFile()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-101");
        Directory.CreateDirectory(stagingDir);

        var outFile = Path.Combine(stagingDir, "stream.webm");
        string stubCmd;
        string emptyStubCmd;
        if (OperatingSystem.IsWindows())
        {
            stubCmd = Path.Combine(_tempDir, "yt-dlp-exit101.cmd");
            await File.WriteAllTextAsync(
                stubCmd,
                $"""
                @echo off
                <nul set /p "=1234567890123456"> "{outFile}"
                echo opus	dQw4w9WgXcQ	{outFile}
                exit /b 101
                """);
            emptyStubCmd = Path.Combine(_tempDir, "yt-dlp-exit101-empty.cmd");
            await File.WriteAllTextAsync(emptyStubCmd, "@echo off\r\nexit /b 101\r\n");
        }
        else
        {
            stubCmd = Path.Combine(_tempDir, "yt-dlp-exit101.sh");
            TestPlatform.WriteUnixScript(
                stubCmd,
                $"""
                printf '1234567890123456' > '{outFile}'
                printf 'opus\tdQw4w9WgXcQ\t%s\n' '{outFile}'
                exit 101

                """);
            emptyStubCmd = Path.Combine(_tempDir, "yt-dlp-exit101-empty.sh");
            TestPlatform.WriteUnixScript(emptyStubCmd, "exit 101\n");
        }

        using var stderr = new StringWriter();
        var helper = new YtDlpStreamHelper(stubCmd, ffmpegDirectory: null, stderr);
        var req = new StreamRequest
        {
            Mode = "smartShuffle",
            Title = "Never Gonna Give You Up",
            Artists = ["Rick Astley"],
            DurationMs = 213_000,
            WebmPlayable = true,
            MaxBytes = 1024 * 1024,
            StagingDirectory = stagingDir,
        };

        var result = await helper.DownloadToStagingAsync(req, stagingDir, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(outFile, result.FilePath);
        Assert.Equal("Opus", result.Codec);
        Assert.Equal("dQw4w9WgXcQ", result.VideoId);

        // Exit 101 with NO after_move output must return null
        var emptyHelper = new YtDlpStreamHelper(emptyStubCmd, ffmpegDirectory: null, stderr);
        var emptyResult = await emptyHelper.DownloadToStagingAsync(req, stagingDir, CancellationToken.None);
        Assert.Null(emptyResult);
    }

    [Fact]
    public async Task SmartShuffle_PreDownloadDurationCheck_SkipsWrongEditsWithoutDownloading()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-duration");
        Directory.CreateDirectory(stagingDir);

        // TIDAL: native ID is 400s (extended live version), FindEquivalent is 220s (+7s > 6s tolerance).
        // NEITHER should be downloaded!
        var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Tidal,
                Title = "Hit Song (Live)",
                Artists = "Artist",
                Duration = "400",
            }),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "tidal-wrong-edit",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
                Duration = "220", // +7s off from 213_000 ms -> rejected before download
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new InvalidOperationException("Should never download duration-mismatched candidates"),
        };

        // Deezer: returns candidate at 219s (+6s, exact inclusive boundary) -> accepted & downloaded!
        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-exact-boundary",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
                Duration = "219",
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([tidal, deezer], ytdlp: null, stderr);

        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Hit Song",
                Artists = ["Artist"],
                DurationMs = 213_000,
                TidalId = "tidal-live-400",
                MaxBytes = 10 * 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.Deezer, res.Source);
        Assert.Single(tidal.NativeIdCalls);
        Assert.Single(tidal.FindEquivalentCalls);
        Assert.Empty(tidal.DownloadTrackIds); // Skipped BEFORE downloading!
        Assert.Equal(["dz-exact-boundary"], deezer.DownloadTrackIds);
        Assert.Contains("duration mismatch", stderr.ToString());

        // Boundary helper checks
        Assert.True(StreamPipeline.IsCandidateDurationAcceptable(213_000, "207", out _));
        Assert.True(StreamPipeline.IsCandidateDurationAcceptable(213_000, "219", out _));
        Assert.False(StreamPipeline.IsCandidateDurationAcceptable(213_000, "206", out _));
        Assert.False(StreamPipeline.IsCandidateDurationAcceptable(213_000, "220", out _));
        Assert.True(StreamPipeline.IsCandidateDurationAcceptable(213_000, "0", out _));
        Assert.True(StreamPipeline.IsCandidateDurationAcceptable(null, "999", out _));
    }

    [Fact]
    public async Task SmartShuffle_PerSourceTimeout_MovesToNextSourceWhenFirstStalls()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-persource-timeout");
        Directory.CreateDirectory(stagingDir);

        var stalledTidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = async (_, _, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new MatchResult(null, MatchKind.NotFound);
            },
        };

        var fastDeezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-fast",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([stalledTidal, fastDeezer], ytdlp: null, stderr, perSourceTimeout: TimeSpan.FromMilliseconds(250));

        var sw = Stopwatch.StartNew();
        var execution = await pipeline.ExecuteWithOutcomeAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Fast Fallback",
                Artists = ["Artist"],
                MaxBytes = 10 * 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);
        sw.Stop();

        Assert.Equal(0, execution.ExitCode);
        Assert.True(execution.Response.Found);
        Assert.Equal(SourceIds.Deezer, execution.Response.Source);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast per-source fallback, took {sw.Elapsed}.");
        Assert.Contains("timed out", stderr.ToString());
    }

    [Fact]
    public async Task SmartShuffle_CapsLosslessToCdQuality_WhileWishlistPreservesHiRes()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-cd-cap");
        Directory.CreateDirectory(stagingDir);

        var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-cd",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".flac";
                File.WriteAllBytes(p, BuildMinimalFlacBytes());
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([tidal], ytdlp: null, stderr);
        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "CD Track",
                Artists = ["Artist"],
                MaxBytes = 10 * 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal], quality: CliQuality.Lossless),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal([true], tidal.DownloadPreferCdLosslessFlags);

        // Backend quality selectors: cap to 16-bit CD lossless when preferCdLossless=true, preserve Hi-Res when false.
        Assert.Equal(DownloadQuality.Lossless, FluentDLBackendFactory.SelectQobuzDownloadQuality(CliQuality.Lossless, savedQualityIndex: 3, preferCdLossless: true));
        Assert.Equal(DownloadQuality.Setting, FluentDLBackendFactory.SelectQobuzDownloadQuality(CliQuality.Lossless, savedQualityIndex: 3, preferCdLossless: false));
        Assert.Equal(DownloadQuality.Mp3, FluentDLBackendFactory.SelectQobuzDownloadQuality(CliQuality.Mp3, savedQualityIndex: 3, preferCdLossless: true));

        Assert.Equal("LOSSLESS", FluentDLBackendFactory.SelectTidalDownloadQuality(CliQuality.Lossless, currentQuality: "HI_RES_LOSSLESS", preferCdLossless: true));
        Assert.Equal("HI_RES_LOSSLESS", FluentDLBackendFactory.SelectTidalDownloadQuality(CliQuality.Lossless, currentQuality: "HI_RES_LOSSLESS", preferCdLossless: false));
        Assert.Equal("HIGH", FluentDLBackendFactory.SelectTidalDownloadQuality(CliQuality.Mp3, currentQuality: "HI_RES_LOSSLESS", preferCdLossless: true));
    }

    [Fact]
    public async Task SmartShuffle_ExitCode_NonZeroWhenZeroSourcesConnect_ZeroOnNormalMiss()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-exitcode");
        Directory.CreateDirectory(stagingDir);

        // 1. All requested sources fail to connect -> ExitCode 1 + NoSourcesConnected=true + Found=false
        var disconnectedTidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL") { Connected = false, ConnectDiagnostic = "Not signed in" };
        var disconnectedDeezer = new StubSourceBackend(SourceIds.Deezer, "Deezer") { Connected = false, ConnectDiagnostic = "No ARL" };
        var disconnectedQobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz") { Connected = false, ConnectDiagnostic = "No token" };

        using var stderr1 = new StringWriter();
        var pipelineDisconnected = new StreamPipeline([disconnectedTidal, disconnectedDeezer, disconnectedQobuz], ytdlp: null, stderr1);
        var outcomeDisconnected = await pipelineDisconnected.ExecuteWithOutcomeAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Any Song",
                Artists = ["Any Artist"],
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer, SourceIds.Qobuz]),
            CancellationToken.None);

        Assert.False(outcomeDisconnected.Response.Found);
        Assert.Equal(1, outcomeDisconnected.ExitCode);
        Assert.True(outcomeDisconnected.NoSourcesConnected);
        Assert.Contains("No requested stream sources connected", stderr1.ToString());

        // 2. At least one source connects, normal track miss -> ExitCode 0 + NoSourcesConnected=false
        var connectedTidalMiss = new StubSourceBackend(SourceIds.Tidal, "TIDAL") { Connected = true };
        using var stderr2 = new StringWriter();
        var pipelineNormalMiss = new StreamPipeline([connectedTidalMiss, disconnectedDeezer], ytdlp: null, stderr2);
        var outcomeMiss = await pipelineNormalMiss.ExecuteWithOutcomeAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Obscure Track",
                Artists = ["Nobody"],
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.Tidal, SourceIds.Deezer]),
            CancellationToken.None);

        Assert.False(outcomeMiss.Response.Found);
        Assert.Equal(0, outcomeMiss.ExitCode);
        Assert.False(outcomeMiss.NoSourcesConnected);
    }

    [Fact]
    public async Task SmartShuffle_PreferYtdlpFallsBackToBuiltInYoutubeBackendWhenYtDlpFails()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-yt-prefer-fallback");
        Directory.CreateDirectory(stagingDir);

        var failingYtDlp = new StubYtDlpStreamClient
        {
            IsAvailable = true,
            OnDownload = (_, _, _) => Task.FromResult<YtDlpDownloadResult?>(null),
        };

        var builtInYoutube = new StubSourceBackend(SourceIds.YouTube, "YouTube")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dQw4w9WgXcQ",
                Source = SourceIds.YouTube,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Close)),
            OnDownload = (_, pathNoExt, _, _, _) =>
            {
                var p = pathNoExt + ".opus";
                File.WriteAllBytes(p, new byte[2048]);
                return Task.FromResult(p);
            },
        };

        using var stderr = new StringWriter();
        var pipeline = new StreamPipeline([builtInYoutube], failingYtDlp, stderr);
        var res = await pipeline.ExecuteAsync(
            new StreamRequest
            {
                Mode = "smartShuffle",
                Title = "Fallback Song",
                Artists = ["Artist"],
                WebmPlayable = true,
                MaxBytes = 1024 * 1024,
                StagingDirectory = stagingDir,
            },
            MakeStreamOptions(sources: [SourceIds.YouTube], preferYtdlp: true),
            CancellationToken.None);

        Assert.True(res.Found);
        Assert.Equal(SourceIds.YouTube, res.Source);
        Assert.Equal("dQw4w9WgXcQ", res.VideoId);
        Assert.Contains("falling back to built-in YouTube source", stderr.ToString());
    }

    [Fact]
    public void AudioMetadataReader_NormalizesAiffBeforeGenericPcmWav()
    {
        Assert.Equal("AIFF", AudioMetadataReader.NormalizeCodec(".aiff", null, "PCM Audio"));
        Assert.Equal("AIFF", AudioMetadataReader.NormalizeCodec(".aif", null, "Linear PCM"));
        Assert.Equal("WAV", AudioMetadataReader.NormalizeCodec(".wav", null, "PCM Audio"));
    }

    [WindowsFact]
    public async Task YtDlpHelper_IsPathInsideDirectory_RejectsReparsePointJunctions()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-reparse");
        var outsideDir = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(outsideDir);

        var outsideFile = Path.Combine(outsideDir, "secret.flac");
        await File.WriteAllBytesAsync(outsideFile, BuildMinimalFlacBytes());

        var junctionDir = Path.Combine(stagingDir, "linked");
        var mklink = await YtDlpStreamHelper.RunProcessAsync(
            "cmd.exe",
            ["/c", "mklink", "/J", junctionDir, outsideDir],
            timeout: TimeSpan.FromSeconds(5),
            ct: CancellationToken.None);

        Assert.Equal(0, mklink.ExitCode);
        var escapedFile = Path.Combine(junctionDir, "secret.flac");
        Assert.True(File.Exists(escapedFile));

        // Lexical prefix looks inside stagingDir, but ReparsePoint check must reject it!
        Assert.False(YtDlpStreamHelper.IsPathInsideDirectory(escapedFile, stagingDir));
        Assert.False(YtDlpStreamHelper.IsPathInsideDirectory(junctionDir, stagingDir));

        // Regular file inside stagingDir is still accepted.
        var legitimateFile = Path.Combine(stagingDir, "ok.flac");
        await File.WriteAllBytesAsync(legitimateFile, BuildMinimalFlacBytes());
        Assert.True(YtDlpStreamHelper.IsPathInsideDirectory(legitimateFile, stagingDir));
    }

    [UnixFact]
    public async Task YtDlpHelper_IsPathInsideDirectory_RejectsSymlinksOnUnix()
    {
        var stagingDir = Path.Combine(_tempDir, "stage-symlink");
        var outsideDir = Path.Combine(_tempDir, "outside-secret-unix");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(outsideDir);

        var outsideFile = Path.Combine(outsideDir, "secret.flac");
        await File.WriteAllBytesAsync(outsideFile, BuildMinimalFlacBytes());

        var linkedDir = Path.Combine(stagingDir, "linked");
        Directory.CreateSymbolicLink(linkedDir, outsideDir);
        var linkedFile = Path.Combine(stagingDir, "linked-file.flac");
        File.CreateSymbolicLink(linkedFile, outsideFile);

        Assert.True(File.Exists(Path.Combine(linkedDir, "secret.flac")));
        Assert.False(YtDlpStreamHelper.IsPathInsideDirectory(Path.Combine(linkedDir, "secret.flac"), stagingDir));
        Assert.False(YtDlpStreamHelper.IsPathInsideDirectory(linkedDir, stagingDir));
        Assert.False(YtDlpStreamHelper.IsPathInsideDirectory(linkedFile, stagingDir));

        var legitimateFile = Path.Combine(stagingDir, "ok.flac");
        await File.WriteAllBytesAsync(legitimateFile, BuildMinimalFlacBytes());
        Assert.True(YtDlpStreamHelper.IsPathInsideDirectory(legitimateFile, stagingDir));
    }

    [Fact]
    public async Task YtDlpHelper_RunProcessAsync_BoundedPostExitDrainDoesNotTurnNormalExitIntoTimeout()
    {
        // Parent echoes output and exits 0 while a spawned background child inherits stdout/stderr handles.
        var (fileName, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo captured-line & start /b cmd /c ping -n 6 127.0.0.1 >nul" })
            : ("/bin/sh", new[] { "-c", "echo captured-line; sleep 6 &" });
        var sw = Stopwatch.StartNew();
        var run = await YtDlpStreamHelper.RunProcessAsync(
            fileName,
            arguments,
            timeout: TimeSpan.FromSeconds(15),
            ct: CancellationToken.None,
            drainTimeout: TimeSpan.FromMilliseconds(350));
        sw.Stop();

        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("captured-line", run.Stdout);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Drain should finish promptly instead of waiting 15s; took {sw.Elapsed}.");
    }

    [Fact]
    public async Task EndToEnd_StreamZeroSourcesConnectedExits1_AndUpdateYtdlpHandlesErrorsAndAlreadyLatest()
    {
        var cliExe = TestPlatform.ResolveCliExecutable();

        var emptySettings = Path.Combine(_tempDir, "EmptySettings-e2e.json");
        await File.WriteAllTextAsync(emptySettings, "{}");

        // 1. M6: smartShuffle when zero credentialed sources connect -> exit 1, exact {"found":false} on stdout, diagnostic on stderr
        var stagingDir = Path.Combine(_tempDir, "e2e-zero-sources");
        Directory.CreateDirectory(stagingDir);
        var streamReqJson = JsonSerializer.Serialize(new
        {
            protocolVersion = 1,
            mode = "smartShuffle",
            title = "Test Song",
            artists = new[] { "Test Artist" },
            maxBytes = 10 * 1024 * 1024,
            stagingDirectory = stagingDir,
        });

        var zeroConnectRun = await RunExeAsync(
            cliExe,
            ["stream", "--sources", "tidal,deezer,qobuz", "--settings", emptySettings],
            stdinText: streamReqJson);

        Assert.Equal(1, zeroConnectRun.ExitCode);
        AssertNoUtf8Bom(zeroConnectRun.StdoutBytes);
        var zeroConnectLines = StrictUtf8NoBom.GetString(zeroConnectRun.StdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("""{"found":false}""", Assert.Single(zeroConnectLines));
        Assert.Contains("No requested stream sources connected", StrictUtf8NoBom.GetString(zeroConnectRun.StderrBytes));

        // 2. update-ytdlp when Process.Start throws (corrupt/non-executable .exe) -> exit 1 + valid JSON report with error
        var brokenExe = Path.Combine(_tempDir, "broken-yt-dlp.exe");
        await File.WriteAllTextAsync(brokenExe, "not a valid PE binary");
        var brokenRun = await RunExeAsync(
            cliExe,
            ["update-ytdlp", "--ytdlp", brokenExe, "--settings", emptySettings]);

        Assert.Equal(1, brokenRun.ExitCode);
        AssertNoUtf8Bom(brokenRun.StdoutBytes);
        var brokenLines = StrictUtf8NoBom.GetString(brokenRun.StdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        using (var doc = JsonDocument.Parse(Assert.Single(brokenLines)))
        {
            Assert.False(doc.RootElement.GetProperty("updated").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyLatest").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }

        // 3. update-ytdlp when yt-dlp reports "is up to date" -> exit 0, updated=false, alreadyLatest=true, error=null
        var upToDateCmd = WriteYtDlpStub(
            "yt-dlp-uptodate",
            "2026.03.17",
            ["Current version: stable@2026.03.17 from yt-dlp/yt-dlp", "yt-dlp is up to date (stable@2026.03.17)"]);

        var upToDateRun = await RunExeAsync(
            cliExe,
            ["update-ytdlp", "--ytdlp", upToDateCmd, "--settings", emptySettings]);

        Assert.Equal(0, upToDateRun.ExitCode);
        AssertNoUtf8Bom(upToDateRun.StdoutBytes);
        var upToDateLines = StrictUtf8NoBom.GetString(upToDateRun.StdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        using (var doc = JsonDocument.Parse(Assert.Single(upToDateLines)))
        {
            Assert.False(doc.RootElement.GetProperty("updated").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyLatest").GetBoolean());
            Assert.Equal("2026.03.17", doc.RootElement.GetProperty("version").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("error").ValueKind);
        }

        // 4. update-ytdlp when yt-dlp actually updates -> exit 0, updated=true, alreadyLatest=false, error=null
        var updatedCmd = WriteYtDlpStub("yt-dlp-updated", "2026.04.01", ["Updated yt-dlp to stable@2026.04.01"]);

        var updatedRun = await RunExeAsync(
            cliExe,
            ["update-ytdlp", "--ytdlp", updatedCmd, "--settings", emptySettings]);

        Assert.Equal(0, updatedRun.ExitCode);
        AssertNoUtf8Bom(updatedRun.StdoutBytes);
        var updatedLines = StrictUtf8NoBom.GetString(updatedRun.StdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        using (var doc = JsonDocument.Parse(Assert.Single(updatedLines)))
        {
            Assert.True(doc.RootElement.GetProperty("updated").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyLatest").GetBoolean());
            Assert.Equal("2026.04.01", doc.RootElement.GetProperty("version").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("error").ValueKind);
        }
    }

    // A fake yt-dlp that requires --ignore-config and --no-plugin-dirs, prints the version for --version and the
    // given lines for -U. A .cmd file on Windows and an executable shell script on Linux and macOS.
    private string WriteYtDlpStub(string name, string version, string[] updateLines)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_tempDir, name + ".cmd");
            File.WriteAllText(
                cmd,
                string.Join("\r\n",
                [
                    "@echo off",
                    "set \"ARGS=%*\"",
                    "echo %ARGS% | findstr /C:\"--ignore-config\" >nul || exit /b 91",
                    "echo %ARGS% | findstr /C:\"--no-plugin-dirs\" >nul || exit /b 92",
                    $"echo %ARGS% | findstr /C:\"--version\" >nul && (echo {version}& exit /b 0)",
                    .. updateLines.Select(l => "echo " + l),
                    "exit /b 0",
                    "",
                ]));
            return cmd;
        }

        var script = Path.Combine(_tempDir, name + ".sh");
        TestPlatform.WriteUnixScript(
            script,
            string.Join("\n",
            [
                "case \" $* \" in *' --ignore-config '*) ;; *) exit 91 ;; esac",
                "case \" $* \" in *' --no-plugin-dirs '*) ;; *) exit 92 ;; esac",
                $"case \" $* \" in *' --version '*) echo '{version}'; exit 0 ;; esac",
                .. updateLines.Select(l => $"echo '{l}'"),
                "exit 0",
                "",
            ]));
        return script;
    }

    private static async Task<(int ExitCode, byte[] StdoutBytes, byte[] StderrBytes)> RunExeAsync(
        string exePath,
        string[] args,
        string? stdinText = null)
    {
        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        // Keep any developer FLUENTDL_* environment variables out of child test runs.
        foreach (var name in startInfo.Environment.Keys.Where(k => k.StartsWith("FLUENTDL_", StringComparison.OrdinalIgnoreCase)).ToList())
            startInfo.Environment.Remove(name);

        using var proc = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start fluentdl-cli.exe.");
        if (stdinText is not null)
        {
            var stdinBytes = StrictUtf8NoBom.GetBytes(stdinText);
            await proc.StandardInput.BaseStream.WriteAsync(stdinBytes);
            await proc.StandardInput.BaseStream.FlushAsync();
            proc.StandardInput.Close();
        }

        using var stdoutMs = new MemoryStream();
        using var stderrMs = new MemoryStream();
        await Task.WhenAll(
            proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs),
            proc.StandardError.BaseStream.CopyToAsync(stderrMs),
            proc.WaitForExitAsync());

        return (proc.ExitCode, stdoutMs.ToArray(), stderrMs.ToArray());
    }

    private static void AssertNoUtf8Bom(byte[] bytes)
    {
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        Assert.False(hasBom, "Output must be pure UTF-8 without a byte order mark (BOM).");
    }

    // -------------------------------------------------------------------------
    // Test stubs
    // -------------------------------------------------------------------------

    private sealed class StubYtDlpStreamClient : IYtDlpStreamClient
    {
        public bool IsAvailable { get; init; } = true;
        public Func<StreamRequest, CancellationToken, Task<YtDlpPreviewResult?>>? OnPreview { get; init; }
        public Func<StreamRequest, string, CancellationToken, Task<YtDlpDownloadResult?>>? OnDownload { get; init; }

        public Task<YtDlpPreviewResult?> ResolvePreviewUrlAsync(StreamRequest request, CancellationToken ct) =>
            OnPreview is not null ? OnPreview(request, ct) : Task.FromResult<YtDlpPreviewResult?>(null);

        public Task<YtDlpDownloadResult?> DownloadToStagingAsync(StreamRequest request, string stagingDirectory, CancellationToken ct) =>
            OnDownload is not null ? OnDownload(request, stagingDirectory, ct) : Task.FromResult<YtDlpDownloadResult?>(null);
    }

    private sealed class StubSourceBackend(string id, string displayName) : ISourceBackend
    {
        public string Id => id;
        public string DisplayName => displayName;
        public bool Connected { get; set; } = true;
        public string? ConnectDiagnostic { get; set; }

        public List<string> NativeIdCalls { get; } = [];
        public List<(SongSearchObject Seed, string? Isrc, bool Strict)> FindEquivalentCalls { get; } = [];
        public List<string> DownloadTrackIds { get; } = [];
        public List<bool> DownloadPreferCdLosslessFlags { get; } = [];

        public Func<bool, CancellationToken, Task<SourceConnectOutcome>>? OnConnect { get; init; }
        public Func<string, CancellationToken, Task<SongSearchObject?>>? OnResolveNativeId { get; init; }
        public Func<SongSearchObject, string?, bool, CancellationToken, Task<MatchResult>>? OnFindEquivalent { get; init; }
        public Func<SongSearchObject, string, CliQuality, IProgress<ProgressData>?, CancellationToken, Task<string>>? OnDownload { get; init; }

        public Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct) =>
            OnConnect is not null
                ? OnConnect(dryRun, ct)
                : Task.FromResult(new SourceConnectOutcome(Connected, ConnectDiagnostic));

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct)
        {
            NativeIdCalls.Add(nativeId);
            return OnResolveNativeId is not null
                ? OnResolveNativeId(nativeId, ct)
                : Task.FromResult<SongSearchObject?>(null);
        }

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct)
        {
            FindEquivalentCalls.Add((seed, isrc, strictIsrc));
            return OnFindEquivalent is not null
                ? OnFindEquivalent(seed, isrc, strictIsrc, ct)
                : Task.FromResult(new MatchResult(null, MatchKind.NotFound));
        }

        public Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct) =>
            Task.FromResult(track);

        public Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            DownloadTrackIds.Add(track.Id);
            DownloadPreferCdLosslessFlags.Add(preferCdLossless);
            if (OnDownload is null)
                throw new InvalidOperationException("No download handler configured.");
            return OnDownload(track, pathWithoutExtension, quality, progress, ct);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
