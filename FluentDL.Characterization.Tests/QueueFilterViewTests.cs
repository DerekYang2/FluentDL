using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO.Compression;
using FluentDL.Core.Services;
using FluentDL.Core.Sources;
using FluentDL.Core.Updates;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.ViewModels;
using Microsoft.Data.Sqlite;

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

    [TestMethod]
    public void UnpinnedStatusTransitionsUpdateVisibleRowsLiveAndCleanUpSubscriptions()
    {
        var first = Row("First");
        first.ConversionStatus = QueueConversionStatus.Error;
        var second = Row("Second");
        second.ConversionStatus = QueueConversionStatus.Success;
        var queue = new ObservableCollection<QueueObject> { first, second };

        using var view = new QueueFilterView(queue, new QueueFilter("", Array.Empty<string>(), new[] { QueueConversionStatus.Error }));
        CollectionAssert.AreEqual(new[] { "First" }, Titles(view));

        // Unpinned transitions update Visible immediately in both directions.
        first.ConversionStatus = QueueConversionStatus.Success;
        second.ConversionStatus = QueueConversionStatus.Error;
        CollectionAssert.AreEqual(new[] { "Second" }, Titles(view));

        // Removing a row must unsubscribe so later status updates on the detached object never re-add it.
        queue.Remove(first);
        first.ConversionStatus = QueueConversionStatus.Error;
        CollectionAssert.AreEqual(new[] { "Second" }, Titles(view));

        // Disposing must unsubscribe remaining rows too.
        view.Dispose();
        second.ConversionStatus = QueueConversionStatus.Success;
        CollectionAssert.AreEqual(new[] { "Second" }, Titles(view));
    }

    [TestMethod]
    public async Task FilteredRemoveDeletesByPersistedStorageHashAndProtectsHiddenRowWithCollidingKey()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync();
        }

        // Legacy imported DB where row 1's SQLite Hash ("legacy-key") differs from Source+Id ("deezer1"),
        // while hidden row 2's SQLite Hash happens to be "deezer1" (holding Source+Id "deezer2").
        var shown = new QueueObject(new SongSearchObject { Source = SourceIds.Deezer, Id = "1", Title = "Shown", QueueCounter = 0 })
        {
            PersistedHash = "legacy-key",
        };
        var hidden = new QueueObject(new SongSearchObject { Source = SourceIds.Deezer, Id = "2", Title = "Hidden", QueueCounter = 1 })
        {
            PersistedHash = "deezer1",
        };
        await QueueItemPersistence.SaveMetadataAsync(connection, "legacy-key", shown.ToString());
        await QueueItemPersistence.SaveMetadataAsync(connection, "deezer1", hidden.ToString());

        var queue = new ObservableCollection<QueueObject> { shown, hidden };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);

        var removed = await QueueRestore.RemoveRowsAsync(
            queue, keys, new[] { shown }, hashes => QueueItemPersistence.RemoveManyAsync(connection, hashes), gate);
        Assert.AreEqual(1, removed);
        CollectionAssert.AreEqual(new[] { hidden }, queue.ToArray());
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(hidden) }, keys.ToArray());

        // Reloading SQLite must still contain hidden ("deezer1" -> Id="2") and no longer contain "legacy-key".
        var surviving = new List<(string Hash, string Id)>();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT Hash, JsonText FROM Items";
        await using var reader = await select.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var parsed = QueueObject.ParseSaved(reader.GetString(1));
            Assert.IsNotNull(parsed);
            surviving.Add((reader.GetString(0), parsed.Id));
        }
        CollectionAssert.AreEqual(new[] { ("deezer1", "2") }, surviving);
    }

    [TestMethod]
    public async Task PausedRestoreSerializesConcurrentAdditionsAndRejectsIncompatibleSchemaBackup()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var restoreStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var restoringStates = new List<bool>();

        var restoreTask = QueueRestore.RestoreBackupAsync(
            async onReplaced =>
            {
                events.Add("restore-start");
                restoreStarted.TrySetResult();
                await releaseRestore.Task;
                onReplaced();
                events.Add("restore-storage-done");
            },
            () =>
            {
                events.Add("restore-reload-done");
                return Task.FromResult(new QueueRestoreResult(true, 2, 0, null));
            },
            gate,
            restoring => restoringStates.Add(restoring));

        await restoreStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(new[] { true }, restoringStates, "setRestoring(true) must fire before storage swap.");

        var addTask = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try { events.Add("add-admitted"); }
            finally { gate.Release(); }
        });

        await Task.Delay(50);
        Assert.IsFalse(addTask.IsCompleted, "Additions must wait until restore finishes swapping and reloading the database.");

        releaseRestore.TrySetResult();
        var restoreResult = await restoreTask;
        await addTask;
        Assert.IsTrue(restoreResult.Succeeded);
        CollectionAssert.AreEqual(new[] { true, false }, restoringStates);
        CollectionAssert.AreEqual(new[] { "restore-start", "restore-storage-done", "restore-reload-done", "add-admitted" }, events);

        // Incompatible SQLite backups (missing Items, missing Image/CreatedUtc, or missing Hash PK/UNIQUE) must be rejected
        // BEFORE touching the live DB, while a valid zip with a leading folder entry succeeds and deletes stale -wal/-shm sidecars.
        var tempDir = Path.Combine(Path.GetTempPath(), "opencode", "restore-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            async Task<string> BuildZipAsync(string name, string sql, bool withLeadingFolder = false)
            {
                var dbPath = Path.Combine(tempDir, name + ".db");
                var zipPath = Path.Combine(tempDir, name + ".zip");
                await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
                {
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync();
                }
                SqliteConnection.ClearAllPools();
                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                if (withLeadingFolder) archive.CreateEntry("nested/");
                archive.CreateEntryFromFile(dbPath, withLeadingFolder ? $"nested/{name}.db" : $"{name}.db");
                return zipPath;
            }

            var liveDb = Path.Combine(tempDir, "live.db");
            await using (var live = new SqliteConnection($"Data Source={liveDb}"))
            {
                await live.OpenAsync();
                using var cmd = live.CreateCommand();
                cmd.CommandText = "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL); INSERT INTO Items VALUES ('keep', '{}', NULL, 'now');";
                await cmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();

            var missingItemsZip = await BuildZipAsync("missing-items", "CREATE TABLE OtherTable (Id INTEGER PRIMARY KEY);");
            var missingImageZip = await BuildZipAsync("missing-image", "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, CreatedUtc TEXT NOT NULL);");
            var missingCreatedZip = await BuildZipAsync("missing-created", "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB);");
            var missingUniqueHashZip = await BuildZipAsync("missing-unique", "CREATE TABLE Items (Hash TEXT NOT NULL, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);");
            var exprUniqueZip = await BuildZipAsync("expr-unique", "CREATE TABLE Items (Hash TEXT NOT NULL, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL); CREATE UNIQUE INDEX u ON Items(Hash, lower(JsonText));");
            var nocaseUniqueZip = await BuildZipAsync("nocase-unique", "CREATE TABLE Items (Hash TEXT NOT NULL, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL); CREATE UNIQUE INDEX u ON Items(Hash COLLATE NOCASE);");
            var intPkZip = await BuildZipAsync("int-pk", "CREATE TABLE Items (Hash INTEGER PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);");
            var extraNotNullZip = await BuildZipAsync("extra-notnull", "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL, Extra TEXT NOT NULL);");

            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(missingItemsZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(missingImageZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(missingCreatedZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(missingUniqueHashZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(exprUniqueZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(nocaseUniqueZip, liveDb));
            await Assert.ThrowsExceptionAsync<SqliteException>(() => DatabaseService.RestoreFromZip(intPkZip, liveDb));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => DatabaseService.RestoreFromZip(extraNotNullZip, liveDb));

            // Live DB must still contain its original row completely untouched.
            await using (var verify = new SqliteConnection($"Data Source={liveDb}"))
            {
                await verify.OpenAsync();
                using var countCmd = verify.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM Items WHERE Hash='keep';";
                Assert.AreEqual(1L, await countCmd.ExecuteScalarAsync());
            }
            SqliteConnection.ClearAllPools();

            // A valid backup in a zip with a leading folder entry succeeds and removes stale -wal/-shm sidecars.
            await File.WriteAllBytesAsync(liveDb + "-wal", new byte[] { 1, 2, 3 });
            await File.WriteAllBytesAsync(liveDb + "-shm", new byte[] { 4, 5, 6 });
            var validNestedZip = await BuildZipAsync(
                "valid-nested",
                "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL); INSERT INTO Items VALUES ('restored', '{}', NULL, 'now');",
                withLeadingFolder: true);
            await DatabaseService.RestoreFromZip(validNestedZip, liveDb);

            Assert.IsFalse(File.Exists(liveDb + "-wal"), "RestoreFromZip must remove stale -wal sidecar.");
            Assert.IsFalse(File.Exists(liveDb + "-shm"), "RestoreFromZip must remove stale -shm sidecar.");
            await using (var verifyRestored = new SqliteConnection($"Data Source={liveDb}"))
            {
                await verifyRestored.OpenAsync();
                using var countCmd = verifyRestored.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM Items WHERE Hash='restored';";
                Assert.AreEqual(1L, await countCmd.ExecuteScalarAsync());
            }

            // Malformed album TrackList or overflowing AlbumTracksCount must be skipped safely rather than crashing restore reload.
            Assert.IsNull(QueueObject.ParseSaved("""{"Id":"1","Source":"qobuz","AlbumTracksCount":2,"TrackList":"bad"}"""));
            Assert.IsNull(QueueObject.ParseSaved("""{"Id":"1","Source":"qobuz","AlbumTracksCount":999999999999999999}"""));

            // RestoreBackupAsync distinguishes pre-swap failures from post-swap reopen/reload failures and clears stale state on post-swap failure.
            var postSwapCleared = false;
            var preSwapFailure = await QueueRestore.RestoreBackupAsync(
                _ => throw new IOException("bad zip"),
                () => Task.FromResult(new QueueRestoreResult(true, 0, 0, null)),
                gate,
                onPostSwapReloadFailed: () => postSwapCleared = true);
            Assert.IsFalse(preSwapFailure.Succeeded);
            Assert.IsFalse(preSwapFailure.StorageReplaced);
            Assert.IsFalse(postSwapCleared);

            var postSwapReopenFailure = await QueueRestore.RestoreBackupAsync(
                onReplaced =>
                {
                    onReplaced();
                    throw new IOException("InitDatabase failed after swap");
                },
                () => Task.FromResult(new QueueRestoreResult(true, 0, 0, null)),
                gate,
                onPostSwapReloadFailed: () => postSwapCleared = true);
            Assert.IsFalse(postSwapReopenFailure.Succeeded);
            Assert.IsTrue(postSwapReopenFailure.StorageReplaced);
            Assert.IsTrue(postSwapCleared);

            postSwapCleared = false;
            var postSwapFailure = await QueueRestore.RestoreBackupAsync(
                onReplaced =>
                {
                    onReplaced();
                    return Task.CompletedTask;
                },
                () => throw new InvalidOperationException("reload failed"),
                gate,
                onPostSwapReloadFailed: () => postSwapCleared = true);
            Assert.IsFalse(postSwapFailure.Succeeded);
            Assert.IsTrue(postSwapFailure.StorageReplaced);
            Assert.IsTrue(postSwapCleared);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task FailedAlbumReplacementSqliteWriteLeavesSourceFilterCountersAndKeysUntouched()
    {
        var album = new QueueObject(new AlbumSearchObject { Source = SourceIds.Qobuz, Id = "alb-1", Title = "Album", TracksCount = 2, QueueCounter = 0 });
        var trailing = new QueueObject(new SongSearchObject { Source = SourceIds.Qobuz, Id = "trk-after", Title = "After", QueueCounter = 1 });
        var expanded = new[]
        {
            new QueueObject(new SongSearchObject { Source = SourceIds.Qobuz, Id = "t1", Title = "Track 1", QueueCounter = 0 }),
            new QueueObject(new SongSearchObject { Source = SourceIds.Qobuz, Id = "t2", Title = "Track 2", QueueCounter = 1 }),
        };

        var queue = new ObservableCollection<QueueObject> { album, trailing };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var view = new QueueFilterView(queue, From(SourceIds.Qobuz));
        using var gate = new SemaphoreSlim(1, 1);
        var counterShiftCalls = 0;

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync();
        }
        await QueueItemPersistence.SaveMetadataAsync(connection, QueueTrackReplacement.KeyOf(album), album.ToString());
        await QueueItemPersistence.SaveMetadataAsync(connection, QueueTrackReplacement.KeyOf(trailing), trailing.ToString());
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER abort_album_delete BEFORE DELETE ON Items BEGIN SELECT RAISE(ABORT, 'disk full'); END;";
            await trigger.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            QueueAlbumExpansion.ApplyReplacementAsync(
                queue, keys, album, expanded,
                (albumHash, pos, shift, rows) => QueueItemPersistence.ReplaceAlbumAsync(connection, albumHash, pos, shift, rows),
                gate,
                (_, _) => counterShiftCalls++));

        Assert.AreEqual(0, counterShiftCalls, "Detached rollback counters must not shift if SQLite rolls back.");
        CollectionAssert.AreEqual(new[] { album, trailing }, queue.ToArray());
        CollectionAssert.AreEqual(new[] { "Album", "After" }, Titles(view));
        Assert.AreEqual(1, trailing.QueueCounter);
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(album), QueueTrackReplacement.KeyOf(trailing) }, keys.ToArray());
    }

    [TestMethod]
    public void PinAndShowIgnoresDetachedRowsAndSourceMoveKeepsVisibleOrderAndPinnedRows()
    {
        var a = Row("Alpha", SourceIds.Qobuz);
        var b = Row("Beta", SourceIds.Spotify);
        var c = Row("Gamma", SourceIds.Qobuz);
        var detached = Row("Detached", SourceIds.Deezer);
        var queue = new ObservableCollection<QueueObject> { a, b, c };
        using var view = new QueueFilterView(queue, From(SourceIds.Qobuz));

        view.Pinned = true;
        view.PinAndShow(detached);
        CollectionAssert.AreEqual(new[] { "Alpha", "Gamma" }, Titles(view));
        queue.Add(detached);
        Assert.IsFalse(view.IsShown(detached), "PinAndShow on a detached row must not leave it pinned for later additions.");

        view.PinAndShow(b);
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" }, Titles(view));

        // Moving a row while pinned must emit a single Move event and reorder Visible without clearing pinned rows.
        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        ((System.Collections.Specialized.INotifyCollectionChanged)view.Visible).CollectionChanged += (_, e) => actions.Add(e.Action);
        queue.Move(2, 0); // Gamma moves before Alpha
        CollectionAssert.AreEqual(new[] { "Gamma", "Alpha", "Beta" }, Titles(view));
        CollectionAssert.AreEqual(new[] { System.Collections.Specialized.NotifyCollectionChangedAction.Move }, actions);
    }

    [TestMethod]
    public async Task CreateBackupAtPathDrainsPendingMetadataWriteEvenAfterEarlierWriteFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "opencode", "backup;drain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "source.db");
        var zipPath = Path.Combine(tempDir, "export.zip");
        var bystanderDb = Path.Combine(tempDir, "export.db");
        var restoredPath = Path.Combine(tempDir, "restored.db");
        await File.WriteAllTextAsync(bystanderDb, "do-not-overwrite-or-delete");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var writerConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        await writerConn.OpenAsync();
        using (var init = writerConn.CreateCommand())
        {
            init.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }

        var persistence = new AsyncPersistenceQueue<Func<Task>>(work => work());
        try
        {
            // Simulate one earlier failed write to confirm backup DrainAsync is not permanently poisoned by FlushAsync's latch.
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                persistence.EnqueueAsync(() => Task.FromResult<Func<Task>>(() => throw new InvalidOperationException("earlier failure"))));

            var writeTask = persistence.EnqueueAsync(() => Task.FromResult<Func<Task>>(async () =>
            {
                started.TrySetResult();
                await release.Task;
                await QueueItemPersistence.SaveMetadataAsync(writerConn, "flushed-key", """{"Id":"1","Source":"qobuz","Title":"Flushed"}""");
            }));

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var backupTask = DatabaseService.CreateBackupAtPathAsync(dbPath, zipPath, () => persistence.DrainAsync());
            Assert.IsFalse(backupTask.IsCompleted, "Backup must wait for the pending write to drain before snapshotting SQLite.");

            release.TrySetResult();
            await backupTask;
            await writeTask;

            // Pre-existing <zipBaseName>.db in the destination directory must never be touched or deleted.
            Assert.AreEqual("do-not-overwrite-or-delete", await File.ReadAllTextAsync(bystanderDb));

            // Verify the exported zip actually contains the pending row that drained before backup read SQLite.
            await DatabaseService.RestoreFromZip(zipPath, restoredPath);
            await using var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = restoredPath }.ToString());
            await verify.OpenAsync();
            using var cmd = verify.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Items WHERE Hash='flushed-key';";
            Assert.AreEqual(1L, await cmd.ExecuteScalarAsync());
        }
        finally
        {
            await persistence.CompleteAsync();
            await writerConn.CloseAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
