using FluentDL.Cli.Pipeline;
using FluentDL.Cli.Settings;
using FluentDL.Models;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class TrackPathBuilderTests
{
    private static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;

    private static string Rooted(params string[] parts) => Path.Combine([Root, .. parts]);

    [Fact]
    public async Task ResolveOutputDirectory_RespectsPrecedence()
    {
        var settings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
        {
            [CliSettingKeys.DownloadDirectory] = Newtonsoft.Json.JsonConvert.SerializeObject(Rooted("FromSettings")),
        });

        // 1. --out wins over everything
        var fromCli = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            Rooted("FromCli"),
            [Rooted("FromHydrate")],
            settings,
            directoryExists: _ => true);
        Assert.Equal(Rooted("FromCli"), fromCli);

        // 2. First existing entry in musicFolders wins over FluentDL settings
        var existing = Rooted("ExistingMusic");
        var fromHydrate = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            null,
            [Rooted("MissingDrive", "Music"), existing],
            settings,
            directoryExists: p => p.Equals(existing, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(existing, fromHydrate);

        // 3. FluentDL saved download_directory wins when musicFolders is empty
        var fromSaved = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            null,
            [],
            settings,
            directoryExists: _ => false);
        Assert.Equal(Rooted("FromSettings"), fromSaved);
    }

    [WindowsFact]
    public async Task ResolveOutputDirectory_SkipsMusicFoldersOnMissingWindowsDrives()
    {
        var settings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
        {
            [CliSettingKeys.DownloadDirectory] = "\"C:\\\\FromSettings\"",
        });

        var fromHydrate = await TrackPathBuilder.ResolveOutputDirectoryAsync(
            null,
            [@"Z:\MissingDrive\Music", @"C:\ExistingMusic"],
            settings,
            directoryExists: p => p.Equals(@"C:\ExistingMusic", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\ExistingMusic", fromHydrate);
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
        var music = Rooted("Music");

        // FluentDL default without ISRC: "{position}. {artist} - {title}"
        var defaultSettings = CliSettingsService.CreateInMemory();
        var defaultPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(song, music, defaultSettings, createDirectories: false);
        Assert.Equal(Path.Combine(music, "3. Artist A - Track_ What_ _ Part_1"), defaultPath);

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
        var defaultIsrcPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(songWithIsrc, music, defaultSettings, createDirectories: false);
        Assert.Equal(Path.Combine(music, "3. Artist A - Track_ What_ _ Part_1 [TCACS1613932]"), defaultIsrcPath);

        // Custom subfolder + file wildcard from FluentDL settings
        var wildcardSettings = CliSettingsService.CreateInMemory(new Dictionary<string, string>
        {
            [CliSettingKeys.Subfolders] = "true",
            [CliSettingKeys.SubfolderWildcard] = "\"{artist}/{year} - {album}\"",
            [CliSettingKeys.FileWildcard] = "\"{position}. {artist} - {title}\"",
        });
        var wildcardPath = await TrackPathBuilder.BuildPathWithoutExtensionAsync(song, music, wildcardSettings, createDirectories: false);
        Assert.Equal(Path.Combine(music, "Artist A", "2024 - Album _Deluxe_", "3. Artist A - Track_ What_ _ Part_1"), wildcardPath);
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
