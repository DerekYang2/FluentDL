using FluentDL.Cli;
using FluentDL.Core.Sources;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliArgumentsTests
{
    [Fact]
    public void Download_DefaultsAreApplied()
    {
        var result = CliArguments.Parse(["download"]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal(CliCommandKind.Download, opt.Command);
        Assert.Equal([SourceIds.Qobuz, SourceIds.Tidal, SourceIds.Deezer], opt.Sources);
        Assert.Equal(CliQuality.Lossless, opt.Quality);
        Assert.Null(opt.OutputDirectory);
        Assert.Null(opt.SettingsPath);
        Assert.False(opt.RemoveDone);
        Assert.False(opt.StrictIsrc);
        Assert.False(opt.DryRun);
        Assert.False(opt.AllowLossy);
        Assert.False(opt.IncludeOwned);
    }

    [Fact]
    public void Download_ParsesAllFlagsAndEqualsSyntax()
    {
        var result = CliArguments.Parse([
            "download",
            "--sources", "Deezer, qobuz, youtube, deezer",
            "--quality=mp3",
            "--out", @"D:\Music\Incoming",
            @"--settings=C:\temp\settings.json",
            "--remove-done",
            "--strict-isrc",
            "--dry-run",
            "--allow-lossy",
            "--include-owned",
        ]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal([SourceIds.Deezer, SourceIds.Qobuz, SourceIds.YouTube], opt.Sources);
        Assert.Equal(CliQuality.Mp3, opt.Quality);
        Assert.Equal(@"D:\Music\Incoming", opt.OutputDirectory);
        Assert.Equal(@"C:\temp\settings.json", opt.SettingsPath);
        Assert.True(opt.RemoveDone);
        Assert.True(opt.StrictIsrc);
        Assert.True(opt.DryRun);
        Assert.True(opt.AllowLossy);
        Assert.True(opt.IncludeOwned);
    }

    [Fact]
    public void CheckSettings_ParsesOptionalSettingsPath()
    {
        var withoutPath = CliArguments.Parse(["check-settings"]);
        Assert.True(withoutPath.IsSuccess);
        Assert.Equal(CliCommandKind.CheckSettings, withoutPath.Options!.Command);
        Assert.Null(withoutPath.Options.SettingsPath);

        var withPath = CliArguments.Parse(["check-settings", "--settings", @"C:\export.json"]);
        Assert.True(withPath.IsSuccess);
        Assert.Equal(CliCommandKind.CheckSettings, withPath.Options!.Command);
        Assert.Equal(@"C:\export.json", withPath.Options.SettingsPath);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void HelpTokens_ReturnHelpCommand(string token)
    {
        var result = CliArguments.Parse([token]);
        Assert.True(result.IsSuccess);
        Assert.Equal(CliCommandKind.Help, result.Options!.Command);
    }

    [Fact]
    public void SubcommandHelp_ReturnsHelpCommand()
    {
        var result = CliArguments.Parse(["download", "--help"]);
        Assert.True(result.IsSuccess);
        Assert.Equal(CliCommandKind.Help, result.Options!.Command);
    }

    [Theory]
    [MemberData(nameof(InvalidArgCases))]
    public void InvalidArguments_ReturnErrors(string[] args)
    {
        var result = CliArguments.Parse(args);
        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    public static IEnumerable<object[]> InvalidArgCases =>
    [
        [Array.Empty<string>()],
        [new[] { "unknown-cmd" }],
        [new[] { "download", "--sources", "spotify" }],
        [new[] { "download", "--quality", "wav" }],
        [new[] { "download", "--out" }],
        [new[] { "download", "--bogus" }],
        [new[] { "check-settings", "--remove-done" }],
        [new[] { "playlists" }],
        [new[] { "playlists", "bogus" }],
        [new[] { "playlists", "list", "--sources", "youtube" }],
        [new[] { "playlists", "tracks", "--url", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", "--id", "123" }],
        [new[] { "playlists", "tracks", "--source", "spotify" }],
        [new[] { "playlists", "tracks", "--id", "123" }],
        [new[] { "playlists", "tracks", "--bogus" }],
    ];

    [Fact]
    public void PlaylistsList_ParsesDefaultsAndExplicitSources()
    {
        var defaults = CliArguments.Parse(["playlists", "list"]);
        Assert.True(defaults.IsSuccess);
        Assert.Equal(CliCommandKind.PlaylistsList, defaults.Options!.Command);
        Assert.Equal([SourceIds.Spotify, SourceIds.Tidal, SourceIds.Qobuz, SourceIds.Deezer], defaults.Options.Sources);

        var custom = CliArguments.Parse(["playlists", "list", "--sources", "Deezer,spotify,deezer", "--settings", @"C:\s.json"]);
        Assert.True(custom.IsSuccess);
        Assert.Equal([SourceIds.Deezer, SourceIds.Spotify], custom.Options!.Sources);
        Assert.Equal(@"C:\s.json", custom.Options.SettingsPath);
    }

    [Fact]
    public void PlaylistsTracks_ParsesUrlSourceIdJsonlAndHelp()
    {
        var byUrl = CliArguments.Parse(["playlists", "tracks", "--url", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", "--jsonl"]);
        Assert.True(byUrl.IsSuccess);
        Assert.Equal(CliCommandKind.PlaylistsTracks, byUrl.Options!.Command);
        Assert.Equal("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", byUrl.Options.PlaylistUrl);
        Assert.True(byUrl.Options.JsonLines);

        var byId = CliArguments.Parse(["playlists", "tracks", "--source", "qobuz", "--id", "43471397", "--name", "Road Trip"]);
        Assert.True(byId.IsSuccess);
        Assert.Equal("qobuz", byId.Options!.PlaylistSource);
        Assert.Equal("43471397", byId.Options.PlaylistId);
        Assert.Equal("Road Trip", byId.Options.PlaylistName);
        Assert.False(byId.Options.JsonLines);

        var stdinMode = CliArguments.Parse(["playlists", "tracks"]);
        Assert.True(stdinMode.IsSuccess);
        Assert.Null(stdinMode.Options!.PlaylistUrl);
        Assert.Null(stdinMode.Options.PlaylistId);

        var help = CliArguments.Parse(["playlists", "--help"]);
        Assert.True(help.IsSuccess);
        Assert.Equal(CliCommandKind.Help, help.Options!.Command);
    }

    [Fact]
    public void PlaylistsDebug_ParsesSettingsAndRejectsUnknownOptions()
    {
        var parsed = CliArguments.Parse(["playlists", "debug", "--settings", @"C:\s.json", "--json"]);
        Assert.True(parsed.IsSuccess, parsed.Error);
        Assert.Equal(CliCommandKind.PlaylistsDebug, parsed.Options!.Command);
        Assert.Equal(@"C:\s.json", parsed.Options.SettingsPath);
        Assert.Equal([SourceIds.Spotify], parsed.Options.Sources);

        var alias = CliArguments.Parse(["playlists", "diagnose"]);
        Assert.True(alias.IsSuccess, alias.Error);
        Assert.Equal(CliCommandKind.PlaylistsDebug, alias.Options!.Command);

        var rejected = CliArguments.Parse(["playlists", "debug", "--bogus"]);
        Assert.False(rejected.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(rejected.Error));
    }
}
