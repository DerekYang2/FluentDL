using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentDL.Cli.Output;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliOutputTests : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "output-" + Guid.NewGuid().ToString("N"));

    public CliOutputTests()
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
    // Argument parsing for --json / --pretty
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(new[] { "search", "Dreams", "--json" }, CliCommandKind.Search, CliOutputFormat.Json)]
    [InlineData(new[] { "search", "Dreams", "--pretty" }, CliCommandKind.Search, CliOutputFormat.Pretty)]
    [InlineData(new[] { "--json", "search", "Dreams" }, CliCommandKind.Search, CliOutputFormat.Json)]
    [InlineData(new[] { "--pretty", "check-settings" }, CliCommandKind.CheckSettings, CliOutputFormat.Pretty)]
    [InlineData(new[] { "match", "--title", "Dreams", "--pretty" }, CliCommandKind.Match, CliOutputFormat.Pretty)]
    [InlineData(new[] { "download", "--title", "Dreams", "--json" }, CliCommandKind.Download, CliOutputFormat.Json)]
    [InlineData(new[] { "download", "--title", "Dreams", "--pretty" }, CliCommandKind.Download, CliOutputFormat.Pretty)]
    [InlineData(new[] { "stream", "--json" }, CliCommandKind.Stream, CliOutputFormat.Json)]
    [InlineData(new[] { "playlists", "list", "--pretty" }, CliCommandKind.PlaylistsList, CliOutputFormat.Pretty)]
    [InlineData(new[] { "playlists", "tracks", "--url", "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M", "--pretty" }, CliCommandKind.PlaylistsTracks, CliOutputFormat.Pretty)]
    [InlineData(new[] { "playlists", "tracks", "--url", "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M", "--jsonl", "--json" }, CliCommandKind.PlaylistsTracks, CliOutputFormat.Json)]
    [InlineData(new[] { "update-ytdlp", "--pretty" }, CliCommandKind.UpdateYtdlp, CliOutputFormat.Pretty)]
    [InlineData(new[] { "config", "show", "--pretty" }, CliCommandKind.ConfigShow, CliOutputFormat.Pretty)]
    [InlineData(new[] { "config", "set", "output", "pretty", "--json" }, CliCommandKind.ConfigSet, CliOutputFormat.Json)]
    [InlineData(new[] { "auth", "status", "--pretty" }, CliCommandKind.AuthStatus, CliOutputFormat.Pretty)]
    public void Parse_OutputFormatFlagsAcrossCommands(string[] args, CliCommandKind expectedCommand, CliOutputFormat expectedFormat)
    {
        var result = CliArguments.Parse(args);
        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(expectedCommand, result.Options!.Command);
        Assert.Equal(expectedFormat, result.Options.OutputFormat);
    }

    [Theory]
    [InlineData(new[] { "search", "Dreams", "--json", "--pretty" }, "Cannot combine --json and --pretty")]
    [InlineData(new[] { "--json", "search", "Dreams", "--pretty" }, "Cannot combine --json and --pretty")]
    [InlineData(new[] { "stream", "--pretty" }, "does not support --pretty")]
    [InlineData(new[] { "--pretty", "stream" }, "does not support --pretty")]
    [InlineData(new[] { "playlists", "tracks", "--jsonl", "--pretty" }, "Cannot combine --pretty with --jsonl")]
    [InlineData(new[] { "--pretty", "playlists", "tracks", "--jsonl" }, "Cannot combine --pretty with --jsonl")]
    [InlineData(new[] { "--json" }, "Missing command")]
    public void Parse_RejectsConflictingOrUnsupportedOutputFlags(string[] args, string expectedError)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.Contains(expectedError, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Output resolver precedence, colors, and live progress
    // -------------------------------------------------------------------------

    [Fact]
    public void Resolver_AutoDefaultsToPrettyOnTtyAndJsonWhenRedirected()
    {
        var opt = CliArguments.Parse(["search", "Dreams"]).Options!;

        var tty = CliOutputResolver.Resolve(opt, isStdoutRedirected: false, supportsAnsi: true, detectedWidth: 110, getEnvironmentVariable: Env(), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.True(tty.UsePretty);
        Assert.True(tty.UseColor);
        Assert.True(tty.UseLiveProgress);
        Assert.Equal(110, tty.Width);

        var piped = CliOutputResolver.Resolve(opt, isStdoutRedirected: true, supportsAnsi: false, detectedWidth: null, getEnvironmentVariable: Env(), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.False(piped.UsePretty);
        Assert.False(piped.UseColor);
        Assert.False(piped.UseLiveProgress);
    }

    [Fact]
    public void Resolver_Precedence_FlagBeatsEnvBeatsConfigBeatsAuto()
    {
        var baseAuto = CliArguments.Parse(["search", "Dreams"]).Options!;
        var flagJson = CliArguments.Parse(["search", "Dreams", "--json"]).Options!;
        var flagPretty = CliArguments.Parse(["search", "Dreams", "--pretty"]).Options!;

        // Flag --json overrides FLUENTDL_OUTPUT=pretty, config=pretty, and TTY
        var r1 = CliOutputResolver.Resolve(flagJson, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: Env(("FLUENTDL_OUTPUT", "pretty")), configuredFormatOverride: "pretty", hasConfiguredFormatOverride: true);
        Assert.False(r1.UsePretty);

        // Flag --pretty overrides FLUENTDL_OUTPUT=json, config=json, and redirected stdout
        var r2 = CliOutputResolver.Resolve(flagPretty, isStdoutRedirected: true, supportsAnsi: false, getEnvironmentVariable: Env(("FLUENTDL_OUTPUT", "json")), configuredFormatOverride: "json", hasConfiguredFormatOverride: true);
        Assert.True(r2.UsePretty);
        Assert.False(r2.UseColor);
        Assert.False(r2.UseLiveProgress);

        // FLUENTDL_OUTPUT=json overrides config=pretty on TTY
        var r3 = CliOutputResolver.Resolve(baseAuto, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: Env(("FLUENTDL_OUTPUT", "json")), configuredFormatOverride: "pretty", hasConfiguredFormatOverride: true);
        Assert.False(r3.UsePretty);

        // Config=json overrides TTY when flag/env are unset
        var r4 = CliOutputResolver.Resolve(baseAuto, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: Env(), configuredFormatOverride: "json", hasConfiguredFormatOverride: true);
        Assert.False(r4.UsePretty);

        // Config=pretty overrides redirected stdout when flag/env are unset
        var r5 = CliOutputResolver.Resolve(baseAuto, isStdoutRedirected: true, supportsAnsi: false, getEnvironmentVariable: Env(), configuredFormatOverride: "pretty", hasConfiguredFormatOverride: true);
        Assert.True(r5.UsePretty);

        // Invalid FLUENTDL_OUTPUT logs warning and falls back to config
        using var diag = new StringWriter();
        var r6 = CliOutputResolver.Resolve(baseAuto, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: Env(("FLUENTDL_OUTPUT", "yaml")), configuredFormatOverride: "json", hasConfiguredFormatOverride: true, diagnostics: diag);
        Assert.False(r6.UsePretty);
        Assert.Contains("FLUENTDL_OUTPUT", diag.ToString());
    }

    [Fact]
    public void Resolver_MachineOnlyProtocolsAlwaysStayJson()
    {
        var stream = CliArguments.Parse(["stream"]).Options!;
        var jsonl = CliArguments.Parse(["playlists", "tracks", "--url", "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M", "--jsonl"]).Options!;
        var prettyEnv = Env(("FLUENTDL_OUTPUT", "pretty"));

        Assert.False(CliOutputResolver.Resolve(stream, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: prettyEnv, configuredFormatOverride: "pretty", hasConfiguredFormatOverride: true).UsePretty);
        Assert.False(CliOutputResolver.Resolve(jsonl, isStdoutRedirected: false, supportsAnsi: true, getEnvironmentVariable: prettyEnv, configuredFormatOverride: "pretty", hasConfiguredFormatOverride: true).UsePretty);
    }

    [Fact]
    public void Resolver_RespectsNoColorDumbTermForceColorAndColumns()
    {
        var opt = CliArguments.Parse(["search", "Dreams"]).Options!;
        var optPretty = CliArguments.Parse(["search", "Dreams", "--pretty"]).Options!;

        var noColor = CliOutputResolver.Resolve(opt, isStdoutRedirected: false, supportsAnsi: true, detectedWidth: 100, getEnvironmentVariable: Env(("NO_COLOR", "1")), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.True(noColor.UsePretty);
        Assert.False(noColor.UseColor);
        Assert.True(noColor.UseLiveProgress);

        var dumb = CliOutputResolver.Resolve(opt, isStdoutRedirected: false, supportsAnsi: true, detectedWidth: 100, getEnvironmentVariable: Env(("TERM", "dumb")), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.True(dumb.UsePretty);
        Assert.False(dumb.UseColor);
        Assert.False(dumb.UseLiveProgress);

        var forced = CliOutputResolver.Resolve(optPretty, isStdoutRedirected: true, supportsAnsi: false, detectedWidth: null, getEnvironmentVariable: Env(("FORCE_COLOR", "1"), ("COLUMNS", "84")), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.True(forced.UsePretty);
        Assert.True(forced.UseColor);
        Assert.False(forced.UseLiveProgress);
        Assert.Equal(84, forced.Width);

        // NO_COLOR takes precedence even over FORCE_COLOR
        var noColorWins = CliOutputResolver.Resolve(optPretty, isStdoutRedirected: true, supportsAnsi: false, detectedWidth: null, getEnvironmentVariable: Env(("FORCE_COLOR", "1"), ("NO_COLOR", "1")), configuredFormatOverride: null, hasConfiguredFormatOverride: true);
        Assert.False(noColorWins.UseColor);
    }

    // -------------------------------------------------------------------------
    // Terminal text sanitization, CJK widths, and tables
    // -------------------------------------------------------------------------

    [Fact]
    public void TerminalText_SanitizesAnsiEscapesAndMeasuresCjkWidths()
    {
        var malicious = "Dreams \x1b[31mRED\x1b[0m \x1b]0;pwned\x07\r\nLine2\tTab";
        Assert.Equal("Dreams RED Line2 Tab", TerminalText.Sanitize(malicious));
        Assert.DoesNotContain("\x1b", TerminalText.Sanitize(malicious), StringComparison.Ordinal);

        Assert.Equal(6, TerminalText.DisplayWidth("Dreams"));
        Assert.Equal(4, TerminalText.DisplayWidth("周深"));
        Assert.Equal(8, TerminalText.DisplayWidth("流水迢迢"));
        Assert.Equal(6, TerminalText.DisplayWidth("e\u0301clair"));

        var truncatedCjk = TerminalText.Truncate("流水迢迢原声带", 7);
        Assert.True(TerminalText.DisplayWidth(truncatedCjk) <= 7);
        Assert.EndsWith("…", truncatedCjk);
    }

    [Fact]
    public void TerminalText_FormatsDurationsAndDeltas()
    {
        Assert.Equal("-", TerminalText.FormatDuration(null));
        Assert.Equal("4:18", TerminalText.FormatDuration(257_800));
        Assert.Equal("1:01:05", TerminalText.FormatDuration(3_665_000));

        Assert.Equal("-", TerminalText.FormatDurationDelta(null));
        Assert.Equal("0ms", TerminalText.FormatDurationDelta(0));
        Assert.Equal("+120ms", TerminalText.FormatDurationDelta(120));
        Assert.Equal("-450ms", TerminalText.FormatDurationDelta(-450));
        Assert.Equal("+1.5s", TerminalText.FormatDurationDelta(1500));
        Assert.Equal("-15.0s", TerminalText.FormatDurationDelta(-15_000));
    }

    // -------------------------------------------------------------------------
    // Pretty formatters across commands
    // -------------------------------------------------------------------------

    [Fact]
    public void PrettyFormatter_RendersSearchMatchPlaylistsCheckSettingsAndConfig()
    {
        var ctx = new CliOutputContext(UsePretty: true, UseColor: false, UseLiveProgress: false, Width: 100);

        // Search
        using (var sw = new StringWriter())
        {
            PrettyFormatter.WriteSearch(sw, new SearchResponse
            {
                Ok = true,
                Query = "Dreams Fleetwood Mac",
                Sources =
                [
                    new SearchSourceReport
                    {
                        Source = SourceIds.Qobuz,
                        DisplayName = "Qobuz",
                        Connected = true,
                        Count = 1,
                        Results =
                        [
                            new CatalogTrackDto
                            {
                                Source = SourceIds.Qobuz,
                                Id = "19512574",
                                Title = "Dreams \x1b[31m(2004 Remaster)\x1b[0m",
                                Artist = "Fleetwood Mac",
                                Album = "Rumours",
                                DurationMs = 257_800,
                                Explicit = true,
                            },
                        ],
                    },
                    new SearchSourceReport
                    {
                        Source = SourceIds.Deezer,
                        DisplayName = "Deezer",
                        Connected = false,
                        Message = "Not signed in",
                    },
                ],
            }, ctx);
            var text = sw.ToString();
            Assert.Contains("Dreams Fleetwood Mac", text);
            Assert.Contains("Qobuz (1 result)", text);
            Assert.Contains("Dreams (2004 Remaster) [E]", text);
            Assert.Contains("4:18", text);
            Assert.Contains("Deezer (Not signed in)", text);
            Assert.DoesNotContain("\x1b", text, StringComparison.Ordinal);
        }

        // Match
        using (var sw = new StringWriter())
        {
            PrettyFormatter.WriteMatch(sw, new MatchResponse
            {
                Ok = true,
                StrictIsrc = true,
                Items =
                [
                    new MatchItemReport
                    {
                        Index = 1,
                        Title = "Dreams",
                        Artists = ["Fleetwood Mac"],
                        Isrc = "USWB11301111",
                        DurationMs = 257_800,
                        Matches =
                        [
                            new MatchSourceOutcome
                            {
                                Source = SourceIds.Qobuz,
                                DisplayName = "Qobuz",
                                Connected = true,
                                Matched = true,
                                MatchKind = "exact",
                                DurationDeltaMs = 0,
                                Track = new CatalogTrackDto { Source = SourceIds.Qobuz, Id = "19512574", Title = "Dreams", Artist = "Fleetwood Mac", DurationMs = 257_800 },
                            },
                            new MatchSourceOutcome
                            {
                                Source = SourceIds.Deezer,
                                DisplayName = "Deezer",
                                Connected = true,
                                Matched = false,
                                MatchKind = "notFound",
                                Message = "No ISRC match",
                            },
                        ],
                    },
                ],
            }, ctx);
            var text = sw.ToString();
            Assert.Contains("strict ISRC", text);
            Assert.Contains("✓ exact", text);
            Assert.Contains("0ms", text);
            Assert.Contains("✕ not found", text);
        }

        // Playlists tracks
        using (var sw = new StringWriter())
        {
            PrettyFormatter.WritePlaylistsTracks(sw, new PlaylistTracksResponse
            {
                Ok = true,
                Source = SourceIds.Spotify,
                Id = "37i9dQZF1DZ06evO00KN2M",
                Url = "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M",
                Name = "This Is Fleetwood Mac",
                Count = 2,
                Tracks =
                [
                    new PlaylistTrackDto
                    {
                        Index = 0,
                        Title = "Dreams - 2004 Remaster",
                        Artist = "Fleetwood Mac",
                        Album = "Rumours",
                        DurationMs = 257_000,
                        Isrc = "USWB11301111",
                    },
                    new PlaylistTrackDto
                    {
                        Index = 1,
                        Title = "Landslide",
                        Artist = "Fleetwood Mac",
                        Album = "Fleetwood Mac",
                        DurationMs = 199_000,
                        Isrc = "USWB10002407",
                    },
                ],
            }, ctx);
            var text = sw.ToString();
            Assert.Contains("This Is Fleetwood Mac", text);
            Assert.Contains("USWB11301111", text);
            Assert.Contains("4:17", text);
            Assert.Contains("   1  Dreams", text);
            Assert.Contains("   2  Landslide", text);
        }

        // Check settings
        using (var sw = new StringWriter())
        {
            PrettyFormatter.WriteCheckSettings(sw, new CheckSettingsReport(
                Loaded: true,
                Source: SettingsSourceKinds.CliConfig,
                Path: "/tmp/settings.json",
                Hint: null,
                Sources: new CheckSettingsSourcesReport(Qobuz: true, Tidal: false, TidalCatalog: true, Deezer: false, Spotify: true, SpotifyUser: false),
                YoutubeAvailable: true,
                YoutubeNote: CliSettingsService.YoutubeAvailabilityNote,
                HasDownloadDirectory: true,
                FfmpegAvailable: true,
                EnvironmentOverrides: ["FLUENTDL_OUTPUT"]), ctx);
            var text = sw.ToString();
            Assert.Contains("Qobuz", text);
            Assert.Contains("signed in", text);
            Assert.Contains("catalog only", text);
            Assert.Contains("FLUENTDL_OUTPUT", text);
        }
    }

    // -------------------------------------------------------------------------
    // PrettyDownloadSink live progress, summary, and stderr coordination
    // -------------------------------------------------------------------------

    [Fact]
    public void PrettyDownloadSink_LiveProgressClearsOnDoneAndDiagnosticsAndWritesSummary()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var ctx = new CliOutputContext(UsePretty: true, UseColor: false, UseLiveProgress: true, Width: 80);
        var sink = new PrettyDownloadSink(stdout, stderr, ctx);
        var writer = new ProtocolWriter(sink);
        var diag = sink.WrapDiagnostics(stderr);

        writer.SetBatchItems([
            new DownloadTrackItem { Id = 1, Title = "Dreams", Artists = ["Fleetwood Mac"] },
            new DownloadTrackItem { Id = 2, Title = "Landslide", Artists = ["Fleetwood Mac"] },
            new DownloadTrackItem { Id = 3, Title = "Missing Track", Artists = ["Unknown"] },
        ]);

        writer.Status("Connected: Qobuz");
        writer.Progress(1, "Downloading (Qobuz)...", 50);
        diag.WriteLine("[fluentdl-cli] minor note");
        writer.Done(1, "Downloaded (Qobuz)", @"D:\Music\Dreams.flac", tone: "success");
        writer.Done(2, "Already on disk", @"D:\Music\Landslide.flac", tone: "muted");
        writer.Error(3, "Not found on Qobuz");
        writer.WriteSummary(dryRun: false);

        var outText = stdout.ToString();
        Assert.Contains("\r\x1b[2K", outText);
        Assert.Contains("[1/3] Dreams - Fleetwood Mac", outText);
        Assert.Contains("Already on disk", outText);
        Assert.Contains("Missing Track - Unknown", outText);
        Assert.Contains("Done: 1 downloaded, 1 skipped, 1 failed", outText);
        Assert.Contains("minor note", stderr.ToString());
    }

    [Fact]
    public void PrettyDownloadSink_NonInteractiveSkipsProgressAndEmitsZeroEscapes()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var ctx = new CliOutputContext(UsePretty: true, UseColor: false, UseLiveProgress: false, Width: 100);
        var sink = new PrettyDownloadSink(stdout, stderr, ctx);
        var writer = new ProtocolWriter(sink);

        writer.SetBatchItems([new DownloadTrackItem { Id = 1, Title = "Dreams", Artists = ["Fleetwood Mac"] }]);
        writer.Progress(1, "Downloading (Qobuz)...", 40);
        writer.Done(1, "Matched (Qobuz · exact): Fleetwood Mac - Dreams", path: null, tone: "success");
        writer.WriteSummary(dryRun: true);

        var outText = stdout.ToString();
        Assert.DoesNotContain("\x1b", outText, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", outText.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("40%", outText);
        Assert.Contains("Dry run: 1 matched", outText);
    }

    // -------------------------------------------------------------------------
    // End-to-end executable tests
    // -------------------------------------------------------------------------

    private static async Task<(int ExitCode, byte[] StdoutBytes, byte[] StderrBytes)> RunCliAsync(
        string[] args,
        string? stdinText = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = TestPlatform.ResolveCliExecutable(),
            UseShellExecute = false,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        foreach (var name in startInfo.Environment.Keys
            .Where(k => k.StartsWith("FLUENTDL_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "NO_COLOR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "FORCE_COLOR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "CLICOLOR_FORCE", StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            startInfo.Environment.Remove(name);
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
        }

        using var proc = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start fluentdl-cli.");
        if (stdinText is not null)
        {
            var bytes = StrictUtf8NoBom.GetBytes(stdinText);
            await proc.StandardInput.BaseStream.WriteAsync(bytes);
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

    [Fact]
    public async Task EndToEnd_PrettyFlagConfigAndEnvOverridesWorkWithoutLeakingSecrets()
    {
        var settingsFile = Path.Combine(_tempDir, "cli-settings.json");

        // 1. Save a secret and output=pretty via config set
        var (setSecretExit, _, _) = await RunCliAsync(
            ["config", "set", "deezer-arl", "--stdin", "--settings", settingsFile],
            stdinText: "super-secret-arl-value\n");
        Assert.Equal(0, setSecretExit);

        var (setOutExit, setOutBytes, _) = await RunCliAsync(
            ["config", "set", "output", "pretty", "--settings", settingsFile]);
        Assert.Equal(0, setOutExit);
        // Output was still auto -> redirected stdout emitted JSON on the set call itself
        using (JsonDocument.Parse(StrictUtf8NoBom.GetString(setOutBytes))) { }

        // 2. Subsequent check-settings reads output=pretty from settings.json even when stdout is redirected
        var (prettyExit, prettyBytes, _) = await RunCliAsync(
            ["check-settings", "--settings", settingsFile]);
        Assert.Equal(0, prettyExit);
        var prettyText = StrictUtf8NoBom.GetString(prettyBytes);
        Assert.Contains("Settings", prettyText);
        Assert.Contains("Deezer", prettyText);
        Assert.DoesNotContain("super-secret", prettyText);
        Assert.DoesNotContain("\x1b", prettyText, StringComparison.Ordinal);

        // 3. --json overrides saved output=pretty back to strict JSON
        var (jsonExit, jsonBytes, _) = await RunCliAsync(
            ["check-settings", "--settings", settingsFile, "--json"]);
        Assert.Equal(0, jsonExit);
        using (var doc = JsonDocument.Parse(StrictUtf8NoBom.GetString(jsonBytes)))
        {
            Assert.True(doc.RootElement.GetProperty("sources").GetProperty("deezer").GetBoolean());
        }

        // 4. FLUENTDL_OUTPUT=json overrides saved output=pretty back to strict JSON
        var (envJsonExit, envJsonBytes, _) = await RunCliAsync(
            ["config", "show", "--settings", settingsFile],
            environment: new Dictionary<string, string?> { ["FLUENTDL_OUTPUT"] = "json" });
        Assert.Equal(0, envJsonExit);
        using (var doc = JsonDocument.Parse(StrictUtf8NoBom.GetString(envJsonBytes)))
        {
            Assert.Equal("pretty", doc.RootElement.GetProperty("settings").GetProperty("output").GetString());
            Assert.True(doc.RootElement.GetProperty("secrets").GetProperty("deezer-arl").GetBoolean());
            Assert.DoesNotContain("super-secret", StrictUtf8NoBom.GetString(envJsonBytes));
        }

        // 5. FORCE_COLOR=1 adds ANSI escapes under --pretty; NO_COLOR=1 suppresses them
        var (colorExit, colorBytes, _) = await RunCliAsync(
            ["config", "show", "--settings", settingsFile, "--pretty"],
            environment: new Dictionary<string, string?> { ["FORCE_COLOR"] = "1" });
        Assert.Equal(0, colorExit);
        Assert.Contains("\x1b[", StrictUtf8NoBom.GetString(colorBytes), StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", StrictUtf8NoBom.GetString(colorBytes));

        var (noColorExit, noColorBytes, _) = await RunCliAsync(
            ["config", "show", "--settings", settingsFile, "--pretty"],
            environment: new Dictionary<string, string?> { ["FORCE_COLOR"] = "1", ["NO_COLOR"] = "1" });
        Assert.Equal(0, noColorExit);
        Assert.DoesNotContain("\x1b", StrictUtf8NoBom.GetString(noColorBytes), StringComparison.Ordinal);

        // 6. Download --pretty offline dry-run renders readable per-track outcomes and summary
        const string batchJson = """
            {
              "protocolVersion": 1,
              "items": [
                { "id": 1, "title": "Dreams", "artists": ["Fleetwood Mac"], "owned": true },
                { "id": 2, "title": "", "artists": [] }
              ]
            }
            """;
        var (dlExit, dlBytes, _) = await RunCliAsync(
            ["download", "--sources", "youtube", "--dry-run", "--pretty", "--settings", settingsFile],
            stdinText: batchJson);
        Assert.Equal(0, dlExit);
        var dlText = StrictUtf8NoBom.GetString(dlBytes);
        Assert.Contains("Dreams - Fleetwood Mac", dlText);
        Assert.Contains("Already in library", dlText);
        Assert.Contains("Dry run: 0 matched, 1 skipped, 1 failed", dlText);
        Assert.DoesNotContain("\x1b", dlText, StringComparison.Ordinal);
    }
}
