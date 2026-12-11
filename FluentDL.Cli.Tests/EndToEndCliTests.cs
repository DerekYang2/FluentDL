using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class EndToEndCliTests : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "e2e-" + Guid.NewGuid().ToString("N"));

    public EndToEndCliTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string ResolveCliExecutable()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, "fluentdl-cli.exe");
        Assert.True(File.Exists(candidate), $"Expected compiled fluentdl-cli.exe at '{candidate}'.");
        return candidate;
    }

    private static async Task<(int ExitCode, byte[] StdoutBytes, byte[] StderrBytes)> RunCliAsync(
        string[] args,
        string? stdinText = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ResolveCliExecutable(),
            UseShellExecute = false,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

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
        var readStdout = proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
        var readStderr = proc.StandardError.BaseStream.CopyToAsync(stderrMs);

        await Task.WhenAll(readStdout, readStderr, proc.WaitForExitAsync());
        return (proc.ExitCode, stdoutMs.ToArray(), stderrMs.ToArray());
    }

    private static void AssertNoUtf8Bom(byte[] bytes)
    {
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        Assert.False(hasBom, "Output must be pure UTF-8 without a byte order mark (BOM).");
    }

    [Fact]
    public async Task BadArguments_ExitsWithCode2AndEmptyStdout()
    {
        var (exitCode, stdoutBytes, stderrBytes) = await RunCliAsync(["download", "--not-a-real-flag"]);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdoutBytes);
        AssertNoUtf8Bom(stderrBytes);
        var stderrText = StrictUtf8NoBom.GetString(stderrBytes);
        Assert.Contains("Unknown option", stderrText);
    }

    [Fact]
    public async Task Help_ExitsWithCode0AndPureUtf8StdoutWithoutBom()
    {
        var (exitCode, stdoutBytes, stderrBytes) = await RunCliAsync(["--help"]);

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(stdoutBytes);
        AssertNoUtf8Bom(stdoutBytes);
        Assert.Empty(stderrBytes);
        var text = StrictUtf8NoBom.GetString(stdoutBytes);
        Assert.Contains("download", text);
        Assert.Contains("--allow-lossy", text);
        Assert.Contains("--include-owned", text);
    }

    [Fact]
    public async Task CheckSettings_EmitsPureUtf8JsonWithoutBomOrSecrets()
    {
        var settingsFile = Path.Combine(_tempDir, "LocalSettings.json");
        await File.WriteAllTextAsync(settingsFile, """
            {
              "qobuz_id": "\"12345\"",
              "qobuz_token": "\"top-secret-qobuz-token\"",
              "tidal_refresh_token": "\"top-secret-tidal-refresh\"",
              "deezer_arl": "\"top-secret-deezer-arl\""
            }
            """);

        var (exitCode, stdoutBytes, _) = await RunCliAsync(["check-settings", "--settings", settingsFile]);

        Assert.Equal(0, exitCode);
        AssertNoUtf8Bom(stdoutBytes);

        var stdoutText = StrictUtf8NoBom.GetString(stdoutBytes);
        Assert.DoesNotContain("top-secret", stdoutText, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(stdoutText);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("loaded").GetBoolean());
        var sources = root.GetProperty("sources");
        Assert.True(sources.GetProperty("qobuz").GetBoolean());
        Assert.True(sources.GetProperty("tidal").GetBoolean());
        Assert.True(sources.GetProperty("deezer").GetBoolean());
        Assert.False(sources.TryGetProperty("youtube", out _));
        Assert.True(root.TryGetProperty("youtubeAvailable", out _));
    }

    [Fact]
    public async Task Download_EmitsPureUtf8NoBomJsonlAndExitsZero()
    {
        var settingsFile = Path.Combine(_tempDir, "EmptySettings.json");
        await File.WriteAllTextAsync(settingsFile, "{}");

        // Offline deterministic payload: YouTube dry-run connects without network; owned item and invalid item emit
        // done/error events immediately without touching external APIs. Non-ASCII title verifies UTF-8 encoding.
        const string stdinJson = """
            {
              "protocolVersion": 1,
              "actionId": "e2e-test",
              "actionName": "E2E",
              "scope": "all",
              "musicFolders": [],
              "items": [
                {
                  "id": 101,
                  "title": "Café — 音楽",
                  "artists": ["Björk"],
                  "owned": true
                },
                {
                  "id": 102,
                  "title": "",
                  "artists": [],
                  "owned": false
                }
              ]
            }
            """;

        var (exitCode, stdoutBytes, _) = await RunCliAsync(
            ["download", "--sources", "youtube", "--dry-run", "--remove-done", "--settings", settingsFile],
            stdinText: stdinJson);

        Assert.Equal(0, exitCode);
        AssertNoUtf8Bom(stdoutBytes);

        var stdoutText = StrictUtf8NoBom.GetString(stdoutBytes);
        var lines = stdoutText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        using (var doc0 = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal("status", doc0.RootElement.GetProperty("type").GetString());
            Assert.Contains("dry run", doc0.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        using (var doc1 = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal("done", doc1.RootElement.GetProperty("type").GetString());
            Assert.Equal(101, doc1.RootElement.GetProperty("id").GetInt64());
            Assert.Equal("Already in library", doc1.RootElement.GetProperty("status").GetString());
            Assert.False(doc1.RootElement.TryGetProperty("path", out _));
            Assert.False(doc1.RootElement.GetProperty("remove").GetBoolean());
        }

        using (var doc2 = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("error", doc2.RootElement.GetProperty("type").GetString());
            Assert.Equal(102, doc2.RootElement.GetProperty("id").GetInt64());
        }
    }

    [Fact]
    public async Task Download_InvalidStdinJson_ExitsWithCode2AndEmitsJsonlError()
    {
        var (exitCode, stdoutBytes, _) = await RunCliAsync(["download"], stdinText: "{not valid json");

        Assert.Equal(2, exitCode);
        AssertNoUtf8Bom(stdoutBytes);

        var lines = StrictUtf8NoBom.GetString(stdoutBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var line = Assert.Single(lines);
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("Invalid stdin JSON", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PlaylistsList_WithEmptySettings_ExitsZeroAndEmitsPureUtf8Json()
    {
        var settingsFile = Path.Combine(_tempDir, "EmptyPlaylistSettings.json");
        await File.WriteAllTextAsync(settingsFile, "{}");

        var (exitCode, stdoutBytes, _) = await RunCliAsync(["playlists", "list", "--settings", settingsFile]);

        Assert.Equal(0, exitCode);
        AssertNoUtf8Bom(stdoutBytes);

        var stdoutText = StrictUtf8NoBom.GetString(stdoutBytes);
        using var doc = JsonDocument.Parse(stdoutText);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(4, root.GetProperty("sources").GetArrayLength());
        Assert.Equal(0, root.GetProperty("playlists").GetArrayLength());
    }

    [Fact]
    public async Task PlaylistsTracks_InvalidUrlViaFlagAndStdinJsonl_ExitsCode2WithStructuredError()
    {
        var (flagExit, flagStdout, _) = await RunCliAsync(["playlists", "tracks", "--url", "https://open.spotify.com/track/3n3Ppam7vgaVa1iaRUc9Lp"]);
        Assert.Equal(2, flagExit);
        AssertNoUtf8Bom(flagStdout);
        using (var doc = JsonDocument.Parse(StrictUtf8NoBom.GetString(flagStdout)))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("playlist", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        var (jsonlExit, jsonlStdout, _) = await RunCliAsync(
            ["playlists", "tracks", "--jsonl"],
            stdinText: """{"protocolVersion":1,"url":"https://example.com/not-a-playlist"}""");
        Assert.Equal(2, jsonlExit);
        AssertNoUtf8Bom(jsonlStdout);
        var line = Assert.Single(StrictUtf8NoBom.GetString(jsonlStdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        using (var doc = JsonDocument.Parse(line))
        {
            Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }
    }
}
