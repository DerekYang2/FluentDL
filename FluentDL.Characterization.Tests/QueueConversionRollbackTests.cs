using System.Collections.ObjectModel;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.ViewModels;
using FluentDL.Views;
using Microsoft.Data.Sqlite;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class QueueConversionRollbackTests
{
    private static QueueObject Row(string source, string id, string title, int counter, string duration = "200") =>
        new(new SongSearchObject { Source = source, Id = id, Title = title, Artists = "Artist", AlbumName = "Album", QueueCounter = counter, Duration = duration });

    private static async Task<SqliteConnection> CreateDatabaseAsync(IEnumerable<QueueObject> rows)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE Items (Hash TEXT PRIMARY KEY, JsonText TEXT NOT NULL, Image BLOB, CreatedUtc TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync();
        }
        foreach (var row in rows)
            await QueueItemPersistence.SaveMetadataAsync(connection, QueueTrackReplacement.KeyOf(row), row.ToString());
        return connection;
    }

    private static async Task<List<SongSearchObject>> LoadOrderedFromDatabaseAsync(SqliteConnection connection)
    {
        var saved = new List<(string Hash, SongSearchObject Song)>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Hash, JsonText FROM Items";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var song = QueueObject.ParseSaved(reader.GetString(1));
            Assert.IsNotNull(song);
            saved.Add((reader.GetString(0), song));
        }
        return saved.OrderBy(pair => pair.Song.QueueCounter).ThenBy(pair => pair.Hash, StringComparer.Ordinal)
            .Select(pair => pair.Song)
            .ToList();
    }

    private static Func<string?, IReadOnlyList<(string Hash, string Json)>, Task> PersistBatchTo(SqliteConnection connection) =>
        (removedHash, upserts) => QueueItemPersistence.ApplyBatchAsync(connection, removedHash, upserts);

    private static Func<string?, string, string, Task> PersistReplaceTo(SqliteConnection connection) =>
        (removedHash, hash, json) => QueueItemPersistence.ReplaceAsync(connection, removedHash, hash, json);

    private static Task<(bool Succeeded, string? ErrorMessage)> ToggleAsync(
        IList<QueueObject> queue,
        ISet<string> keys,
        ConversionResultEntry entry,
        IReadOnlyList<ConversionResultEntry> allEntries,
        SqliteConnection connection,
        SemaphoreSlim? gate = null,
        Func<bool>? isBulkAdding = null) =>
        QueueConversionRollback.ToggleAsync(
            queue, keys, entry, allEntries, PersistBatchTo(connection), gate ?? new SemaphoreSlim(1, 1), isBulkAdding: isBulkAdding);

    [TestMethod]
    public async Task OnlineConversionRollbackAndRedoRestoreExactPositionKeysStatusAndStorage()
    {
        var before = Row(SourceIds.Spotify, "sp-1", "Original", counter: 2);
        var after = Row(SourceIds.Deezer, "dz-1", "Converted", counter: 2);
        after.ConversionStatus = QueueConversionStatus.Warning;
        var other = Row(SourceIds.Tidal, "td-1", "Neighbor", counter: 1);

        var queue = new ObservableCollection<QueueObject> { other, after };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var entry = new ConversionResultEntry(StatusLevel.Warning, before, after, (1, 0));
        var entries = new[] { entry };
        await using var connection = await CreateDatabaseAsync(queue);

        // Prepare is strictly read-only.
        var previewPlan = QueueConversionRollback.Prepare(queue, keys, entry, entries);
        Assert.IsInstanceOfType<QueueConversionRollback.RollbackPlan.Replace>(previewPlan);
        Assert.AreSame(after, queue[1]);

        var (rolledBack, rollbackError) = await ToggleAsync(queue, keys, entry, entries, connection);
        Assert.IsTrue(rolledBack, rollbackError);
        Assert.IsTrue(entry.IsRolledBack);
        Assert.AreSame(before, queue[1]);
        Assert.AreEqual(QueueConversionStatus.None, before.ConversionStatus);
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(other), QueueTrackReplacement.KeyOf(before) }, keys.ToArray());
        CollectionAssert.AreEqual(new[] { "td-1", "sp-1" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());

        var (redone, redoError) = await ToggleAsync(queue, keys, entry, entries, connection);
        Assert.IsTrue(redone, redoError);
        Assert.IsFalse(entry.IsRolledBack);
        Assert.AreSame(after, queue[1]);
        Assert.AreEqual(QueueConversionStatus.Warning, after.ConversionStatus);
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(other), QueueTrackReplacement.KeyOf(after) }, keys.ToArray());
        CollectionAssert.AreEqual(new[] { "td-1", "dz-1" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public async Task LocalDownloadRollbackRestoresOnlineRowAndNotesDiskRetention()
    {
        var before = Row(SourceIds.Deezer, "dz-10", "Dreams", counter: 0);
        var after = Row(SourceIds.Local, @"C:\Music\Dreams.flac", "Dreams", counter: 0);
        after.ConversionStatus = QueueConversionStatus.Success;
        var queue = new ObservableCollection<QueueObject> { after };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var entry = new ConversionResultEntry(StatusLevel.Success, before, after, (0, 0), isLocalDownload: true);
        var entries = new[] { entry };
        await using var connection = await CreateDatabaseAsync(queue);

        StringAssert.Contains(entry.RollbackToolTip, "keeps downloaded file on disk");

        var (rolledBack, error) = await ToggleAsync(queue, keys, entry, entries, connection);
        Assert.IsTrue(rolledBack, error);
        Assert.IsTrue(entry.IsRolledBack);
        Assert.AreSame(before, queue[0]);
        StringAssert.Contains(entry.StatusNote, "downloaded file kept on disk");
        CollectionAssert.AreEqual(new[] { "dz-10" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PreExistingTargetEarlierOrLaterInQueueSurvivesUndoRedoAndDatabaseReload(bool targetFirst)
    {
        var original = Row(SourceIds.Qobuz, "qb-1", "Original", counter: targetFirst ? 4 : 1);
        var preExisting = Row(SourceIds.Spotify, "sp-target", "Pre-existing", counter: targetFirst ? 1 : 4);
        var queue = targetFirst
            ? new ObservableCollection<QueueObject> { preExisting, original }
            : new ObservableCollection<QueueObject> { original, preExisting };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        var created = Row(SourceIds.Spotify, "sp-target", "Converted", counter: original.QueueCounter!.Value);
        var replacement = await QueueTrackReplacement.ReplaceAsync(queue, keys, original, created, PersistReplaceTo(connection), gate);
        Assert.IsNotNull(replacement);
        var merged = !ReferenceEquals(replacement.Row, created);
        if (!merged) created.ConversionStatus = QueueConversionStatus.Success;
        var entry = new ConversionResultEntry(
            StatusLevel.Success,
            original,
            created,
            (targetFirst ? 1 : 0, 0),
            mergedWithExisting: merged,
            initialRetainedRow: merged ? replacement.Row : null,
            displacedRows: replacement.DisplacedRows);
        var entries = new[] { entry };

        // Untouched pre-existing track never acquires a conversion badge when merged.
        Assert.AreEqual(QueueConversionStatus.None, preExisting.ConversionStatus);
        Assert.AreEqual(1, queue.Count);

        // Undo must restore BOTH original and the pre-existing target in original queue order.
        var (rolledBack, rollbackError) = await ToggleAsync(queue, keys, entry, entries, connection, gate);
        Assert.IsTrue(rolledBack, rollbackError);
        var expectedRestored = targetFirst ? new[] { preExisting, original } : new[] { original, preExisting };
        CollectionAssert.AreEqual(expectedRestored, queue.ToArray());
        Assert.AreEqual(QueueConversionStatus.None, preExisting.ConversionStatus);
        Assert.AreEqual(QueueConversionStatus.None, original.ConversionStatus);
        CollectionAssert.AreEqual(
            expectedRestored.Select(r => r.Id).ToArray(),
            (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());

        // Redo must re-collapse cleanly back to 1 row in both memory and SQLite.
        var (redone, redoError) = await ToggleAsync(queue, keys, entry, entries, connection, gate);
        Assert.IsTrue(redone, redoError);
        Assert.AreEqual(1, queue.Count);
        Assert.AreEqual("sp-target", queue[0].Id);
        Assert.AreEqual(1, queue[0].QueueCounter);
        var reloaded = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual(1, reloaded.Count);
        Assert.AreEqual("sp-target", reloaded[0].Id);
        Assert.AreEqual(1, reloaded[0].QueueCounter);
    }

    [TestMethod]
    public async Task MergedDuplicateRedoMergesWhenTargetExistsAndReplacesWhenTargetWasRemoved()
    {
        var existingTarget = Row(SourceIds.Deezer, "dz-shared", "Shared", counter: 1);
        var laterRow = Row(SourceIds.Tidal, "td-9", "Later", counter: 5);
        var before = Row(SourceIds.Spotify, "sp-dup", "Shared", counter: 3);
        var createdAfter = Row(SourceIds.Deezer, "dz-shared", "Shared", counter: 3);

        var queue = new ObservableCollection<QueueObject> { existingTarget, laterRow };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var entry = new ConversionResultEntry(
            StatusLevel.Success, before, createdAfter, (1, 0), mergedWithExisting: true, initialRetainedRow: existingTarget);
        var entries = new[] { entry };
        await using var connection = await CreateDatabaseAsync(queue);

        Assert.AreEqual("Merged with existing queue item", entry.StatusNote);
        Assert.AreSame(createdAfter, entry.Item);

        // Undo reinserts original without disturbing existingTarget.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection)).Succeeded);
        CollectionAssert.AreEqual(new[] { existingTarget, before, laterRow }, queue.ToArray());

        // Redo while existingTarget is still present merges back into existingTarget.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection)).Succeeded);
        CollectionAssert.AreEqual(new[] { existingTarget, laterRow }, queue.ToArray());
        Assert.IsTrue(entry.MergedWithExisting);

        // Manually remove existingTarget, then Undo and Redo -> must replace before with createdAfter.
        var existingKey = QueueTrackReplacement.KeyOf(existingTarget);
        queue.Remove(existingTarget);
        keys.Remove(existingKey);
        await QueueItemPersistence.RemoveAsync(connection, existingKey);

        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection)).Succeeded);
        CollectionAssert.AreEqual(new[] { before, laterRow }, queue.ToArray());

        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection)).Succeeded);
        CollectionAssert.AreEqual(new[] { createdAfter, laterRow }, queue.ToArray());
        Assert.IsFalse(entry.MergedWithExisting);
        CollectionAssert.AreEqual(new[] { "dz-shared", "td-9" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConvergingSuccessAndWarningEntriesHandOffOwnershipPreserveBadgesAndSyncMergedFlags(bool laterFinishesFirst)
    {
        var firstBefore = Row(SourceIds.Qobuz, "qb-1", "Track", counter: 1);
        var middle = Row(SourceIds.Deezer, "dz-mid", "Middle", counter: 2);
        var lastBefore = Row(SourceIds.Tidal, "td-2", "Track", counter: 3);

        var earlierMatch = Row(SourceIds.Spotify, "same-id", "Track", counter: 1);
        var laterMatch = Row(SourceIds.Spotify, "same-id", "Track", counter: 3);

        var queue = new ObservableCollection<QueueObject> { firstBefore, middle, lastBefore };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        ConversionResultEntry? firstEntry = null;
        ConversionResultEntry? lastEntry = null;
        var steps = new[]
        {
            (Before: firstBefore, Created: earlierMatch, Index: 0, Level: StatusLevel.Success),
            (Before: lastBefore, Created: laterMatch, Index: 2, Level: StatusLevel.Warning),
        };
        if (laterFinishesFirst) Array.Reverse(steps);
        foreach (var step in steps)
        {
            var result = await QueueTrackReplacement.ReplaceAsync(queue, keys, step.Before, step.Created, PersistReplaceTo(connection), gate);
            Assert.IsNotNull(result);
            var merged = !ReferenceEquals(result.Row, step.Created);
            if (!merged) step.Created.ConversionStatus = QueueObject.ToConversionStatus(step.Level);
            var createdEntry = new ConversionResultEntry(
                step.Level, step.Before, step.Created, (step.Index, 0), merged,
                initialRetainedRow: merged ? result.Row : null, displacedRows: result.DisplacedRows);
            if (step.Index == 0) firstEntry = createdEntry;
            else lastEntry = createdEntry;
        }

        var allEntries = new[] { firstEntry!, lastEntry! };
        // SyncMergedFlags runs when the dialog opens so laterFinishesFirst immediately shows lastEntry as merged.
        QueueConversionRollback.SyncMergedFlags(queue, keys, allEntries);
        CollectionAssert.AreEqual(new[] { earlierMatch, middle }, queue.ToArray());
        Assert.AreEqual(QueueConversionStatus.Success, earlierMatch.ConversionStatus, "Warning merge must not clobber Success owner badge.");
        Assert.IsFalse(firstEntry!.MergedWithExisting);
        Assert.IsTrue(lastEntry!.MergedWithExisting);

        // Undo A hands off ownership of same-id to B with B's Warning badge.
        Assert.IsTrue((await ToggleAsync(queue, keys, firstEntry, allEntries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { firstBefore, middle, laterMatch }, queue.ToArray());
        Assert.AreEqual(QueueConversionStatus.None, firstBefore.ConversionStatus);
        Assert.AreEqual(QueueConversionStatus.Warning, laterMatch.ConversionStatus);
        Assert.IsFalse(lastEntry.MergedWithExisting);
        CollectionAssert.AreEqual(new[] { "qb-1", "dz-mid", "same-id" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());

        // Undo B restores lastBefore and removes same-id.
        Assert.IsTrue((await ToggleAsync(queue, keys, lastEntry, allEntries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { firstBefore, middle, lastBefore }, queue.ToArray());
        CollectionAssert.AreEqual(new[] { "qb-1", "dz-mid", "td-2" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());

        // Redo B restores laterMatch (Warning), then Redo A collapses back to earlierMatch (Success) and marks B merged.
        Assert.IsTrue((await ToggleAsync(queue, keys, lastEntry, allEntries, connection, gate)).Succeeded);
        Assert.AreEqual(QueueConversionStatus.Warning, laterMatch.ConversionStatus);

        Assert.IsTrue((await ToggleAsync(queue, keys, firstEntry, allEntries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { earlierMatch, middle }, queue.ToArray());
        Assert.AreEqual(QueueConversionStatus.Success, earlierMatch.ConversionStatus);
        Assert.IsTrue(lastEntry.MergedWithExisting);
        CollectionAssert.AreEqual(new[] { "same-id", "dz-mid" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManuallyReAddedTrackBeforeOrAfterConvertedRowIsNeverOverwrittenOnUndoOrRedo(bool addedAfter)
    {
        // Part 1: Undo conflict when user manually re-adds the original track either before or after the converted row.
        var originalA = Row(SourceIds.Spotify, "sp-1", "Original A", counter: addedAfter ? 0 : 2);
        var convertedX = Row(SourceIds.Deezer, "dz-2", "Converted X", counter: addedAfter ? 0 : 2);
        var userAddedA = Row(SourceIds.Spotify, "sp-1", "User Added A", counter: addedAfter ? 2 : 0);

        var undoQueue = addedAfter
            ? new ObservableCollection<QueueObject> { convertedX, userAddedA }
            : new ObservableCollection<QueueObject> { userAddedA, convertedX };
        var undoKeys = undoQueue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var undoEntry = new ConversionResultEntry(StatusLevel.Success, originalA, convertedX, (0, 0));
        await using var undoDb = await CreateDatabaseAsync(undoQueue);

        var (undone, undoError) = await ToggleAsync(undoQueue, undoKeys, undoEntry, new[] { undoEntry }, undoDb);
        Assert.IsFalse(undone);
        StringAssert.Contains(undoError, "already in the queue");
        Assert.IsFalse(undoEntry.IsRolledBack);
        Assert.AreEqual(2, undoQueue.Count);
        Assert.IsTrue(undoQueue.Contains(userAddedA));
        Assert.IsTrue(undoQueue.Contains(convertedX));
        Assert.AreEqual(2, (await LoadOrderedFromDatabaseAsync(undoDb)).Count);

        // Part 2: Redo conflict when user rolls back A -> X, then manually adds a fresh X-new before or after A.
        var restoredA = Row(SourceIds.Spotify, "sp-1", "Restored A", counter: addedAfter ? 0 : 2);
        var detachedX = Row(SourceIds.Deezer, "dz-2", "Detached X", counter: addedAfter ? 0 : 2);
        var userAddedX = Row(SourceIds.Deezer, "dz-2", "User Added X", counter: addedAfter ? 2 : 0);

        var redoQueue = addedAfter
            ? new ObservableCollection<QueueObject> { restoredA, userAddedX }
            : new ObservableCollection<QueueObject> { userAddedX, restoredA };
        var redoKeys = redoQueue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var redoEntry = new ConversionResultEntry(StatusLevel.Success, restoredA, detachedX, (0, 0)) { IsRolledBack = true };
        await using var redoDb = await CreateDatabaseAsync(redoQueue);

        var (redone, redoError) = await ToggleAsync(redoQueue, redoKeys, redoEntry, new[] { redoEntry }, redoDb);
        Assert.IsFalse(redone);
        StringAssert.Contains(redoError, "already in the queue");
        Assert.IsTrue(redoEntry.IsRolledBack);
        Assert.AreEqual(2, redoQueue.Count);
        Assert.IsTrue(redoQueue.Contains(restoredA));
        Assert.IsTrue(redoQueue.Contains(userAddedX));
        Assert.AreEqual(2, (await LoadOrderedFromDatabaseAsync(redoDb)).Count);
    }

    [TestMethod]
    public async Task FailedSqliteWriteLeavesLiveQueueAndStorageUntouchedForBothForwardAndRollbackPaths()
    {
        // Forward replacement SQLite failure must leave Source, keys, and SQLite unchanged.
        var original = Row(SourceIds.Spotify, "sp-1", "Original", counter: 1);
        var converted = Row(SourceIds.Deezer, "dz-1", "Converted", counter: 1);
        var forwardQueue = new ObservableCollection<QueueObject> { original };
        var forwardKeys = forwardQueue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var forwardDb = await CreateDatabaseAsync(forwardQueue);

        using (var trigger = forwardDb.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER fail_forward_delete BEFORE DELETE ON Items BEGIN SELECT RAISE(ABORT, 'disk full'); END;";
            await trigger.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            QueueTrackReplacement.ReplaceAsync(forwardQueue, forwardKeys, original, converted, PersistReplaceTo(forwardDb), gate));

        Assert.AreSame(original, forwardQueue[0]);
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(original) }, forwardKeys.ToArray());
        CollectionAssert.AreEqual(new[] { "sp-1" }, (await LoadOrderedFromDatabaseAsync(forwardDb)).Select(s => s.Id).ToArray());

        // Rollback SQLite failure must leave Source, keys, detached counter, entry state, and SQLite unchanged.
        var before = Row(SourceIds.Spotify, "sp-2", "Before", counter: 1);
        var after = Row(SourceIds.Deezer, "dz-2", "After", counter: 8);
        var rollbackQueue = new ObservableCollection<QueueObject> { after };
        var rollbackKeys = rollbackQueue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var entry = new ConversionResultEntry(StatusLevel.Success, before, after, (0, 0));
        await using var rollbackDb = await CreateDatabaseAsync(rollbackQueue);

        using (var trigger = rollbackDb.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER fail_rollback_delete BEFORE DELETE ON Items BEGIN SELECT RAISE(ABORT, 'disk full'); END;";
            await trigger.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            ToggleAsync(rollbackQueue, rollbackKeys, entry, new[] { entry }, rollbackDb, gate));

        Assert.IsFalse(entry.IsRolledBack);
        Assert.AreSame(after, rollbackQueue[0]);
        Assert.AreEqual(1, before.QueueCounter);
        CollectionAssert.AreEquivalent(new[] { QueueTrackReplacement.KeyOf(after) }, rollbackKeys.ToArray());
        var stored = await LoadOrderedFromDatabaseAsync(rollbackDb);
        Assert.AreEqual(1, stored.Count);
        Assert.AreEqual("dz-2", stored[0].Id);
        Assert.AreEqual(8, stored[0].QueueCounter);
    }

    [TestMethod]
    public async Task RollbackAdoptsShiftedQueueCounterAfterAlbumExpansionAndAvoidsInsertCollisions()
    {
        var expanded = Enumerable.Range(0, 10).Select(i => Row(SourceIds.Spotify, $"alb-{i}", $"Album Track {i}", counter: i)).ToList();
        var beforeReplaced = Row(SourceIds.Qobuz, "qb-1", "Track Y", counter: 1);
        var afterReplaced = Row(SourceIds.Deezer, "dz-1", "Track Y", counter: 10);
        var beforeMerged = Row(SourceIds.Tidal, "td-2", "Track Z", counter: 2);
        var afterMerged = Row(SourceIds.Deezer, "dz-1", "Track Z", counter: 2);

        var queue = new ObservableCollection<QueueObject>(expanded.Append(afterReplaced));
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var replacedEntry = new ConversionResultEntry(StatusLevel.Success, beforeReplaced, afterReplaced, (1, 0));
        var mergedEntry = new ConversionResultEntry(StatusLevel.Success, beforeMerged, afterMerged, (2, 0), mergedWithExisting: true);
        await using var connection = await CreateDatabaseAsync(queue);

        Assert.IsTrue((await ToggleAsync(queue, keys, replacedEntry, new[] { replacedEntry }, connection)).Succeeded);
        Assert.AreEqual(10, beforeReplaced.QueueCounter);
        var restored = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual("qb-1", restored.Last().Id);
        Assert.AreEqual(10, restored.Last().QueueCounter);

        Assert.IsTrue((await ToggleAsync(queue, keys, mergedEntry, new[] { mergedEntry }, connection)).Succeeded);
        Assert.AreEqual(11, beforeMerged.QueueCounter);
        Assert.AreSame(beforeMerged, queue.Last());
        restored = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual("td-2", restored.Last().Id);
        Assert.AreEqual(11, restored.Last().QueueCounter);
    }

    [TestMethod]
    public async Task PausedRollbackSerializesConcurrentQueueMutationsBlocksBulkAddAndDetectsInPlaceCounterMutation()
    {
        var before1 = Row(SourceIds.Spotify, "sp-1", "One", counter: 1);
        var after1 = Row(SourceIds.Deezer, "dz-1", "One", counter: 1);
        var row2 = Row(SourceIds.Qobuz, "qb-2", "Two", counter: 2);
        var row2New = Row(SourceIds.Tidal, "td-2", "Two Converted", counter: 2);
        var queue = new ObservableCollection<QueueObject> { after1, row2 };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        var entry1 = new ConversionResultEntry(StatusLevel.Success, before1, after1, (0, 0));
        var entries = new[] { entry1 };
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        // Bulk add in progress blocks rollback immediately.
        var bulkBlocked = await ToggleAsync(queue, keys, entry1, entries, connection, gate, isBulkAdding: () => true);
        Assert.IsFalse(bulkBlocked.Succeeded);
        StringAssert.Contains(bulkBlocked.ErrorMessage, "finish being added");

        var persistStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersistToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var rollbackTask = QueueConversionRollback.ToggleAsync(queue, keys, entry1, entries, async (removed, upserts) =>
        {
            persistStarted.TrySetResult();
            await allowPersistToFinish.Task;
            await QueueItemPersistence.ApplyBatchAsync(connection, removed, upserts);
        }, gate);

        await persistStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Concurrent rollback fails fast; concurrent unrelated queue mutation waits on the shared gate.
        var secondRollback = await ToggleAsync(queue, keys, entry1, entries, connection, gate);
        Assert.IsFalse(secondRollback.Succeeded);
        StringAssert.Contains(secondRollback.ErrorMessage, "already in progress");

        var concurrentReplace = QueueTrackReplacement.ReplaceAsync(queue, keys, row2, row2New, PersistReplaceTo(connection), gate);
        Assert.IsFalse(concurrentReplace.IsCompleted, "Unrelated queue mutation must wait until rollback commits.");

        allowPersistToFinish.TrySetResult();
        Assert.IsTrue((await rollbackTask).Succeeded);
        Assert.IsNotNull(await concurrentReplace);

        // Both memory and SQLite must contain the exact combined result of both serialized mutations.
        CollectionAssert.AreEqual(new[] { before1, row2New }, queue.ToArray());
        CollectionAssert.AreEqual(new[] { "sp-1", "td-2" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());

        // Snapshot verification catches even an in-place QueueCounter mutation on the same reference.
        var plan = QueueConversionRollback.Prepare(queue, keys, entry1, entries);
        before1.QueueCounter = 99;
        Assert.ThrowsException<InvalidOperationException>(() => QueueConversionRollback.Commit(queue, keys, plan, entries));
    }

    [TestMethod]
    public void UnconvertedEntriesNotesSharedBusyStateAndDialogWidthBehaveAsExpected()
    {
        var failed = new ConversionResultEntry(StatusLevel.Error, Row(SourceIds.Spotify, "sp-err", "Missing", 0), (0, 0));
        Assert.IsFalse(failed.HasBefore);
        Assert.IsFalse(failed.CanRollback);
        Assert.AreEqual(string.Empty, failed.StatusNote);
        Assert.IsFalse(failed.IsCautionNote);
        Assert.AreEqual("Missing", failed.ToString());

        var sharedState = new ConversionRollbackState();
        var notifications = 0;
        sharedState.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ConversionRollbackState.IsBusy)) notifications++; };

        var beforeLong = Row(SourceIds.Spotify, "sp-ghost", "Ghost", 0, duration: "255");
        var afterShort = Row(SourceIds.Deezer, "dz-ghost", "Ghost", 0, duration: "104");
        var mismatch = new ConversionResultEntry(StatusLevel.Warning, beforeLong, afterShort, (0, 0), rollbackState: sharedState);
        Assert.IsTrue(mismatch.HasDurationMismatch);
        Assert.IsTrue(mismatch.IsCautionNote);
        Assert.AreEqual("Length changed (4:15 to 1:44)", mismatch.StatusNote);

        var mergedMismatch = new ConversionResultEntry(StatusLevel.Warning, beforeLong, afterShort, (1, 0), mergedWithExisting: true, rollbackState: sharedState);
        Assert.IsTrue(mergedMismatch.IsCautionNote);
        StringAssert.Contains(mergedMismatch.StatusNote, "Merged with existing queue item");
        StringAssert.Contains(mergedMismatch.StatusNote, "Length changed (4:15 to 1:44)");

        sharedState.IsBusy = true;
        Assert.IsTrue(mismatch.RollbackState.IsBusy);
        Assert.IsTrue(mergedMismatch.RollbackState.IsBusy);
        Assert.AreEqual(1, notifications);

        var afterClose = Row(SourceIds.Deezer, "dz-close", "Ghost", 0, duration: "252");
        var mergedNormal = new ConversionResultEntry(StatusLevel.Warning, beforeLong, afterClose, (2, 0), mergedWithExisting: true);
        Assert.IsFalse(mergedNormal.HasDurationMismatch);
        Assert.IsFalse(mergedNormal.IsCautionNote);
        Assert.AreEqual("Merged with existing queue item", mergedNormal.StatusNote);

        Assert.AreEqual(880d, QueuePage.ComputeConversionDialogWidth(1400, hasComparisons: true));
        Assert.AreEqual(520d, QueuePage.ComputeConversionDialogWidth(1400, hasComparisons: false));
        Assert.AreEqual(264d, QueuePage.ComputeConversionDialogWidth(360, hasComparisons: true));
        Assert.AreEqual(880d, QueuePage.ComputeConversionDialogWidth(0, hasComparisons: true));
    }
}
