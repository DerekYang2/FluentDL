using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.ViewModels;

namespace FluentDL.Services;

/// <summary>
/// Thread-safe session ledger of the latest conversion or download status for every badged queue row.
/// Accumulates disjoint runs, replaces superseded entries on retry or chained conversion, removes entries
/// when the user deletes rows from the queue, and orders entries to match the live queue.
/// </summary>
internal sealed class QueueConversionHistory
{
    private sealed record Slot(QueueObject? TrackedRow, ConversionResultEntry Entry, long Sequence);

    private readonly object sync = new();
    private readonly List<Slot> slots = new();
    private long nextSequence;

    internal bool IsEmpty
    {
        get
        {
            lock (sync) return slots.Count == 0;
        }
    }

    internal IReadOnlyList<ConversionResultEntry> Values
    {
        get
        {
            lock (sync) return slots.Select(slot => slot.Entry).ToArray();
        }
    }

    internal bool Contains(ConversionResultEntry entry)
    {
        lock (sync) return slots.Any(slot => ReferenceEquals(slot.Entry, entry));
    }

    internal void Clear()
    {
        lock (sync) slots.Clear();
    }

    /// <summary>
    /// Prepares the ledger for a new conversion or download run by dropping already-undone entries from
    /// earlier runs (whose restored rows no longer carry a badge) while preserving active badged results.
    /// </summary>
    internal void BeginRun(IReadOnlyList<QueueObject>? liveQueue = null)
    {
        lock (sync)
        {
            RemoveSlotsLocked(slot => slot.Entry.IsRolledBack);
            if (liveQueue != null) PruneDetachedNonRollbackLocked(liveQueue);
        }
    }

    /// <summary>
    /// Prunes non-rollback entries whose tracked queue row left the live queue (for example, a skipped
    /// duplicate album track tracking a converted row that was just undone) and is not actively displaced.
    /// </summary>
    internal bool OnRollbackToggled(IReadOnlyList<QueueObject> liveQueue)
    {
        lock (sync) return PruneDetachedNonRollbackLocked(liveQueue);
    }

    /// <summary>
    /// Records the latest outcome for <paramref name="sourceRow"/>, replacing any earlier entry for that row.
    /// </summary>
    internal void Record(QueueObject? sourceRow, ConversionResultEntry entry, QueueObject? liveRow = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (sync)
        {
            if (sourceRow != null)
            {
                var replacedSourceLeftQueue = entry.CanRollback && ReferenceEquals(entry.BeforeItem, sourceRow);
                var sourceKey = QueueTrackReplacement.KeyOf(sourceRow);
                var removedRollbackOwner = !replacedSourceLeftQueue
                    && slots.Any(slot => slot.Entry.CanRollback && ReferenceEquals(slot.Entry.AfterQueueRow, sourceRow));
                RemoveSlotsLocked(slot => MatchesSourceRow(slot, sourceRow, sourceKey, removeMergedRetained: replacedSourceLeftQueue));
                if (replacedSourceLeftQueue && slots.Count > 0)
                {
                    QueueConversionRollback.OnRowsRemovedFromQueue(slots.Select(s => s.Entry), new[] { sourceRow });
                }
                else if (removedRollbackOwner)
                {
                    // sourceRow stayed live with a new non-rollback outcome (e.g. failed retry); keep surviving active
                    // siblings targeting sourceKey aware of sourceRow so Undo followed by Redo still recognizes it.
                    foreach (var surviving in slots)
                    {
                        var other = surviving.Entry;
                        if (!other.CanRollback || other.IsRolledBack || other.AfterRowRemovedByUser || other.AfterQueueRow == null)
                            continue;
                        if (QueueTrackReplacement.KeyOf(other.AfterQueueRow) == sourceKey
                            && !other.KnownDisplacedRows.Any(existing => ReferenceEquals(existing, sourceRow)))
                        {
                            other.KnownDisplacedRows.Add(sourceRow);
                        }
                    }
                }
            }

            var tracked = liveRow ?? InferTrackedRow(entry);
            slots.Add(new Slot(tracked, entry, ++nextSequence));
        }
    }

    /// <summary>
    /// Replaces any prior entry for <paramref name="albumRow"/> with the per-track entries produced by
    /// downloading the queued album into individual rows.
    /// </summary>
    internal void RecordAlbumDownload(
        QueueObject albumRow,
        IReadOnlyList<(ConversionResultEntry Entry, QueueObject? TrackedRow)> trackEntries)
    {
        ArgumentNullException.ThrowIfNull(albumRow);
        ArgumentNullException.ThrowIfNull(trackEntries);
        lock (sync)
        {
            var albumKey = QueueTrackReplacement.KeyOf(albumRow);
            RemoveSlotsLocked(slot => MatchesSourceRow(slot, albumRow, albumKey, removeMergedRetained: true));
            if (slots.Count > 0)
                QueueConversionRollback.OnRowsRemovedFromQueue(slots.Select(s => s.Entry), new[] { albumRow });

            var incomingTracked = new HashSet<QueueObject>(
                trackEntries.Select(t => t.TrackedRow).Where(r => r != null)!,
                ReferenceEqualityComparer.Instance);
            if (incomingTracked.Count > 0)
            {
                RemoveSlotsLocked(slot =>
                    !slot.Entry.CanRollback
                    && ((slot.TrackedRow != null && incomingTracked.Contains(slot.TrackedRow))
                        || (slot.Entry.Item is QueueObject itemRow && incomingTracked.Contains(itemRow))));
            }

            foreach (var (entry, trackedRow) in trackEntries)
                slots.Add(new Slot(trackedRow ?? entry.Item as QueueObject, entry, ++nextSequence));
        }
    }

    /// <summary>
    /// Reconciles rollback tracking and drops entries whose queue row was explicitly removed by the user.
    /// </summary>
    internal void OnRowsRemoved(IEnumerable<QueueObject> removedRows)
    {
        var removed = new HashSet<QueueObject>(removedRows, ReferenceEqualityComparer.Instance);
        if (removed.Count == 0) return;
        var removedKeys = removed.Select(QueueTrackReplacement.KeyOf).ToHashSet(StringComparer.Ordinal);
        lock (sync)
        {
            if (slots.Count == 0) return;
            QueueConversionRollback.OnRowsRemovedFromQueue(slots.Select(s => s.Entry), removed);
            RemoveSlotsLocked(slot => IsRemovedByUser(slot, removed, removedKeys));
        }
    }

    /// <summary>
    /// Returns entries filtered by <paramref name="level"/> ordered by their current position in
    /// <paramref name="liveQueue"/>, falling back to queue counter and recorded order for detached items.
    /// </summary>
    internal IReadOnlyList<ConversionResultEntry> GetOrdered(IReadOnlyList<QueueObject> liveQueue, StatusLevel? level = null)
    {
        var liveIndex = new Dictionary<QueueObject, int>(liveQueue.Count, ReferenceEqualityComparer.Instance);
        var liveIndexByKey = new Dictionary<string, int>(liveQueue.Count, StringComparer.Ordinal);
        for (var i = 0; i < liveQueue.Count; i++)
        {
            var row = liveQueue[i];
            liveIndex[row] = i;
            liveIndexByKey.TryAdd(QueueTrackReplacement.KeyOf(row), i);
        }

        Slot[] snapshot;
        lock (sync)
        {
            snapshot = level == null
                ? slots.ToArray()
                : slots.Where(slot => slot.Entry.Level == level.Value).ToArray();
        }

        return snapshot
            .OrderBy(slot => ResolveSortKey(slot, liveIndex, liveIndexByKey))
            .Select(slot => slot.Entry)
            .ToList();
    }

    /// <summary>Fixture compatibility indexer for direct synthetic summary population.</summary>
    internal ConversionResultEntry this[(int Queue, int Track) order]
    {
        set
        {
            lock (sync)
            {
                RemoveSlotsLocked(slot => slot.Entry.Order == order);
                slots.Add(new Slot(value.Item as QueueObject, value, ++nextSequence));
            }
        }
    }

    private bool PruneDetachedNonRollbackLocked(IReadOnlyList<QueueObject> liveQueue)
    {
        if (slots.Count == 0) return false;
        var liveSet = new HashSet<QueueObject>(liveQueue, ReferenceEqualityComparer.Instance);
        var activeDisplaced = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var slot in slots)
        {
            if (slot.Entry.IsRolledBack) continue;
            foreach (var displaced in slot.Entry.ActiveDisplacedRows)
                activeDisplaced.Add(displaced);
        }

        var before = slots.Count;
        RemoveSlotsLocked(slot =>
        {
            if (slot.Entry.CanRollback) return false;
            var row = slot.TrackedRow ?? slot.Entry.Item as QueueObject;
            return row != null && !liveSet.Contains(row) && !activeDisplaced.Contains(row);
        });
        return slots.Count != before;
    }

    private void RemoveSlotsLocked(Predicate<Slot> predicate)
    {
        List<QueueObject>? removedAfterRows = null;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            if (!predicate(slots[i])) continue;
            if (slots[i].Entry.AfterQueueRow is { } afterRow)
                (removedAfterRows ??= new List<QueueObject>()).Add(afterRow);
            slots.RemoveAt(i);
        }

        if (removedAfterRows == null || slots.Count == 0) return;
        var removedSet = new HashSet<QueueObject>(removedAfterRows, ReferenceEqualityComparer.Instance);
        foreach (var surviving in slots)
            surviving.Entry.ActiveDisplacedRows.RemoveAll(removedSet.Contains);
    }

    private static QueueObject? InferTrackedRow(ConversionResultEntry entry)
    {
        if (!entry.CanRollback) return entry.Item as QueueObject;
        return entry.InitialRetainedRow == null ? entry.AfterQueueRow : null;
    }

    private static bool MatchesSourceRow(Slot slot, QueueObject sourceRow, string sourceKey, bool removeMergedRetained)
    {
        var entry = slot.Entry;
        if (ReferenceEquals(slot.TrackedRow, sourceRow)
            || ReferenceEquals(entry.Item, sourceRow)
            || ReferenceEquals(entry.AfterQueueRow, sourceRow))
            return true;
        if (entry.IsRolledBack && ReferenceEquals(entry.BeforeItem, sourceRow))
            return true;
        if (!entry.CanRollback)
        {
            var tracked = slot.TrackedRow ?? entry.Item as QueueObject;
            if (tracked != null && QueueTrackReplacement.KeyOf(tracked) == sourceKey) return true;
            if (QueueTrackReplacement.KeyOf(entry.Item) == sourceKey) return true;
        }
        if (removeMergedRetained && !entry.IsRolledBack)
        {
            if (ReferenceEquals(entry.InitialRetainedRow, sourceRow)) return true;
            if (entry.AfterQueueRow != null && QueueTrackReplacement.KeyOf(entry.AfterQueueRow) == sourceKey) return true;
        }
        return false;
    }

    private static bool IsRemovedByUser(Slot slot, HashSet<QueueObject> removed, HashSet<string> removedKeys)
    {
        var entry = slot.Entry;
        if (!entry.CanRollback)
        {
            if ((slot.TrackedRow != null && (removed.Contains(slot.TrackedRow) || removedKeys.Contains(QueueTrackReplacement.KeyOf(slot.TrackedRow))))
                || (entry.Item is QueueObject itemRow && (removed.Contains(itemRow) || removedKeys.Contains(QueueTrackReplacement.KeyOf(itemRow)))))
                return true;
            return removedKeys.Contains(QueueTrackReplacement.KeyOf(entry.Item));
        }

        if (entry.IsRolledBack)
            return entry.BeforeItem != null && removed.Contains(entry.BeforeItem);

        return (entry.AfterQueueRow != null
                && (removed.Contains(entry.AfterQueueRow) || removedKeys.Contains(QueueTrackReplacement.KeyOf(entry.AfterQueueRow))))
            || (entry.InitialRetainedRow != null && removed.Contains(entry.InitialRetainedRow));
    }

    private static (int Bucket, int Primary, int Secondary, int OrderQueue, int OrderTrack, long Sequence) ResolveSortKey(
        Slot slot,
        Dictionary<QueueObject, int> liveIndex,
        Dictionary<string, int> liveIndexByKey)
    {
        var entry = slot.Entry;
        if (entry.IsRolledBack)
        {
            if (entry.BeforeItem != null && liveIndex.TryGetValue(entry.BeforeItem, out var restoredIdx))
                return (0, restoredIdx, 0, entry.Order.Queue, entry.Order.Track, slot.Sequence);
        }
        else
        {
            if (entry.AfterQueueRow != null && liveIndex.TryGetValue(entry.AfterQueueRow, out var afterIdx))
                return (0, afterIdx, 0, entry.Order.Queue, entry.Order.Track, slot.Sequence);
            if (slot.TrackedRow != null && liveIndex.TryGetValue(slot.TrackedRow, out var trackedIdx))
                return (0, trackedIdx, 0, entry.Order.Queue, entry.Order.Track, slot.Sequence);
            if (entry.Item is QueueObject itemRow && liveIndex.TryGetValue(itemRow, out var itemIdx))
                return (0, itemIdx, 0, entry.Order.Queue, entry.Order.Track, slot.Sequence);
            if (entry.InitialRetainedRow != null && liveIndex.TryGetValue(entry.InitialRetainedRow, out var retainedIdx))
                return (0, retainedIdx, 1, entry.Order.Queue, entry.Order.Track, slot.Sequence);
            if (entry.AfterQueueRow != null && liveIndexByKey.TryGetValue(QueueTrackReplacement.KeyOf(entry.AfterQueueRow), out var keyIdx))
                return (0, keyIdx, 1, entry.Order.Queue, entry.Order.Track, slot.Sequence);
            if (!entry.CanRollback && liveIndexByKey.TryGetValue(QueueTrackReplacement.KeyOf(entry.Item), out var itemKeyIdx))
                return (0, itemKeyIdx, 1, entry.Order.Queue, entry.Order.Track, slot.Sequence);
        }

        var fallbackCounter = entry.BeforeItem?.QueueCounter
            ?? entry.AfterQueueRow?.QueueCounter
            ?? slot.TrackedRow?.QueueCounter
            ?? (entry.Item as QueueObject)?.QueueCounter
            ?? int.MaxValue;
        return (1, fallbackCounter, 0, entry.Order.Queue, entry.Order.Track, slot.Sequence);
    }
}
