using System.Net;
using System.Text;
using System.Text.Json;
using FluentDL.Cli.Settings;
using FluentDL.Core.Sources;
using FluentDL.Services;
using FluentDL.Services.Playlists;
using FluentDL.Services.Tidal;
using SpotifyAPI.Web;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliAuthTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FluentDL.Cli.Tests", "auth-" + Guid.NewGuid().ToString("N"));

    public CliAuthTests()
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

    [Fact]
    public void ParseAuth_SupportsLoginLogoutStatusAndHelp()
    {
        var tidal = CliArguments.Parse(["auth", "login", "tidal", "--no-browser", "--settings", "cli.json"]);
        Assert.True(tidal.IsSuccess, tidal.Error);
        Assert.Equal(CliCommandKind.AuthLogin, tidal.Options!.Command);
        Assert.Equal(SourceIds.Tidal, tidal.Options.AuthProvider);
        Assert.True(tidal.Options.NoBrowser);
        Assert.Equal("cli.json", tidal.Options.SettingsPath);

        var spotify = CliArguments.Parse(["auth", "login", "spotify", "--no-browser"]);
        Assert.True(spotify.IsSuccess, spotify.Error);
        Assert.Equal(SourceIds.Spotify, spotify.Options!.AuthProvider);

        var logout = CliArguments.Parse(["auth", "logout", "tidal"]);
        Assert.True(logout.IsSuccess, logout.Error);
        Assert.Equal(CliCommandKind.AuthLogout, logout.Options!.Command);
        Assert.Equal(SourceIds.Tidal, logout.Options.AuthProvider);

        var status = CliArguments.Parse(["auth", "status", "--settings", "cli.json"]);
        Assert.True(status.IsSuccess, status.Error);
        Assert.Equal(CliCommandKind.AuthStatus, status.Options!.Command);

        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["auth", "--help"]).Options!.Command);
        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["auth", "login", "tidal", "--help"]).Options!.Command);
        // Missing --settings value followed by --help displays help instead of using '--help' as a filename.
        Assert.Equal(CliCommandKind.Help, CliArguments.Parse(["auth", "login", "tidal", "--settings", "--help"]).Options!.Command);
    }

    [Theory]
    [InlineData(new[] { "auth" }, "Missing subcommand")]
    [InlineData(new[] { "auth", "whoami" }, "Unknown auth subcommand")]
    [InlineData(new[] { "auth", "login" }, "Missing provider")]
    [InlineData(new[] { "auth", "login", "deezer" }, "Unsupported auth provider")]
    [InlineData(new[] { "auth", "login", "tidal", "--settings", "--no-browser" }, "requires a value")]
    [InlineData(new[] { "auth", "login", "tidal", "--settings", "--settings", "x.json" }, "requires a value")]
    [InlineData(new[] { "auth", "login", "spotify", "--settings", "--settings=x.json" }, "requires a value")]
    [InlineData(new[] { "auth", "logout" }, "Missing provider")]
    [InlineData(new[] { "auth", "logout", "qobuz" }, "Unsupported auth provider")]
    [InlineData(new[] { "auth", "status", "extra" }, "Unexpected argument")]
    [InlineData(new[] { "auth", "logout", "tidal", "--no-browser" }, "Unknown option")]
    public void ParseAuth_RejectsInvalidArguments(string[] args, string expectedError)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.Contains(expectedError, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseAuth_NeverEchoesSecretCallbackUrlsOrOptionValuesInErrors()
    {
        var optErr = CliArguments.Parse(["auth", "status", "--callback-url=https://tidal.com/android/login/auth?code=SECRET_CODE_123"]);
        Assert.False(optErr.IsSuccess);
        Assert.DoesNotContain("SECRET_CODE_123", optErr.Error);
        Assert.DoesNotContain("tidal.com", optErr.Error);

        var posErr = CliArguments.Parse(["auth", "login", "tidal", "https://tidal.com/android/login/auth?code=SECRET_CODE_456"]);
        Assert.False(posErr.IsSuccess);
        Assert.DoesNotContain("SECRET_CODE_456", posErr.Error);

        var badProv = CliArguments.Parse(["auth", "login", "https://tidal.com/android/login/auth?code=SECRET_CODE_789"]);
        Assert.False(badProv.IsSuccess);
        Assert.DoesNotContain("SECRET_CODE_789", badProv.Error);

        var badSub = CliArguments.Parse(["auth", "https://tidal.com/android/login/auth?code=SECRET_CODE_999"]);
        Assert.False(badSub.IsSuccess);
        Assert.DoesNotContain("SECRET_CODE_999", badSub.Error);
    }

    [Fact]
    public async Task LoginTidal_SavesProtectedSessionAndLogoutRemovesBothTidalKeysAndPreservesOthers()
    {
        var settingsPath = Path.Combine(_tempDir, "fluentdl-cli", "settings.json");
        CliConfigStore.Write(settingsPath, new Dictionary<string, string>
        {
            [SettingKeys.DeezerArl] = "\"keep-this-arl\"",
            [SettingKeys.TidalRefreshToken] = JsonSerializer.Serialize(SecretStorage.ProtectString("old-catalog-refresh")),
        });

        var openedUrls = new List<Uri>();
        string? capturedState = null;

        TidalDownloadClient CreateClient(FluentDL.Core.Contracts.Services.ILocalSettingsService s) =>
            new(s, new HttpClient(new FakeTidalAuthHandler(FakeTidalMode.Success)))
            {
                FallbackClientId = "test-tidal-client-id",
                ConfigUrl = "",
            };

        var parseLogin = CliArguments.Parse(["auth", "login", "tidal", "--no-browser", "--settings", settingsPath]);
        Assert.True(parseLogin.IsSuccess, parseLogin.Error);

        using var stdout = new StringWriter();
        using var stderr = new InterceptingTextWriter(line =>
        {
            if (line.StartsWith("https://login.tidal.com/authorize?", StringComparison.Ordinal))
                capturedState = System.Web.HttpUtility.ParseQueryString(new Uri(line).Query)["state"];
        });

        var exit = await CliAuthCommands.RunAsync(
            parseLogin.Options!,
            stdout,
            stderr,
            openStdin: () => new StringReader($"https://tidal.com/android/login/auth?code=fake-oauth-code&state={capturedState}\n"),
            getEnvironmentVariable: Env(),
            createTidalClient: CreateClient,
            openBrowser: uri => openedUrls.Add(uri));

        Assert.Equal(0, exit);
        Assert.Empty(openedUrls);

        var stdoutText = stdout.ToString();
        var stderrText = stderr.ToString();
        Assert.DoesNotContain("super-secret-access-token", stdoutText);
        Assert.DoesNotContain("super-secret-refresh-token", stdoutText);
        Assert.DoesNotContain("fake-oauth-code", stdoutText);
        Assert.DoesNotContain("super-secret-access-token", stderrText);
        Assert.DoesNotContain("super-secret-refresh-token", stderrText);

        using var doc = JsonDocument.Parse(stdoutText);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(SourceIds.Tidal, doc.RootElement.GetProperty("provider").GetString());
        Assert.True(doc.RootElement.GetProperty("signedIn").GetBoolean());
        Assert.Equal("derek@example.com", doc.RootElement.GetProperty("account").GetString());

        var rawValues = CliSettingsService.ReadJsonFile(settingsPath);
        Assert.True(rawValues.ContainsKey(SettingKeys.TidalDownloadSession));
        Assert.Equal("\"keep-this-arl\"", rawValues[SettingKeys.DeezerArl]);
        var storedBlob = CliSettingsService.DecodeSetting<string>(rawValues[SettingKeys.TidalDownloadSession]);
        Assert.True(SecretStorage.CanReadOnCurrentPlatform(storedBlob));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settingsPath));

        // auth status reports tidal=true and deezer=true.
        using var statusOut = new StringWriter();
        using var statusErr = new StringWriter();
        var statusExit = await CliAuthCommands.RunAsync(
            CliArguments.Parse(["auth", "status", "--settings", settingsPath]).Options!,
            statusOut,
            statusErr,
            getEnvironmentVariable: Env());
        Assert.Equal(0, statusExit);
        using var statusDoc = JsonDocument.Parse(statusOut.ToString());
        Assert.True(statusDoc.RootElement.GetProperty("providers").GetProperty("tidal").GetBoolean());
        Assert.True(statusDoc.RootElement.GetProperty("providers").GetProperty("deezer").GetBoolean());

        // auth logout tidal removes BOTH tidal_download_session and tidal_refresh_token, keeping deezer_arl intact.
        using var logoutOut = new StringWriter();
        using var logoutErr = new StringWriter();
        var logoutExit = await CliAuthCommands.RunAsync(
            CliArguments.Parse(["auth", "logout", "tidal", "--settings", settingsPath]).Options!,
            logoutOut,
            logoutErr,
            getEnvironmentVariable: Env());
        Assert.Equal(0, logoutExit);
        using var logoutDoc = JsonDocument.Parse(logoutOut.ToString());
        Assert.True(logoutDoc.RootElement.GetProperty("removed").GetBoolean());
        var afterLogout = CliSettingsService.ReadJsonFile(settingsPath);
        Assert.False(afterLogout.ContainsKey(SettingKeys.TidalDownloadSession));
        Assert.False(afterLogout.ContainsKey(SettingKeys.TidalRefreshToken));
        Assert.Equal("\"keep-this-arl\"", afterLogout[SettingKeys.DeezerArl]);

        // Repeated logout is idempotent and reports removed=false.
        using var logoutAgainOut = new StringWriter();
        using var logoutAgainErr = new StringWriter();
        var againExit = await CliAuthCommands.RunAsync(
            CliArguments.Parse(["auth", "logout", "tidal", "--settings", settingsPath]).Options!,
            logoutAgainOut,
            logoutAgainErr,
            getEnvironmentVariable: Env());
        Assert.Equal(0, againExit);
        using var againDoc = JsonDocument.Parse(logoutAgainOut.ToString());
        Assert.False(againDoc.RootElement.GetProperty("removed").GetBoolean());
    }

    [Fact]
    public async Task LoginTidal_MalformedResponseTimeoutAndCancellation_AlwaysEmitJsonErrors()
    {
        var settingsPath = Path.Combine(_tempDir, "tidal-errors.json");
        var parse = CliArguments.Parse(["auth", "login", "tidal", "--no-browser", "--settings", settingsPath]).Options!;

        // 1. Malformed token JSON (missing required 'user' property -> KeyNotFoundException) emits JSON error with exit 1.
        string? capturedState = null;
        using (var stdout = new StringWriter())
        using (var stderr = new InterceptingTextWriter(line =>
        {
            if (line.StartsWith("https://login.tidal.com/authorize?", StringComparison.Ordinal))
                capturedState = System.Web.HttpUtility.ParseQueryString(new Uri(line).Query)["state"];
        }))
        {
            var exit = await CliAuthCommands.RunAsync(
                parse,
                stdout,
                stderr,
                openStdin: () => new StringReader($"https://tidal.com/android/login/auth?code=abc&state={capturedState}\n"),
                getEnvironmentVariable: Env(),
                createTidalClient: s => new TidalDownloadClient(s, new HttpClient(new FakeTidalAuthHandler(FakeTidalMode.MalformedJson)))
                {
                    FallbackClientId = "test-id",
                    ConfigUrl = "",
                });
            Assert.Equal(1, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("unexpected OAuth response", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. HTTP timeout (TaskCanceledException while caller ct is not cancelled) emits JSON error with exit 1.
        capturedState = null;
        using (var stdout = new StringWriter())
        using (var stderr = new InterceptingTextWriter(line =>
        {
            if (line.StartsWith("https://login.tidal.com/authorize?", StringComparison.Ordinal))
                capturedState = System.Web.HttpUtility.ParseQueryString(new Uri(line).Query)["state"];
        }))
        {
            var exit = await CliAuthCommands.RunAsync(
                parse,
                stdout,
                stderr,
                openStdin: () => new StringReader($"https://tidal.com/android/login/auth?code=abc&state={capturedState}\n"),
                getEnvironmentVariable: Env(),
                createTidalClient: s => new TidalDownloadClient(s, new HttpClient(new FakeTidalAuthHandler(FakeTidalMode.Timeout)))
                {
                    FallbackClientId = "test-id",
                    ConfigUrl = "",
                });
            Assert.Equal(1, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("timed out", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // 3. Pre-cancelled token returns exit code 130 with valid JSON error.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliAuthCommands.RunAsync(
                parse,
                stdout,
                stderr,
                getEnvironmentVariable: Env(),
                ct: cts.Token);
            Assert.Equal(130, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("cancelled", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task LoginSpotify_FailedEnvCredentialsPreserveExistingSession_AndRestoredSessionSurvivesCatalogFailure()
    {
        var settingsPath = Path.Combine(_tempDir, "spotify-staged.json");
        var entropy = Encoding.UTF8.GetBytes("FluentDL.SpotifyUserSession.v1");
        var savedSession = new SpotifyUserSessionStore.Session(
            ClientId: "existing-client-id",
            CredentialsHash: SpotifyUserSessionStore.CredentialsHash("existing-client-id", "existing-client-secret"),
            UserId: "user-42",
            RefreshToken: "saved-refresh-token",
            Scope: string.Join(' ', SpotifyUserAuthorization.PlaylistScopes));
        var protectedBlob = SecretStorage.Protect(JsonSerializer.SerializeToUtf8Bytes(savedSession), entropy);
        var encodedBlob = JsonSerializer.Serialize(protectedBlob);

        CliConfigStore.Write(settingsPath, new Dictionary<string, string>
        {
            [SettingKeys.SpotifyClientId] = "\"existing-client-id\"",
            [SettingKeys.SpotifyClientSecret] = "\"existing-client-secret\"",
            [SettingKeys.SpotifyUserSession] = encodedBlob,
            [SettingKeys.DeezerArl] = "\"keep-arl\"",
        });

        // 1. Replacement env credentials that fail catalog check MUST NOT delete the existing saved session on disk.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliAuthCommands.RunAsync(
                CliArguments.Parse(["auth", "login", "spotify", "--no-browser", "--settings", settingsPath]).Options!,
                stdout,
                stderr,
                getEnvironmentVariable: Env(
                    ("FLUENTDL_SPOTIFY_CLIENT_ID", "bad-replacement-id"),
                    ("FLUENTDL_SPOTIFY_CLIENT_SECRET", "bad-replacement-secret")),
                configureSpotifySource: spotify => spotify.CheckCatalogCredentialsAsync = () => Task.FromResult(false));

            Assert.Equal(1, exit);
            var onDisk = CliSettingsService.ReadJsonFile(settingsPath);
            Assert.Equal(encodedBlob, onDisk[SettingKeys.SpotifyUserSession]);
            Assert.Equal("\"existing-client-id\"", onDisk[SettingKeys.SpotifyClientId]);
        }

        // 2. Restored playlist session succeeds even if the catalog check probe fails/times out.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliAuthCommands.RunAsync(
                CliArguments.Parse(["auth", "login", "spotify", "--no-browser", "--settings", settingsPath]).Options!,
                stdout,
                stderr,
                getEnvironmentVariable: Env(),
                configureSpotifySource: spotify =>
                {
                    spotify.CheckCatalogCredentialsAsync = () => Task.FromResult(false);
                    spotify.RefreshUserTokenAsync = (_, _, _, _) => Task.FromResult(new AuthorizationCodeRefreshResponse
                    {
                        AccessToken = "fresh-access-token",
                        RefreshToken = "rotated-refresh-token",
                        ExpiresIn = 3600,
                        Scope = string.Join(' ', SpotifyUserAuthorization.PlaylistScopes),
                        TokenType = "Bearer",
                    });
                    spotify.VerifyUserAccountAsync = (_, _) => Task.FromResult("user-42");
                });

            Assert.Equal(0, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("user-42", doc.RootElement.GetProperty("userId").GetString());
            // Verify rotated refresh token was persisted on disk.
            var refreshedBlob = CliSettingsService.DecodeSetting<string>(CliSettingsService.ReadJsonFile(settingsPath)[SettingKeys.SpotifyUserSession]);
            var refreshedSession = JsonSerializer.Deserialize<SpotifyUserSessionStore.Session>(SecretStorage.Unprotect(refreshedBlob!, entropy));
            Assert.Equal("rotated-refresh-token", refreshedSession!.RefreshToken);
        }

        // 2b. If refresh rotates the token and profile verification fails transiently, the rotated token is still saved.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliAuthCommands.RunAsync(
                CliArguments.Parse(["auth", "login", "spotify", "--no-browser", "--settings", settingsPath]).Options!,
                stdout,
                stderr,
                getEnvironmentVariable: Env(),
                configureSpotifySource: spotify =>
                {
                    spotify.CheckCatalogCredentialsAsync = () => Task.FromResult(false);
                    spotify.RefreshUserTokenAsync = (_, _, _, _) => Task.FromResult(new AuthorizationCodeRefreshResponse
                    {
                        AccessToken = "fresh-access-token-2",
                        RefreshToken = "rotated-before-profile-failure",
                        ExpiresIn = 3600,
                        Scope = string.Join(' ', SpotifyUserAuthorization.PlaylistScopes),
                        TokenType = "Bearer",
                    });
                    spotify.VerifyUserAccountAsync = (_, _) => throw new HttpRequestException("transient profile 503");
                });

            Assert.Equal(1, exit);
            var survivedBlob = CliSettingsService.DecodeSetting<string>(CliSettingsService.ReadJsonFile(settingsPath)[SettingKeys.SpotifyUserSession]);
            var survivedSession = JsonSerializer.Deserialize<SpotifyUserSessionStore.Session>(SecretStorage.Unprotect(survivedBlob!, entropy));
            Assert.Equal("rotated-before-profile-failure", survivedSession!.RefreshToken);
        }

        // 3. auth logout spotify removes spotify_user_session while preserving deezer_arl and client credentials.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliAuthCommands.RunAsync(
                CliArguments.Parse(["auth", "logout", "spotify", "--settings", settingsPath]).Options!,
                stdout,
                stderr,
                getEnvironmentVariable: Env());

            Assert.Equal(0, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            var onDisk = CliSettingsService.ReadJsonFile(settingsPath);
            Assert.False(onDisk.ContainsKey(SettingKeys.SpotifyUserSession));
            Assert.Equal("\"keep-arl\"", onDisk[SettingKeys.DeezerArl]);
            Assert.Equal("\"existing-client-id\"", onDisk[SettingKeys.SpotifyClientId]);
        }
    }

    [Fact]
    public async Task LoginSpotify_WithoutClientCredentials_ExitsWithCode2AndHelpfulHint()
    {
        var settingsPath = Path.Combine(_tempDir, "spotify-missing.json");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAuthCommands.RunAsync(
            CliArguments.Parse(["auth", "login", "spotify", "--no-browser", "--settings", settingsPath]).Options!,
            stdout,
            stderr,
            getEnvironmentVariable: Env());

        Assert.Equal(2, exit);
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("spotify-client-id", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AuthCommands_RefuseFluentDlDesktopSettingsPath()
    {
        var desktopJson = CliSettingsService.DesktopCandidates()[0].Path;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAuthCommands.RunAsync(
            CliArguments.Parse(["auth", "logout", "tidal", "--settings", desktopJson]).Options!,
            stdout,
            stderr,
            getEnvironmentVariable: Env());

        Assert.Equal(1, exit);
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("Refusing to write", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task WritableSettingsService_ReadsEnvOverridesWithoutPersistingThemToDisk()
    {
        var settingsPath = Path.Combine(_tempDir, "writable.json");
        var service = new CliWritableSettingsService(
            settingsPath,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SettingKeys.SpotifyClientId] = "\"env-spotify-id\"",
            });

        Assert.Equal("env-spotify-id", await service.ReadSettingAsync<string>(SettingKeys.SpotifyClientId));
        await service.SaveSettingAsync(SettingKeys.SpotifyUserSession, "saved-session");

        var onDisk = CliSettingsService.ReadJsonFile(settingsPath);
        Assert.False(onDisk.ContainsKey(SettingKeys.SpotifyClientId));
        Assert.Equal("\"saved-session\"", onDisk[SettingKeys.SpotifyUserSession]);
    }

    private sealed class InterceptingTextWriter(Action<string> onLine) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value is not null)
                onLine(value);
            base.WriteLine(value);
        }
    }

    private enum FakeTidalMode
    {
        Success,
        MalformedJson,
        Timeout,
    }

    private sealed class FakeTidalAuthHandler(FakeTidalMode mode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == "https://auth.tidal.com/v1/oauth2/token")
            {
                if (mode == FakeTidalMode.Timeout)
                    throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");

                var json = mode == FakeTidalMode.MalformedJson
                    ? """{"access_token":"x"}"""
                    : """
                      {
                        "access_token": "super-secret-access-token",
                        "refresh_token": "super-secret-refresh-token",
                        "expires_in": 3600,
                        "user": {
                          "userId": 123456,
                          "countryCode": "US",
                          "email": "derek@example.com"
                        }
                      }
                      """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
