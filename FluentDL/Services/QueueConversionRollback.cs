using FluentDL.Helpers;
using FluentDL.ViewModels;

namespace FluentDL.Services;

/// <summary>
/// Collection-level planning and commit logic for rolling back or re-applying a Conversion Summary entry.
/// <see cref="Prepare"/> is read-only so callers can commit SQLite first and only apply the prepared plan to
/// memory after storage succeeds.
/// </summary>
internal static class QueueConversionRollback
{
    internal readonly record struct SnapshotItem(QueueObject Row, string Key, int? Counter);

    internal abstract record RollbackPlan(
        ConversionResultEntry Entry,
        bool TargetRolledBack,
        string? RemovedHash,
        IReadOnlyList<(string Hash, string Json)> Upserts,
        IReadOnlyList<SnapshotItem> ExpectedSnapshot)
    {
        internal sealed record NoOp(
            ConversionResultEntry Entry,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot,
            string FailureReason)
            : RollbackPlan(Entry, Entry.IsRolledBack, null, Array.Empty<(string, string)>(), ExpectedSnapshot);

        internal sealed record Insert(
            ConversionResultEntry Entry,
            QueueObject Row,
            int Counter,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, true, null, Upserts, ExpectedSnapshot);

        internal sealed record Replace(
            ConversionResultEntry Entry,
            bool TargetRolledBack,
            QueueTrackReplacement.PlanResult ReplacePlan,
            QueueObject ReplacementRow,
            int? ReplacementCounter,
            string? RemovedHash,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, TargetRolledBack, RemovedHash, Upserts, ExpectedSnapshot);

        internal sealed record ReplaceAndHandoff(
            ConversionResultEntry Entry,
            QueueTrackReplacement.PlanResult ReplacePlan,
            QueueObject ReplacementRow,
            int? ReplacementCounter,
            QueueObject HandoffRow,
            QueueConversionStatus HandoffStatus,
            int HandoffCounter,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, true, null, Upserts, ExpectedSnapshot);
    }

    /// <summary>
    /// Serializes planning, storage persistence, and memory commit under <paramref name="gate"/> so concurrent
    /// queue mutations cannot interleave and a storage failure leaves the live queue untouched.
    /// </summary>
    internal static async Task<(bool Succeeded, string? ErrorMessage)> ToggleAsync(
        IList<QueueObject> rows,
        ISet<string> keys,
        ConversionResultEntry entry,
        IReadOnlyList<ConversionResultEntry> allEntries,
        Func<string?, IReadOnlyList<(string Hash, string Json)>, Task> persistAsync,
        SemaphoreSlim gate,
        Func<bool>? isClosing = null,
        Func<bool>? isBulkAdding = null)
    {
        if ((isClosing?.Invoke() ?? false) || !entry.CanRollback)
            return (false, "This row cannot be rolled back.");
        if (isBulkAdding?.Invoke() ?? false)
            return (false, "Wait for tracks to finish being added to the queue.");
        if (!gate.Wait(0))
            return (false, "Another queue update is already in progress.");
        try
        {
            if (isClosing?.Invoke() ?? false) return (false, null);
            if (isBulkAdding?.Invoke() ?? false)
                return (false, "Wait for tracks to finish being added to the queue.");

            var plan = Prepare(rows, keys, entry, allEntries);
            if (plan is RollbackPlan.NoOp noOp)
                return (false, noOp.FailureReason);

            await persistAsync(plan.RemovedHash, plan.Upserts);
            if (isClosing?.Invoke() ?? false) return (false, null);

            return (Commit(rows, keys, plan, allEntries), null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Computes the storage write and exact memory mutation without mutating any state.</summary>
    internal static RollbackPlan Prepare(
        IList<QueueObject> rows,
        ISet<string> keys,
        ConversionResultEntry entry,
        IReadOnlyList<ConversionResultEntry>? allEntries = null)
    {
        var snapshot = CaptureSnapshot(rows);
        if (!entry.CanRollback || entry.BeforeItem is not { } before || entry.AfterQueueRow is not { } after)
            return new RollbackPlan.NoOp(entry, snapshot, "This row cannot be rolled back.");

        var entries = allEntries ?? new[] { entry };
        return entry.IsRolledBack
            ? PrepareRedo(rows, entry, before, after, entries, snapshot)
            : PrepareRollback(rows, keys, entry, before, after, entries, snapshot);
    }

    /// <summary>
    /// Applies a prepared <paramref name="plan"/> to the live queue after verifying the queue still matches
    /// the snapshot captured during <see cref="Prepare"/>.
    /// </summary>
    internal static bool Commit(
        IList<QueueObject> rows,
        ISet<string> keys,
        RollbackPlan plan,
        IReadOnlyList<ConversionResultEntry>? allEntries = null)
    {
        if (plan is RollbackPlan.NoOp) return false;
        if (plan.Entry.IsRolledBack == plan.TargetRolledBack || !MatchesSnapshot(rows, plan.ExpectedSnapshot))
            throw new InvalidOperationException("Queue changed while rollback was saving.");

        switch (plan)
        {
            case RollbackPlan.Insert insert:
                insert.Row.ConversionStatus = QueueConversionStatus.None;
                insert.Row.ResultString = null;
                insert.Row.QueueCounter = insert.Counter;
                keys.Add(QueueTrackReplacement.KeyOf(insert.Row));
                rows.Insert(InsertionIndex(rows, insert.Row), insert.Row);
                plan.Entry.IsRolledBack = true;
                break;

            case RollbackPlan.Replace replace:
                ApplyReplacement(rows, keys, replace.ReplacePlan, replace.ReplacementRow, replace.ReplacementCounter, replace.TargetRolledBack, replace.Entry);
                plan.Entry.IsRolledBack = replace.TargetRolledBack;
                break;

            case RollbackPlan.ReplaceAndHandoff handoff:
                ApplyReplacement(rows, keys, handoff.ReplacePlan, handoff.ReplacementRow, handoff.ReplacementCounter, targetRolledBack: true, handoff.Entry);
                handoff.HandoffRow.ConversionStatus = handoff.HandoffStatus;
                handoff.HandoffRow.QueueCounter = handoff.HandoffCounter;
                keys.Add(QueueTrackReplacement.KeyOf(handoff.HandoffRow));
                rows.Insert(InsertionIndex(rows, handoff.HandoffRow), handoff.HandoffRow);
                plan.Entry.IsRolledBack = true;
                break;

            default:
                throw new InvalidOperationException($"Unsupported rollback plan type: {plan.GetType().Name}");
        }

        SyncMergedFlags(rows, keys, allEntries ?? new[] { plan.Entry });
        return true;
    }

    /// <summary>Reconciles <see cref="ConversionResultEntry.MergedWithExisting"/> against the live queue in O(N).</summary>
    internal static void SyncMergedFlags(
        IList<QueueObject> rows,
        ISet<string> keys,
        IReadOnlyList<ConversionResultEntry> entries)
    {
        var liveRows = new HashSet<QueueObject>(rows, ReferenceEqualityComparer.Instance);
        foreach (var entry in entries)
        {
            if (!entry.CanRollback || entry.IsRolledBack || entry.AfterQueueRow is not { } after) continue;
            var ownsLiveRow = liveRows.Contains(after);
            entry.MergedWithExisting = !ownsLiveRow && keys.Contains(QueueTrackReplacement.KeyOf(after));
        }
    }

    private static RollbackPlan PrepareRollback(
        IList<QueueObject> rows,
        ISet<string> keys,
        ConversionResultEntry entry,
        QueueObject before,
        QueueObject after,
        IReadOnlyList<ConversionResultEntry> allEntries,
        SnapshotItem[] snapshot)
    {
        var beforeKey = QueueTrackReplacement.KeyOf(before);
        // Never overwrite or delete a separate live row with the original track's key (for example a manually re-added track).
        foreach (var row in rows)
        {
            if (!ReferenceEquals(row, after) && QueueTrackReplacement.KeyOf(row) == beforeKey)
                return new RollbackPlan.NoOp(entry, snapshot, "Original track is already in the queue.");
        }

        var afterIndex = FindRowByReference(rows, after);
        if (afterIndex >= 0)
        {
            var replacePlan = QueueTrackReplacement.Plan(rows, afterIndex, before);
            if (replacePlan == null)
                return new RollbackPlan.NoOp(entry, snapshot, "Could not update this track in the queue.");

            var (adoptedCounter, savedJson) = PrepareReplacementPayload(rows, replacePlan, before);
            var afterKey = QueueTrackReplacement.KeyOf(after);
            if (replacePlan.RemovedHash == afterKey)
            {
                var handoff = FindHandoffOwner(rows, allEntries, entry, afterKey);
                if (handoff != null)
                {
                    var remainingCounters = CountersAfterReplace(rows, replacePlan, adoptedCounter);
                    var handoffCounter = ResolveInsertCounter(remainingCounters, handoff.Value.Row.QueueCounter);
                    var handoffJson = QueueTrackReplacement.SerializeWithCounter(handoff.Value.Row, handoffCounter);
                    return new RollbackPlan.ReplaceAndHandoff(
                        entry,
                        replacePlan,
                        before,
                        adoptedCounter,
                        handoff.Value.Row,
                        handoff.Value.Status,
                        handoffCounter,
                        new[] { (replacePlan.SavedHash, savedJson), (afterKey, handoffJson) },
                        snapshot);
                }
            }

            return new RollbackPlan.Replace(
                entry,
                TargetRolledBack: true,
                replacePlan,
                before,
                adoptedCounter,
                replacePlan.RemovedHash,
                new[] { (replacePlan.SavedHash, savedJson) },
                snapshot);
        }

        if (keys.Contains(beforeKey))
            return new RollbackPlan.NoOp(entry, snapshot, "Original track is already in the queue.");

        var insertCounter = ResolveInsertCounter(rows.Select(row => row.QueueCounter), before.QueueCounter);
        var insertJson = QueueTrackReplacement.SerializeWithCounter(before, insertCounter);
        return new RollbackPlan.Insert(
            entry,
            before,
            insertCounter,
            new[] { (beforeKey, insertJson) },
            snapshot);
    }

    private static RollbackPlan PrepareRedo(
        IList<QueueObject> rows,
        ConversionResultEntry entry,
        QueueObject before,
        QueueObject after,
        IReadOnlyList<ConversionResultEntry> allEntries,
        SnapshotItem[] snapshot)
    {
        var beforeIndex = FindRowByReference(rows, before);
        if (beforeIndex < 0)
            return new RollbackPlan.NoOp(entry, snapshot, "Original track is no longer in the queue.");

        var afterKey = QueueTrackReplacement.KeyOf(after);
        var knownRunRows = CollectKnownTargetRows(allEntries);
        foreach (var row in rows)
        {
            if (ReferenceEquals(row, before) || QueueTrackReplacement.KeyOf(row) != afterKey) continue;
            if (!knownRunRows.Contains(row))
                return new RollbackPlan.NoOp(entry, snapshot, "Converted track is already in the queue.");
        }

        var replacePlan = QueueTrackReplacement.Plan(rows, beforeIndex, after);
        if (replacePlan == null)
            return new RollbackPlan.NoOp(entry, snapshot, "Could not update this track in the queue.");

        var (adoptedCounter, savedJson) = PrepareReplacementPayload(rows, replacePlan, after);
        return new RollbackPlan.Replace(
            entry,
            TargetRolledBack: false,
            replacePlan,
            after,
            adoptedCounter,
            replacePlan.RemovedHash,
            new[] { (replacePlan.SavedHash, savedJson) },
            snapshot);
    }

    private static (int? AdoptedCounter, string SavedJson) PrepareReplacementPayload(
        IList<QueueObject> rows,
        QueueTrackReplacement.PlanResult replacePlan,
        QueueObject replacement)
    {
        if (replacePlan.KeepIndex == replacePlan.ReplacedIndex)
        {
            var adoptedCounter = rows[replacePlan.ReplacedIndex].QueueCounter ?? replacement.QueueCounter;
            return (adoptedCounter, QueueTrackReplacement.SerializeWithCounter(replacement, adoptedCounter));
        }

        return (replacePlan.Retained.QueueCounter, replacePlan.Retained.ToString());
    }

    private static void ApplyReplacement(
        IList<QueueObject> rows,
        ISet<string> keys,
        QueueTrackReplacement.PlanResult replacePlan,
        QueueObject replacement,
        int? replacementCounter,
        bool targetRolledBack,
        ConversionResultEntry entry)
    {
        if (targetRolledBack)
        {
            replacement.ConversionStatus = QueueConversionStatus.None;
            replacement.ResultString = null;
        }
        else
        {
            replacement.ConversionStatus = QueueObject.ToConversionStatus(entry.Level);
        }

        if (replacePlan.KeepIndex == replacePlan.ReplacedIndex)
            replacement.QueueCounter = replacementCounter;

        QueueTrackReplacement.ApplyPlan(rows, keys, replacePlan, replacement);
    }

    private static HashSet<QueueObject> CollectKnownTargetRows(IReadOnlyList<ConversionResultEntry> allEntries)
    {
        var known = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var item in allEntries)
        {
            if (item.AfterQueueRow != null) known.Add(item.AfterQueueRow);
            if (item.InitialRetainedRow != null) known.Add(item.InitialRetainedRow);
            foreach (var displaced in item.DisplacedRows) known.Add(displaced);
        }
        return known;
    }

    private static (QueueObject Row, QueueConversionStatus Status)? FindHandoffOwner(
        IList<QueueObject> rows,
        IReadOnlyList<ConversionResultEntry> allEntries,
        ConversionResultEntry rollingBack,
        string targetKey)
    {
        var liveRows = new HashSet<QueueObject>(rows, ReferenceEqualityComparer.Instance);
        var conversionRows = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var item in allEntries)
        {
            if (item.BeforeItem != null) conversionRows.Add(item.BeforeItem);
            if (item.AfterQueueRow != null) conversionRows.Add(item.AfterQueueRow);
        }

        (QueueObject Row, QueueConversionStatus Status, int Counter, bool IsPreExisting, (int Queue, int Track) Order)? best = null;

        void Consider(QueueObject row, QueueConversionStatus status, bool isPreExisting, (int Queue, int Track) order)
        {
            var counter = row.QueueCounter ?? int.MaxValue;
            if (best == null
                || counter < best.Value.Counter
                || (counter == best.Value.Counter && isPreExisting && !best.Value.IsPreExisting)
                || (counter == best.Value.Counter && isPreExisting == best.Value.IsPreExisting
                    && (order.Queue < best.Value.Order.Queue || (order.Queue == best.Value.Order.Queue && order.Track < best.Value.Order.Track))))
            {
                best = (row, status, counter, isPreExisting, order);
            }
        }

        // Pre-existing targets that were displaced when an earlier conversion collided with them survive Undo.
        var seenDisplaced = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var item in allEntries)
        {
            foreach (var displaced in item.DisplacedRows)
            {
                if (!seenDisplaced.Add(displaced) || liveRows.Contains(displaced) || conversionRows.Contains(displaced))
                    continue;
                if (QueueTrackReplacement.KeyOf(displaced) == targetKey)
                    Consider(displaced, displaced.ConversionStatus, isPreExisting: true, (int.MinValue, 0));
            }
        }

        // Other still-applied conversions targeting the same output key inherit ownership when the owner rolls back.
        foreach (var other in allEntries)
        {
            if (ReferenceEquals(other, rollingBack) || !other.CanRollback || other.IsRolledBack) continue;
            if (other.AfterQueueRow is not { } otherAfter || liveRows.Contains(otherAfter)) continue;
            if (QueueTrackReplacement.KeyOf(otherAfter) == targetKey)
                Consider(otherAfter, QueueObject.ToConversionStatus(other.Level), isPreExisting: false, other.Order);
        }

        return best == null ? null : (best.Value.Row, best.Value.Status);
    }

    private static List<int?> CountersAfterReplace(
        IList<QueueObject> rows,
        QueueTrackReplacement.PlanResult replacePlan,
        int? adoptedCounter)
    {
        var displaced = replacePlan.DisplacedRows.Count == 0
            ? null
            : new HashSet<QueueObject>(replacePlan.DisplacedRows, ReferenceEqualityComparer.Instance);
        var counters = new List<int?>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == replacePlan.ReplacedIndex)
            {
                if (replacePlan.KeepIndex == replacePlan.ReplacedIndex) counters.Add(adoptedCounter);
                continue;
            }
            if (displaced != null && displaced.Contains(rows[i])) continue;
            counters.Add(rows[i].QueueCounter);
        }
        return counters;
    }

    private static int ResolveInsertCounter(IEnumerable<int?> existingCounters, int? preferredCounter)
    {
        var max = -1;
        var collides = false;
        foreach (var counter in existingCounters)
        {
            if (counter is not { } value) continue;
            if (value > max) max = value;
            if (preferredCounter.HasValue && value == preferredCounter.Value) collides = true;
        }
        return preferredCounter.HasValue && !collides ? preferredCounter.Value : max + 1;
    }

    private static SnapshotItem[] CaptureSnapshot(IList<QueueObject> rows)
    {
        var snapshot = new SnapshotItem[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            snapshot[i] = new(rows[i], QueueTrackReplacement.KeyOf(rows[i]), rows[i].QueueCounter);
        return snapshot;
    }

    private static bool MatchesSnapshot(IList<QueueObject> rows, IReadOnlyList<SnapshotItem> snapshot)
    {
        if (rows.Count != snapshot.Count) return false;
        for (var i = 0; i < rows.Count; i++)
        {
            var expected = snapshot[i];
            if (!ReferenceEquals(rows[i], expected.Row)
                || QueueTrackReplacement.KeyOf(rows[i]) != expected.Key
                || rows[i].QueueCounter != expected.Counter)
                return false;
        }
        return true;
    }

    private static int FindRowByReference(IList<QueueObject> rows, QueueObject target)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], target)) return i;
        }
        return -1;
    }

    private static int InsertionIndex(IList<QueueObject> rows, QueueObject target)
    {
        if (target.QueueCounter is not { } counter) return rows.Count;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].QueueCounter is { } rowCounter && rowCounter > counter) return i;
        }
        return rows.Count;
    }
}
