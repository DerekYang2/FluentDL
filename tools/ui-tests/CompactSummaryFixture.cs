using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;

namespace FluentDL.Views;

// Included only by the compact-layout UI fixture. No matching, downloads or conversions run here.
public sealed partial class QueuePage
{
    internal async Task ShowCompactSummaryFixtureAsync(IReadOnlyList<SongSearchObject> songs)
    {
        ClearConversionSummary();
        for (var index = 14; index >= 0; index--)
        {
            var level = index < 5 ? StatusLevel.Success : index < 10 ? StatusLevel.Warning : StatusLevel.Error;
            var song = songs[index];
            SongSearchObject item = index % 5 == 0 ? new AlbumSearchObject
            {
                Title = $"Fixture album result {index / 5 + 1}", Artists = song.Artists,
                TracksCount = 12, Duration = song.Duration, ReleaseDate = song.ReleaseDate,
                LocalBitmapImage = song.LocalBitmapImage,
            } : song;
            conversionResults[(index, 0)] = new ConversionResultEntry(level, item, (index, 0));
        }
        UpdateLastResultsMenuState();
        await ShowConversionDialog();
    }
}
