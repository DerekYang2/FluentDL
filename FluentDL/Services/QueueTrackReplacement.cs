using FluentDL.Models;
using FluentDL.ViewModels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FluentDL.Services;

internal static class QueueTrackReplacement
{
    internal sealed record Result(
        QueueObject Row,
        IReadOnlyList<string> RemovedHashes,
        IReadOnlyList<QueueObject> DisplacedRows,
        bool KeptProtectedHidden = false)
    {
        internal string? RemovedHash => RemovedHashes.Count > 0 ? RemovedHashes[0] : null;
    }

    internal sealed record PlanResult(
        int ReplacedIndex,
        int KeepIndex,
        QueueObject Retained,
        IReadOnlyList<QueueObject> DisplacedRows,
        IReadOnlyList<string> RemovedHashes,
        string SavedHash,
        bool KeepRetainedUntouched = false)
    {
        internal string? RemovedHash => RemovedHashes.Count > 0 ? RemovedHashes[0] : null;
    }

    internal static string KeyOf(SongSearchObject song) =>
        (QueueObject.IsAlbumItem(song) ? "album:" : "") + song.Source + song.Id;

    internal static string StorageHashOf(QueueObject row) => row.PersistedHash ?? KeyOf(row);

    /// <summary>
    /// Returns <paramref name="desiredHash"/> when no surviving row already uses it as its persisted SQLite key;
    /// otherwise allocates a unique collision-free storage hash so surviving rows with legacy keys are never overwritten.
    /// </summary>
    internal static string ResolveStorageHash(
        IList<QueueObject> rows,
        string desiredHash,
        IEnumerable<QueueObject>? excludedRows = null,
        ISet<string>? reservedHashes = null)
    {
        var excluded = excludedRows != null
            ? new HashSet<QueueObject>(excludedRows, ReferenceEqualityComparer.Instance)
            : null;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (excluded != null && excluded.Contains(row)) continue;
            used.Add(StorageHashOf(row));
        }
        if (reservedHashes != null)
        {
            foreach (var h in reservedHashes) used.Add(h);
        }

        if (!used.Contains(desiredHash)) return desiredHash;

        string candidate;
        do
        {
            candidate = $"{desiredHash}#{Guid.NewGuid():N}";
        } while (used.Contains(candidate));
        return candidate;
    }

    internal static string SerializeWithCounter(QueueObject row, int? counter)
    {
        var json = row.ToString();
        if (row.QueueCounter == counter) return json;
        var parsed = JObject.Parse(json);
        parsed[nameof(SongSearchObject.QueueCounter)] = counter.HasValue ? new JValue(counter.Value) : JValue.CreateNull();
        return parsed.ToString(Formatting.None);
    }

    internal static PlanResult? Plan(
        IList<QueueObject> rows,
        int index,
        QueueObject replacement,
        Func<QueueObject, bool>? isProtectedHidden = null)
    {
        if (index < 0 || index >= rows.Count) return null;
        var replacedRow = rows[index];
        var oldStorageHash = StorageHashOf(replacedRow);
        var newKey = KeyOf(replacement);

        var keepIndex = index;
        var keepRetainedUntouched = false;
        if (isProtectedHidden != null)
        {
            // When a filter is active, never overwrite or delete a pre-existing hidden target row regardless of position.
            for (var i = 0; i < rows.Count; i++)
            {
                if (i == index) continue;
                if (KeyOf(rows[i]) == newKey && isProtectedHidden(rows[i]))
                {
                    keepIndex = i;
                    keepRetainedUntouched = true;
                    break;
                }
            }
        }

        if (!keepRetainedUntouched)
        {
            for (var i = 0; i < index; i++)
            {
                if (KeyOf(rows[i]) != newKey) continue;
                keepIndex = i;
                break;
            }
        }

        var retained = keepIndex == index ? replacement : rows[keepIndex];
        var displaced = new List<QueueObject>();
        if (keepRetainedUntouched)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (i != index && i != keepIndex && KeyOf(rows[i]) == newKey) displaced.Add(rows[i]);
            }
        }
        else
        {
            for (var i = keepIndex + 1; i < rows.Count; i++)
            {
                if (i != index && KeyOf(rows[i]) == newKey) displaced.Add(rows[i]);
            }
        }

        var displacedSet = displaced.Count == 0 ? null : new HashSet<QueueObject>(displaced, ReferenceEqualityComparer.Instance);
        // Keep an existing retained row's persisted SQLite key to avoid orphaning legacy keys,
        // and allocate a non-colliding key for new rows if a surviving row already owns newKey as its PersistedHash.
        var savedStorageHash = keepIndex != index
            ? StorageHashOf(retained)
            : ResolveStorageHash(rows, newKey, displaced.Append(replacedRow));

        var survivingStorageHashes = new HashSet<string>(StringComparer.Ordinal) { savedStorageHash };
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == index) continue;
            if (displacedSet != null && displacedSet.Contains(rows[i])) continue;
            survivingStorageHashes.Add(StorageHashOf(rows[i]));
        }

        var removedHashes = new List<string>();
        var seenRemoved = new HashSet<string>(StringComparer.Ordinal);
        if (!survivingStorageHashes.Contains(oldStorageHash) && seenRemoved.Add(oldStorageHash))
            removedHashes.Add(oldStorageHash);
        foreach (var row in displaced)
        {
            var displacedHash = StorageHashOf(row);
            if (!survivingStorageHashes.Contains(displacedHash) && seenRemoved.Add(displacedHash))
                removedHashes.Add(displacedHash);
        }

        return new(index, keepIndex, retained, displaced, removedHashes, savedStorageHash, keepRetainedUntouched);
    }

    // Apply without awaiting so another conversion cannot observe a partially merged queue.
    internal static Result? Apply(IList<QueueObject> rows, ISet<string> keys, int index, QueueObject replacement)
    {
        var plan = Plan(rows, index, replacement);
        return plan == null ? null : ApplyPlan(rows, keys, plan, replacement);
    }

    internal static Result ApplyPlan(IList<QueueObject> rows, ISet<string> keys, PlanResult plan, QueueObject replacement)
    {
        var oldKey = KeyOf(rows[plan.ReplacedIndex]);
        var newKey = KeyOf(replacement);
        if (plan.KeepIndex == plan.ReplacedIndex)
        {
            rows[plan.ReplacedIndex] = replacement;
            for (var i = rows.Count - 1; i > plan.KeepIndex; i--)
                if (KeyOf(rows[i]) == newKey) rows.RemoveAt(i);
        }
        else
        {
            var retained = plan.Retained;
            rows.RemoveAt(plan.ReplacedIndex);
            for (var i = rows.Count - 1; i >= 0; i--)
                if (!ReferenceEquals(rows[i], retained) && KeyOf(rows[i]) == newKey) rows.RemoveAt(i);
        }

        if (!rows.Any(row => KeyOf(row) == oldKey)) keys.Remove(oldKey);
        keys.Add(newKey);
        return new(plan.Retained, plan.RemovedHashes, plan.DisplacedRows, plan.KeepRetainedUntouched);
    }

    /// <summary>
    /// Serializes planning, storage persistence, and memory application for a forward replacement so
    /// a failed SQLite write leaves the live queue untouched.
    /// </summary>
    internal static async Task<Result?> ReplaceAsync(
        IList<QueueObject> rows,
        ISet<string> keys,
        QueueObject target,
        QueueObject replacement,
        Func<IReadOnlyList<string>, IReadOnlyList<(string Hash, string Json)>, Task> persistBatchAsync,
        SemaphoreSlim gate,
        Func<bool>? isClosing = null,
        Func<QueueObject, bool>? isProtectedHidden = null)
    {
        if (isClosing?.Invoke() ?? false) return null;
        await gate.WaitAsync();
        try
        {
            if (isClosing?.Invoke() ?? false) return null;
            var index = rows.IndexOf(target);
            var plan = Plan(rows, index, replacement, isProtectedHidden);
            if (plan == null) return null;

            var retainedCounter = plan.KeepIndex == plan.ReplacedIndex
                ? rows[index].QueueCounter ?? replacement.QueueCounter
                : plan.Retained.QueueCounter;

            IReadOnlyList<(string Hash, string Json)> upserts;
            if (plan.KeepRetainedUntouched)
            {
                // Leave the hidden target's SQLite record untouched; only remove the merged input row.
                upserts = Array.Empty<(string, string)>();
            }
            else
            {
                var savedJson = plan.KeepIndex == plan.ReplacedIndex
                    ? SerializeWithCounter(replacement, retainedCounter)
                    : plan.Retained.ToString();
                upserts = new[] { (plan.SavedHash, savedJson) };
            }

            await persistBatchAsync(plan.RemovedHashes, upserts);
            if (isClosing?.Invoke() ?? false) return null;

            if (plan.KeepIndex == plan.ReplacedIndex)
            {
                replacement.QueueCounter = retainedCounter;
                replacement.PersistedHash = plan.SavedHash;
            }
            else if (!plan.KeepRetainedUntouched)
            {
                plan.Retained.PersistedHash = plan.SavedHash;
            }
            return ApplyPlan(rows, keys, plan, replacement);
        }
        finally
        {
            gate.Release();
        }
    }
}
