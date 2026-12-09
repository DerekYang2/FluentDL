using FluentDL.Cli;
using FluentDL.Core.Sources;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class CliArgumentsTests
{
    [Fact]
    public void WishlistDownload_DefaultsAreApplied()
    {
        var result = CliArguments.Parse(["wishlist-download"]);

        Assert.True(result.IsSuccess);
        var opt = result.Options!;
        Assert.Equal(CliCommandKind.WishlistDownload, opt.Command);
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
    public void WishlistDownload_ParsesAllFlagsAndEqualsSyntax()
    {
        var result = CliArguments.Parse([
            "wishlist-download",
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
        var result = CliArguments.Parse(["wishlist-download", "--help"]);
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
        [new[] { "wishlist-download", "--sources", "spotify" }],
        [new[] { "wishlist-download", "--quality", "wav" }],
        [new[] { "wishlist-download", "--out" }],
        [new[] { "wishlist-download", "--bogus" }],
        [new[] { "check-settings", "--remove-done" }],
    ];
}
