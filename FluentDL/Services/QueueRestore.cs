using FluentDL.Models;
using FluentDL.ViewModels;

namespace FluentDL.Services;

public sealed record QueueRestoreResult(bool Succeeded, int LoadedCount, int SkippedCount, string? ErrorMessage, bool StorageReplaced = false);

internal static class QueueRestore
{
    /// <summary>
    /// A saved local row's current metadata: the file is read again, so tag edits made after queueing it show up, and
    /// it keeps its saved position. Null when the file can't be read (an unplugged drive), so the saved row is used.
    /// </summary>
    internal static SongSearchObject? CurrentLocalFile(SongSearchObject saved, Func<string, SongSearchObject?> parseFile)
    {
        var current = parseFile(saved.Id);
        if (current != null) current.QueueCounter = saved.QueueCounter;
        return current;
    }

    /// <summary>
    /// Deletes confirmed rows by their persisted SQLite primary keys before mutating the live collection,
    /// protecting surviving rows even when an imported database has legacy or mismatched Hash keys.
    /// </summary>
    internal static async Task<int> RemoveRowsAsync(
        IList<QueueObject> source,
        ISet<string> keys,
        IEnumerable<QueueObject> rows,
        Func<IReadOnlyList<string>, Task> removeManyAsync,
        SemaphoreSlim gate,
        Func<bool>? isClosing = null)
    {
        await gate.WaitAsync();
        try
        {
            if (isClosing?.Invoke() ?? false) return 0;
            var toRemove = new HashSet<QueueObject>(rows, ReferenceEqualityComparer.Instance);
            if (toRemove.Count == 0) return 0;

            var matched = new List<QueueObject>();
            var survivingStorageHashes = new HashSet<string>(StringComparer.Ordinal);
            var survivingKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in source)
            {
                if (toRemove.Contains(row))
                {
                    matched.Add(row);
                }
                else
                {
                    survivingStorageHashes.Add(QueueTrackReplacement.StorageHashOf(row));
                    survivingKeys.Add(QueueTrackReplacement.KeyOf(row));
                }
            }
            if (matched.Count == 0) return 0;

            var storageHashesToDelete = matched.Select(QueueTrackReplacement.StorageHashOf)
                .Where(hash => !survivingStorageHashes.Contains(hash))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var keysToRemove = matched.Select(QueueTrackReplacement.KeyOf)
                .Where(key => !survivingKeys.Contains(key))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // Always commit the confirmed row deletes before mutating the live queue, even when every live row matches,
            // so a failed write never drops rows only in memory and skipped storage rows stay untouched.
            await removeManyAsync(storageHashesToDelete);
            if (isClosing?.Invoke() ?? false) return 0;

            if (matched.Count == source.Count)
            {
                source.Clear();
                keys.Clear();
                return matched.Count;
            }

            for (var i = source.Count - 1; i >= 0; i--)
            {
                if (!toRemove.Contains(source[i])) continue;
                source.RemoveAt(i);
            }
            foreach (var key in keysToRemove) keys.Remove(key);
            return matched.Count;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Serializes backup file replacement and queue reload under <paramref name="gate"/> so concurrent
    /// Search/Local additions wait until the restored database and collection are ready.
    /// </summary>
    internal static async Task<QueueRestoreResult> RestoreBackupAsync(
        Func<Action, Task> restoreStorageAsync,
        Func<Task<QueueRestoreResult>> reloadLockedAsync,
        SemaphoreSlim gate,
        Action<bool>? setRestoring = null,
        Action? onPostSwapReloadFailed = null)
    {
        await gate.WaitAsync();
        setRestoring?.Invoke(true);
        var storageReplaced = false;
        try
        {
            await restoreStorageAsync(() => storageReplaced = true);
            storageReplaced = true;
            var result = await reloadLockedAsync();
            return result with { StorageReplaced = true };
        }
        catch (Exception ex)
        {
            if (storageReplaced) onPostSwapReloadFailed?.Invoke();
            return new QueueRestoreResult(false, 0, 0, ex.Message, StorageReplaced: storageReplaced);
        }
        finally
        {
            setRestoring?.Invoke(false);
            gate.Release();
        }
    }
}
