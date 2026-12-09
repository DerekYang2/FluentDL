using System.Text.Json;
using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class WishlistDownloadPipelineTests
{
    private static CliOptions MakeOptions(
        IReadOnlyList<string>? sources = null,
        CliQuality quality = CliQuality.Lossless,
        bool removeDone = false,
        bool strictIsrc = false,
        bool dryRun = false,
        bool allowLossy = false,
        bool includeOwned = false) =>
        new(
            Command: CliCommandKind.WishlistDownload,
            Sources: sources ?? [SourceIds.Qobuz, SourceIds.Tidal, SourceIds.Deezer],
            Quality: quality,
            OutputDirectory: @"C:\Music",
            SettingsPath: null,
            RemoveDone: removeDone,
            StrictIsrc: strictIsrc,
            DryRun: dryRun,
            AllowLossy: allowLossy,
            IncludeOwned: includeOwned);

    private static List<JsonElement> ParseLines(string stdout)
    {
        var result = new List<JsonElement>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            result.Add(doc.RootElement.Clone());
        }
        return result;
    }

    [Fact]
    public async Task NativeIdLookup_DownloadsAndTagsWithProgressAndRemoveDone()
    {
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Qobuz,
                Title = "Digital Love",
                Artists = "Daft Punk",
                AlbumName = "Discovery",
                Isrc = "GBDUW0000059",
            }),
            OnDownload = (track, pathNoExt, quality, progress, _) =>
            {
                Assert.Equal(CliQuality.Lossless, quality);
                progress?.Report(new ProgressData { currentBytes = 500, totalBytes = 1000 });
                progress?.Report(new ProgressData { currentBytes = 1000, totalBytes = 1000 });
                return Task.FromResult(pathNoExt + ".flac");
            },
        };

        var payload = new WishlistInputPayload
        {
            Items =
            [
                new WishlistItem
                {
                    Id = 7,
                    Title = "Digital Love",
                    Artists = ["Daft Punk"],
                    Album = "Discovery",
                    Isrc = "GBDUW0000059",
                    QobuzId = "999111",
                    DurationMs = 298000,
                },
            ],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(payload, MakeOptions(sources: [SourceIds.Qobuz], removeDone: true), @"C:\Music", null, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(["999111"], qobuz.NativeIdCalls);
        Assert.Empty(qobuz.FindEquivalentCalls);
        Assert.Single(qobuz.TagCalls);

        var events = ParseLines(stdout.ToString());
        Assert.Equal("status", events[0].GetProperty("type").GetString());
        Assert.Equal("Connected: Qobuz", events[0].GetProperty("message").GetString());

        Assert.Contains(events, e => e.GetProperty("type").GetString() == "progress"
            && e.GetProperty("id").GetInt64() == 7
            && e.GetProperty("percent").GetInt32() is > 15 and <= 90);

        var done = events[^1];
        Assert.Equal("done", done.GetProperty("type").GetString());
        Assert.Equal(7, done.GetProperty("id").GetInt64());
        Assert.Equal("Downloaded (Qobuz)", done.GetProperty("status").GetString());
        Assert.Equal(@"C:\Music\1. Daft Punk - Digital Love [GBDUW0000059].flac", done.GetProperty("path").GetString());
        Assert.True(done.GetProperty("remove").GetBoolean());
    }

    [Fact]
    public async Task CrossSourceConversion_DeezerItemResolvesOnQobuzWithStrictIsrc()
    {
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, isrc, strict, _) =>
            {
                Assert.Equal("USDMG1260805", isrc);
                Assert.True(strict);
                Assert.Equal("243", seed.Duration);
                return Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "q-42",
                    Source = SourceIds.Qobuz,
                    Title = "Ho Hey",
                    Artists = "The Lumineers",
                    AlbumName = "The Lumineers",
                    Isrc = isrc,
                }, MatchKind.Exact));
            },
            OnDownload = (_, pathNoExt, _, _, _) => Task.FromResult(pathNoExt + ".flac"),
        };

        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer");

        var payload = new WishlistInputPayload
        {
            Items =
            [
                new WishlistItem
                {
                    Id = 10,
                    Title = "Ho Hey",
                    Artists = ["The Lumineers"],
                    Album = "The Lumineers",
                    Isrc = "USDMG1260805",
                    DeezerId = "69549556",
                    DurationMs = 243120,
                    Source = "deezer",
                },
            ],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz, deezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Deezer], strictIsrc: true),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Single(qobuz.FindEquivalentCalls);
        Assert.Empty(deezer.NativeIdCalls);
        Assert.Empty(deezer.FindEquivalentCalls);

        var done = ParseLines(stdout.ToString())[^1];
        Assert.Equal("done", done.GetProperty("type").GetString());
        Assert.Equal("Downloaded (Qobuz)", done.GetProperty("status").GetString());
        // When --remove-done is omitted on a real download, "remove" is omitted so Hydrate's AutoRemoveDone decides.
        Assert.False(done.TryGetProperty("remove", out _));
    }

    [Fact]
    public async Task DeadDeezerNativeId_FallsBackToEquivalentSearch_AndFirstSourceDownloadErrorFallsBackToSecondSource()
    {
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, isrc, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-locked",
                Source = SourceIds.Qobuz,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new IOException("Region locked on Qobuz"),
        };

        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            // Simulate withdrawn/unreadable native Deezer ID returning null
            OnResolveNativeId = (_, _) => Task.FromResult<SongSearchObject?>(null),
            OnFindEquivalent = (seed, isrc, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-live-id",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
                Isrc = isrc,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) => Task.FromResult(pathNoExt + ".flac"),
        };

        var payload = new WishlistInputPayload
        {
            Items =
            [
                new WishlistItem
                {
                    Id = 55,
                    Title = "Ho Hey",
                    Artists = ["The Lumineers"],
                    Isrc = "USDMG1260805",
                    DeezerId = "dead-id-69549556",
                },
            ],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz, deezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Deezer]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(["dead-id-69549556"], deezer.NativeIdCalls);
        Assert.Single(deezer.FindEquivalentCalls);

        var done = ParseLines(stdout.ToString())[^1];
        Assert.Equal("done", done.GetProperty("type").GetString());
        Assert.Equal(55, done.GetProperty("id").GetInt64());
        Assert.Equal("Downloaded (Deezer)", done.GetProperty("status").GetString());
        Assert.Contains("Region locked on Qobuz", stderr.ToString());
    }

    [Fact]
    public async Task DryRun_ResolvesWithoutDownloadingAndNeverSetsRemoveTrue()
    {
        var downloadCalled = false;
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-1",
                Source = SourceIds.Qobuz,
                Title = "Around the World",
                Artists = "Daft Punk",
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) =>
            {
                downloadCalled = true;
                throw new InvalidOperationException("Should not download during dry-run");
            },
        };

        var payload = new WishlistInputPayload
        {
            Items = [new WishlistItem { Id = 88, Title = "Around the World", Artists = ["Daft Punk"] }],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz], removeDone: true, dryRun: true),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.False(downloadCalled);

        var done = ParseLines(stdout.ToString())[^1];
        Assert.Equal("done", done.GetProperty("type").GetString());
        Assert.Equal(88, done.GetProperty("id").GetInt64());
        Assert.Contains("Matched (Qobuz", done.GetProperty("status").GetString());
        Assert.Equal("success", done.GetProperty("tone").GetString());
        Assert.False(done.TryGetProperty("path", out _));
        Assert.False(done.GetProperty("remove").GetBoolean());
    }

    [Fact]
    public async Task AllSourcesMiss_EmitsItemErrorAndCompletesBatch()
    {
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz");
        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer");

        var payload = new WishlistInputPayload
        {
            Items = [new WishlistItem { Id = 99, Title = "Nonexistent Song", Artists = ["Nobody"] }],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz, deezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Deezer]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);

        var err = ParseLines(stdout.ToString())[^1];
        Assert.Equal("error", err.GetProperty("type").GetString());
        Assert.Equal(99, err.GetProperty("id").GetInt64());
        Assert.Equal("Could not find a playable match", err.GetProperty("message").GetString());
    }

    [Fact]
    public async Task NoSourcesConnected_EmitsRunErrorWithHintAndReturnsNonZero()
    {
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz") { Connected = false, ConnectDiagnostic = "No token" };

        var payload = new WishlistInputPayload
        {
            Items = [new WishlistItem { Id = 1, Title = "Song", Artists = ["Artist"] }],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz]),
            @"C:\Music",
            settingsHint: "FluentDL is running and locks settings.dat",
            CancellationToken.None);

        Assert.Equal(1, exitCode);
        var evt = Assert.Single(ParseLines(stdout.ToString()));
        Assert.Equal("error", evt.GetProperty("type").GetString());
        Assert.False(evt.TryGetProperty("id", out _));
        Assert.Contains("settings.dat", evt.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Cancellation_StopsProcessingCleanly()
    {
        using var cts = new CancellationTokenSource();
        var matchedCount = 0;
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (seed, _, _, ct) =>
            {
                matchedCount++;
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "q-1",
                    Source = SourceIds.Qobuz,
                    Title = seed.Title,
                    Artists = seed.Artists,
                }, MatchKind.Exact));
            },
        };

        var payload = new WishlistInputPayload
        {
            Items =
            [
                new WishlistItem { Id = 1, Title = "First", Artists = ["Artist"] },
                new WishlistItem { Id = 2, Title = "Second", Artists = ["Artist"] },
            ],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.ExecuteAsync(payload, MakeOptions(sources: [SourceIds.Qobuz], dryRun: true), @"C:\Music", null, cts.Token));

        Assert.Equal(1, matchedCount);
    }

    [Fact]
    public async Task NetworkTimeoutTaskCanceledException_DoesNotAbortBatchAndFallsThrough()
    {
        // Simulate HttpClient timeouts throwing TaskCanceledException while ct is NOT cancelled across connect,
        // native lookup, match, and download.
        var timedOutConnect = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnConnect = (_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."),
        };

        var timedOutDownload = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
        {
            OnResolveNativeId = (_, _) => throw new TaskCanceledException("Native lookup timed out."),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "t-timeout",
                Source = SourceIds.Tidal,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new TaskCanceledException("Stream download timed out."),
        };

        var workingDeezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-ok-" + seed.Title,
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) => Task.FromResult(pathNoExt + ".flac"),
        };

        var payload = new WishlistInputPayload
        {
            Items =
            [
                new WishlistItem { Id = 1, Title = "First Track", Artists = ["Artist"], TidalId = "999" },
                new WishlistItem { Id = 2, Title = "Second Track", Artists = ["Artist"] },
            ],
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [timedOutConnect, timedOutDownload, workingDeezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            payload,
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Tidal, SourceIds.Deezer]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        var events = ParseLines(stdout.ToString());
        var doneEvents = events.Where(e => e.GetProperty("type").GetString() == "done").ToList();
        Assert.Equal(2, doneEvents.Count);
        Assert.Equal(1, doneEvents[0].GetProperty("id").GetInt64());
        Assert.Equal("Downloaded (Deezer)", doneEvents[0].GetProperty("status").GetString());
        Assert.Equal(2, doneEvents[1].GetProperty("id").GetInt64());
        Assert.Equal("Downloaded (Deezer)", doneEvents[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task StagingDirectory_MovesOnlyOnSuccessAndCleansUpOnDownloadAndTaggingErrors()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "stage-" + Guid.NewGuid().ToString("N"));
        var outputDir = Path.Combine(testRoot, "Library");
        var tempRoot = Path.Combine(testRoot, "CliTemp");
        Directory.CreateDirectory(testRoot);

        try
        {
            string? failingDownloadStagePath = null;
            string? failingTagStagePath = null;
            string? successDownloadStagePath = null;
            string? successTagStagePath = null;

            // Source 1 writes a partial file into staging, then throws mid-download.
            var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "q-partial",
                    Source = SourceIds.Qobuz,
                    Title = seed.Title,
                    Artists = seed.Artists,
                    AlbumName = "Album",
                    ReleaseDate = "2024-01-01",
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    failingDownloadStagePath = pathNoExt + ".flac";
                    Assert.StartsWith(tempRoot, failingDownloadStagePath, StringComparison.OrdinalIgnoreCase);
                    Assert.False(Directory.Exists(outputDir));
                    File.WriteAllBytes(failingDownloadStagePath, [1, 2, 3, 4]);
                    throw new IOException("Connection reset mid-stream");
                },
            };

            // Source 2 writes a corrupt file into staging, then fails during tagging.
            var tidal = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "t-corrupt",
                    Source = SourceIds.Tidal,
                    Title = seed.Title,
                    Artists = seed.Artists,
                    AlbumName = "Album",
                    ReleaseDate = "2024-01-01",
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    failingTagStagePath = pathNoExt + ".flac";
                    Assert.StartsWith(tempRoot, failingTagStagePath, StringComparison.OrdinalIgnoreCase);
                    File.WriteAllBytes(failingTagStagePath, [9, 9, 9]);
                    return Task.FromResult(failingTagStagePath);
                },
                OnWriteTags = (filePath, _, _) =>
                {
                    Assert.Equal(failingTagStagePath, filePath);
                    Assert.False(Directory.Exists(outputDir));
                    throw new InvalidDataException("Corrupt FLAC header");
                },
            };

            // Source 3 succeeds in staging, tags in staging, and only THEN moves into outputDir.
            var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "dz-good",
                    Source = SourceIds.Deezer,
                    Title = seed.Title,
                    Artists = seed.Artists,
                    AlbumName = "Album",
                    ReleaseDate = "2024-01-01",
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    successDownloadStagePath = pathNoExt + ".flac";
                    Assert.StartsWith(tempRoot, successDownloadStagePath, StringComparison.OrdinalIgnoreCase);
                    Assert.False(Directory.Exists(outputDir));
                    File.WriteAllBytes(successDownloadStagePath, [0x66, 0x4C, 0x61, 0x43, 0x01, 0x02]);
                    return Task.FromResult(successDownloadStagePath);
                },
                OnWriteTags = (filePath, _, _) =>
                {
                    successTagStagePath = filePath;
                    // Destination must still not exist while tagging is in progress.
                    Assert.False(Directory.Exists(outputDir));
                    return Task.CompletedTask;
                },
            };

            var settings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
            {
                [CliSettingKeys.Subfolders] = "true",
                [CliSettingKeys.SubfolderWildcard] = "\"{artist}/{year} - {album}\"",
            });

            var payload = new WishlistInputPayload
            {
                Items = [new WishlistItem { Id = 12, Title = "Clean Track", Artists = ["The Band"] }],
            };

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var pipeline = new WishlistDownloadPipeline(
                [qobuz, tidal, deezer],
                settings,
                new ProtocolWriter(stdout),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            var exitCode = await pipeline.ExecuteAsync(
                payload,
                MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Tidal, SourceIds.Deezer]),
                outputDir,
                null,
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.NotNull(failingDownloadStagePath);
            Assert.NotNull(failingTagStagePath);
            Assert.NotNull(successDownloadStagePath);
            Assert.Equal(successDownloadStagePath, successTagStagePath);

            // All staging files and per-run stage-* directories must be cleaned up.
            Assert.False(File.Exists(failingDownloadStagePath));
            Assert.False(File.Exists(failingTagStagePath));
            Assert.False(File.Exists(successDownloadStagePath));
            Assert.Empty(Directory.GetDirectories(tempRoot));

            // Only the final finished file exists in the library folder.
            var expectedFinal = Path.Combine(outputDir, "The Band", "2024 - Album", "1. The Band - Clean Track.flac");
            Assert.True(File.Exists(expectedFinal));
            Assert.Equal(new byte[] { 0x66, 0x4C, 0x61, 0x43, 0x01, 0x02 }, await File.ReadAllBytesAsync(expectedFinal));

            var done = ParseLines(stdout.ToString())[^1];
            Assert.Equal("done", done.GetProperty("type").GetString());
            Assert.Equal(expectedFinal, done.GetProperty("path").GetString());
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExistingFileAndOwnedItem_SkipDownloadingWithoutOverwriting()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "existing-" + Guid.NewGuid().ToString("N"));
        var outputDir = Path.Combine(testRoot, "Library");
        var tempRoot = Path.Combine(testRoot, "CliTemp");
        Directory.CreateDirectory(outputDir);

        try
        {
            var existingFile = Path.Combine(outputDir, "1. Daft Punk - Voyager.mp3");
            await File.WriteAllTextAsync(existingFile, "original-user-file");

            var downloadCalled = false;
            var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "q-1",
                    Source = SourceIds.Qobuz,
                    Title = seed.Title,
                    Artists = seed.Artists,
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    downloadCalled = true;
                    var path = pathNoExt + ".flac";
                    File.WriteAllText(path, "new-download");
                    return Task.FromResult(path);
                },
            };

            var payload = new WishlistInputPayload
            {
                Items =
                [
                    new WishlistItem { Id = 1, Title = "Owned Song", Artists = ["Daft Punk"], Owned = true },
                    new WishlistItem { Id = 2, Title = "Voyager", Artists = ["Daft Punk"], Owned = false },
                ],
            };

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var pipeline = new WishlistDownloadPipeline(
                [qobuz],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdout),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            var exitCode = await pipeline.ExecuteAsync(
                payload,
                MakeOptions(sources: [SourceIds.Qobuz], removeDone: false, includeOwned: false),
                outputDir,
                null,
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.False(downloadCalled);
            // Existing file on disk must remain untouched.
            Assert.Equal("original-user-file", await File.ReadAllTextAsync(existingFile));

            var doneEvents = ParseLines(stdout.ToString()).Where(e => e.GetProperty("type").GetString() == "done").ToList();
            Assert.Equal(2, doneEvents.Count);

            // Item 1: Owned skipped
            Assert.Equal(1, doneEvents[0].GetProperty("id").GetInt64());
            Assert.Equal("Already in library", doneEvents[0].GetProperty("status").GetString());
            Assert.False(doneEvents[0].TryGetProperty("path", out _));
            Assert.False(doneEvents[0].GetProperty("remove").GetBoolean());

            // Item 2: Existing file on disk skipped, remove=false when --remove-done not set
            Assert.Equal(2, doneEvents[1].GetProperty("id").GetInt64());
            Assert.Equal("Already on disk", doneEvents[1].GetProperty("status").GetString());
            Assert.Equal(existingFile, doneEvents[1].GetProperty("path").GetString());
            Assert.False(doneEvents[1].GetProperty("remove").GetBoolean());

            // With --remove-done and --include-owned: existing file emits remove=true and owned item downloads!
            using var stdout2 = new StringWriter();
            var pipeline2 = new WishlistDownloadPipeline(
                [qobuz],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdout2),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            var exitCode2 = await pipeline2.ExecuteAsync(
                payload,
                MakeOptions(sources: [SourceIds.Qobuz], removeDone: true, includeOwned: true),
                outputDir,
                null,
                CancellationToken.None);

            Assert.Equal(0, exitCode2);
            Assert.True(downloadCalled);
            var doneEvents2 = ParseLines(stdout2.ToString()).Where(e => e.GetProperty("type").GetString() == "done").ToList();
            Assert.Equal(2, doneEvents2.Count);
            Assert.Equal("Downloaded (Qobuz)", doneEvents2[0].GetProperty("status").GetString());
            Assert.True(doneEvents2[0].GetProperty("remove").GetBoolean());
            Assert.Equal("Already on disk", doneEvents2[1].GetProperty("status").GetString());
            Assert.True(doneEvents2[1].GetProperty("remove").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LosslessQuality_RejectsLossyDownloadsAndYouTubeTranscodesAndFallsThrough()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "lossless-" + Guid.NewGuid().ToString("N"));
        var outputDir = Path.Combine(testRoot, "Library");
        var tempRoot = Path.Combine(testRoot, "CliTemp");
        Directory.CreateDirectory(testRoot);

        try
        {
            string? rejectedMp3StagePath = null;
            string? rejectedM4aStagePath = null;

            var deezerFree = new StubSourceBackend(SourceIds.Deezer, "Deezer")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "dz-128",
                    Source = SourceIds.Deezer,
                    Title = seed.Title,
                    Artists = seed.Artists,
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    rejectedMp3StagePath = pathNoExt + ".mp3";
                    File.WriteAllBytes(rejectedMp3StagePath, [0x49, 0x44, 0x33, 0x03]);
                    return Task.FromResult(rejectedMp3StagePath);
                },
            };

            var tidalAac = new StubSourceBackend(SourceIds.Tidal, "TIDAL")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "t-aac",
                    Source = SourceIds.Tidal,
                    Title = seed.Title,
                    Artists = seed.Artists,
                }, MatchKind.Exact)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    rejectedM4aStagePath = pathNoExt + ".m4a";
                    File.WriteAllBytes(rejectedM4aStagePath, [0x00, 0x00, 0x00, 0x20]);
                    return Task.FromResult(rejectedM4aStagePath);
                },
            };

            var youtube = new StubSourceBackend(SourceIds.YouTube, "YouTube")
            {
                OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "yt-1",
                    Source = SourceIds.YouTube,
                    Title = seed.Title,
                    Artists = seed.Artists,
                }, MatchKind.Close)),
                OnDownload = (_, pathNoExt, _, _, _) =>
                {
                    var path = pathNoExt + ".flac";
                    File.WriteAllBytes(path, [0x66, 0x4C, 0x61, 0x43]);
                    return Task.FromResult(path);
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
                    var path = pathNoExt + ".flac";
                    File.WriteAllBytes(path, [0x66, 0x4C, 0x61, 0x43, 0x99]);
                    return Task.FromResult(path);
                },
            };

            var payload = new WishlistInputPayload
            {
                Items = [new WishlistItem { Id = 21, Title = "Hi-Fi Song", Artists = ["Audiophile"] }],
            };

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var pipeline = new WishlistDownloadPipeline(
                [deezerFree, tidalAac, youtube, qobuzFlac],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdout),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            var exitCode = await pipeline.ExecuteAsync(
                payload,
                MakeOptions(sources: [SourceIds.Deezer, SourceIds.Tidal, SourceIds.YouTube, SourceIds.Qobuz], quality: CliQuality.Lossless, allowLossy: false),
                outputDir,
                null,
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.NotNull(rejectedMp3StagePath);
            Assert.NotNull(rejectedM4aStagePath);
            Assert.False(File.Exists(rejectedMp3StagePath));
            Assert.False(File.Exists(rejectedM4aStagePath));
            Assert.Empty(deezerFree.TagCalls);
            Assert.Empty(tidalAac.TagCalls);
            Assert.Empty(youtube.TagCalls);
            Assert.Single(qobuzFlac.TagCalls);

            var done = ParseLines(stdout.ToString())[^1];
            Assert.Equal("done", done.GetProperty("type").GetString());
            Assert.Equal("Downloaded (Qobuz)", done.GetProperty("status").GetString());
            Assert.EndsWith(".flac", done.GetProperty("path").GetString());

            // If all sources only yield lossy without --allow-lossy, error clearly reports why.
            using var stdoutFail = new StringWriter();
            var pipelineFail = new WishlistDownloadPipeline(
                [deezerFree],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdoutFail),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            await pipelineFail.ExecuteAsync(
                new WishlistInputPayload { Items = [new WishlistItem { Id = 22, Title = "Lossy Only", Artists = ["Artist"] }] },
                MakeOptions(sources: [SourceIds.Deezer], quality: CliQuality.Lossless, allowLossy: false),
                outputDir,
                null,
                CancellationToken.None);

            var err = ParseLines(stdoutFail.ToString())[^1];
            Assert.Equal("error", err.GetProperty("type").GetString());
            Assert.Contains("lossy", err.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

            // With --allow-lossy, Deezer MP3 is accepted.
            using var stdoutAllow = new StringWriter();
            var pipelineAllow = new WishlistDownloadPipeline(
                [deezerFree],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdoutAllow),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            await pipelineAllow.ExecuteAsync(
                new WishlistInputPayload { Items = [new WishlistItem { Id = 23, Title = "Allowed Lossy", Artists = ["Artist"] }] },
                MakeOptions(sources: [SourceIds.Deezer], quality: CliQuality.Lossless, allowLossy: true),
                outputDir,
                null,
                CancellationToken.None);

            var allowDone = ParseLines(stdoutAllow.ToString())[^1];
            Assert.Equal("done", allowDone.GetProperty("type").GetString());
            Assert.EndsWith(".mp3", allowDone.GetProperty("path").GetString());

            // When YouTube is explicitly chosen as the sole source, its FLAC transcode is accepted.
            using var stdoutYtOnly = new StringWriter();
            var pipelineYtOnly = new WishlistDownloadPipeline(
                [youtube],
                CliSettingsService.CreateInMemory(),
                new ProtocolWriter(stdoutYtOnly),
                stderr,
                verifyDownloadedFileExists: true,
                tempRoot: tempRoot);

            await pipelineYtOnly.ExecuteAsync(
                new WishlistInputPayload { Items = [new WishlistItem { Id = 24, Title = "YT Only", Artists = ["Artist"] }] },
                MakeOptions(sources: [SourceIds.YouTube], quality: CliQuality.Lossless, allowLossy: false),
                outputDir,
                null,
                CancellationToken.None);

            var ytDone = ParseLines(stdoutYtOnly.ToString())[^1];
            Assert.Equal("done", ytDone.GetProperty("type").GetString());
            Assert.Equal("Downloaded (YouTube · close)", ytDone.GetProperty("status").GetString());
            Assert.Equal("warning", ytDone.GetProperty("tone").GetString());
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NativeIdDownloadFailure_FallsBackToFindEquivalentOnSameSourceBeforeNextSource_AndDeduplicatesSameTrackId()
    {
        // Case 1: Native ID resolves and fails to download -> FindEquivalent on SAME source returns alternate ID -> succeeds on Qobuz!
        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Qobuz,
                Title = "Reissued Song",
                Artists = "Artist",
            }),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-reissue-2",
                Source = SourceIds.Qobuz,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (track, pathNoExt, _, _, _) =>
            {
                if (track.Id == "q-dead-1")
                    throw new IOException("Original release unavailable");
                return Task.FromResult(pathNoExt + ".flac");
            },
        };

        var deezer = new StubSourceBackend(SourceIds.Deezer, "Deezer")
        {
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "dz-backup",
                Source = SourceIds.Deezer,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, pathNoExt, _, _, _) => Task.FromResult(pathNoExt + ".flac"),
        };

        using var stdout1 = new StringWriter();
        using var stderr1 = new StringWriter();
        var pipeline1 = new WishlistDownloadPipeline(
            [qobuz, deezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout1),
            stderr1,
            verifyDownloadedFileExists: false);

        var exit1 = await pipeline1.ExecuteAsync(
            new WishlistInputPayload
            {
                Items = [new WishlistItem { Id = 30, Title = "Reissued Song", Artists = ["Artist"], QobuzId = "q-dead-1" }],
            },
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Deezer]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exit1);
        Assert.Equal(["q-dead-1"], qobuz.NativeIdCalls);
        Assert.Single(qobuz.FindEquivalentCalls);
        Assert.Equal(["q-dead-1", "q-reissue-2"], qobuz.DownloadTrackIds);
        Assert.Empty(deezer.FindEquivalentCalls);
        Assert.Equal("Downloaded (Qobuz)", ParseLines(stdout1.ToString())[^1].GetProperty("status").GetString());

        // Case 2: FindEquivalent returns the EXACT SAME track ID that just failed -> must NOT retry download on Qobuz; moves to Deezer.
        var qobuzDup = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnResolveNativeId = (id, _) => Task.FromResult<SongSearchObject?>(new SongSearchObject
            {
                Id = id,
                Source = SourceIds.Qobuz,
                Title = "Dup Song",
                Artists = "Artist",
            }),
            OnFindEquivalent = (seed, _, _, _) => Task.FromResult(new MatchResult(new SongSearchObject
            {
                Id = "q-same-id",
                Source = SourceIds.Qobuz,
                Title = seed.Title,
                Artists = seed.Artists,
            }, MatchKind.Exact)),
            OnDownload = (_, _, _, _, _) => throw new IOException("Always fails"),
        };

        using var stdout2 = new StringWriter();
        using var stderr2 = new StringWriter();
        var pipeline2 = new WishlistDownloadPipeline(
            [qobuzDup, deezer],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout2),
            stderr2,
            verifyDownloadedFileExists: false);

        var exit2 = await pipeline2.ExecuteAsync(
            new WishlistInputPayload
            {
                Items = [new WishlistItem { Id = 31, Title = "Dup Song", Artists = ["Artist"], QobuzId = "q-same-id" }],
            },
            MakeOptions(sources: [SourceIds.Qobuz, SourceIds.Deezer]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exit2);
        Assert.Single(qobuzDup.FindEquivalentCalls);
        Assert.Equal(["q-same-id"], qobuzDup.DownloadTrackIds); // Downloaded only once, NOT retried!
        Assert.Single(deezer.FindEquivalentCalls);
        Assert.Equal("Downloaded (Deezer)", ParseLines(stdout2.ToString())[^1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task BuildSeed_LeavesIdAndSourceEmpty_AndRejectsInvalidNativeIds()
    {
        var item = new WishlistItem
        {
            Id = 777,
            Title = "Seed Test",
            Artists = ["Artist"],
            Album = "Album",
            Isrc = "US1234567890",
            Source = "hydrate-wishlist",
            QobuzId = "../evil/path?x=1",
            DeezerId = new string('9', 65),
        };

        var seed = WishlistDownloadPipeline.BuildSeed(item);
        Assert.Equal(string.Empty, seed.Id);
        Assert.Equal(string.Empty, seed.Source);
        Assert.False(WishlistDownloadPipeline.TrySanitizeNativeId("../evil", out _));
        Assert.False(WishlistDownloadPipeline.TrySanitizeNativeId("123?a=b", out _));
        Assert.False(WishlistDownloadPipeline.TrySanitizeNativeId(new string('a', 65), out _));
        Assert.True(WishlistDownloadPipeline.TrySanitizeNativeId("track_123-ABC", out var clean));
        Assert.Equal("track_123-ABC", clean);

        var qobuz = new StubSourceBackend(SourceIds.Qobuz, "Qobuz")
        {
            OnFindEquivalent = (s, _, _, _) =>
            {
                Assert.Equal(string.Empty, s.Id);
                Assert.Equal(string.Empty, s.Source);
                return Task.FromResult(new MatchResult(new SongSearchObject
                {
                    Id = "q-valid",
                    Source = SourceIds.Qobuz,
                    Title = s.Title,
                    Artists = s.Artists,
                }, MatchKind.Exact));
            },
            OnDownload = (_, pathNoExt, _, _, _) => Task.FromResult(pathNoExt + ".flac"),
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var pipeline = new WishlistDownloadPipeline(
            [qobuz],
            CliSettingsService.CreateInMemory(),
            new ProtocolWriter(stdout),
            stderr,
            verifyDownloadedFileExists: false);

        var exitCode = await pipeline.ExecuteAsync(
            new WishlistInputPayload { Items = [item] },
            MakeOptions(sources: [SourceIds.Qobuz]),
            @"C:\Music",
            null,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Empty(qobuz.NativeIdCalls); // Invalid native ID was skipped before hitting QobuzSource
        Assert.Single(qobuz.FindEquivalentCalls);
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
        public List<string> TagCalls { get; } = [];

        public Func<bool, CancellationToken, Task<SourceConnectOutcome>>? OnConnect { get; init; }
        public Func<string, CancellationToken, Task<SongSearchObject?>>? OnResolveNativeId { get; init; }
        public Func<SongSearchObject, string?, bool, CancellationToken, Task<MatchResult>>? OnFindEquivalent { get; init; }
        public Func<SongSearchObject, string, CliQuality, IProgress<ProgressData>?, CancellationToken, Task<string>>? OnDownload { get; init; }
        public Func<string, SongSearchObject, CancellationToken, Task>? OnWriteTags { get; init; }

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
            Assert.False(preferCdLossless);
            DownloadTrackIds.Add(track.Id);
            if (OnDownload is null)
                throw new InvalidOperationException("No download handler configured.");
            return OnDownload(track, pathWithoutExtension, quality, progress, ct);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct)
        {
            TagCalls.Add(filePath);
            return OnWriteTags is not null
                ? OnWriteTags(filePath, track, ct)
                : Task.CompletedTask;
        }
    }
}
