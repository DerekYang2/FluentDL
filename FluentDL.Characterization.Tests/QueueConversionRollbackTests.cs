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
            await QueueItemPersistence.SaveMetadataAsync(connection, QueueTrackReplacement.StorageHashOf(row), row.ToString());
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

    private static Func<IReadOnlyList<string>, IReadOnlyList<(string Hash, string Json)>, Task> PersistBatchTo(SqliteConnection connection) =>
        (removedHashes, upserts) => QueueItemPersistence.ApplyBatchAsync(connection, removedHashes, upserts);

    private static Task<(bool Succeeded, string? ErrorMessage)> ToggleAsync(
        IList<QueueObject> queue,
        ISet<string> keys,
        ConversionResultEntry entry,
        IReadOnlyList<ConversionResultEntry> allEntries,
        SqliteConnection connection,
        SemaphoreSlim? gate = null,
        Func<bool>? isBulkAdding = null,
        Func<QueueObject, bool>? isProtectedHidden = null) =>
        QueueConversionRollback.ToggleAsync(
            queue, keys, entry, allEntries, PersistBatchTo(connection), gate ?? new SemaphoreSlim(1, 1), isBulkAdding: isBulkAdding, isProtectedHidden: isProtectedHidden);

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
        var replacement = await QueueTrackReplacement.ReplaceAsync(queue, keys, original, created, PersistBatchTo(connection), gate);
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
            var result = await QueueTrackReplacement.ReplaceAsync(queue, keys, step.Before, step.Created, PersistBatchTo(connection), gate);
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
            QueueTrackReplacement.ReplaceAsync(forwardQueue, forwardKeys, original, converted, PersistBatchTo(forwardDb), gate));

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

        var concurrentReplace = QueueTrackReplacement.ReplaceAsync(queue, keys, row2, row2New, PersistBatchTo(connection), gate);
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

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FilteredConversionProtectsHiddenPreExistingTargetInBothOrdersAndPinsMergedRow(bool hiddenFirst)
    {
        var shownQobuz1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz Original 1", counter: hiddenFirst ? 4 : 1);
        var shownQobuz2 = Row(SourceIds.Qobuz, "qb-2", "Qobuz Original 2", counter: hiddenFirst ? 5 : 2);
        var hiddenSpotify = Row(SourceIds.Spotify, "sp-target", "Pre-existing Hidden Metadata", counter: hiddenFirst ? 1 : 4);
        hiddenSpotify.ConversionStatus = QueueConversionStatus.Warning;

        var queue = hiddenFirst
            ? new ObservableCollection<QueueObject> { hiddenSpotify, shownQobuz1, shownQobuz2 }
            : new ObservableCollection<QueueObject> { shownQobuz1, shownQobuz2, hiddenSpotify };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        using var filterView = new QueueFilterView(queue, new QueueFilter("", new[] { SourceIds.Qobuz }));
        var protectedHiddenRows = new HashSet<QueueObject>(queue.Where(row => !filterView.IsShown(row)), ReferenceEqualityComparer.Instance);
        Func<QueueObject, bool> isProtectedHidden = row => protectedHiddenRows.Contains(row) || !filterView.IsShown(row);
        filterView.Pinned = true;
        CollectionAssert.AreEqual(new[] { shownQobuz1, shownQobuz2 }, filterView.Visible.ToArray());

        var created1 = Row(SourceIds.Spotify, "sp-target", "Converted Metadata 1", counter: shownQobuz1.QueueCounter!.Value);
        var replacement1 = await QueueTrackReplacement.ReplaceAsync(
            queue, keys, shownQobuz1, created1, PersistBatchTo(connection), gate, isProtectedHidden: isProtectedHidden);
        Assert.IsNotNull(replacement1);
        Assert.AreSame(hiddenSpotify, replacement1.Row, "Filtered conversion must merge into the hidden target instead of overwriting it.");
        Assert.AreEqual(QueueConversionStatus.Warning, hiddenSpotify.ConversionStatus, "Hidden target status must stay untouched.");

        filterView.PinAndShow(replacement1.Row);
        CollectionAssert.AreEquivalent(new[] { hiddenSpotify, shownQobuz2 }, filterView.Visible.ToArray(), "Pinned filtered view should keep the merged target visible until unpinned.");

        // A second visible row colliding with the same initially-hidden target after PinAndShow must also leave it untouched.
        var created2 = Row(SourceIds.Spotify, "sp-target", "Converted Metadata 2", counter: shownQobuz2.QueueCounter!.Value);
        var replacement2 = await QueueTrackReplacement.ReplaceAsync(
            queue, keys, shownQobuz2, created2, PersistBatchTo(connection), gate, isProtectedHidden: isProtectedHidden);
        Assert.IsNotNull(replacement2);
        Assert.AreSame(hiddenSpotify, replacement2.Row, "Second collision must still keep the initially-hidden target untouched.");
        Assert.AreEqual(0, replacement2.DisplacedRows.Count);
        CollectionAssert.AreEqual(new[] { hiddenSpotify }, filterView.Visible.ToArray());

        // SQLite must still contain hiddenSpotify's original metadata and counter.
        var savedAfterConvert = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual(1, savedAfterConvert.Count);
        Assert.AreEqual("Pre-existing Hidden Metadata", savedAfterConvert[0].Title);
        Assert.AreEqual(hiddenFirst ? 1 : 4, savedAfterConvert[0].QueueCounter);

        filterView.Pinned = false;
        Assert.AreEqual(0, filterView.Visible.Count);

        // Undo must restore both shown Qobuz rows at their original slots while leaving hiddenSpotify untouched.
        var entry1 = new ConversionResultEntry(
            StatusLevel.Success, shownQobuz1, created1, (0, 0),
            mergedWithExisting: true, initialRetainedRow: hiddenSpotify, displacedRows: replacement1.DisplacedRows);
        var entry2 = new ConversionResultEntry(
            StatusLevel.Success, shownQobuz2, created2, (1, 0),
            mergedWithExisting: true, initialRetainedRow: hiddenSpotify, displacedRows: replacement2.DisplacedRows);
        var entries = new[] { entry1, entry2 };
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate, isProtectedHidden: row => !filterView.IsShown(row))).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate, isProtectedHidden: row => !filterView.IsShown(row))).Succeeded);
        var expectedOrder = hiddenFirst
            ? new[] { hiddenSpotify, shownQobuz1, shownQobuz2 }
            : new[] { shownQobuz1, shownQobuz2, hiddenSpotify };
        CollectionAssert.AreEqual(expectedOrder, queue.ToArray());
        CollectionAssert.AreEqual(new[] { shownQobuz1, shownQobuz2 }, filterView.Visible.ToArray());
        CollectionAssert.AreEqual(
            expectedOrder.Select(r => r.Title).ToArray(),
            (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Title).ToArray());

        // Redo must ALSO preserve hiddenSpotify untouched (even when hiddenSpotify appears after shownQobuz1 or after filter is cleared).
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate, isProtectedHidden: row => !filterView.IsShown(row))).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate, isProtectedHidden: null)).Succeeded);
        CollectionAssert.AreEqual(new[] { hiddenSpotify }, queue.ToArray());
        Assert.AreEqual(QueueConversionStatus.Warning, hiddenSpotify.ConversionStatus, "Redo must not overwrite hidden target status.");
        var savedAfterRedo = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual(1, savedAfterRedo.Count);
        Assert.AreEqual("Pre-existing Hidden Metadata", savedAfterRedo[0].Title);
        Assert.AreEqual(hiddenFirst ? 1 : 4, savedAfterRedo[0].QueueCounter);
    }

    [TestMethod]
    public async Task MidRunAddedHiddenTargetStaysProtectedAcrossMultipleCollisions()
    {
        var shown1 = Row(SourceIds.Qobuz, "qb-1", "Shown 1", counter: 1);
        var shown2 = Row(SourceIds.Qobuz, "qb-2", "Shown 2", counter: 2);
        var queue = new ObservableCollection<QueueObject> { shown1, shown2 };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        using var filterView = new QueueFilterView(queue, new QueueFilter("", new[] { SourceIds.Qobuz }));
        var protectedHiddenRows = new HashSet<QueueObject>(queue.Where(row => !filterView.IsShown(row)), ReferenceEqualityComparer.Instance);
        Func<QueueObject, bool> isProtectedHidden = row => protectedHiddenRows.Contains(row) || !filterView.IsShown(row);
        filterView.Pinned = true;

        // User adds a Spotify track (hidden by the Qobuz filter) mid-run, after both shown Qobuz rows.
        var midRunHidden = Row(SourceIds.Spotify, "sp-mid", "Mid-Run Hidden Target", counter: 5);
        queue.Add(midRunHidden);
        keys.Add(QueueTrackReplacement.KeyOf(midRunHidden));
        await QueueItemPersistence.SaveMetadataAsync(connection, QueueTrackReplacement.KeyOf(midRunHidden), midRunHidden.ToString());
        Assert.IsFalse(filterView.IsShown(midRunHidden));

        var created1 = Row(SourceIds.Spotify, "sp-mid", "Converted 1", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(
            queue, keys, shown1, created1, PersistBatchTo(connection), gate, isProtectedHidden: isProtectedHidden);
        Assert.IsNotNull(rep1);
        Assert.IsTrue(rep1.KeptProtectedHidden);
        Assert.AreSame(midRunHidden, rep1.Row);
        if (rep1.KeptProtectedHidden) protectedHiddenRows.Add(rep1.Row);
        filterView.PinAndShow(rep1.Row);

        // Second shown row colliding after PinAndShow must still protect midRunHidden.
        var created2 = Row(SourceIds.Spotify, "sp-mid", "Converted 2", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(
            queue, keys, shown2, created2, PersistBatchTo(connection), gate, isProtectedHidden: isProtectedHidden);
        Assert.IsNotNull(rep2);
        Assert.IsTrue(rep2.KeptProtectedHidden);
        Assert.AreSame(midRunHidden, rep2.Row);
        CollectionAssert.AreEqual(new[] { midRunHidden }, queue.ToArray());
        var saved = await LoadOrderedFromDatabaseAsync(connection);
        Assert.AreEqual(1, saved.Count);
        Assert.AreEqual("Mid-Run Hidden Target", saved[0].Title);
    }

    [TestMethod]
    public async Task DeletingAfterQueueRowThenUndoingClearsActiveDisplacedRowsSoSecondEntryCannotResurrectIt()
    {
        var original1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
        var original2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
        var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
        var queue = new ObservableCollection<QueueObject> { original1, original2, preExistingB };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, original1, created1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, original1, created1, (0, 0), false, displacedRows: rep1.DisplacedRows);

        var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, original2, created2, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, original2, created2, (1, 0), true, initialRetainedRow: created1, displacedRows: rep2.DisplacedRows);
        var entries = new[] { entry1, entry2 };

        // User deletes entry1's converted row from the queue before Undo.
        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { created1 }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        Assert.AreEqual(0, queue.Count);

        // Undo entry1 takes RollbackPlan.Insert and must clear entry1.ActiveDisplacedRows.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded);
        Assert.AreEqual(0, entry1.ActiveDisplacedRows.Count);
        CollectionAssert.AreEqual(new[] { original1 }, queue.ToArray());

        // Redo entry1, then Undo entry2 and Undo entry1: preExistingB must never be resurrected.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded);
        Assert.IsFalse(queue.Contains(preExistingB), "Displaced row must not resurrect after owner row was deleted and rolled back.");
    }

    [TestMethod]
    public async Task LegacyPersistedHashesAvoidOrphansAndSurvivingRowOverwritesAcrossMergeDisplaceAndExpansion()
    {
        // 1. Unfiltered merge into legacy retained row keeps legacy hash and leaves zero orphans.
        var legacyRetained = Row(SourceIds.Spotify, "sp-1", "Legacy Retained", counter: 1);
        legacyRetained.PersistedHash = "legacy-sp1";
        var qobuzRow = Row(SourceIds.Qobuz, "qb-1", "Qobuz Track", counter: 2);
        var queue1 = new ObservableCollection<QueueObject> { legacyRetained, qobuzRow };
        var keys1 = queue1.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var conn1 = await CreateDatabaseAsync(queue1);

        var created1 = Row(SourceIds.Spotify, "sp-1", "Merged Target", counter: 2);
        var merged = await QueueTrackReplacement.ReplaceAsync(queue1, keys1, qobuzRow, created1, PersistBatchTo(conn1), gate);
        Assert.IsNotNull(merged);
        Assert.AreEqual("legacy-sp1", legacyRetained.PersistedHash);
        var hashes1 = new List<string>();
        using (var cmd = conn1.CreateCommand())
        {
            cmd.CommandText = "SELECT Hash FROM Items;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) hashes1.Add(reader.GetString(0));
        }
        CollectionAssert.AreEqual(new[] { "legacy-sp1" }, hashes1, "Unfiltered merge into legacy row must not leave an orphaned SQLite hash.");

        // 2. Displacing a legacy row deletes its legacy hash atomically so it never resurrects on restart.
        var earlierQobuz = Row(SourceIds.Qobuz, "qb-2", "Earlier Qobuz", counter: 1);
        var laterLegacy = Row(SourceIds.Spotify, "sp-2", "Later Legacy", counter: 4);
        laterLegacy.PersistedHash = "legacy-sp2";
        var queue2 = new ObservableCollection<QueueObject> { earlierQobuz, laterLegacy };
        var keys2 = queue2.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        await using var conn2 = await CreateDatabaseAsync(queue2);

        var created2 = Row(SourceIds.Spotify, "sp-2", "Converted Earlier", counter: 1);
        var displaced = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, earlierQobuz, created2, PersistBatchTo(conn2), gate);
        Assert.IsNotNull(displaced);
        var hashes2 = new List<string>();
        using (var cmd = conn2.CreateCommand())
        {
            cmd.CommandText = "SELECT Hash FROM Items;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) hashes2.Add(reader.GetString(0));
        }
        CollectionAssert.AreEqual(new[] { QueueTrackReplacement.KeyOf(created2) }, hashes2, "Displaced legacy row hash must be removed from SQLite.");

        // 3. Surviving row with colliding legacy PersistedHash ('deezer1' while KeyOf='deezer2') is never overwritten by Replace or AlbumExpansion.
        var survivor = Row(SourceIds.Deezer, "2", "Surviving Legacy Row", counter: 1);
        survivor.PersistedHash = "deezer1";
        var album = new QueueObject(new AlbumSearchObject { Source = SourceIds.Qobuz, Id = "alb-1", Title = "Album", TracksCount = 1, QueueCounter = 2 });
        var queue3 = new ObservableCollection<QueueObject> { survivor, album };
        var keys3 = queue3.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        await using var conn3 = await CreateDatabaseAsync(queue3);

        var collidingTrack = Row(SourceIds.Deezer, "1", "Expanded Colliding Track", counter: 2);
        var accepted = await QueueAlbumExpansion.ApplyReplacementAsync(
            queue3, keys3, album, new[] { collidingTrack },
            (albumHash, pos, shift, rows) => QueueItemPersistence.ReplaceAlbumAsync(conn3, albumHash, pos, shift, rows),
            gate);
        Assert.IsNotNull(accepted);
        Assert.AreNotEqual("deezer1", collidingTrack.PersistedHash, "New row must allocate a non-colliding storage hash instead of overwriting survivor.");
        var saved3 = await LoadOrderedFromDatabaseAsync(conn3);
        CollectionAssert.AreEqual(new[] { "Surviving Legacy Row", "Expanded Colliding Track" }, saved3.Select(s => s.Title).ToArray());
    }

    [TestMethod]
    public async Task UndoDoesNotResurrectDisplacedTargetAfterUserExplicitlyClearsIt()
    {
        var originalA = Row(SourceIds.Qobuz, "qb-1", "Original A", counter: 1);
        var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 4);
        var queue = new ObservableCollection<QueueObject> { originalA, preExistingB };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        // 1. Convert A -> Spotify target (displaces B).
        var created = Row(SourceIds.Spotify, "sp-target", "Converted A", counter: 1);
        var replacement = await QueueTrackReplacement.ReplaceAsync(queue, keys, originalA, created, PersistBatchTo(connection), gate);
        Assert.IsNotNull(replacement);
        var entry = new ConversionResultEntry(
            StatusLevel.Success, originalA, created, (0, 0),
            mergedWithExisting: false, displacedRows: replacement.DisplacedRows);
        var entries = new[] { entry };

        // 2. Undo A -> restores both A and B.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { originalA, preExistingB }, queue.ToArray());

        // 3. User explicitly removes B via filtered Clear while A remains hidden.
        var removed = await QueueRestore.RemoveRowsAsync(
            queue, keys, new[] { preExistingB }, hashes => QueueItemPersistence.RemoveManyAsync(connection, hashes), gate);
        Assert.AreEqual(1, removed);
        QueueConversionRollback.OnRowsRemovedFromQueue(entries, new[] { preExistingB });
        CollectionAssert.AreEqual(new[] { originalA }, queue.ToArray());

        // 4. Redo A (no pre-existing B to displace), then Undo A again -> B must NOT be resurrected!
        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { created }, queue.ToArray());

        Assert.IsTrue((await ToggleAsync(queue, keys, entry, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { originalA }, queue.ToArray());
        CollectionAssert.AreEqual(new[] { "qb-1" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public async Task UndoingAllEntriesInDefaultOrderPreservesDisplacedPreExistingTrackViaHandoffTransfer()
    {
        var orig1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
        var orig2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
        var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
        var queue = new ObservableCollection<QueueObject> { orig1, orig2, preExistingB };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        // Default single-threaded order: orig1 displaces preExistingB, then orig2 merges into created1.
        var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig1, created1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, orig1, created1, (0, 0), false, displacedRows: rep1.DisplacedRows);

        var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig2, created2, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, orig2, created2, (1, 0), true, initialRetainedRow: created1, displacedRows: rep2.DisplacedRows);
        var entries = new[] { entry1, entry2 };

        // Undo entry1 hands off sp-target to created2 (counter 2 < 5) and must transfer preExistingB to entry2.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { orig1, created2 }, queue.ToArray());

        // Undo entry2 must now restore preExistingB so full Undo loses zero tracks.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { orig1, orig2, preExistingB }, queue.ToArray());
        CollectionAssert.AreEqual(
            new[] { "Original 1", "Original 2", "Pre-existing B" },
            (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Title).ToArray());
    }

    [TestMethod]
    public async Task DeletingLiveConvertedRowPreventsHandoffResurrectionOnLaterSiblingUndoRedo()
    {
        var orig1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
        var orig2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
        var other = Row(SourceIds.Deezer, "dz-1", "Other Track", counter: 3);
        var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
        var queue = new ObservableCollection<QueueObject> { orig1, orig2, other, preExistingB };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);

        var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig1, created1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, orig1, created1, (0, 0), false, displacedRows: rep1.DisplacedRows);

        var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig2, created2, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, orig2, created2, (1, 0), true, initialRetainedRow: created1, displacedRows: rep2.DisplacedRows);
        var entries = new[] { entry1, entry2 };

        // User deletes live converted row created1 from the queue.
        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { created1 }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        QueueConversionRollback.OnRowsRemovedFromQueue(entries, new[] { created1 });
        CollectionAssert.AreEqual(new[] { other }, queue.ToArray());

        // Undo -> Redo -> Undo on sibling entry2 must NEVER resurrect deleted created1 or preExistingB.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { orig2, other }, queue.ToArray());
        CollectionAssert.AreEqual(new[] { "qb-2", "dz-1" }, (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public async Task ParallelConversionAndUndoRedoUndoPreserveDisplacedPreExistingTrack()
    {
        // Case 1: Parallel completion where worker 2 displaces preExistingB first, then worker 1 displaces created2.
        {
            var orig1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
            var orig2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
            var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
            var queue = new ObservableCollection<QueueObject> { orig1, orig2, preExistingB };
            var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            using var gate = new SemaphoreSlim(1, 1);
            await using var connection = await CreateDatabaseAsync(queue);

            var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
            var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig2, created2, PersistBatchTo(connection), gate);
            Assert.IsNotNull(rep2);
            var entry2 = new ConversionResultEntry(StatusLevel.Success, orig2, created2, (1, 0), false, displacedRows: rep2.DisplacedRows);

            var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
            var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig1, created1, PersistBatchTo(connection), gate);
            Assert.IsNotNull(rep1);
            var entry1 = new ConversionResultEntry(StatusLevel.Success, orig1, created1, (0, 0), false, displacedRows: rep1.DisplacedRows);
            var entries = new[] { entry1, entry2 };

            // Undo entry2 (Insert) must transfer preExistingB to live owner entry1; Undo entry1 must restore preExistingB.
            Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded);
            Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded);
            CollectionAssert.AreEqual(new[] { orig1, orig2, preExistingB }, queue.ToArray());
            CollectionAssert.AreEqual(
                new[] { "Original 1", "Original 2", "Pre-existing B" },
                (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Title).ToArray());
        }

        // Case 2: Single-threaded conversion -> Undo entry1 -> Redo entry1 -> Undo entry2 -> Undo entry1.
        {
            var orig1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
            var orig2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
            var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
            var queue = new ObservableCollection<QueueObject> { orig1, orig2, preExistingB };
            var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            using var gate = new SemaphoreSlim(1, 1);
            await using var connection = await CreateDatabaseAsync(queue);

            var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
            var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig1, created1, PersistBatchTo(connection), gate);
            Assert.IsNotNull(rep1);
            var entry1 = new ConversionResultEntry(StatusLevel.Success, orig1, created1, (0, 0), false, displacedRows: rep1.DisplacedRows);

            var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
            var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig2, created2, PersistBatchTo(connection), gate);
            Assert.IsNotNull(rep2);
            var entry2 = new ConversionResultEntry(StatusLevel.Success, orig2, created2, (1, 0), true, initialRetainedRow: created1, displacedRows: rep2.DisplacedRows);
            var entries = new[] { entry1, entry2 };

            Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded); // hands off to created2 + transfers preExistingB to entry2
            Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded); // Redo entry1 displaces created2 + inherits preExistingB
            Assert.IsTrue((await ToggleAsync(queue, keys, entry2, entries, connection, gate)).Succeeded); // Undo entry2
            Assert.IsTrue((await ToggleAsync(queue, keys, entry1, entries, connection, gate)).Succeeded); // Undo entry1 restores preExistingB
            CollectionAssert.AreEqual(new[] { orig1, orig2, preExistingB }, queue.ToArray());
            CollectionAssert.AreEqual(
                new[] { "Original 1", "Original 2", "Pre-existing B" },
                (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Title).ToArray());
        }
    }

    [TestMethod]
    public async Task ConversionHistoryAccumulatesDisjointRunsOrdersByLiveQueueAndSupersedesRetriesAndChains()
    {
        var q1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz One", counter: 1);
        var d1 = Row(SourceIds.Deezer, "dz-1", "Deezer One", counter: 2);
        var q2 = Row(SourceIds.Qobuz, "qb-2", "Qobuz Fail", counter: 3);
        var queue = new ObservableCollection<QueueObject> { q1, d1, q2 };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        // Run 1: Qobuz -> YouTube (q1 succeeds, q2 fails; d1 untouched).
        history.BeginRun();
        var yt1 = Row(SourceIds.YouTube, "yt-1", "YouTube One", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q1, yt1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        yt1.ConversionStatus = QueueConversionStatus.Success;
        var entry1 = new ConversionResultEntry(StatusLevel.Success, q1, yt1, (0, 0), false, displacedRows: rep1.DisplacedRows);
        history.Record(q1, entry1, liveRow: yt1);

        q2.ConversionStatus = QueueConversionStatus.Error;
        history.Record(q2, new ConversionResultEntry(StatusLevel.Error, q2, (2, 0)), liveRow: q2);

        // Run 2: Deezer -> Spotify (d1 succeeds; Run 1's yt1 and q2 stay in history).
        history.BeginRun();
        var sp1 = Row(SourceIds.Spotify, "sp-1", "Spotify One", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, d1, sp1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        sp1.ConversionStatus = QueueConversionStatus.Success;
        var entry2 = new ConversionResultEntry(StatusLevel.Success, d1, sp1, (1, 0), false, displacedRows: rep2.DisplacedRows);
        history.Record(d1, entry2, liveRow: sp1);

        // Both runs appear together in exact live queue order.
        var successes = history.GetOrdered(queue, StatusLevel.Success);
        CollectionAssert.AreEqual(new[] { "YouTube One", "Spotify One" }, successes.Select(e => e.Item.Title).ToArray());
        var errors = history.GetOrdered(queue, StatusLevel.Error);
        CollectionAssert.AreEqual(new[] { "Qobuz Fail" }, errors.Select(e => e.Item.Title).ToArray());

        // Run 3: Retry q2 -> Tidal (replaces Error) and chain yt1 -> Tidal (replaces Qobuz->YouTube with YouTube->Tidal).
        history.BeginRun();
        var td2 = Row(SourceIds.Tidal, "td-2", "Tidal Two", counter: 3);
        var rep3 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q2, td2, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep3);
        td2.ConversionStatus = QueueConversionStatus.Success;
        var entry3 = new ConversionResultEntry(StatusLevel.Success, q2, td2, (2, 0), false, displacedRows: rep3.DisplacedRows);
        history.Record(q2, entry3, liveRow: td2);

        var td1 = Row(SourceIds.Tidal, "td-1", "Tidal One", counter: 1);
        var rep4 = await QueueTrackReplacement.ReplaceAsync(queue, keys, yt1, td1, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep4);
        td1.ConversionStatus = QueueConversionStatus.Warning;
        var entry4 = new ConversionResultEntry(StatusLevel.Warning, yt1, td1, (0, 0), false, displacedRows: rep4.DisplacedRows);
        history.Record(yt1, entry4, liveRow: td1);

        Assert.AreEqual(0, history.GetOrdered(queue, StatusLevel.Error).Count, "Retried failure must be replaced, not duplicated.");
        CollectionAssert.AreEqual(new[] { "Spotify One", "Tidal Two" }, history.GetOrdered(queue, StatusLevel.Success).Select(e => e.Item.Title).ToArray());
        CollectionAssert.AreEqual(new[] { "Tidal One" }, history.GetOrdered(queue, StatusLevel.Warning).Select(e => e.Item.Title).ToArray());

        // Undo entry4 keeps it available for Redo until the next run starts, then BeginRun drops already-undone entries.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry4, history.Values, connection, gate)).Succeeded);
        Assert.IsTrue(history.Contains(entry4));
        history.BeginRun();
        Assert.IsFalse(history.Contains(entry4), "Already-undone entry must drop when a new run begins.");
        Assert.AreEqual(2, history.Values.Count);

        // Removing badged rows from the queue drops their entries and empties history once no badged rows remain.
        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { sp1, td2 }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        history.OnRowsRemoved(new[] { sp1, td2 });
        Assert.IsTrue(history.IsEmpty, "Removing all badged rows must empty conversion history even while unconverted rows remain.");
        CollectionAssert.AreEqual(new[] { yt1 }, queue.ToArray());
    }

    [TestMethod]
    public async Task ConversionHistoryHandlesCrossRunDisplacementAndAlbumDownloadSplit()
    {
        var t1 = Row(SourceIds.Tidal, "td-1", "Tidal Early", counter: 1);
        var q1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz Late", counter: 5);
        var qAlb = new QueueObject(new AlbumSearchObject { Source = SourceIds.Qobuz, Id = "alb-1", Title = "Qobuz Album", TracksCount = 2, QueueCounter = 6 });
        var queue = new ObservableCollection<QueueObject> { t1, q1, qAlb };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        // Run 1: q1 -> dz-shared (c=5) and qAlb -> dAlb (c=6).
        history.BeginRun();
        var dLate = Row(SourceIds.Deezer, "dz-shared", "Deezer Late", counter: 5);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q1, dLate, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, q1, dLate, (1, 0), false, displacedRows: rep1.DisplacedRows);
        history.Record(q1, entry1, liveRow: dLate);

        var dAlb = new QueueObject(new AlbumSearchObject { Source = SourceIds.Deezer, Id = "dz-alb", Title = "Deezer Album", TracksCount = 2, QueueCounter = 6 });
        var repAlb = await QueueTrackReplacement.ReplaceAsync(queue, keys, qAlb, dAlb, PersistBatchTo(connection), gate);
        Assert.IsNotNull(repAlb);
        var entryAlb = new ConversionResultEntry(StatusLevel.Success, qAlb, dAlb, (2, 0), false, displacedRows: repAlb.DisplacedRows);
        history.Record(qAlb, entryAlb, liveRow: dAlb);

        // Run 2: t1 (c=1) -> dz-shared displaces Run 1's dLate (c=5), and dAlb splits into 2 downloaded tracks.
        history.BeginRun();
        var dEarly = Row(SourceIds.Deezer, "dz-shared", "Deezer Early", counter: 1);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, t1, dEarly, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, t1, dEarly, (0, 0), false, displacedRows: rep2.DisplacedRows);
        history.Record(t1, entry2, liveRow: dEarly);

        var local1 = Row(SourceIds.Local, "C:\\music\\t1.flac", "Track 1", counter: 6);
        var failed2 = Row(SourceIds.Deezer, "dz-trk2", "Track 2", counter: 7);
        var accepted = await QueueAlbumExpansion.ApplyReplacementAsync(
            queue, keys, dAlb, new[] { local1, failed2 },
            (albumHash, pos, shift, rows) => QueueItemPersistence.ReplaceAlbumAsync(connection, albumHash, pos, shift, rows),
            gate);
        Assert.IsNotNull(accepted);
        history.RecordAlbumDownload(dAlb, new (ConversionResultEntry, QueueObject?)[]
        {
            (new ConversionResultEntry(StatusLevel.Success, local1, (2, 0)), local1),
            (new ConversionResultEntry(StatusLevel.Error, failed2, (2, 1)), failed2),
        });

        Assert.IsFalse(history.Contains(entryAlb), "Album conversion entry must be superseded when the album downloads into tracks.");
        CollectionAssert.AreEqual(new[] { "Track 2" }, history.GetOrdered(queue, StatusLevel.Error).Select(e => e.Item.Title).ToArray());

        // Cross-run displaced entry sorts next to the live target row by key rather than falling after later tracks.
        var orderedBeforeUndo = history.GetOrdered(queue, StatusLevel.Success);
        CollectionAssert.AreEqual(new[] { "Deezer Early", "Deezer Late", "Track 1" }, orderedBeforeUndo.Select(e => e.Item.Title).ToArray());

        // Cross-run Undo: Undo entry2 hands off dz-shared back to Run 1's dLate; Undo entry1 restores q1.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, history.Values, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { t1, dLate, local1, failed2 }, queue.ToArray());
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, history.Values, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { t1, q1, local1, failed2 }, queue.ToArray());

        // Deleting local1 removes only local1 from history while keeping failed2.
        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { local1 }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        history.OnRowsRemoved(new[] { local1 });
        CollectionAssert.AreEqual(new[] { "Track 2" }, history.GetOrdered(queue, StatusLevel.Error).Select(e => e.Item.Title).ToArray());
        Assert.IsFalse(history.Values.Any(e => ReferenceEquals(e.Item, local1)));
    }

    [TestMethod]
    public async Task DroppingRolledBackDisplacedEntryNeverResurrectsItsAfterRowAndPreservesPreExistingTrack()
    {
        // Queue: [T1 (c=1), Q1 (c=5), D1_pre (c=10), Other (c=20)].
        var t1 = Row(SourceIds.Tidal, "td-1", "Tidal Early", counter: 1);
        var q1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz Late", counter: 5);
        var d1Pre = Row(SourceIds.Deezer, "dz-1", "Pre-existing Deezer", counter: 10);
        var other = Row(SourceIds.Qobuz, "qb-other", "Other Track", counter: 20);
        var queue = new ObservableCollection<QueueObject> { t1, q1, d1Pre, other };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        // Run 1: Q1 -> D1_late (c=5), displacing D1_pre (c=10).
        history.BeginRun();
        var d1Late = Row(SourceIds.Deezer, "dz-1", "Deezer Late", counter: 5);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q1, d1Late, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep1);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, q1, d1Late, (1, 0), false, displacedRows: rep1.DisplacedRows);
        history.Record(q1, entry1, liveRow: d1Late);

        // Run 2: T1 -> D1_early (c=1), displacing D1_late (c=5).
        history.BeginRun();
        var d1Early = Row(SourceIds.Deezer, "dz-1", "Deezer Early", counter: 1);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, t1, d1Early, PersistBatchTo(connection), gate);
        Assert.IsNotNull(rep2);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, t1, d1Early, (0, 0), false, displacedRows: rep2.DisplacedRows);
        history.Record(t1, entry2, liveRow: d1Early);

        // Undo entry1 (transfers D1_pre to entry2 and purges D1_late from entry2.ActiveDisplacedRows), then BeginRun drops entry1.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, history.Values, connection, gate)).Succeeded);
        history.BeginRun();
        Assert.IsFalse(history.Contains(entry1));

        // Undo entry2 must restore T1 AND D1_pre (never resurrecting already-undone D1_late!).
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, history.Values, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { t1, q1, d1Pre, other }, queue.ToArray());
        CollectionAssert.AreEqual(
            new[] { "Tidal Early", "Qobuz Late", "Pre-existing Deezer", "Other Track" },
            (await LoadOrderedFromDatabaseAsync(connection)).Select(s => s.Title).ToArray());
    }

    [TestMethod]
    public async Task DeletingOrChainingLiveTargetRemovesDisplacedAndPostHandoffSiblingsWithoutOrphans()
    {
        var t1 = Row(SourceIds.Tidal, "td-1", "Tidal 1", counter: 1);
        var q1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz 1", counter: 5);
        var bystander = Row(SourceIds.Spotify, "sp-keep", "Bystander", counter: 10);
        var queue = new ObservableCollection<QueueObject> { t1, q1, bystander };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        // Run 1: q1 -> d1Late (c=5); Run 2: t1 -> d1Early (c=1, displaces d1Late).
        history.BeginRun();
        var d1Late = Row(SourceIds.Deezer, "dz-1", "Deezer Late", counter: 5);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q1, d1Late, PersistBatchTo(connection), gate);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, q1, d1Late, (1, 0), false, displacedRows: rep1!.DisplacedRows);
        history.Record(q1, entry1, liveRow: d1Late);

        history.BeginRun();
        var d1Early = Row(SourceIds.Deezer, "dz-1", "Deezer Early", counter: 1);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, t1, d1Early, PersistBatchTo(connection), gate);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, t1, d1Early, (0, 0), false, displacedRows: rep2!.DisplacedRows);
        history.Record(t1, entry2, liveRow: d1Early);

        // Deleting d1Early must remove BOTH entry2 and displaced sibling entry1 so history empties cleanly.
        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { d1Early }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        history.OnRowsRemoved(new[] { d1Early });
        Assert.IsTrue(history.IsEmpty, "Deleting the live target must not leave displaced sibling entries orphaned.");

        // Chaining a live target with a displaced sibling AND a 3-way post-handoff sibling removes all siblings cleanly.
        var r1 = Row(SourceIds.Qobuz, "qb-c1", "Q1", counter: 1);
        var r2 = Row(SourceIds.Qobuz, "qb-c2", "Q2", counter: 2);
        var r3 = Row(SourceIds.Qobuz, "qb-c3", "Q3", counter: 3);
        var queue2 = new ObservableCollection<QueueObject> { r1, r2, r3 };
        var keys2 = queue2.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        await using var conn2 = await CreateDatabaseAsync(queue2);
        var history2 = new QueueConversionHistory();

        var c1 = Row(SourceIds.Deezer, "dz-chain", "D1", counter: 1);
        var p1 = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, r1, c1, PersistBatchTo(conn2), gate);
        var e1 = new ConversionResultEntry(StatusLevel.Success, r1, c1, (0, 0), false, displacedRows: p1!.DisplacedRows);
        history2.Record(r1, e1, liveRow: c1);

        var c2 = Row(SourceIds.Deezer, "dz-chain", "D2", counter: 2);
        var p2 = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, r2, c2, PersistBatchTo(conn2), gate);
        var e2 = new ConversionResultEntry(StatusLevel.Success, r2, c2, (1, 0), true, initialRetainedRow: c1, displacedRows: p2!.DisplacedRows);
        history2.Record(r2, e2, liveRow: null);

        var c3 = Row(SourceIds.Deezer, "dz-chain", "D3", counter: 3);
        var p3 = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, r3, c3, PersistBatchTo(conn2), gate);
        var e3 = new ConversionResultEntry(StatusLevel.Success, r3, c3, (2, 0), true, initialRetainedRow: c1, displacedRows: p3!.DisplacedRows);
        history2.Record(r3, e3, liveRow: null);

        // Undo e1 hands off dz-chain to c2 (e3 still has InitialRetainedRow == c1 != c2). Chaining c2 -> Spotify drops e2 AND e3.
        Assert.IsTrue((await ToggleAsync(queue2, keys2, e1, history2.Values, conn2, gate)).Succeeded);
        history2.BeginRun(queue2); // drops rolled-back e1
        var spFinal = Row(SourceIds.Spotify, "sp-final", "Spotify Final", counter: 2);
        var pChain = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, c2, spFinal, PersistBatchTo(conn2), gate);
        var eChain = new ConversionResultEntry(StatusLevel.Success, c2, spFinal, (1, 0), false, displacedRows: pChain!.DisplacedRows);
        history2.Record(c2, eChain, liveRow: spFinal);
        CollectionAssert.AreEqual(new[] { eChain }, history2.Values.ToArray(), "Chaining post-handoff target must drop all remaining siblings.");

        // Fixture indexer overwrites existing order even when Item is a QueueObject.
        history[(0, 0)] = new ConversionResultEntry(StatusLevel.Success, bystander, (0, 0));
        history[(0, 0)] = new ConversionResultEntry(StatusLevel.Warning, bystander, (0, 0));
        Assert.AreEqual(1, history.Values.Count);
        Assert.AreEqual(StatusLevel.Warning, history.Values[0].Level);
    }

    [TestMethod]
    public async Task RedoSucceedsAfterDonorThatTransferredDisplacedRowIsDroppedByBeginRun()
    {
        var orig1 = Row(SourceIds.Qobuz, "qb-1", "Original 1", counter: 1);
        var orig2 = Row(SourceIds.Qobuz, "qb-2", "Original 2", counter: 2);
        var preExistingB = Row(SourceIds.Spotify, "sp-target", "Pre-existing B", counter: 5);
        var queue = new ObservableCollection<QueueObject> { orig1, orig2, preExistingB };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        var created1 = Row(SourceIds.Spotify, "sp-target", "Converted 1", counter: 1);
        var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig1, created1, PersistBatchTo(connection), gate);
        var entry1 = new ConversionResultEntry(StatusLevel.Success, orig1, created1, (0, 0), false, displacedRows: rep1!.DisplacedRows);
        history.Record(orig1, entry1, liveRow: created1);

        var created2 = Row(SourceIds.Spotify, "sp-target", "Converted 2", counter: 2);
        var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, orig2, created2, PersistBatchTo(connection), gate);
        var entry2 = new ConversionResultEntry(StatusLevel.Success, orig2, created2, (1, 0), true, initialRetainedRow: created1, displacedRows: rep2!.DisplacedRows);
        history.Record(orig2, entry2, liveRow: null);

        // Undo entry1 transfers preExistingB to entry2, then BeginRun drops rolled-back entry1.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry1, history.Values, connection, gate)).Succeeded);
        history.BeginRun(queue);
        Assert.IsFalse(history.Contains(entry1));

        // Undo entry2 restores preExistingB; immediate Redo on entry2 must still recognize preExistingB as a known displaced row.
        Assert.IsTrue((await ToggleAsync(queue, keys, entry2, history.Values, connection, gate)).Succeeded);
        CollectionAssert.AreEqual(new[] { orig1, orig2, preExistingB }, queue.ToArray());

        var redo = await ToggleAsync(queue, keys, entry2, history.Values, connection, gate);
        Assert.IsTrue(redo.Succeeded, redo.ErrorMessage);
        CollectionAssert.AreEqual(new[] { orig1, created2 }, queue.ToArray());
    }

    [TestMethod]
    public async Task DisplacedAndSharedNonRollbackEntriesCleanUpOnDeleteChainFailedRetryAndRollback()
    {
        var sp1 = Row(SourceIds.Spotify, "sp-1", "Spotify 1", counter: 1);
        var qbFail = Row(SourceIds.Qobuz, "qb-1", "Failed Qobuz", counter: 5);
        var qAlb = new QueueObject(new AlbumSearchObject { Source = SourceIds.Qobuz, Id = "alb-1", Title = "Album", TracksCount = 1, QueueCounter = 6 });
        var bystander = Row(SourceIds.Tidal, "td-keep", "Bystander", counter: 10);
        var queue = new ObservableCollection<QueueObject> { sp1, qbFail, qAlb, bystander };
        var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
        using var gate = new SemaphoreSlim(1, 1);
        await using var connection = await CreateDatabaseAsync(queue);
        var history = new QueueConversionHistory();

        // Run 1: qbFail records an Error (!CanRollback).
        qbFail.ConversionStatus = QueueConversionStatus.Error;
        history.Record(qbFail, new ConversionResultEntry(StatusLevel.Error, qbFail, (1, 0)), liveRow: qbFail);

        // Run 2: sp1 converts to qb-1, displacing qbFail; album downloads and skips duplicate qb-1 tracking qbNew.
        var qbNew = Row(SourceIds.Qobuz, "qb-1", "Converted Qobuz", counter: 1);
        var rep = await QueueTrackReplacement.ReplaceAsync(queue, keys, sp1, qbNew, PersistBatchTo(connection), gate);
        var entrySp = new ConversionResultEntry(StatusLevel.Success, sp1, qbNew, (0, 0), false, displacedRows: rep!.DisplacedRows);
        history.Record(sp1, entrySp, liveRow: qbNew);

        var skippedDup = Row(SourceIds.Qobuz, "qb-1", "Skipped Album Track", counter: 6);
        var accepted = await QueueAlbumExpansion.ApplyReplacementAsync(
            queue, keys, qAlb, new[] { skippedDup },
            (albumHash, pos, shift, rows) => QueueItemPersistence.ReplaceAlbumAsync(connection, albumHash, pos, shift, rows),
            gate);
        Assert.IsNotNull(accepted);
        Assert.AreEqual(0, accepted.Length);
        history.RecordAlbumDownload(qAlb, new (ConversionResultEntry, QueueObject?)[]
        {
            (new ConversionResultEntry(StatusLevel.Error, skippedDup, (2, 0)), qbNew),
        });

        // Undo entrySp restores sp1 and qbFail (removing qbNew); OnRollbackToggled must prune skippedDup while keeping qbFail.
        Assert.IsTrue((await ToggleAsync(queue, keys, entrySp, history.Values, connection, gate)).Succeeded);
        Assert.IsTrue(history.OnRollbackToggled(queue), "Skipped album track tracking rolled-back qbNew must be pruned.");
        Assert.IsFalse(history.Values.Any(e => ReferenceEquals(e.Item, skippedDup)));
        Assert.IsTrue(history.Values.Any(e => ReferenceEquals(e.Item, qbFail)));

        // Redo entrySp displaces qbFail again; failed retry on qbNew must supersede displaced qbFail (no ghost Error duplicate).
        Assert.IsTrue((await ToggleAsync(queue, keys, entrySp, history.Values, connection, gate)).Succeeded);
        qbNew.ConversionStatus = QueueConversionStatus.Error;
        history.Record(qbNew, new ConversionResultEntry(StatusLevel.Error, qbNew, (0, 0)), liveRow: qbNew);
        Assert.AreEqual(1, history.GetOrdered(queue, StatusLevel.Error).Count, "Failed retry on qbNew must supersede displaced qbFail.");
        Assert.AreSame(qbNew, history.GetOrdered(queue, StatusLevel.Error)[0].Item);

        // Chaining qbNew -> tdNew replaces Error(qbNew); then deleting tdNew empties history cleanly.
        var tdNew = Row(SourceIds.Tidal, "td-new", "Chained Tidal", counter: 1);
        var chainRep = await QueueTrackReplacement.ReplaceAsync(queue, keys, qbNew, tdNew, PersistBatchTo(connection), gate);
        var entryChain = new ConversionResultEntry(StatusLevel.Success, qbNew, tdNew, (0, 0), false, displacedRows: chainRep!.DisplacedRows);
        history.Record(qbNew, entryChain, liveRow: tdNew);
        Assert.AreEqual(0, history.GetOrdered(queue, StatusLevel.Error).Count);
        Assert.AreEqual(1, history.GetOrdered(queue, StatusLevel.Success).Count);

        await QueueRestore.RemoveRowsAsync(queue, keys, new[] { tdNew }, h => QueueItemPersistence.RemoveManyAsync(connection, h), gate);
        history.OnRowsRemoved(new[] { tdNew });
        Assert.IsTrue(history.IsEmpty);
    }

    [TestMethod]
    public async Task KnownDisplacedRowsPreserveRedoAcrossDirectRedoDisplacementPreExistingHandoffAndFailedRetry()
    {
        // Case 1: Direct displacement during Redo -> BeginRun drops rolled-back sibling -> Undo -> Redo succeeds.
        {
            var a = Row(SourceIds.Qobuz, "qb-a", "Track A", counter: 1);
            var b = Row(SourceIds.Qobuz, "qb-b", "Track B", counter: 5);
            var pre = Row(SourceIds.Deezer, "dz-1", "Pre-existing", counter: 10);
            var queue = new ObservableCollection<QueueObject> { a, b, pre };
            var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            using var gate = new SemaphoreSlim(1, 1);
            await using var connection = await CreateDatabaseAsync(queue);
            var history = new QueueConversionHistory();

            var dB = Row(SourceIds.Deezer, "dz-1", "Deezer B", counter: 5);
            var repB = await QueueTrackReplacement.ReplaceAsync(queue, keys, b, dB, PersistBatchTo(connection), gate);
            var entryB = new ConversionResultEntry(StatusLevel.Success, b, dB, (1, 0), false, displacedRows: repB!.DisplacedRows);
            history.Record(b, entryB, liveRow: dB);

            var dA = Row(SourceIds.Deezer, "dz-1", "Deezer A", counter: 1);
            var repA = await QueueTrackReplacement.ReplaceAsync(queue, keys, a, dA, PersistBatchTo(connection), gate);
            var entryA = new ConversionResultEntry(StatusLevel.Success, a, dA, (0, 0), false, displacedRows: repA!.DisplacedRows);
            history.Record(a, entryA, liveRow: dA);

            Assert.IsTrue((await ToggleAsync(queue, keys, entryA, history.Values, connection, gate)).Succeeded); // hands off dB
            Assert.IsTrue((await ToggleAsync(queue, keys, entryB, history.Values, connection, gate)).Succeeded); // hands off pre
            Assert.IsTrue((await ToggleAsync(queue, keys, entryA, history.Values, connection, gate)).Succeeded); // Redo entryA directly displaces pre
            history.BeginRun(queue); // drops rolled-back entryB
            Assert.IsFalse(history.Contains(entryB));

            Assert.IsTrue((await ToggleAsync(queue, keys, entryA, history.Values, connection, gate)).Succeeded); // Undo restores a and pre
            var redoA = await ToggleAsync(queue, keys, entryA, history.Values, connection, gate);
            Assert.IsTrue(redoA.Succeeded, redoA.ErrorMessage);
        }

        // Case 2: Handoff to pre-existing row with surviving merged sibling -> BeginRun drops donor -> Undo -> Redo succeeds.
        {
            var a = Row(SourceIds.Qobuz, "qb-a", "Track A", counter: 1);
            var pre = Row(SourceIds.Deezer, "dz-1", "Pre-existing", counter: 2);
            var b = Row(SourceIds.Qobuz, "qb-b", "Track B", counter: 5);
            var queue = new ObservableCollection<QueueObject> { a, pre, b };
            var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            using var gate = new SemaphoreSlim(1, 1);
            await using var connection = await CreateDatabaseAsync(queue);
            var history = new QueueConversionHistory();

            var dA = Row(SourceIds.Deezer, "dz-1", "Deezer A", counter: 1);
            var repA = await QueueTrackReplacement.ReplaceAsync(queue, keys, a, dA, PersistBatchTo(connection), gate);
            var entryA = new ConversionResultEntry(StatusLevel.Success, a, dA, (0, 0), false, displacedRows: repA!.DisplacedRows);
            history.Record(a, entryA, liveRow: dA);

            var dB = Row(SourceIds.Deezer, "dz-1", "Deezer B", counter: 5);
            var repB = await QueueTrackReplacement.ReplaceAsync(queue, keys, b, dB, PersistBatchTo(connection), gate);
            var entryB = new ConversionResultEntry(StatusLevel.Success, b, dB, (2, 0), true, initialRetainedRow: dA, displacedRows: repB!.DisplacedRows);
            history.Record(b, entryB, liveRow: null);

            Assert.IsTrue((await ToggleAsync(queue, keys, entryA, history.Values, connection, gate)).Succeeded); // hands off pre (c=2 < c=5)
            history.BeginRun(queue); // drops rolled-back entryA
            Assert.IsTrue((await ToggleAsync(queue, keys, entryB, history.Values, connection, gate)).Succeeded); // Undo entryB inserts b
            var redoB = await ToggleAsync(queue, keys, entryB, history.Values, connection, gate);
            Assert.IsTrue(redoB.Succeeded, redoB.ErrorMessage);
            // Undo entryB BEFORE Undo entryA (hands off pre to queue while entryB is already rolled back), then delete A -> Redo entryB must still succeed.
            var a2 = Row(SourceIds.Qobuz, "qb-a2", "Track A2", counter: 1);
            var pre2 = Row(SourceIds.Deezer, "dz-2", "Pre-existing 2", counter: 2);
            var b2 = Row(SourceIds.Qobuz, "qb-b2", "Track B2", counter: 5);
            var queue2 = new ObservableCollection<QueueObject> { a2, pre2, b2 };
            var keys2 = queue2.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            await using var conn2 = await CreateDatabaseAsync(queue2);
            var history2 = new QueueConversionHistory();

            var dA2 = Row(SourceIds.Deezer, "dz-2", "Deezer A2", counter: 1);
            var repA2 = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, a2, dA2, PersistBatchTo(conn2), gate);
            var entryA2 = new ConversionResultEntry(StatusLevel.Success, a2, dA2, (0, 0), false, displacedRows: repA2!.DisplacedRows);
            history2.Record(a2, entryA2, liveRow: dA2);

            var dB2 = Row(SourceIds.Deezer, "dz-2", "Deezer B2", counter: 5);
            var repB2 = await QueueTrackReplacement.ReplaceAsync(queue2, keys2, b2, dB2, PersistBatchTo(conn2), gate);
            var entryB2 = new ConversionResultEntry(StatusLevel.Success, b2, dB2, (2, 0), true, initialRetainedRow: dA2, displacedRows: repB2!.DisplacedRows);
            history2.Record(b2, entryB2, liveRow: null);

            Assert.IsTrue((await ToggleAsync(queue2, keys2, entryB2, history2.Values, conn2, gate)).Succeeded); // entryB2 rolled back first
            Assert.IsTrue((await ToggleAsync(queue2, keys2, entryA2, history2.Values, conn2, gate)).Succeeded); // hands off pre2 while entryB2 is rolled back
            await QueueRestore.RemoveRowsAsync(queue2, keys2, new[] { a2 }, h => QueueItemPersistence.RemoveManyAsync(conn2, h), gate);
            history2.OnRowsRemoved(new[] { a2 }); // drops entryA2

            var redoB2 = await ToggleAsync(queue2, keys2, entryB2, history2.Values, conn2, gate);
            Assert.IsTrue(redoB2.Succeeded, redoB2.ErrorMessage); // merges into retained pre2
            Assert.IsTrue((await ToggleAsync(queue2, keys2, entryB2, history2.Values, conn2, gate)).Succeeded);
            var redoB2Again = await ToggleAsync(queue2, keys2, entryB2, history2.Values, conn2, gate);
            Assert.IsTrue(redoB2Again.Succeeded, redoB2Again.ErrorMessage);
        }

        // Case 3: Failed retry on live owner keeps displaced sibling redoable, and skipped album download deduplicates prior non-rollback error.
        {
            var t1 = Row(SourceIds.Tidal, "td-1", "Tidal Early", counter: 1);
            var q1 = Row(SourceIds.Qobuz, "qb-1", "Qobuz Late", counter: 5);
            var qAlb = new QueueObject(new AlbumSearchObject { Source = SourceIds.Qobuz, Id = "alb-2", Title = "Album 2", TracksCount = 1, QueueCounter = 8 });
            var queue = new ObservableCollection<QueueObject> { t1, q1, qAlb };
            var keys = queue.Select(QueueTrackReplacement.KeyOf).ToHashSet();
            using var gate = new SemaphoreSlim(1, 1);
            await using var connection = await CreateDatabaseAsync(queue);
            var history = new QueueConversionHistory();

            var dLate = Row(SourceIds.Deezer, "dz-1", "Deezer Late", counter: 5);
            var rep1 = await QueueTrackReplacement.ReplaceAsync(queue, keys, q1, dLate, PersistBatchTo(connection), gate);
            var entry1 = new ConversionResultEntry(StatusLevel.Success, q1, dLate, (1, 0), false, displacedRows: rep1!.DisplacedRows);
            history.Record(q1, entry1, liveRow: dLate);

            var dEarly = Row(SourceIds.Deezer, "dz-1", "Deezer Early", counter: 1);
            var rep2 = await QueueTrackReplacement.ReplaceAsync(queue, keys, t1, dEarly, PersistBatchTo(connection), gate);
            var entry2 = new ConversionResultEntry(StatusLevel.Success, t1, dEarly, (0, 0), false, displacedRows: rep2!.DisplacedRows);
            history.Record(t1, entry2, liveRow: dEarly);

            // Failed conversion of dEarly removes entry2 and keeps entry1 aware of dEarly.
            history.Record(dEarly, new ConversionResultEntry(StatusLevel.Error, dEarly, (0, 0)), liveRow: dEarly);
            Assert.IsTrue((await ToggleAsync(queue, keys, entry1, history.Values, connection, gate)).Succeeded);
            var redo1 = await ToggleAsync(queue, keys, entry1, history.Values, connection, gate);
            Assert.IsTrue(redo1.Succeeded, redo1.ErrorMessage);

            // Skipped duplicate album track tracking dEarly replaces prior Error(dEarly) without duplicating ErrorCount.
            var skippedAlbTrack = Row(SourceIds.Deezer, "dz-1", "Skipped Track", counter: 8);
            history.RecordAlbumDownload(qAlb, new (ConversionResultEntry, QueueObject?)[]
            {
                (new ConversionResultEntry(StatusLevel.Error, skippedAlbTrack, (2, 0)), dEarly),
            });
            Assert.AreEqual(1, history.GetOrdered(queue, StatusLevel.Error).Count);
        }
    }
}
