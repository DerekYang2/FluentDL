using System.Text;
using System.Text.Json;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliConfigTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "config-" + Guid.NewGuid().ToString("N"));

    public CliConfigTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Name, v => (string?)v.Value, StringComparer.Ordinal);
        return name => map.TryGetValue(name, out var value) ? value : null;
    }

    // -------------------------------------------------------------------------
    // Default paths and FLUENTDL_SETTINGS_PATH
    // -------------------------------------------------------------------------

    [Fact]
    public void DefaultPath_FollowsEachPlatformsConvention()
    {
        var windows = CliConfigStore.DefaultPathFor(CliPlatform.Windows, Env(), homeDirectory: @"C:\Users\me", appDataDirectory: @"C:\Users\me\AppData\Roaming");
        Assert.Equal(Path.Combine(@"C:\Users\me\AppData\Roaming", "fluentdl-cli", "settings.json"), windows);

        var mac = CliConfigStore.DefaultPathFor(CliPlatform.MacOS, Env(), homeDirectory: "/Users/me", appDataDirectory: null);
        Assert.Equal(Path.Combine("/Users/me", "Library", "Application Support", "fluentdl-cli", "settings.json"), mac);

        var linuxXdg = CliConfigStore.DefaultPathFor(CliPlatform.Linux, Env(("XDG_CONFIG_HOME", "/home/me/.xdg")), homeDirectory: "/home/me", appDataDirectory: null);
        Assert.Equal(Path.Combine("/home/me/.xdg", "fluentdl-cli", "settings.json"), linuxXdg);

        var linuxDefault = CliConfigStore.DefaultPathFor(CliPlatform.Linux, Env(), homeDirectory: "/home/me", appDataDirectory: null);
        Assert.Equal(Path.Combine("/home/me", ".config", "fluentdl-cli", "settings.json"), linuxDefault);

        // A relative XDG_CONFIG_HOME is invalid per the XDG spec and falls back to ~/.config.
        var linuxRelative = CliConfigStore.DefaultPathFor(CliPlatform.Linux, Env(("XDG_CONFIG_HOME", "relative/xdg")), homeDirectory: "/home/me", appDataDirectory: null);
        Assert.Equal(linuxDefault, linuxRelative);
    }

    [Fact]
    public void ResolvePath_ExplicitWinsOverEnvironmentWhichWinsOverDefault()
    {
        var explicitPath = Path.Combine(_tempDir, "explicit.json");
        var envPath = Path.Combine(_tempDir, "env.json");
        var env = Env((CliConfigStore.SettingsPathEnvironmentVariable, envPath));

        Assert.Equal(explicitPath, CliConfigStore.ResolvePath(explicitPath, env));
        Assert.Equal(envPath, CliConfigStore.ResolvePath(null, env));
        Assert.Equal(CliConfigStore.DefaultPath(Env()), CliConfigStore.ResolvePath(null, Env()));
        Assert.EndsWith(Path.Combine("fluentdl-cli", "settings.json"), CliConfigStore.ResolvePath("  ", Env()));
    }

    [Fact]
    public async Task Load_UsesSettingsPathEnvironmentVariableBelowExplicitPath()
    {
        var explicitFile = Path.Combine(_tempDir, "explicit.json");
        var envFile = Path.Combine(_tempDir, "env.json");
        await File.WriteAllTextAsync(explicitFile, """{"deezer_arl":"\"explicit-arl\""}""");
        await File.WriteAllTextAsync(envFile, """{"deezer_arl":"\"env-arl\""}""");
        var env = Env((CliConfigStore.SettingsPathEnvironmentVariable, envFile));

        var fromEnv = CliSettingsService.Load(candidates: [], isMsix: () => false, getEnvironmentVariable: env);
        Assert.Equal(SettingsSourceKinds.ExplicitFile, fromEnv.SourceKind);
        Assert.Equal(envFile, fromEnv.SourcePath);
        Assert.Equal("env-arl", await fromEnv.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.Contains(CliConfigStore.SettingsPathEnvironmentVariable, fromEnv.EnvironmentOverrides);

        var fromExplicit = CliSettingsService.Load(explicitFile, candidates: [], isMsix: () => false, getEnvironmentVariable: env);
        Assert.Equal(explicitFile, fromExplicit.SourcePath);
        Assert.Equal("explicit-arl", await fromExplicit.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.DoesNotContain(CliConfigStore.SettingsPathEnvironmentVariable, fromExplicit.EnvironmentOverrides);

        var missing = Env((CliConfigStore.SettingsPathEnvironmentVariable, Path.Combine(_tempDir, "missing.json")));
        var ex = Assert.Throws<FileNotFoundException>(() => CliSettingsService.Load(candidates: [], isMsix: () => false, getEnvironmentVariable: missing));
        Assert.Contains(CliConfigStore.SettingsPathEnvironmentVariable, ex.Message);
    }

    // -------------------------------------------------------------------------
    // Candidates: CLI config and FluentDL Desktop
    // -------------------------------------------------------------------------

    [Fact]
    public void DefaultCandidates_PutCliConfigFirstAndDesktopOnlyOnWindows()
    {
        var cliPath = Path.Combine(_tempDir, "cli.json");

        var withDesktop = CliSettingsService.DefaultCandidates(_tempDir, cliPath, includeDesktop: true);
        Assert.Equal(SettingsSourceKinds.CliConfig, withDesktop[0].Kind);
        Assert.Equal(cliPath, withDesktop[0].Path);
        Assert.Equal(5, withDesktop.Count);
        Assert.Contains(withDesktop, c => c.Kind == SettingsSourceKinds.UnpackagedJson);

        var cliOnly = CliSettingsService.DefaultCandidates(_tempDir, cliPath, includeDesktop: false);
        Assert.Equal(SettingsSourceKinds.CliConfig, Assert.Single(cliOnly).Kind);

        var platformDefault = CliSettingsService.DefaultCandidates(_tempDir, cliPath);
        Assert.Equal(OperatingSystem.IsWindows() ? 5 : 1, platformDefault.Count);
    }

    [Fact]
    public async Task Load_ScoresCliConfigAgainstDesktopAndPrefersCliConfigOnTies()
    {
        var cliPath = Path.Combine(_tempDir, "cli.json");
        var desktopPath = Path.Combine(_tempDir, "LocalSettings.json");
        SettingsCandidate[] candidates =
        [
            new(SettingsSourceKinds.CliConfig, cliPath, IsHive: false),
            new(SettingsSourceKinds.UnpackagedJson, desktopPath, IsHive: false),
        ];

        await File.WriteAllTextAsync(cliPath, """{"deezer_arl":"\"cli-arl\""}""");
        await File.WriteAllTextAsync(desktopPath, """{"deezer_arl":"\"desktop-arl\""}""");
        var tie = CliSettingsService.Load(candidates: candidates, isMsix: () => false, getEnvironmentVariable: Env());
        Assert.Equal(SettingsSourceKinds.CliConfig, tie.SourceKind);
        Assert.Equal("cli-arl", await tie.ReadSettingAsync<string>(SettingKeys.DeezerArl));

        // Even when Desktop has more source credentials, CLI config preferences and credentials overlay Desktop in memory.
        var cliDownloadDir = Path.Combine(_tempDir, "cli-downloads");
        var cliJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [SettingKeys.DeezerArl] = "\"cli-arl\"",
            [CliSettingKeys.DownloadDirectory] = JsonSerializer.Serialize(cliDownloadDir),
        });
        await File.WriteAllTextAsync(cliPath, cliJson);
        await File.WriteAllTextAsync(desktopPath, """{"deezer_arl":"\"desktop-arl\"","qobuz_id":"\"1\"","qobuz_token":"\"t\""}""");

        var desktopPrimaryWithOverlay = CliSettingsService.Load(candidates: candidates, isMsix: () => false, getEnvironmentVariable: Env());
        Assert.Equal(SettingsSourceKinds.UnpackagedJson, desktopPrimaryWithOverlay.SourceKind);
        Assert.Equal(desktopPath, desktopPrimaryWithOverlay.SourcePath);
        Assert.Equal(cliPath, desktopPrimaryWithOverlay.OverlayPath);
        Assert.Equal("1", await desktopPrimaryWithOverlay.ReadSettingAsync<string>(SettingKeys.QobuzId));
        Assert.Equal("cli-arl", await desktopPrimaryWithOverlay.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.Equal(cliDownloadDir, await desktopPrimaryWithOverlay.ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory));
        var overlayReport = await desktopPrimaryWithOverlay.BuildCheckReportAsync(ffmpegAvailable: false);
        Assert.Equal(cliPath, overlayReport.OverlayPath);

        // Loading never writes either file.
        Assert.Equal(cliJson, await File.ReadAllTextAsync(cliPath));
    }

    [Fact]
    public async Task Load_CliConfigEdgeCases_MsixOverlayCorruptWarningEmptyTieAndLockedHiveHint()
    {
        var cliPath = Path.Combine(_tempDir, "cli-edge.json");
        var desktopPath = Path.Combine(_tempDir, "desktop-edge.json");
        var hivePath = Path.Combine(_tempDir, "locked.settings.dat");
        await File.WriteAllBytesAsync(hivePath, [1, 2, 3]);

        // 1. Packaged MSIX overlays CliConfig preferences in memory.
        var cliDir = Path.Combine(_tempDir, "msix-cli-downloads");
        await File.WriteAllTextAsync(cliPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [CliSettingKeys.DownloadDirectory] = JsonSerializer.Serialize(cliDir),
        }));
        var msixLoaded = CliSettingsService.Load(
            candidates: [new(SettingsSourceKinds.CliConfig, cliPath, IsHive: false)],
            isMsix: () => true,
            getPackageFamilyName: () => CliSettingsService.PackagedReleaseFamily,
            readMsixLocalSettings: () => new Dictionary<string, string>
            {
                [SettingKeys.DeezerArl] = "\"msix-arl\"",
            },
            getEnvironmentVariable: Env());
        Assert.Equal(SettingsSourceKinds.MsixLocalSettings, msixLoaded.SourceKind);
        Assert.Equal(cliPath, msixLoaded.OverlayPath);
        Assert.Equal("msix-arl", await msixLoaded.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.Equal(cliDir, await msixLoaded.ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory));

        // 2. Empty CliConfig '{}' alongside Desktop with non-credential keys keeps Desktop as primary source.
        await File.WriteAllTextAsync(cliPath, "{}");
        await File.WriteAllTextAsync(desktopPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [CliSettingKeys.DownloadDirectory] = JsonSerializer.Serialize(cliDir),
        }));
        var emptyCliTie = CliSettingsService.Load(
            candidates:
            [
                new(SettingsSourceKinds.CliConfig, cliPath, IsHive: false),
                new(SettingsSourceKinds.UnpackagedJson, desktopPath, IsHive: false),
            ],
            isMsix: () => false,
            getEnvironmentVariable: Env());
        Assert.Equal(SettingsSourceKinds.UnpackagedJson, emptyCliTie.SourceKind);
        Assert.Null(emptyCliTie.OverlayPath);

        // 3. Corrupt CliConfig alongside valid Desktop surfaces a warning instead of being silently discarded.
        await File.WriteAllTextAsync(cliPath, "{corrupt json");
        await File.WriteAllTextAsync(desktopPath, """{"deezer_arl":"\"desktop-arl\""}""");
        using var diag = new StringWriter();
        var corruptCli = CliSettingsService.Load(
            candidates:
            [
                new(SettingsSourceKinds.CliConfig, cliPath, IsHive: false),
                new(SettingsSourceKinds.UnpackagedJson, desktopPath, IsHive: false),
            ],
            isMsix: () => false,
            diagnostics: diag,
            getEnvironmentVariable: Env());
        Assert.Equal(SettingsSourceKinds.UnpackagedJson, corruptCli.SourceKind);
        Assert.NotNull(corruptCli.WarningHint);
        Assert.Contains(cliPath, corruptCli.WarningHint);
        Assert.Contains(cliPath, diag.ToString());

        // 4. Non-credential env var (e.g. FLUENTDL_DOWNLOAD_DIR) preserves a locked-hive warning hint.
        var lockedWithDirEnv = CliSettingsService.Load(
            candidates: [new(SettingsSourceKinds.PackagedHive, hivePath, IsHive: true)],
            isMsix: () => false,
            readHive: path => throw new SettingsHiveLockedException(path, new IOException("locked")),
            getEnvironmentVariable: Env(("FLUENTDL_DOWNLOAD_DIR", cliDir)));
        Assert.Equal(SettingsSourceKinds.Environment, lockedWithDirEnv.SourceKind);
        Assert.NotNull(lockedWithDirEnv.WarningHint);
        Assert.Contains("locked", lockedWithDirEnv.WarningHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Load_NoFilesFound_HintMentionsConfigCommand()
    {
        var none = CliSettingsService.Load(candidates: [new(SettingsSourceKinds.CliConfig, Path.Combine(_tempDir, "missing.json"), IsHive: false)], isMsix: () => false, getEnvironmentVariable: Env());
        Assert.False(none.IsLoaded);
        Assert.Contains("config set", none.WarningHint);
        Assert.Empty((await none.BuildCheckReportAsync(false)).EnvironmentOverrides!);
    }

    // -------------------------------------------------------------------------
    // Environment variable overrides
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EnvironmentOverrides_LayerOverFileSettingsInMemoryOnly()
    {
        var settingsFile = Path.Combine(_tempDir, "settings.json");
        const string original = """{"deezer_arl":"\"file-arl\"","qobuz_id":"\"file-id\""}""";
        await File.WriteAllTextAsync(settingsFile, original);

        var downloadDir = Path.Combine(_tempDir, "Downloads");
        var env = Env(
            ("FLUENTDL_DEEZER_ARL", "env-arl"),
            ("FLUENTDL_QOBUZ_AUTH_TOKEN", "env-token"),
            ("FLUENTDL_QOBUZ_APP_ID", "env-app-id"),
            ("FLUENTDL_QOBUZ_APP_SECRET", "env-app-secret"),
            ("FLUENTDL_SPOTIFY_CLIENT_ID", "env-spotify-id"),
            ("FLUENTDL_SPOTIFY_CLIENT_SECRET", "env-spotify-secret"),
            ("FLUENTDL_TIDAL_CLIENT_ID", "env-tidal-id"),
            ("FLUENTDL_TIDAL_CLIENT_SECRET", "env-tidal-secret"),
            ("FLUENTDL_FFMPEG_PATH", _tempDir),
            ("FLUENTDL_YTDLP_PATH", Path.Combine(_tempDir, TestPlatform.YtDlpName)),
            ("FLUENTDL_DOWNLOAD_DIR", downloadDir),
            ("FLUENTDL_QOBUZ_USER_ID", "   "));

        var settings = CliSettingsService.Load(settingsFile, getEnvironmentVariable: env);

        Assert.Equal(SettingsSourceKinds.ExplicitFile, settings.SourceKind);
        Assert.Equal("env-arl", await settings.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.Equal("file-id", await settings.ReadSettingAsync<string>(SettingKeys.QobuzId)); // blank variables are ignored
        Assert.Equal("env-token", await settings.ReadSettingAsync<string>(SettingKeys.QobuzToken));
        Assert.Equal("env-app-id", await settings.ReadSettingAsync<string>(SettingKeys.QobuzAppId));
        Assert.Equal("env-app-secret", await settings.ReadSettingAsync<string>(SettingKeys.QobuzAppSecret));
        Assert.Equal("env-spotify-id", await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientId));
        Assert.Equal("env-spotify-secret", await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientSecret));
        Assert.Equal("env-tidal-id", await settings.ReadSettingAsync<string>(SettingKeys.TidalClientId));
        Assert.Equal("env-tidal-secret", await settings.ReadSettingAsync<string>(SettingKeys.TidalClientSecret));
        Assert.Equal(_tempDir, await settings.ReadSettingAsync<string>(CliSettingKeys.FFmpegPath));
        Assert.Equal(Path.Combine(_tempDir, TestPlatform.YtDlpName), await settings.ReadSettingAsync<string>(SettingKeys.YtdlpPath));
        Assert.Equal(downloadDir, await settings.ReadSettingAsync<string>(CliSettingKeys.DownloadDirectory));

        Assert.Equal(11, settings.EnvironmentOverrides.Count);
        Assert.DoesNotContain("FLUENTDL_QOBUZ_USER_ID", settings.EnvironmentOverrides);

        var report = await settings.BuildCheckReportAsync(ffmpegAvailable: false);
        var json = JsonSerializer.Serialize(report);
        Assert.True(report.Sources.Deezer);
        Assert.True(report.Sources.Qobuz);
        Assert.True(report.Sources.Spotify);
        Assert.True(report.HasDownloadDirectory);
        Assert.Contains("FLUENTDL_DEEZER_ARL", json);
        Assert.DoesNotContain("env-arl", json);
        Assert.DoesNotContain("env-token", json);
        Assert.DoesNotContain("env-tidal-secret", json);

        Assert.Equal(original, await File.ReadAllTextAsync(settingsFile));
    }

    [Fact]
    public async Task EnvironmentOverrides_WithoutAnySettingsFile_LoadAsEnvironmentSource()
    {
        var settings = CliSettingsService.Load(
            candidates: [new(SettingsSourceKinds.CliConfig, Path.Combine(_tempDir, "missing.json"), IsHive: false)],
            isMsix: () => false,
            getEnvironmentVariable: Env(("FLUENTDL_DEEZER_ARL", "env-only-arl")));

        Assert.True(settings.IsLoaded);
        Assert.Equal(SettingsSourceKinds.Environment, settings.SourceKind);
        Assert.Null(settings.SourcePath);
        Assert.Null(settings.WarningHint);
        Assert.Equal("env-only-arl", await settings.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.False(await settings.ReadSettingAsync<bool>(SettingKeys.Overwrite));
    }

    // -------------------------------------------------------------------------
    // CliConfigStore
    // -------------------------------------------------------------------------

    [Fact]
    public void Keys_MatchTheDocumentedWhitelistAndFluentDlSettingKeys()
    {
        Assert.Equal(
            [
                "deezer-arl", "qobuz-user-id", "qobuz-auth-token", "qobuz-app-id", "qobuz-app-secret",
                "spotify-client-id", "spotify-client-secret", "tidal-client-id", "tidal-client-secret",
                "download-dir", "ffmpeg-path", "ytdlp-path", "file-wildcard", "subfolders", "replaygain", "output",
                "llm-match-enabled", "llm-match-endpoint", "llm-match-model", "llm-match-api-key",
                "llm-match-fallback-endpoint", "llm-match-fallback-model", "llm-match-fallback-api-key",
            ],
            CliConfigStore.Keys.Select(k => k.Name));

        Assert.True(CliConfigStore.TryGetKey("QOBUZ-USER-ID", out var qobuzId));
        Assert.Equal(SettingKeys.QobuzId, qobuzId.SettingKey);
        Assert.True(CliConfigStore.TryGetKey("replaygain", out var replayGain));
        Assert.Equal(CliSettingKeys.ReplayGainAutoApply, replayGain.SettingKey);
        Assert.True(CliConfigStore.TryGetKey("output", out var outputKey));
        Assert.Equal(CliSettingKeys.OutputFormat, outputKey.SettingKey);
        Assert.False(outputKey.IsSecret);
        Assert.True(CliConfigStore.TryGetKey("llm-match-api-key", out var llmApiKey));
        Assert.True(llmApiKey.IsSecret);
        Assert.Equal(SettingKeys.LlmMatchApiKey, llmApiKey.SettingKey);
        Assert.True(CliConfigStore.TryGetKey("llm-match-fallback-api-key", out var llmFallbackKey));
        Assert.True(llmFallbackKey.IsSecret);
        Assert.Equal(SettingKeys.LlmMatchFallbackApiKey, llmFallbackKey.SettingKey);
        Assert.False(CliConfigStore.TryGetKey("overwrite", out _));
        Assert.False(CliConfigStore.TryGetKey(null, out _));

        Assert.Equal(20, CliConfigStore.EnvironmentOverrides.Count);
        Assert.All(CliConfigStore.EnvironmentOverrides, o => Assert.StartsWith("FLUENTDL_", o.Variable));
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("YES", "true")]
    [InlineData("on", "true")]
    [InlineData("1", "true")]
    [InlineData("false", "false")]
    [InlineData("No", "false")]
    [InlineData("off", "false")]
    [InlineData("0", "false")]
    public void TryEncodeValue_Booleans(string raw, string expected)
    {
        Assert.True(CliConfigStore.TryEncodeValue(CliConfigValueKind.Boolean, raw, out var encoded, out _));
        Assert.Equal(expected, encoded);
    }

    [Fact]
    public void TryEncodeValue_StringsPathsAndErrors()
    {
        Assert.True(CliConfigStore.TryEncodeValue(CliConfigValueKind.String, "  arl \"quoted\"\n", out var encoded, out _));
        Assert.Equal("\"arl \\\"quoted\\\"\"", encoded);
        Assert.Equal("arl \"quoted\"", CliSettingsService.DecodeSetting<string>(encoded));

        Assert.True(CliConfigStore.TryEncodeValue(CliConfigValueKind.Path, Path.Combine(_tempDir, "a", "..", "Music"), out var path, out _));
        Assert.Equal(Path.Combine(_tempDir, "Music"), CliSettingsService.DecodeSetting<string>(path));

        Assert.True(CliConfigStore.TryEncodeValue(CliConfigValueKind.Path, "~/Music", out var home, out _));
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music"),
            CliSettingsService.DecodeSetting<string>(home));

        // Double slashes after '~' still resolve under UserProfile, never filesystem root.
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "settings.json"),
            CliConfigStore.ExpandHome("~//settings.json"));

        Assert.False(CliConfigStore.TryEncodeValue(CliConfigValueKind.String, "   ", out _, out var emptyError));
        Assert.Contains("unset", emptyError);
        Assert.False(CliConfigStore.TryEncodeValue(CliConfigValueKind.Boolean, "maybe", out _, out var boolError));
        Assert.Contains("true or false", boolError);
    }

    [Fact]
    public async Task SetAndUnset_PreserveOtherKeysAndUseFluentDlFormat()
    {
        var path = Path.Combine(_tempDir, "nested", "fluentdl-cli", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{"qobuz_quality":"27","custom_key":"\"keep me\""}""");

        Assert.True(CliConfigStore.TryGetKey("deezer-arl", out var arl));
        Assert.True(CliConfigStore.TryGetKey("subfolders", out var subfolders));
        CliConfigStore.Set(path, arl, JsonSerializer.Serialize("arl-value"));
        CliConfigStore.Set(path, subfolders, "true");

        var text = await File.ReadAllTextAsync(path);
        Assert.Contains("\"deezer_arl\": \"\\\"arl-value\\\"\"", text);
        Assert.Contains("\"subfolders\": \"true\"", text);
        var values = CliSettingsService.ReadJsonFile(path);
        Assert.Equal("27", values["qobuz_quality"]);
        Assert.Equal("\"keep me\"", values["custom_key"]);

        var loaded = CliSettingsService.Load(path, getEnvironmentVariable: Env());
        Assert.Equal("arl-value", await loaded.ReadSettingAsync<string>(SettingKeys.DeezerArl));
        Assert.True(await loaded.ReadSettingAsync<bool>(CliSettingKeys.Subfolders));

        Assert.True(CliConfigStore.Unset(path, arl));
        Assert.False(CliConfigStore.Unset(path, arl));
        Assert.False(CliSettingsService.ReadJsonFile(path).ContainsKey(SettingKeys.DeezerArl));
        Assert.False(CliConfigStore.Unset(Path.Combine(_tempDir, "missing.json"), arl));

        // No temp files are left behind by the atomic writes.
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Write_OnUnix_CreatesOwnerOnlyFolderAndFile()
    {
        var folder = Path.Combine(_tempDir, "xdg", "fluentdl-cli");
        var path = Path.Combine(folder, "settings.json");

        CliConfigStore.Write(path, new Dictionary<string, string> { ["deezer_arl"] = "\"x\"" });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

        // Rewriting tightens a file someone loosened.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        CliConfigStore.Write(path, new Dictionary<string, string> { ["deezer_arl"] = "\"y\"" });
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Write_RefusesFluentDlDesktopSettingsLocations()
    {
        var desktopCandidates = CliSettingsService.DesktopCandidates();
        var desktopJson = desktopCandidates[0].Path;
        var msixSettingsDir = Path.GetDirectoryName(desktopCandidates[1].Path)!;
        var hiveSibling = Path.Combine(msixSettingsDir, "settings.dat.LOG1");
        Assert.True(CliConfigStore.TryGetKey("deezer-arl", out var arl));

        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Write(desktopJson, new Dictionary<string, string>()));
        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Set(desktopJson, arl, "\"x\""));
        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Unset(desktopJson, arl));
        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Write(hiveSibling, new Dictionary<string, string>()));
        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Write(Path.Combine(_tempDir, "settings.dat"), new Dictionary<string, string>()));
        Assert.Throws<InvalidOperationException>(() => CliConfigStore.Set(Path.Combine(_tempDir, "settings.dat"), arl, "\"x\""));
        Assert.False(File.Exists(Path.Combine(_tempDir, "settings.dat")));

        if (OperatingSystem.IsWindows())
            Assert.Throws<InvalidOperationException>(() => CliConfigStore.Write(@"\\?\" + desktopJson, new Dictionary<string, string>()));
    }

    // -------------------------------------------------------------------------
    // config argument parsing
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseConfig_AllSubcommands()
    {
        var path = CliArguments.Parse(["config", "path", "--settings", "x.json"]);
        Assert.True(path.IsSuccess);
        Assert.Equal(CliCommandKind.ConfigPath, path.Options!.Command);
        Assert.Equal("x.json", path.Options.SettingsPath);

        var show = CliArguments.Parse(["config", "show"]);
        Assert.Equal(CliCommandKind.ConfigShow, show.Options!.Command);

        var set = CliArguments.Parse(["config", "set", "Deezer-ARL", "the-value", "--settings=y.json"]);
        Assert.True(set.IsSuccess, set.Error);
        Assert.Equal(CliCommandKind.ConfigSet, set.Options!.Command);
        Assert.Equal("deezer-arl", set.Options.ConfigKey);
        Assert.Equal("the-value", set.Options.ConfigValue);
        Assert.False(set.Options.ConfigFromStdin);
        Assert.Equal("y.json", set.Options.SettingsPath);

        var stdin = CliArguments.Parse(["config", "set", "qobuz-auth-token", "--stdin"]);
        Assert.True(stdin.IsSuccess, stdin.Error);
        Assert.True(stdin.Options!.ConfigFromStdin);
        Assert.Null(stdin.Options.ConfigValue);

        var dashValue = CliArguments.Parse(["config", "set", "file-wildcard", "--", "-{title}"]);
        Assert.True(dashValue.IsSuccess, dashValue.Error);
        Assert.Equal("-{title}", dashValue.Options!.ConfigValue);

        var unset = CliArguments.Parse(["config", "unset", "subfolders"]);
        Assert.Equal(CliCommandKind.ConfigUnset, unset.Options!.Command);
        Assert.Equal("subfolders", unset.Options.ConfigKey);

        var models = CliArguments.Parse(["config", "models", "--settings", "m.json"]);
        Assert.True(models.IsSuccess, models.Error);
        Assert.Equal(CliCommandKind.ConfigModels, models.Options!.Command);
        Assert.Equal("m.json", models.Options.SettingsPath);
        Assert.False(models.Options.ConfigFallback);

        var fbModels = CliArguments.Parse(["config", "models", "--fallback", "--settings", "m.json"]);
        Assert.True(fbModels.IsSuccess, fbModels.Error);
        Assert.Equal(CliCommandKind.ConfigModels, fbModels.Options!.Command);
        Assert.True(fbModels.Options.ConfigFallback);

        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["config", "--help"]).Options!.Command);
        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["config", "set", "--help"]).Options!.Command);
        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["config", "set", "deezer-arl", "--help"]).Options!.Command);
        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["config", "unset", "subfolders", "-h"]).Options!.Command);

        // Secret parse errors must never echo raw secret values back to stderr.
        var dashSecret = CliArguments.Parse(["config", "set", "tidal-client-secret", "-superSecretToken"]);
        Assert.False(dashSecret.IsSuccess);
        Assert.DoesNotContain("superSecretToken", dashSecret.Error, StringComparison.OrdinalIgnoreCase);

        var splitSecret = CliArguments.Parse(["config", "set", "qobuz-auth-token", "partOne", "secretPartTwo"]);
        Assert.False(splitSecret.IsSuccess);
        Assert.DoesNotContain("secretPartTwo", splitSecret.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(new[] { "config" }, "Missing subcommand")]
    [InlineData(new[] { "config", "list" }, "Unknown config subcommand")]
    [InlineData(new[] { "config", "set" }, "Missing key")]
    [InlineData(new[] { "config", "set", "password", "x" }, "Unknown config key")]
    [InlineData(new[] { "config", "set", "deezer-arl" }, "Missing value")]
    [InlineData(new[] { "config", "set", "deezer-arl", "x", "--stdin" }, "not both")]
    [InlineData(new[] { "config", "set", "deezer-arl", "x", "y" }, "Unexpected argument")]
    [InlineData(new[] { "config", "unset" }, "Missing key")]
    [InlineData(new[] { "config", "unset", "nope" }, "Unknown config key")]
    [InlineData(new[] { "config", "path", "extra" }, "Unexpected argument")]
    [InlineData(new[] { "config", "show", "--stdin" }, "Unknown option")]
    [InlineData(new[] { "config", "path", "--settings" }, "requires a value")]
    public void ParseConfig_RejectsInvalidArguments(string[] args, string expectedError)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.Contains(expectedError, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HelpText_DocumentsConfigCommandsAndEnvironmentVariables()
    {
        var help = CliArguments.HelpText;
        Assert.Contains("config set <key> [<value>] [--stdin]", help);
        Assert.Contains("config unset <key>", help);
        Assert.Contains("config show", help);
        Assert.Contains("config models", help);
        Assert.Contains("FLUENTDL_SETTINGS_PATH", help);
        foreach (var entry in CliConfigStore.EnvironmentOverrides)
            Assert.Contains(entry.Variable, help);
        foreach (var key in CliConfigStore.Keys)
            Assert.Contains(key.Name, help);
    }

    // -------------------------------------------------------------------------
    // config command execution
    // -------------------------------------------------------------------------

    private static async Task<(int ExitCode, JsonElement Json, string Stdout, string Stderr)> RunConfigAsync(
        string[] args,
        string? stdin = null,
        Func<string, string?>? env = null)
    {
        var parse = CliArguments.Parse(args);
        Assert.True(parse.IsSuccess, parse.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = await CliConfigCommands.RunAsync(
            parse.Options!,
            stdout,
            stderr,
            openStdin: stdin is null ? null : () => new StringReader(stdin),
            getEnvironmentVariable: env ?? Env());
        var text = stdout.ToString();
        using var doc = JsonDocument.Parse(text);
        return (exit, doc.RootElement.Clone(), text, stderr.ToString());
    }

    [Fact]
    public async Task ConfigCommands_PathSetShowUnset_NeverEchoSecrets()
    {
        var path = Path.Combine(_tempDir, "cfg", "settings.json");

        var (pathExit, pathJson, _, _) = await RunConfigAsync(["config", "path", "--settings", path]);
        Assert.Equal(0, pathExit);
        Assert.True(pathJson.GetProperty("ok").GetBoolean());
        Assert.Equal(path, pathJson.GetProperty("path").GetString());
        Assert.False(pathJson.GetProperty("exists").GetBoolean());

        const string secret = "unit-secret-token-value";
        var (setExit, setJson, setText, setErr) = await RunConfigAsync(["config", "set", "qobuz-auth-token", "--stdin", "--settings", path], stdin: secret + "\r\n");
        Assert.Equal(0, setExit);
        Assert.Equal("qobuz-auth-token", setJson.GetProperty("key").GetString());
        Assert.Equal(path, setJson.GetProperty("path").GetString());
        Assert.DoesNotContain(secret, setText);
        Assert.DoesNotContain(secret, setErr);
        Assert.Equal("\"" + secret + "\"", CliSettingsService.ReadJsonFile(path)[SettingKeys.QobuzToken]);

        var downloads = Path.Combine(_tempDir, "Downloads");
        Assert.Equal(0, (await RunConfigAsync(["config", "set", "download-dir", downloads, "--settings", path])).ExitCode);
        Assert.Equal(0, (await RunConfigAsync(["config", "set", "replaygain", "off", "--settings", path])).ExitCode);
        Assert.Equal(0, (await RunConfigAsync(["config", "set", "file-wildcard", "{artist} - {title}", "--settings", path])).ExitCode);

        var (showExit, showJson, showText, _) = await RunConfigAsync(
            ["config", "show", "--settings", path],
            env: Env(("FLUENTDL_DEEZER_ARL", "env-arl-secret")));
        Assert.Equal(0, showExit);
        Assert.DoesNotContain(secret, showText);
        Assert.DoesNotContain("env-arl-secret", showText);
        Assert.True(showJson.GetProperty("exists").GetBoolean());
        var shownSettings = showJson.GetProperty("settings");
        Assert.Equal(downloads, shownSettings.GetProperty("download-dir").GetString());
        Assert.False(shownSettings.GetProperty("replaygain").GetBoolean());
        Assert.Equal("{artist} - {title}", shownSettings.GetProperty("file-wildcard").GetString());
        Assert.Equal(JsonValueKind.Null, shownSettings.GetProperty("ffmpeg-path").ValueKind);
        Assert.False(shownSettings.TryGetProperty("qobuz-auth-token", out _));
        var secrets = showJson.GetProperty("secrets");
        Assert.True(secrets.GetProperty("qobuz-auth-token").GetBoolean());
        Assert.False(secrets.GetProperty("deezer-arl").GetBoolean());
        Assert.False(secrets.GetProperty("llm-match-api-key").GetBoolean());
        Assert.False(secrets.GetProperty("llm-match-fallback-api-key").GetBoolean());
        Assert.Equal(11, secrets.EnumerateObject().Count());
        Assert.Equal(["FLUENTDL_DEEZER_ARL"], showJson.GetProperty("environmentOverrides").EnumerateArray().Select(e => e.GetString()));

        // Verify llm-match-api-key is treated as a secret and never echoed.
        const string llmSecret = "sk-llm-unit-secret";
        var (llmSetExit, _, llmSetText, llmSetErr) = await RunConfigAsync(["config", "set", "llm-match-api-key", "--stdin", "--settings", path], stdin: llmSecret + "\n");
        Assert.Equal(0, llmSetExit);
        Assert.DoesNotContain(llmSecret, llmSetText);
        Assert.DoesNotContain(llmSecret, llmSetErr);
        var (_, llmShowJson, llmShowText, _) = await RunConfigAsync(["config", "show", "--settings", path]);
        Assert.DoesNotContain(llmSecret, llmShowText);
        Assert.True(llmShowJson.GetProperty("secrets").GetProperty("llm-match-api-key").GetBoolean());

        var (unsetExit, unsetJson, _, _) = await RunConfigAsync(["config", "unset", "qobuz-auth-token", "--settings", path]);
        Assert.Equal(0, unsetExit);
        Assert.True(unsetJson.GetProperty("removed").GetBoolean());
        var (_, unsetAgainJson, _, _) = await RunConfigAsync(["config", "unset", "qobuz-auth-token", "--settings", path]);
        Assert.False(unsetAgainJson.GetProperty("removed").GetBoolean());
    }

    [Fact]
    public async Task ConfigCommands_InvalidValuesAndUnreadableFiles_ReturnJsonErrors()
    {
        var path = Path.Combine(_tempDir, "errors.json");

        var (boolExit, boolJson, _, boolErr) = await RunConfigAsync(["config", "set", "subfolders", "maybe", "--settings", path]);
        Assert.Equal(2, boolExit);
        Assert.False(boolJson.GetProperty("ok").GetBoolean());
        Assert.Contains("true or false", boolJson.GetProperty("error").GetString());
        Assert.Contains("true or false", boolErr);
        Assert.False(File.Exists(path));

        var (emptyExit, _, _, _) = await RunConfigAsync(["config", "set", "deezer-arl", "--stdin", "--settings", path], stdin: "\n");
        Assert.Equal(2, emptyExit);
        Assert.False(File.Exists(path));

        var (httpRemoteExit, httpRemoteJson, _, _) = await RunConfigAsync(["config", "set", "llm-match-endpoint", "http://api.groq.com/openai/v1", "--settings", path]);
        Assert.Equal(2, httpRemoteExit);
        Assert.False(httpRemoteJson.GetProperty("ok").GetBoolean());
        Assert.Contains("HTTPS", httpRemoteJson.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(path));

        var (credsExit, credsJson, _, _) = await RunConfigAsync(["config", "set", "llm-match-endpoint", "https://user:pass@api.groq.com/openai/v1", "--settings", path]);
        Assert.Equal(2, credsExit);
        Assert.False(credsJson.GetProperty("ok").GetBoolean());
        Assert.False(File.Exists(path));

        var (loopbackExit, _, _, _) = await RunConfigAsync(["config", "set", "llm-match-endpoint", "http://localhost:11434/v1", "--settings", path]);
        Assert.Equal(0, loopbackExit);

        // Endpoint preset shorthand expands to canonical HTTPS URL on config set.
        var (presetExit, _, _, _) = await RunConfigAsync(["config", "set", "llm-match-fallback-endpoint", "gemini", "--settings", path]);
        Assert.Equal(0, presetExit);
        Assert.Equal("\"https://generativelanguage.googleapis.com/v1beta/openai\"", CliSettingsService.ReadJsonFile(path)[SettingKeys.LlmMatchFallbackEndpoint]);

        // config models fails gracefully with exit 1 when no endpoint is configured in an empty file.
        var emptyModelsPath = Path.Combine(_tempDir, "empty-models.json");
        await File.WriteAllTextAsync(emptyModelsPath, "{}");
        var (missingEndpointExit, missingEndpointJson, _, _) = await RunConfigAsync(["config", "models", "--settings", emptyModelsPath]);
        Assert.Equal(1, missingEndpointExit);
        Assert.False(missingEndpointJson.GetProperty("ok").GetBoolean());
        Assert.Contains("Endpoint URL", missingEndpointJson.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        await File.WriteAllTextAsync(path, "[not an object]");
        var (showExit, showJson, _, _) = await RunConfigAsync(["config", "show", "--settings", path]);
        Assert.Equal(1, showExit);
        Assert.False(showJson.GetProperty("ok").GetBoolean());

        var (setExit, setJson, _, _) = await RunConfigAsync(["config", "set", "deezer-arl", "secret-not-in-error", "--settings", path]);
        Assert.Equal(1, setExit);
        Assert.DoesNotContain("secret-not-in-error", setJson.GetRawText());
        Assert.Equal("[not an object]", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ConfigCommands_UseSettingsPathEnvironmentVariable()
    {
        var envPath = Path.Combine(_tempDir, "from-env.json");
        var env = Env((CliConfigStore.SettingsPathEnvironmentVariable, envPath));

        var (setExit, setJson, _, _) = await RunConfigAsync(["config", "set", "deezer-arl", "abc"], env: env);
        Assert.Equal(0, setExit);
        Assert.Equal(envPath, setJson.GetProperty("path").GetString());
        Assert.True(File.Exists(envPath));

        var (_, showJson, _, _) = await RunConfigAsync(["config", "show"], env: env);
        Assert.Contains(CliConfigStore.SettingsPathEnvironmentVariable, showJson.GetProperty("environmentOverrides").EnumerateArray().Select(e => e.GetString()));

        // Explicit --settings supersedes FLUENTDL_SETTINGS_PATH, so show should not report the ignored env var.
        var explicitPath = Path.Combine(_tempDir, "explicit-show.json");
        var (_, explicitShowJson, _, _) = await RunConfigAsync(["config", "show", "--settings", explicitPath], env: env);
        Assert.DoesNotContain(CliConfigStore.SettingsPathEnvironmentVariable, explicitShowJson.GetProperty("environmentOverrides").EnumerateArray().Select(e => e.GetString()));
    }

    // -------------------------------------------------------------------------
    // ffmpeg and yt-dlp discovery with Unix executable names
    // -------------------------------------------------------------------------

    [Fact]
    public void ExecutableNames_MatchThePlatform()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg", CliAudioConverter.FfmpegExecutableName);
        Assert.Equal(OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp", YtDlpStreamHelper.ExecutableName);
    }

    [Fact]
    public void LocateFfmpeg_WithUnixName_ChecksConfiguredBundledBaseThenPath()
    {
        var configured = Path.Combine(_tempDir, "configured");
        var baseDir = Path.Combine(_tempDir, "base");
        var bundled = Path.Combine(baseDir, "Assets", "ffmpeg", "bin");
        var pathA = Path.Combine(_tempDir, "path-a");
        var pathB = Path.Combine(_tempDir, "path-b");
        foreach (var dir in new[] { configured, bundled, pathA, pathB })
            Directory.CreateDirectory(dir);

        TestPlatform.WriteStubExecutable(Path.Combine(pathB, "ffmpeg"));
        TestPlatform.WriteStubExecutable(Path.Combine(pathA, "ffmpeg.exe"), "wrong name on Unix");
        var pathEnv = string.Join(Path.PathSeparator, pathA, "relative-dir", pathB);

        // PATH: every fully qualified entry is checked, and only the Unix name counts.
        Assert.Equal(pathB, CliAudioConverter.LocateFfmpegDirectory(null, pathEnv, baseDir, "ffmpeg"));

        // The executable folder beats PATH.
        TestPlatform.WriteStubExecutable(Path.Combine(baseDir, "ffmpeg"));
        Assert.Equal(baseDir, CliAudioConverter.LocateFfmpegDirectory(null, pathEnv, baseDir, "ffmpeg"));

        // Bundled Assets/ffmpeg/bin beats the executable folder.
        TestPlatform.WriteStubExecutable(Path.Combine(bundled, "ffmpeg"));
        Assert.Equal(bundled, CliAudioConverter.LocateFfmpegDirectory(null, pathEnv, baseDir, "ffmpeg"));

        // A configured folder or file beats everything.
        var configuredExe = Path.Combine(configured, "ffmpeg");
        TestPlatform.WriteStubExecutable(configuredExe);
        Assert.Equal(configured, CliAudioConverter.LocateFfmpegDirectory(configured, pathEnv, baseDir, "ffmpeg"));
        Assert.Equal(configured, CliAudioConverter.LocateFfmpegDirectory(configuredExe, pathEnv, baseDir, "ffmpeg"));

        // Nothing found anywhere.
        Assert.Null(CliAudioConverter.LocateFfmpegDirectory(null, null, Path.Combine(_tempDir, "empty"), "ffmpeg"));
    }

    [Fact]
    public void LocateYtDlp_WithUnixName_ChecksSettingBundledBaseThenPath()
    {
        var baseDir = Path.Combine(_tempDir, "yt-base");
        var bundledDir = Path.Combine(baseDir, "Assets", "yt-dlp");
        var settingDir = Path.Combine(_tempDir, "yt-setting");
        var pathDir = Path.Combine(_tempDir, "yt-path");
        foreach (var dir in new[] { bundledDir, settingDir, pathDir })
            Directory.CreateDirectory(dir);

        var pathExe = Path.Combine(pathDir, "yt-dlp");
        TestPlatform.WriteStubExecutable(pathExe);
        TestPlatform.WriteStubExecutable(Path.Combine(pathDir, "yt-dlp.exe"), "wrong name on Unix");
        Assert.Equal(pathExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, baseDir, pathDir, "yt-dlp"));

        var besideExe = Path.Combine(baseDir, "yt-dlp");
        TestPlatform.WriteStubExecutable(besideExe);
        Assert.Equal(besideExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, baseDir, pathDir, "yt-dlp"));

        var bundledExe = Path.Combine(bundledDir, "yt-dlp");
        TestPlatform.WriteStubExecutable(bundledExe);
        Assert.Equal(bundledExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, baseDir, pathDir, "yt-dlp"));

        // A configured folder resolves the Unix name inside it.
        var settingExe = Path.Combine(settingDir, "yt-dlp");
        TestPlatform.WriteStubExecutable(settingExe);
        Assert.Equal(settingExe, YtDlpStreamHelper.LocateYtDlpExecutable(null, settingDir, baseDir, pathDir, "yt-dlp"));

        // An explicit --ytdlp folder without the Unix name never falls back.
        Assert.Null(YtDlpStreamHelper.LocateYtDlpExecutable(pathDir + "-missing", settingDir, baseDir, pathDir, "yt-dlp"));
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Unix_LocateExecutables_SkipNonExecutableFiles()
    {
        var nonExecDir = Path.Combine(_tempDir, "non-exec");
        var execDir = Path.Combine(_tempDir, "exec");
        var emptyBase = Path.Combine(_tempDir, "no-base-exec");
        Directory.CreateDirectory(nonExecDir);
        Directory.CreateDirectory(execDir);
        Directory.CreateDirectory(emptyBase);

        var nonExecFfmpeg = Path.Combine(nonExecDir, "ffmpeg");
        File.WriteAllText(nonExecFfmpeg, "not executable");
        File.SetUnixFileMode(nonExecFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        TestPlatform.WriteStubExecutable(Path.Combine(execDir, "ffmpeg"));

        var nonExecYtDlp = Path.Combine(nonExecDir, "yt-dlp");
        File.WriteAllText(nonExecYtDlp, "not executable");
        File.SetUnixFileMode(nonExecYtDlp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var execYtDlp = Path.Combine(execDir, "yt-dlp");
        TestPlatform.WriteStubExecutable(execYtDlp);

        var pathEnv = string.Join(Path.PathSeparator, nonExecDir, execDir);
        Assert.Equal(execDir, CliAudioConverter.LocateFfmpegDirectory(null, pathEnv, emptyBase, "ffmpeg"));
        Assert.Equal(execYtDlp, YtDlpStreamHelper.LocateYtDlpExecutable(null, null, emptyBase, pathEnv, "yt-dlp"));
    }

    [UnixFact]
    public async Task Unix_UpdateYtdlp_RunsExtensionlessScriptFromPath()
    {
        var pathDir = Path.Combine(_tempDir, "unix-path");
        Directory.CreateDirectory(pathDir);
        var script = Path.Combine(pathDir, "yt-dlp");
        TestPlatform.WriteUnixScript(
            script,
            """
            case " $* " in *' --version '*) echo '2026.05.05'; exit 0 ;; esac
            echo 'yt-dlp is up to date (stable@2026.05.05)'
            exit 0

            """);

        var located = YtDlpStreamHelper.LocateYtDlpExecutable(null, null, Path.Combine(_tempDir, "no-base"), pathDir);
        Assert.Equal(script, located);

        var result = await YtDlpStreamHelper.UpdateYtDlpAsync(located!, CancellationToken.None);
        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.AlreadyLatest);
        Assert.Equal("2026.05.05", result.Version);
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Unix_CliTempStorage_CreatesOwnerOnlyDirectories()
    {
        var root = Path.Combine(_tempDir, "CliTemp");
        var stage = CliTempStorage.CreateRunStagingDirectory(root);

        Assert.StartsWith(Path.Combine(root, CliTempStorage.StagePrefix), stage);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(root));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(stage));
    }

    [Fact]
    public void IsPackagedMsix_IsFalseOutsideWindowsPackages()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(CliSettingsService.IsPackagedMsix());
            Assert.Null(CliSettingsService.GetCurrentPackageFamilyName());
        }
        else
        {
            // Test hosts are never packaged.
            Assert.False(CliSettingsService.IsPackagedMsix());
        }
    }
}
