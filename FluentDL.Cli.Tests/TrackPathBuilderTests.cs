using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Settings;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class TrackPathBuilderTests
{
    [Fact]
    public async Task ResolveOutputDirectory_RespectsPrecedence()
    {
        var settings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
        {
            [CliSettingKeys.DownloadDirectory] = "\"C:\\\\FromSettings\"",
        });

        // 1. --out wins over everything
        var fromCli = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            @"C:\FromCli",
            [@"C:\FromHydrate"],
            settings,
            directoryExists: _ => true);
        Assert.Equal(@"C:\FromCli", fromCli);

        // 2. First existing entry in musicFolders wins over FluentDL settings
        var fromHydrate = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            null,
            [@"Z:\MissingDrive\Music", @"C:\ExistingMusic"],
            settings,
            directoryExists: p => p.Equals(@"C:\ExistingMusic", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\ExistingMusic", fromHydrate);

        // 3. FluentDL saved download_directory wins when musicFolders is empty
        var fromSaved = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            null,
            [],
            settings,
            directoryExists: _ => false);
        Assert.Equal(@"C:\FromSettings", fromSaved);
    }

    [Fact]
    public async Task BuildPathWithoutExtension_SanitizesDefaultAndWildcardPatterns()
    {
        var song = new SongSearchObject
        {
            Id = "123",
            Source = "qobuz",
            Title = "Track: What? / Part*1",
            Artists = "Artist A, Artist B",
            AlbumName = "Album <Deluxe>",
            ReleaseDate = "2024-05-01",
            TrackPosition = "3",
        };

        // FluentDL default without ISRC: "{position}. {artist} - {title}"
        var defaultSettings = CliSettingsService.CreateInMemory();
        var defaultPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(song, @"C:\Music", defaultSettings, createDirectories: false);
        Assert.Equal(@"C:\Music\3. Artist A - Track_ What_ _ Part_1", defaultPath);

        // FluentDL default with ISRC: "{position}. {artist} - {title} [{isrc}]"
        var songWithIsrc = new SongSearchObject
        {
            Id = song.Id,
            Source = song.Source,
            Title = song.Title,
            Artists = song.Artists,
            AlbumName = song.AlbumName,
            ReleaseDate = song.ReleaseDate,
            TrackPosition = song.TrackPosition,
            Isrc = "TCACS1613932",
        };
        var defaultIsrcPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(songWithIsrc, @"C:\Music", defaultSettings, createDirectories: false);
        Assert.Equal(@"C:\Music\3. Artist A - Track_ What_ _ Part_1 [TCACS1613932]", defaultIsrcPath);

        // Custom subfolder + file wildcard from FluentDL settings
        var wildcardSettings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
        {
            [CliSettingKeys.Subfolders] = "true",
            [CliSettingKeys.SubfolderWildcard] = "\"{artist}/{year} - {album}\"",
            [CliSettingKeys.FileWildcard] = "\"{position}. {artist} - {title}\"",
        });
        var wildcardPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(song, @"C:\Music", wildcardSettings, createDirectories: false);
        Assert.Equal(@"C:\Music\Artist A\2024 - Album _Deluxe_\3. Artist A - Track_ What_ _ Part_1", wildcardPath);
    }

    [Fact]
    public void GetSafeFilename_ProtectsReservedWindowsDeviceNames()
    {
        Assert.Equal("_CON", TrackPathBuilder.GetSafeFilename("CON"));
        Assert.Equal("_nul", TrackPathBuilder.GetSafeFilename("nul."));
        Assert.Equal("_NUL.track", TrackPathBuilder.GetSafeFilename("NUL.track"));
        Assert.Equal("_CON.1", TrackPathBuilder.GetSafeFilename("CON.1"));
        Assert.Equal("_NUL.Something", TrackPathBuilder.GetSafeFilename("NUL.Something"));
        Assert.Equal("_aux.flac", TrackPathBuilder.GetSafeFilename("aux.flac"));
        Assert.Equal("_COM1.2.3", TrackPathBuilder.GetSafeFilename("COM1.2.3"));
        Assert.Equal("_CON .txt", TrackPathBuilder.GetSafeFilename("CON .txt"));
        Assert.Equal("Console.Log", TrackPathBuilder.GetSafeFilename("Console.Log"));
        Assert.Equal("_", TrackPathBuilder.GetSafeFilename("   ...  "));
    }

    [Fact]
    public void GetSafeFilename_TruncatingLongNameDoesNotSplitUtf16SurrogatePair()
    {
        // Place a UTF-16 surrogate pair (😀 = \uD83D\uDE00) spanning indices 159 and 160.
        var input = new string('a', 159) + "\U0001F600" + "tail";
        var safe = TrackPathBuilder.GetSafeFilename(input);

        Assert.Equal(159, safe.Length);
        Assert.False(char.IsHighSurrogate(safe[^1]));
        Assert.Equal(new string('a', 159), safe);

        // When the surrogate pair fits completely within 160 chars (indices 158..159), it is preserved intact.
        var fitsInput = new string('a', 158) + "\U0001F600" + "tail";
        var safeFits = TrackPathBuilder.GetSafeFilename(fitsInput);

        Assert.Equal(160, safeFits.Length);
        Assert.True(char.IsSurrogatePair(safeFits[158], safeFits[159]));
    }
}
