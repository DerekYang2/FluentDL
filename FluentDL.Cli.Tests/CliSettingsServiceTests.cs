using System.Text;
using System.Text.Json;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliSettingsServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", Guid.NewGuid().ToString("N"));

    public CliSettingsServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ReadsFluentDlDoubleEncodedLocalSettingsJson()
    {
        var path = Path.Combine(_tempDir, "LocalSettings.json");
        var content = """
            {
              "qobuz_id": "\"998877\"",
              "qobuz_token": "\"super-secret-qobuz-token\"",
              "deezer_arl": "\"super-secret-deezer-arl\"",
              "qobuz_quality": "3",
              "overwrite": "true",
              "subfolders": "false",
              "download_directory": "\"D:\\\\Music\\\\FluentDL\"",
              "file_naming_wildcard": "\"{artist} - {title}\""
            }
            """;
        await File.WriteAllTextAsync(path, content);

        var settings = CliSettingsService.Load(explicitSettingsPath: path);

        Assert.True(settings.IsLoaded);
        Assert.Equal(SettingsSourceKinds.ExplicitFile, settings.SourceKind);
        Assert.Equal("998877", await settings.ReadSettingAsync<string>(SettingKeys.QobuzId));
        Assert.Equal("super-secret-qobuz-token", await settings.ReadSettingAsync<string>(SettingKeys.QobuzToken));
        Assert.Equal("super-secret-deezer-arl", await settings.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.Equal(3, await settings.ReadSettingAsync<int?>(SettingKeys.QobuzQuality));
        // Overwrite is forced to false in CLI mode even when FluentDL settings specify true.
        Assert.False(await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite));
        await settings.SaveSettingAsync(SettingKeys.Overwrite, true);
        Assert.False(await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite));
        Assert.False(await settings.ReadSettingAsync<bool>(CliSettingKeys.Subfolders));
        Assert.Equal(@"D:\Music\FluentDL", await settings.ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory));

        // Saving in CLI mode stays strictly in memory and never touches disk.
        var originalFileText = await File.ReadAllTextAsync(path);
        await settings.SaveSettingAsync(SettingKeys.QobuzToken, "mutated-in-memory");
        Assert.Equal("mutated-in-memory", await settings.ReadSettingAsync<string>(SettingKeys.QobuzToken));
        Assert.Equal(originalFileText, await File.ReadAllTextAsync(path));

        // CheckSettingsReport exposes booleans only and never leaks any secret values.
        var report = await settings.BuildCheckReportAsync(ffmpegAvailable: true);
        var serialized = JsonSerializer.Serialize(report);
        Assert.True(report.Sources.Qobuz);
        Assert.True(report.Sources.Deezer);
        Assert.False(report.Sources.Tidal);
        Assert.True(report.YoutubeAvailable);
        Assert.True(report.HasDownloadDirectory);
        Assert.True(report.FfmpegAvailable);
        Assert.False(report.LlmMatching);
        Assert.DoesNotContain("super-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mutated-in-memory", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("998877", serialized, StringComparison.OrdinalIgnoreCase);

        // Enabling valid LLM fallback config flips LlmMatching without leaking the API key.
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEnabled, true);
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEndpoint, "https://api.groq.com/openai/v1");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchModel, "llama-3.3-70b-versatile");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchApiKey, "super-secret-llm-api-key");
        var llmReport = await settings.BuildCheckReportAsync(ffmpegAvailable: true);
        var llmSerialized = JsonSerializer.Serialize(llmReport);
        Assert.True(llmReport.LlmMatching);
        Assert.DoesNotContain("super-secret-llm-api-key", llmSerialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CandidateFallback_PrefersFirstCandidateWithCredentialsAndPreservesLockHint()
    {
        var unpackagedPath = Path.Combine(_tempDir, "LocalSettings.json");
        var releaseHivePath = Path.Combine(_tempDir, "release.settings.dat");
        var devHivePath = Path.Combine(_tempDir, "dev.settings.dat");

        // Unpackaged JSON exists with defaults only (no credentials).
        await File.WriteAllTextAsync(unpackagedPath, """{"qobuz_id":"\"\"","qobuz_token":"\"\""}""");
        await File.WriteAllBytesAsync(releaseHivePath, [1, 2, 3]);
        await File.WriteAllBytesAsync(devHivePath, [4, 5, 6]);

        SettingsCandidate[] candidates =
        [
            new(SettingsSourceKinds.UnpackagedJson, unpackagedPath, IsHive: false),
            new(SettingsSourceKinds.PackagedHive, releaseHivePath, IsHive: true),
            new(SettingsSourceKinds.PackagedDevHive, devHivePath, IsHive: true),
        ];

        // Release hive is locked, Dev hive has credentials -> Dev hive wins.
        var fromDev = CliSettingsService.Load(
            explicitSettingsPath: null,
            candidates: candidates,
            isMsix: () => false,
            readHive: path =>
            {
                if (path == releaseHivePath)
                    throw new SettingsHiveLockedException(path, new IOException("locked"));
                return new Dictionary<string, string> { [SettingKeys.DeezerArl] = "\"dev-arl\"" };
            });

        Assert.Equal(SettingsSourceKinds.PackagedDevHive, fromDev.SourceKind);
        Assert.Equal("dev-arl", await fromDev.ReadSettingAsync<string>(SettingKeys.DeezerArl));

        // If both hives are locked and unpackaged had no credentials, unpackaged is returned WITH the lock hint.
        var locked = CliSettingsService.Load(
            explicitSettingsPath: null,
            candidates: candidates,
            isMsix: () => false,
            readHive: path => throw new SettingsHiveLockedException(path, new IOException("locked")));

        Assert.Equal(SettingsSourceKinds.UnpackagedJson, locked.SourceKind);
        Assert.NotNull(locked.WarningHint);
        Assert.Contains("locked", locked.WarningHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--settings", locked.WarningHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MsixIdentity_UsesApplicationDataBeforeDiskCandidates_OnlyForFluentDlFamilies()
    {
        var loadedRelease = CliSettingsService.Load(
            explicitSettingsPath: null,
            candidates: [],
            isMsix: () => true,
            getPackageFamilyName: () => CliSettingsService.PackagedReleaseFamily,
            readMsixLocalSettings: () => new Dictionary<string, string>
            {
                [SettingKeys.DeezerArl] = "\"msix-arl\"",
            });

        Assert.Equal(SettingsSourceKinds.MsixLocalSettings, loadedRelease.SourceKind);
        Assert.Null(loadedRelease.SourcePath);
        Assert.Equal("msix-arl", await loadedRelease.ReadSettingAsync<string>(SettingKeys.DeezerArl));

        var loadedDev = CliSettingsService.Load(
            explicitSettingsPath: null,
            candidates: [],
            isMsix: () => true,
            getPackageFamilyName: () => CliSettingsService.PackagedDevFamily,
            readMsixLocalSettings: () => new Dictionary<string, string>
            {
                [SettingKeys.DeezerArl] = "\"msix-dev-arl\"",
            });

        Assert.Equal(SettingsSourceKinds.MsixLocalSettings, loadedDev.SourceKind);
        Assert.Equal("msix-dev-arl", await loadedDev.ReadSettingAsync<string>(SettingKeys.DeezerArl));

        // Running under another MSIX package identity (e.g. Hydrate Player) must skip ApplicationData.Current
        // and fall through to FluentDL's own settings locations.
        var unpackagedPath = Path.Combine(_tempDir, "ForeignMsixFallback.json");
        await File.WriteAllTextAsync(unpackagedPath, """{"deezer_arl":"\"disk-arl\""}""");
        var msixReadCalled = false;

        var loadedForeign = CliSettingsService.Load(
            explicitSettingsPath: null,
            candidates: [new SettingsCandidate(SettingsSourceKinds.UnpackagedJson, unpackagedPath, IsHive: false)],
            isMsix: () => true,
            getPackageFamilyName: () => "DerekYang2.HydratePlayer_abcdef1234567",
            readMsixLocalSettings: () =>
            {
                msixReadCalled = true;
                return new Dictionary<string, string> { [SettingKeys.DeezerArl] = "\"wrong-app-arl\"" };
            });

        Assert.False(msixReadCalled);
        Assert.Equal(SettingsSourceKinds.UnpackagedJson, loadedForeign.SourceKind);
        Assert.Equal("disk-arl", await loadedForeign.ReadSettingAsync<string>(SettingKeys.DeezerArl));
    }

    [Fact]
    public async Task TidalTokenRotation_EmitsNonSecretWarningOnlyWhenValueChanges()
    {
        using var diag = new StringWriter();
        var settings = CliSettingsService.CreateInMemory(
            new Dictionary<string, string>
            {
                [SettingKeys.TidalRefreshToken] = "\"original-secret-refresh-token\"",
                [SettingKeys.TidalDownloadSession] = "\"original-secret-download-session\"",
            },
            diagnostics: diag);

        // Writing the exact same values produces no warning.
        await settings.SaveSettingAsync(SettingKeys.TidalRefreshToken, "original-secret-refresh-token");
        await settings.SaveSettingAsync(SettingKeys.TidalDownloadSession, "original-secret-download-session");
        Assert.Equal(string.Empty, diag.ToString());

        // Writing rotated values emits non-secret warnings without leaking either token.
        await settings.SaveSettingAsync(SettingKeys.TidalRefreshToken, "rotated-secret-refresh-token-xyz");
        await settings.SaveSettingAsync(SettingKeys.TidalDownloadSession, "rotated-secret-download-session-abc");

        var output = diag.ToString();
        Assert.Contains("TIDAL rotated", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("in memory only", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("original-secret", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rotated-secret", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TidalRefreshTokenCountsAsCredentials_AndYoutubeReportsHonestAvailability()
    {
        var values = new Dictionary<string, string>
        {
            [SettingKeys.TidalRefreshToken] = JsonSerializer.Serialize(FluentDL.Services.SecretStorage.ProtectString("encrypted-refresh-token")),
        };

        Assert.True(CliSettingsService.HasAnySourceCredentials(values));

        var settings = CliSettingsService.CreateInMemory(values);
        var noFfmpegReport = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        Assert.True(noFfmpegReport.Sources.Tidal);
        Assert.True(noFfmpegReport.Sources.TidalCatalog);
        Assert.False(noFfmpegReport.YoutubeAvailable);

        var withFfmpegReport = await settings.BuildCheckReportAsync(ffmpegAvailable: true);
        Assert.True(withFfmpegReport.YoutubeAvailable);

        // yt-dlp enabled also makes YouTube available even without FFmpeg.
        await settings.SaveSettingAsync(SettingKeys.UseYtdlp, true);
        var withYtdlpReport = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        Assert.True(withYtdlpReport.YoutubeAvailable);
    }

    [Fact]
    public void SweepStaleDirectories_RemovesOldStageAndHiveFoldersOnly()
    {
        var tempRoot = Path.Combine(_tempDir, "CliTemp");
        var staleStage = Path.Combine(tempRoot, "stage-old");
        var staleHive = Path.Combine(tempRoot, "hive-old");
        var freshStage = Path.Combine(tempRoot, "stage-fresh");
        var unrelatedOld = Path.Combine(tempRoot, "keep-me");

        Directory.CreateDirectory(staleStage);
        Directory.CreateDirectory(staleHive);
        Directory.CreateDirectory(freshStage);
        Directory.CreateDirectory(unrelatedOld);

        var staleFile = Path.Combine(staleStage, "partial.flac");
        File.WriteAllText(staleFile, "partial");

        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var oldTime = now - TimeSpan.FromMinutes(30);
        var freshTime = now - TimeSpan.FromMinutes(2);

        File.SetLastWriteTimeUtc(staleFile, oldTime);
        Directory.SetCreationTimeUtc(staleStage, oldTime);
        Directory.SetLastWriteTimeUtc(staleStage, oldTime);

        Directory.SetCreationTimeUtc(staleHive, oldTime);
        Directory.SetLastWriteTimeUtc(staleHive, oldTime);

        Directory.SetCreationTimeUtc(unrelatedOld, oldTime);
        Directory.SetLastWriteTimeUtc(unrelatedOld, oldTime);

        Directory.SetCreationTimeUtc(freshStage, freshTime);
        Directory.SetLastWriteTimeUtc(freshStage, freshTime);

        CliTempStorage.SweepStaleDirectories(tempRoot, TimeSpan.FromMinutes(10), utcNow: now);

        Assert.False(Directory.Exists(staleStage));
        Assert.False(Directory.Exists(staleHive));
        Assert.True(Directory.Exists(freshStage));
        Assert.True(Directory.Exists(unrelatedOld));
    }

    [Fact]
    public void LocateFfmpegDirectory_SkipsRelativePathEntries()
    {
        // Create a relative subdir under current dir with a fake ffmpeg.exe and a fully qualified dir with ffmpeg.exe.
        var relativeName = "rel-ffmpeg-" + Guid.NewGuid().ToString("N");
        var relativeFull = Path.Combine(Environment.CurrentDirectory, relativeName);
        var absoluteDir = Path.Combine(_tempDir, "abs-ffmpeg");
        Directory.CreateDirectory(relativeFull);
        Directory.CreateDirectory(absoluteDir);

        try
        {
            TestPlatform.WriteStubExecutable(Path.Combine(relativeFull, TestPlatform.FfmpegName));
            TestPlatform.WriteStubExecutable(Path.Combine(absoluteDir, TestPlatform.FfmpegName));

            // Only relative PATH entry -> must NOT pick up the relative directory (unless bundled ffmpeg exists in test bin).
            var bundledExists = File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "ffmpeg", "bin", TestPlatform.FfmpegName))
                || File.Exists(Path.Combine(AppContext.BaseDirectory, TestPlatform.FfmpegName));

            var pathWithRelativeFirst = $"{relativeName}{Path.PathSeparator}.{Path.PathSeparator}{absoluteDir}";
            var resolved = CliAudioConverter.LocateFfmpegDirectory(configuredPath: null, pathEnv: pathWithRelativeFirst);

            Assert.NotNull(resolved);
            Assert.NotEqual(Path.GetFullPath(relativeFull), resolved, StringComparer.OrdinalIgnoreCase);
            if (!bundledExists)
                Assert.Equal(Path.GetFullPath(absoluteDir), resolved, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(relativeFull, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinRtHiveDecoder_DecodesWinRtStringAndRegSz()
    {
        var encoded = WinRtSettingsHiveReader.EncodeWinRtString("\"hello-world\"", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var decodedWinRt = WinRtSettingsHiveReader.DecodeString(WinRtSettingsHiveReader.WinRtStringType, encoded);
        Assert.Equal("\"hello-world\"", decodedWinRt);

        var regSzBytes = Encoding.Unicode.GetBytes("\"plain\"\0");
        var decodedRegSz = WinRtSettingsHiveReader.DecodeString(1, regSzBytes);
        Assert.Equal("\"plain\"", decodedRegSz);

        Assert.Null(WinRtSettingsHiveReader.DecodeString(4, [1, 0, 0, 0])); // REG_DWORD ignored
    }

    [Fact]
    public async Task SideloadPackageFamilyAndSpotifySettings_AreRecognizedWithoutLeakingSecrets()
    {
        Assert.True(CliSettingsService.IsFluentDlPackageFamily(CliSettingsService.PackagedSideloadFamily));
        var candidates = CliSettingsService.DefaultCandidates(@"C:\FakeLocal", cliConfigPath: Path.Combine(_tempDir, "cli.json"), includeDesktop: true);
        Assert.Contains(candidates, c =>
            c.Kind == SettingsSourceKinds.PackagedSideloadHive
            && c.Path.Contains(CliSettingsService.PackagedSideloadFamily, StringComparison.OrdinalIgnoreCase));

        var values = new Dictionary<string, string>
        {
            [SettingKeys.SpotifyClientId] = "\"secret-spotify-client-id\"",
            [SettingKeys.SpotifyClientSecret] = "\"secret-spotify-client-secret\"",
            [SettingKeys.SpotifyUserSession] = JsonSerializer.Serialize(FluentDL.Services.SecretStorage.ProtectString("secret-spotify-user-session")),
        };

        Assert.True(CliSettingsService.HasAnySourceCredentials(values));

        var settings = CliSettingsService.CreateInMemory(values);
        var report = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        var serialized = JsonSerializer.Serialize(report);

        Assert.True(report.Sources.Spotify);
        Assert.True(report.Sources.SpotifyUser);
        Assert.DoesNotContain("secret-spotify", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SpotifySessionRotation_IgnoresUnsetAndSameRefreshTokenReEncryption()
    {
        using var diagEmpty = new StringWriter();
        var emptySettings = CliSettingsService.CreateInMemory(diagnostics: diagEmpty);
        await emptySettings.SaveSettingAsync(SettingKeys.SpotifyUserSession, "");
        Assert.Equal(string.Empty, diagEmpty.ToString());

        var entropy = Encoding.UTF8.GetBytes("FluentDL.SpotifyUserSession.v1");
        string Protect(string refreshToken) =>
            FluentDL.Services.SecretStorage.ProtectString(JsonSerializer.Serialize(new { RefreshToken = refreshToken }), entropy);

        using var diag = new StringWriter();
        var settings = CliSettingsService.CreateInMemory(
            new Dictionary<string, string> { [SettingKeys.SpotifyUserSession] = JsonSerializer.Serialize(Protect("refresh-v1")) },
            diagnostics: diag);

        // Fresh DPAPI ciphertext for the exact same refresh token produces no warning.
        await settings.SaveSettingAsync(SettingKeys.SpotifyUserSession, Protect("refresh-v1"));
        Assert.Equal(string.Empty, diag.ToString());

        // A rotated refresh token emits a single non-secret warning.
        await settings.SaveSettingAsync(SettingKeys.SpotifyUserSession, Protect("refresh-v2"));
        var output = diag.ToString();
        Assert.Contains("Spotify rotated", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh-v1", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh-v2", output, StringComparison.OrdinalIgnoreCase);
    }

    [UnixFact]
    public async Task Unix_WindowsDpapiBlobs_ReportUnconfiguredAndClearQuietly()
    {
        var dpapiBlob = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0xD0, 0x8C, 0x9D, 0xDF });
        var values = new Dictionary<string, string>
        {
            [SettingKeys.TidalDownloadSession] = JsonSerializer.Serialize(dpapiBlob),
            [SettingKeys.TidalRefreshToken] = JsonSerializer.Serialize(dpapiBlob),
            [SettingKeys.SpotifyClientId] = "\"spotify-id\"",
            [SettingKeys.SpotifyClientSecret] = "\"spotify-secret\"",
            [SettingKeys.SpotifyUserSession] = JsonSerializer.Serialize(dpapiBlob),
        };

        using var diag = new StringWriter();
        var settings = CliSettingsService.CreateInMemory(values, diagnostics: diag);
        var report = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        Assert.False(report.Sources.Tidal);
        Assert.True(report.Sources.Spotify);
        Assert.False(report.Sources.SpotifyUser);

        // Clearing unreadable DPAPI blobs on Unix does not emit misleading rotation/cleared warnings.
        await settings.SaveSettingAsync(SettingKeys.TidalDownloadSession, "");
        await settings.SaveSettingAsync(SettingKeys.TidalRefreshToken, "");
        await settings.SaveSettingAsync(SettingKeys.SpotifyUserSession, "");
        Assert.Equal(string.Empty, diag.ToString());
    }
}
