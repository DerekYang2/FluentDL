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
        IReadOnlyList<string> RemovedHashes,
        IReadOnlyList<(string Hash, string Json)> Upserts,
        IReadOnlyList<SnapshotItem> ExpectedSnapshot)
    {
        internal sealed record NoOp(
            ConversionResultEntry Entry,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot,
            string FailureReason)
            : RollbackPlan(Entry, Entry.IsRolledBack, Array.Empty<string>(), Array.Empty<(string, string)>(), ExpectedSnapshot);

        internal sealed record Insert(
            ConversionResultEntry Entry,
            QueueObject Row,
            int Counter,
            string InsertHash,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, true, Array.Empty<string>(), Upserts, ExpectedSnapshot);

        internal sealed record Replace(
            ConversionResultEntry Entry,
            bool TargetRolledBack,
            QueueTrackReplacement.PlanResult ReplacePlan,
            QueueObject ReplacementRow,
            int? ReplacementCounter,
            IReadOnlyList<string> RemovedHashes,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, TargetRolledBack, RemovedHashes, Upserts, ExpectedSnapshot);

        internal sealed record ReplaceAndHandoff(
            ConversionResultEntry Entry,
            QueueTrackReplacement.PlanResult ReplacePlan,
            QueueObject ReplacementRow,
            int? ReplacementCounter,
            QueueObject HandoffRow,
            QueueConversionStatus HandoffStatus,
            int HandoffCounter,
            string HandoffHash,
            IReadOnlyList<string> RemovedHashes,
            IReadOnlyList<(string Hash, string Json)> Upserts,
            IReadOnlyList<SnapshotItem> ExpectedSnapshot)
            : RollbackPlan(Entry, true, RemovedHashes, Upserts, ExpectedSnapshot);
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
        Func<IReadOnlyList<string>, IReadOnlyList<(string Hash, string Json)>, Task> persistAsync,
        SemaphoreSlim gate,
        Func<bool>? isClosing = null,
        Func<bool>? isBulkAdding = null,
        Func<QueueObject, bool>? isProtectedHidden = null)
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

            var plan = Prepare(rows, keys, entry, allEntries, isProtectedHidden);
            if (plan is RollbackPlan.NoOp noOp)
                return (false, noOp.FailureReason);

            await persistAsync(plan.RemovedHashes, plan.Upserts);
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
        IReadOnlyList<ConversionResultEntry>? allEntries = null,
        Func<QueueObject, bool>? isProtectedHidden = null)
    {
        var snapshot = CaptureSnapshot(rows);
        if (!entry.CanRollback || entry.BeforeItem is not { } before || entry.AfterQueueRow is not { } after)
            return new RollbackPlan.NoOp(entry, snapshot, "This row cannot be rolled back.");

        var entries = allEntries ?? new[] { entry };
        return entry.IsRolledBack
            ? PrepareRedo(rows, entry, before, after, entries, snapshot, isProtectedHidden)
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
                insert.Row.PersistedHash = insert.InsertHash;
                keys.Add(QueueTrackReplacement.KeyOf(insert.Row));
                rows.Insert(InsertionIndex(rows, insert.Row), insert.Row);
                var insertEntries = allEntries ?? new[] { plan.Entry };
                if (plan.Entry.AfterQueueRow is { } insertAfter)
                {
                    if (plan.Entry.ActiveDisplacedRows.Count > 0)
                    {
                        var targetKey = QueueTrackReplacement.KeyOf(insertAfter);
                        var liveOwner = insertEntries.FirstOrDefault(other =>
                            !ReferenceEquals(other, plan.Entry)
                            && !other.IsRolledBack
                            && !other.AfterRowRemovedByUser
                            && other.AfterQueueRow is { } otherAfter
                            && QueueTrackReplacement.KeyOf(otherAfter) == targetKey
                            && rows.Any(r => ReferenceEquals(r, otherAfter)));
                        if (liveOwner != null)
                            TransferDisplacedRows(plan.Entry, liveOwner);
                    }
                    // This rolled-back entry's AfterQueueRow is no longer an active conversion result; purge it from
                    // every entry's ActiveDisplacedRows so dropping this entry later can never resurrect it as pre-existing.
                    foreach (var other in insertEntries)
                        other.ActiveDisplacedRows.RemoveAll(row => ReferenceEquals(row, insertAfter));
                }
                plan.Entry.ActiveDisplacedRows.Clear();
                plan.Entry.AfterRowRemovedByUser = false;
                plan.Entry.IsRolledBack = true;
                break;

            case RollbackPlan.Replace replace:
                ApplyReplacement(rows, keys, replace.ReplacePlan, replace.ReplacementRow, replace.ReplacementCounter, replace.TargetRolledBack, replace.Entry);
                replace.Entry.ActiveDisplacedRows.Clear();
                if (!replace.TargetRolledBack)
                {
                    // Record rows displaced or retained during this Redo and inherit any displaced pre-existing rows owned by displaced conversion entries.
                    var replaceEntries = allEntries ?? new[] { plan.Entry };
                    if (replace.ReplacePlan.KeepIndex != replace.ReplacePlan.ReplacedIndex
                        && !replace.Entry.KnownDisplacedRows.Any(existing => ReferenceEquals(existing, replace.ReplacePlan.Retained)))
                    {
                        replace.Entry.KnownDisplacedRows.Add(replace.ReplacePlan.Retained);
                    }
                    foreach (var displaced in replace.ReplacePlan.DisplacedRows)
                    {
                        if (!replace.Entry.ActiveDisplacedRows.Any(existing => ReferenceEquals(existing, displaced)))
                            replace.Entry.ActiveDisplacedRows.Add(displaced);
                        if (!replace.Entry.KnownDisplacedRows.Any(existing => ReferenceEquals(existing, displaced)))
                            replace.Entry.KnownDisplacedRows.Add(displaced);
                        foreach (var other in replaceEntries)
                        {
                            if (ReferenceEquals(other, replace.Entry) || !ReferenceEquals(other.AfterQueueRow, displaced))
                                continue;
                            TransferDisplacedRows(other, replace.Entry, excludeRow: replace.ReplacementRow);
                            other.ActiveDisplacedRows.Clear();
                        }
                    }
                }
                replace.Entry.AfterRowRemovedByUser = false;
                plan.Entry.IsRolledBack = replace.TargetRolledBack;
                break;

            case RollbackPlan.ReplaceAndHandoff handoff:
                ApplyReplacement(rows, keys, handoff.ReplacePlan, handoff.ReplacementRow, handoff.ReplacementCounter, targetRolledBack: true, handoff.Entry);
                handoff.HandoffRow.ConversionStatus = handoff.HandoffStatus;
                handoff.HandoffRow.QueueCounter = handoff.HandoffCounter;
                handoff.HandoffRow.PersistedHash = handoff.HandoffHash;
                keys.Add(QueueTrackReplacement.KeyOf(handoff.HandoffRow));
                rows.Insert(InsertionIndex(rows, handoff.HandoffRow), handoff.HandoffRow);
                var entriesList = allEntries ?? new[] { plan.Entry };
                // When handing off to another conversion entry's AfterQueueRow, transfer any remaining displaced rows to it
                // so undoing all conversions in any order never drops a displaced pre-existing track.
                var inheritingEntry = entriesList.FirstOrDefault(item =>
                    !ReferenceEquals(item, plan.Entry) && ReferenceEquals(item.AfterQueueRow, handoff.HandoffRow));
                if (inheritingEntry != null)
                {
                    TransferDisplacedRows(plan.Entry, inheritingEntry, excludeRow: handoff.HandoffRow);
                }
                else
                {
                    // When handing off to a pre-existing row, record it on all surviving siblings targeting the same key
                    // (including already rolled-back siblings) so Redo still recognizes it even if plan.Entry is later dropped.
                    var handoffKey = QueueTrackReplacement.KeyOf(handoff.HandoffRow);
                    foreach (var sibling in entriesList)
                    {
                        if (ReferenceEquals(sibling, plan.Entry) || sibling.AfterRowRemovedByUser || sibling.AfterQueueRow == null)
                            continue;
                        if (QueueTrackReplacement.KeyOf(sibling.AfterQueueRow) == handoffKey
                            && !sibling.KnownDisplacedRows.Any(existing => ReferenceEquals(existing, handoff.HandoffRow)))
                        {
                            sibling.KnownDisplacedRows.Add(handoff.HandoffRow);
                        }
                    }
                }
                // The handed-off row is live in the queue again, so remove it from active displacement lists.
                foreach (var item in entriesList)
                    item.ActiveDisplacedRows.RemoveAll(row => ReferenceEquals(row, handoff.HandoffRow));
                plan.Entry.ActiveDisplacedRows.Clear();
                plan.Entry.AfterRowRemovedByUser = false;
                plan.Entry.IsRolledBack = true;
                break;

            default:
                throw new InvalidOperationException($"Unsupported rollback plan type: {plan.GetType().Name}");
        }

        SyncMergedFlags(rows, keys, allEntries ?? new[] { plan.Entry });
        return true;
    }

    private static void TransferDisplacedRows(
        ConversionResultEntry from,
        ConversionResultEntry to,
        QueueObject? excludeRow = null)
    {
        foreach (var displaced in from.ActiveDisplacedRows)
        {
            if (excludeRow != null && ReferenceEquals(displaced, excludeRow))
                continue;
            if (!to.ActiveDisplacedRows.Any(existing => ReferenceEquals(existing, displaced)))
                to.ActiveDisplacedRows.Add(displaced);
            // Remember inherited displaced rows on the recipient too so Redo still recognizes them even if `from` is later dropped.
            if (!to.KnownDisplacedRows.Any(existing => ReferenceEquals(existing, displaced)))
                to.KnownDisplacedRows.Add(displaced);
        }
    }

    /// <summary>
    /// Reconciles rollback tracking when the user explicitly removes rows from the live queue so later Undo/Redo
    /// steps never resurrect deleted converted or displaced tracks.
    /// </summary>
    internal static void OnRowsRemovedFromQueue(
        IEnumerable<ConversionResultEntry> entries,
        IEnumerable<QueueObject> removedRows)
    {
        var removed = new HashSet<QueueObject>(removedRows, ReferenceEqualityComparer.Instance);
        if (removed.Count == 0) return;
        var removedKeys = new HashSet<string>(removed.Select(QueueTrackReplacement.KeyOf), StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            entry.ActiveDisplacedRows.RemoveAll(removed.Contains);
            if (entry.IsRolledBack || entry.AfterQueueRow == null) continue;
            if (removed.Contains(entry.AfterQueueRow)
                || (entry.InitialRetainedRow != null && removed.Contains(entry.InitialRetainedRow))
                || removedKeys.Contains(QueueTrackReplacement.KeyOf(entry.AfterQueueRow)))
            {
                entry.ActiveDisplacedRows.Clear();
                entry.AfterRowRemovedByUser = true;
            }
        }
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
            var displacedSet = replacePlan.DisplacedRows.Count == 0
                ? null
                : new HashSet<QueueObject>(replacePlan.DisplacedRows, ReferenceEqualityComparer.Instance);
            var afterKeyVacated = afterKey != beforeKey
                && !rows.Where((r, i) => i != afterIndex && (displacedSet == null || !displacedSet.Contains(r)))
                    .Any(r => QueueTrackReplacement.KeyOf(r) == afterKey);
            if (afterKeyVacated)
            {
                var handoff = FindHandoffOwner(rows, allEntries, entry, afterKey);
                if (handoff != null)
                {
                    var remainingCounters = CountersAfterReplace(rows, replacePlan, adoptedCounter);
                    var handoffCounter = ResolveInsertCounter(remainingCounters, handoff.Value.Row.QueueCounter);
                    var handoffJson = QueueTrackReplacement.SerializeWithCounter(handoff.Value.Row, handoffCounter);
                    var handoffHash = QueueTrackReplacement.ResolveStorageHash(
                        rows,
                        afterKey,
                        replacePlan.DisplacedRows.Append(after),
                        new HashSet<string>(StringComparer.Ordinal) { replacePlan.SavedHash });
                    return new RollbackPlan.ReplaceAndHandoff(
                        entry,
                        replacePlan,
                        before,
                        adoptedCounter,
                        handoff.Value.Row,
                        handoff.Value.Status,
                        handoffCounter,
                        handoffHash,
                        replacePlan.RemovedHashes,
                        new[] { (replacePlan.SavedHash, savedJson), (handoffHash, handoffJson) },
                        snapshot);
                }
            }

            return new RollbackPlan.Replace(
                entry,
                TargetRolledBack: true,
                replacePlan,
                before,
                adoptedCounter,
                replacePlan.RemovedHashes,
                new[] { (replacePlan.SavedHash, savedJson) },
                snapshot);
        }

        if (keys.Contains(beforeKey))
            return new RollbackPlan.NoOp(entry, snapshot, "Original track is already in the queue.");

        var insertCounter = ResolveInsertCounter(rows.Select(row => row.QueueCounter), before.QueueCounter);
        var insertJson = QueueTrackReplacement.SerializeWithCounter(before, insertCounter);
        var insertHash = QueueTrackReplacement.ResolveStorageHash(rows, beforeKey);
        return new RollbackPlan.Insert(
            entry,
            before,
            insertCounter,
            insertHash,
            new[] { (insertHash, insertJson) },
            snapshot);
    }

    private static RollbackPlan PrepareRedo(
        IList<QueueObject> rows,
        ConversionResultEntry entry,
        QueueObject before,
        QueueObject after,
        IReadOnlyList<ConversionResultEntry> allEntries,
        SnapshotItem[] snapshot,
        Func<QueueObject, bool>? isProtectedHidden)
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

        Func<QueueObject, bool>? effectiveProtectedHidden = (isProtectedHidden != null || entry.InitialRetainedRow != null)
            ? row => ReferenceEquals(row, entry.InitialRetainedRow) || (isProtectedHidden?.Invoke(row) ?? false)
            : null;
        var replacePlan = QueueTrackReplacement.Plan(rows, beforeIndex, after, effectiveProtectedHidden);
        if (replacePlan == null)
            return new RollbackPlan.NoOp(entry, snapshot, "Could not update this track in the queue.");

        IReadOnlyList<(string Hash, string Json)> upserts;
        int? adoptedCounter;
        if (replacePlan.KeepRetainedUntouched)
        {
            adoptedCounter = replacePlan.Retained.QueueCounter;
            upserts = Array.Empty<(string, string)>();
        }
        else
        {
            string savedJson;
            (adoptedCounter, savedJson) = PrepareReplacementPayload(rows, replacePlan, after);
            upserts = new[] { (replacePlan.SavedHash, savedJson) };
        }

        return new RollbackPlan.Replace(
            entry,
            TargetRolledBack: false,
            replacePlan,
            after,
            adoptedCounter,
            replacePlan.RemovedHashes,
            upserts,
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
        if (replacePlan.KeepIndex == replacePlan.ReplacedIndex)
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
            replacement.QueueCounter = replacementCounter;
            replacement.PersistedHash = replacePlan.SavedHash;
        }
        else if (!replacePlan.KeepRetainedUntouched)
        {
            replacePlan.Retained.PersistedHash = replacePlan.SavedHash;
        }

        QueueTrackReplacement.ApplyPlan(rows, keys, replacePlan, replacement);
    }

    private static HashSet<QueueObject> CollectKnownTargetRows(IReadOnlyList<ConversionResultEntry> allEntries)
    {
        var known = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var item in allEntries)
        {
            if (item.AfterQueueRow != null) known.Add(item.AfterQueueRow);
            if (item.InitialRetainedRow != null) known.Add(item.InitialRetainedRow);
            foreach (var displaced in item.InitialDisplacedRows) known.Add(displaced);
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

        // Pre-existing targets that are currently displaced by an active (non-rolled-back) conversion survive Undo.
        var seenDisplaced = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var item in allEntries)
        {
            if (item.IsRolledBack) continue;
            foreach (var displaced in item.ActiveDisplacedRows)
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
            if (ReferenceEquals(other, rollingBack) || !other.CanRollback || other.IsRolledBack || other.AfterRowRemovedByUser) continue;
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
