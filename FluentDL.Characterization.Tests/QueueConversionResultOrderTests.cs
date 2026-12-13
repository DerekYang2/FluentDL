using System.Collections.Concurrent;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.ViewModels;
using FluentDL.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class QueueConversionResultOrderTests
{
    [TestMethod]
    public void ResultsFollowQueuePositionsRatherThanCompletionOrderOrTitles()
    {
        var first = new SongSearchObject { Title = "Z first" };
        var last = new SongSearchObject { Title = "A last" };
        var results = new ConcurrentDictionary<(int Queue, int Track), ConversionResultEntry>();
        results[(9, 0)] = new ConversionResultEntry(StatusLevel.Success, last, (9, 0));
        results[(2, 0)] = new ConversionResultEntry(StatusLevel.Success, first, (2, 0));

        CollectionAssert.AreEqual(
            new[] { first, last },
            QueuePage.OrderedConversionResults(results.Values, StatusLevel.Success).Select(e => e.Item).ToArray());
    }

    [TestMethod]
    public void DownloadedAlbumTracksStayInAlbumOrderAtTheirQueuePosition()
    {
        var first = new SongSearchObject { Title = "first" };
        var albumFirst = new SongSearchObject { Title = "album-1" };
        var albumLast = new SongSearchObject { Title = "album-12" };
        var last = new SongSearchObject { Title = "last" };
        var entries = new[]
        {
            new ConversionResultEntry(StatusLevel.Success, last, (8, 0)),
            new ConversionResultEntry(StatusLevel.Success, albumLast, (3, 11)),
            new ConversionResultEntry(StatusLevel.Success, first, (1, 0)),
            new ConversionResultEntry(StatusLevel.Success, albumFirst, (3, 0)),
        };

        CollectionAssert.AreEqual(
            new[] { first, albumFirst, albumLast, last },
            QueuePage.OrderedConversionResults(entries, StatusLevel.Success).Select(e => e.Item).ToArray());
        Assert.AreEqual(0, QueuePage.OrderedConversionResults(Array.Empty<ConversionResultEntry>(), StatusLevel.Success).Count);
    }

    [TestMethod]
    public void TwoDownloadsToTheSameFilePathKeepSeparateSummaryEntriesInOrder()
    {
        var firstOnline = new QueueObject(new SongSearchObject { Source = SourceIds.Deezer, Id = "1", Title = "First", QueueCounter = 1 });
        var secondOnline = new QueueObject(new SongSearchObject { Source = SourceIds.Tidal, Id = "2", Title = "Second", QueueCounter = 4 });
        var firstLocal = new QueueObject(new SongSearchObject { Source = SourceIds.Local, Id = @"C:\Music\same.flac", Title = "Same", QueueCounter = 1 });
        var secondLocal = new QueueObject(new SongSearchObject { Source = SourceIds.Local, Id = @"C:\Music\same.flac", Title = "Same", QueueCounter = 4 });

        var rows = new List<QueueObject> { firstOnline, secondOnline };
        var keys = rows.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var results = new ConcurrentDictionary<(int Queue, int Track), ConversionResultEntry>();

        var firstResult = QueueTrackReplacement.Apply(rows, keys, rows.IndexOf(firstOnline), firstLocal)!;
        var firstMerged = !ReferenceEquals(firstResult.Row, firstLocal);
        results[(1, 0)] = new ConversionResultEntry(
            StatusLevel.Success, firstOnline, firstLocal, (1, 0), firstMerged, isLocalDownload: true,
            initialRetainedRow: firstMerged ? firstResult.Row : null, displacedRows: firstResult.DisplacedRows);

        var secondResult = QueueTrackReplacement.Apply(rows, keys, rows.IndexOf(secondOnline), secondLocal)!;
        var secondMerged = !ReferenceEquals(secondResult.Row, secondLocal);
        results[(4, 0)] = new ConversionResultEntry(
            StatusLevel.Success, secondOnline, secondLocal, (4, 0), secondMerged, isLocalDownload: true,
            initialRetainedRow: secondMerged ? secondResult.Row : null, displacedRows: secondResult.DisplacedRows);

        var ordered = QueuePage.OrderedConversionResults(results.Values, StatusLevel.Success);
        Assert.AreEqual(2, ordered.Count);
        Assert.AreSame(firstOnline, ordered[0].BeforeItem);
        Assert.AreSame(secondOnline, ordered[1].BeforeItem);
        Assert.IsFalse(ordered[0].MergedWithExisting);
        Assert.IsTrue(ordered[1].MergedWithExisting);
        Assert.AreEqual(1, rows.Count);
        Assert.AreSame(firstLocal, rows[0]);
    }
}
