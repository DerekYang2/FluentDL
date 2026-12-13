using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;

namespace FluentDL.Views;

public sealed partial class QueuePage
{
    internal async Task ShowArtworkResultFixtureAsync(SongSearchObject result)
    {
        ClearConversionSummary();
        conversionResults[(0, 0)] = new ConversionResultEntry(StatusLevel.Success, result, (0, 0));
        UpdateLastResultsMenuState();
        await ShowConversionDialog();
    }
}
