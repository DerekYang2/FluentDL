using System.Collections.ObjectModel;
using System.Collections.Specialized;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.ViewModels;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class QueueFilterViewTests
{
    private static QueueObject Row(string title, string source = SourceIds.Deezer, string artists = "Artist", string album = "Album") =>
        new(new SongSearchObject { Id = title, Title = title, Source = source, Artists = artists, AlbumName = album });

    private static QueueFilter Text(string text) => new(text, Array.Empty<string>());
    private static QueueFilter From(params string[] sources) => new("", sources);
    private static string[] Titles(QueueFilterView view) => view.Visible.Select(row => row.Title).ToArray();

    [TestMethod]
    public void TextMatchesEveryWordInTitleArtistsOrAlbumIgnoringCaseAccentsAndScript()
    {
        Assert.IsTrue(Text("beyonce halo").Matches(Row("Halo", artists: "Beyoncé")));
        Assert.IsTrue(Text("KINO").Matches(Row("Gruppa krovi", artists: "Кино")));
        Assert.IsTrue(Text("tsoy").Matches(Row("Песня", artists: "Виктор Цой")));
        Assert.IsTrue(Text("mumiy").Matches(Row("Владивосток 2000", artists: "Мумий Тролль")));
        Assert.IsTrue(Text("kiyiv yizhak").Matches(Row("Їжак", album: "Київ")));
        Assert.IsTrue(Text("memories").Matches(Row("Get Lucky", album: "Random Access Memories")));
        Assert.IsFalse(Text("halo lucky").Matches(Row("Halo")));
    }

    [TestMethod]
    public void FilterHandlesUnicodeWhitespaceInvalidUnicodeEqualityAndDefensiveCopy()
    {
        Assert.IsTrue(QueueFilter.None.IsEmpty);
        Assert.AreEqual(2, new QueueFilter("x", new[] { SourceIds.Tidal }).ActiveCount);
        Assert.AreEqual(0, new QueueFilter(" \t\r\n\u00A0 ", Array.Empty<string>()).ActiveCount);
        Assert.IsTrue(Text("Daft\u00A0Punk").Matches(Row("Get Lucky", artists: "Daft Punk")));
        Assert.IsTrue(Text("beyonce").Matches(Row("Halo\uFFFE", artists: "Beyoncé\uD800")));

        var mutableSources = new HashSet<string> { SourceIds.Deezer };
        var a = new QueueFilter("  Beyoncé ", mutableSources);
        var b = new QueueFilter("beyonce", new[] { SourceIds.Deezer });
        mutableSources.Add(SourceIds.Tidal);
        Assert.AreEqual(a, b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());
        Assert.IsFalse(a.Matches(Row("Beyoncé", SourceIds.Tidal)));
    }

    [TestMethod]
    public void TheViewKeepsQueueOrderThroughAppendsMiddleInsertsAndRemovals()
    {
        var queue = new ObservableCollection<QueueObject> { Row("a"), Row("b", SourceIds.Tidal), Row("c") };
        using var view = new QueueFilterView(queue, From(SourceIds.Deezer));
        CollectionAssert.AreEqual(new[] { "a", "c" }, Titles(view));

        queue.Add(Row("d"));
        queue.Add(Row("e", SourceIds.Tidal));
        queue.Insert(2, Row("b2"));          // between the hidden "b" and "c", like an expanded album
        queue.Insert(0, Row("first"));
        CollectionAssert.AreEqual(new[] { "first", "a", "b2", "c", "d" }, Titles(view));

        queue.RemoveAt(queue.IndexOf(queue.First(r => r.Title == "c")));
        queue.Remove(queue.First(r => r.Title == "b"));  // hidden: no change
        CollectionAssert.AreEqual(new[] { "first", "a", "b2", "d" }, Titles(view));

        queue.Clear();
        Assert.AreEqual(0, view.Visible.Count);
    }

    [TestMethod]
    public void ReplacingARowAppliesTheFilterToTheReplacement()
    {
        var queue = new ObservableCollection<QueueObject> { Row("a"), Row("b"), Row("c", SourceIds.Tidal) };
        using var view = new QueueFilterView(queue, From(SourceIds.Deezer));

        queue[1] = Row("b-tidal", SourceIds.Tidal);   // a shown row converted away from the filter
        queue[2] = Row("c-deezer");                   // a hidden row converted into it
        CollectionAssert.AreEqual(new[] { "a", "c-deezer" }, Titles(view));
    }

    [TestMethod]
    public void WhilePinnedShownReplacementsAndPinnedAlbumTracksStayVisibleButUnrelatedAddsFollowTheFilter()
    {
        var queue = new ObservableCollection<QueueObject> { Row("a"), Row("b"), Row("hidden", SourceIds.Tidal) };
        using var view = new QueueFilterView(queue, From(SourceIds.Deezer));
        view.Pinned = true;

        queue[0] = Row("a-tidal", SourceIds.Tidal);   // converted mid-run: stays where it was
        queue[2] = Row("hidden-deezer");              // hidden row does not pop in mid-run
        queue.Add(Row("unrelated-tidal", SourceIds.Tidal)); // bulk/background add does not leak into filtered view

        var albumTrack = Row("album-track", SourceIds.Local);
        view.PinRows(new[] { albumTrack });
        queue.Insert(2, albumTrack);                  // explicitly pinned album-download track stays visible
        CollectionAssert.AreEqual(new[] { "a-tidal", "b", "album-track" }, Titles(view));

        view.Pinned = false;
        CollectionAssert.AreEqual(new[] { "b", "hidden-deezer" }, Titles(view));
    }

    [TestMethod]
    public void UnpinningAndFilterChangesReconcileInPlaceWithoutResettingUnchangedRows()
    {
        var a = Row("Alpha");
        var b = Row("Beta");
        var c = Row("Alpha Beta", SourceIds.Tidal);
        var queue = new ObservableCollection<QueueObject> { a, b, c };
        using var view = new QueueFilterView(queue, Text("alpha"));

        var events = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)view.Visible).CollectionChanged += (_, args) => events.Add(args.Action);

        view.Pinned = true;
        view.Pinned = false;
        Assert.AreEqual(0, events.Count, "Unpinning with unchanged membership must emit no notifications.");

        view.SetFilter(new QueueFilter("alpha", new[] { SourceIds.Deezer }));
        CollectionAssert.AreEqual(new[] { "Alpha" }, Titles(view));
        Assert.IsFalse(events.Contains(NotifyCollectionChangedAction.Reset), "Narrowing to a non-empty subset should remove in place without Reset.");
        CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Remove }, events);
    }

    [TestMethod]
    public void DisposeStopsMirroringSourceChanges()
    {
        var queue = new ObservableCollection<QueueObject> { Row("a") };
        var view = new QueueFilterView(queue, From(SourceIds.Deezer));
        view.Dispose();

        queue.Add(Row("b"));
        Assert.AreEqual(1, view.Visible.Count);
        Assert.IsFalse(view.IsShown(queue[0]));
    }

    [TestMethod]
    public void QueueReplacementThatDropsADuplicateUpdatesTheView()
    {
        // QueueTrackReplacement removes the row instead when its replacement is already in the queue.
        var duplicate = Row("same");
        var queue = new ObservableCollection<QueueObject> { duplicate, Row("x"), Row("y") };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var view = new QueueFilterView(queue, From(SourceIds.Deezer));

        QueueTrackReplacement.Apply(queue, keys, 1, Row("same"));
        Assert.AreEqual(2, queue.Count);
        CollectionAssert.AreEqual(queue.Select(r => r.Title).ToArray(), Titles(view));
    }

    [TestMethod]
    public void ActionScopeHelpersActOnlyOnShownRowsAndKeepOriginalIndices()
    {
        var d1 = Row("First", SourceIds.Deezer);
        var d2 = Row("Second", SourceIds.Deezer);
        var t1 = Row("Third", SourceIds.Tidal);
        var queue = new ObservableCollection<QueueObject> { d1, d2, t1 };
        using var view = new QueueFilterView(queue, Text("second"));

        var toConvert = QueueFilterView.SelectRowsToConvert(queue, view.IsShown, new[] { SourceIds.Deezer, SourceIds.Tidal }, SourceIds.Local);
        Assert.AreEqual(1, toConvert.Count);
        Assert.AreSame(d2, toConvert[0].Song);
        Assert.AreEqual(1, toConvert[0].OriginalIndex);

        var toClear = QueueFilterView.SelectRowsToClear(view.Visible, new HashSet<string> { SourceIds.Deezer });
        CollectionAssert.AreEqual(new[] { d2 }, toClear);
    }

    [TestMethod]
    public void StatusFilterMatchesConversionStatusesAndReconcilesAfterUnpinning()
    {
        var ok = Row("Ok");
        var warn = Row("Warn");
        var err = Row("Err");
        var none = Row("None");
        ok.ConversionStatus = QueueConversionStatus.Success;
        warn.ConversionStatus = QueueConversionStatus.Warning;
        err.ConversionStatus = QueueConversionStatus.Error;

        var mutableStatuses = new HashSet<QueueConversionStatus> { QueueConversionStatus.Error };
        var errorOnly = new QueueFilter("", Array.Empty<string>(), mutableStatuses);
        mutableStatuses.Add(QueueConversionStatus.Success);
        Assert.AreEqual(1, errorOnly.ActiveCount);
        Assert.AreEqual(new QueueFilter("", Array.Empty<string>(), new[] { QueueConversionStatus.Error }), errorOnly);
        Assert.AreEqual(3, new QueueFilter("a", new[] { SourceIds.Deezer }, new[] { QueueConversionStatus.Error }).ActiveCount);

        var queue = new ObservableCollection<QueueObject> { ok, warn, err, none };
        using var view = new QueueFilterView(queue, errorOnly);
        CollectionAssert.AreEqual(new[] { "Err" }, Titles(view));

        // Retry run: Err stays shown while pinned even after its status changes, then leaves on unpin.
        view.Pinned = true;
        err.ConversionStatus = QueueConversionStatus.Success;
        warn.ConversionStatus = QueueConversionStatus.Error;
        CollectionAssert.AreEqual(new[] { "Err" }, Titles(view));

        view.Pinned = false;
        CollectionAssert.AreEqual(new[] { "Warn" }, Titles(view));

        view.SetFilter(new QueueFilter("", Array.Empty<string>(), new[] { QueueConversionStatus.None }));
        CollectionAssert.AreEqual(new[] { "None" }, Titles(view));
    }

    [TestMethod]
    [DataRow(800, 140, 420, 210, false, false)] // wide: 1 row with labels
    [DataRow(500, 140, 420, 210, true, false)]  // medium: 1 row icon-only (never 2-row full text)
    [DataRow(340, 140, 420, 210, true, true)]   // very narrow: 2 rows icon-only
    public void ToolbarLayoutCollapsesToIconsBeforeStacking(
        double available, double info, double fullActions, double compactActions, bool expectedIconOnly, bool expectedStacked)
    {
        var (iconOnly, stacked) = Views.QueuePage.ComputeToolbarLayout(available, info, fullActions, compactActions);
        Assert.AreEqual(expectedIconOnly, iconOnly);
        Assert.AreEqual(expectedStacked, stacked);
    }

    [TestMethod]
    public void SetConversionStatusIsIdempotentAndMapsStatusLevelsConsistently()
    {
        var row = Row("Track");
        var changed = new List<string?>();
        row.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        row.SetConversionStatus(QueueConversionStatus.None);
        Assert.AreEqual(0, changed.Count);

        row.ConversionStatus = QueueConversionStatus.Success;
        Assert.AreEqual(QueueConversionStatus.Success, row.ConversionStatus);
        CollectionAssert.Contains(changed, nameof(QueueObject.ConversionStatus));
        CollectionAssert.Contains(changed, nameof(QueueObject.ConvertBadgeColor));
        changed.Clear();

        row.ConversionStatus = QueueConversionStatus.Success;
        Assert.AreEqual(0, changed.Count, "Re-setting the same status and color must not raise redundant notifications.");

        Assert.AreEqual(QueueConversionStatus.Success, QueueObject.ToConversionStatus(FluentDL.Core.Sources.StatusLevel.Success));
        Assert.AreEqual(QueueConversionStatus.Warning, QueueObject.ToConversionStatus(FluentDL.Core.Sources.StatusLevel.Warning));
        Assert.AreEqual(QueueConversionStatus.Error, QueueObject.ToConversionStatus(FluentDL.Core.Sources.StatusLevel.Error));
        Assert.AreEqual(QueueConversionStatus.None, QueueObject.ToConversionStatus(FluentDL.Core.Sources.StatusLevel.Informational));
    }

    [TestMethod]
    public void WideningFilterReconcilesNewMatchesInPlaceWithoutReset()
    {
        var a = Row("Alpha", SourceIds.Deezer);
        var b = Row("Beta", SourceIds.Tidal);
        var c = Row("Gamma", SourceIds.Deezer);
        var queue = new ObservableCollection<QueueObject> { a, b, c };
        using var view = new QueueFilterView(queue, From(SourceIds.Deezer));
        CollectionAssert.AreEqual(new[] { "Alpha", "Gamma" }, Titles(view));

        var actions = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)view.Visible).CollectionChanged += (_, args) => actions.Add(args.Action);

        view.SetFilter(From(SourceIds.Deezer, SourceIds.Tidal));
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" }, Titles(view));
        CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Add }, actions);
    }
}
