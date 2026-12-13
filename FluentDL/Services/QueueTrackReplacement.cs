using FluentDL.Models;
using FluentDL.ViewModels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FluentDL.Services;

internal static class QueueTrackReplacement
{
    internal sealed record Result(QueueObject Row, string? RemovedHash, IReadOnlyList<QueueObject> DisplacedRows);

    internal sealed record PlanResult(
        int ReplacedIndex,
        int KeepIndex,
        QueueObject Retained,
        IReadOnlyList<QueueObject> DisplacedRows,
        string? RemovedHash,
        string SavedHash);

    internal static string KeyOf(SongSearchObject song) =>
        (QueueObject.IsAlbumItem(song) ? "album:" : "") + song.Source + song.Id;

    internal static string SerializeWithCounter(QueueObject row, int? counter)
    {
        var json = row.ToString();
        if (row.QueueCounter == counter) return json;
        var parsed = JObject.Parse(json);
        parsed[nameof(SongSearchObject.QueueCounter)] = counter.HasValue ? new JValue(counter.Value) : JValue.CreateNull();
        return parsed.ToString(Formatting.None);
    }

    internal static PlanResult? Plan(IList<QueueObject> rows, int index, QueueObject replacement)
    {
        if (index < 0 || index >= rows.Count) return null;
        var oldKey = KeyOf(rows[index]);
        var newKey = KeyOf(replacement);
        var keepIndex = index;
        for (var i = 0; i < index; i++)
        {
            if (KeyOf(rows[i]) != newKey) continue;
            keepIndex = i;
            break;
        }

        var retained = keepIndex == index ? replacement : rows[keepIndex];
        var displaced = new List<QueueObject>();
        for (var i = keepIndex + 1; i < rows.Count; i++)
        {
            if (i != index && KeyOf(rows[i]) == newKey) displaced.Add(rows[i]);
        }

        var oldKeyRemains = oldKey == newKey;
        if (!oldKeyRemains)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (i == index) continue;
                var key = KeyOf(rows[i]);
                if (i > keepIndex && key == newKey) continue;
                if (key == oldKey) { oldKeyRemains = true; break; }
            }
        }

        return new(index, keepIndex, retained, displaced, oldKeyRemains ? null : oldKey, newKey);
    }

    // Apply without awaiting so another conversion cannot observe a partially merged queue.
    internal static Result? Apply(IList<QueueObject> rows, ISet<string> keys, int index, QueueObject replacement)
    {
        var plan = Plan(rows, index, replacement);
        return plan == null ? null : ApplyPlan(rows, keys, plan, replacement);
    }

    internal static Result ApplyPlan(IList<QueueObject> rows, ISet<string> keys, PlanResult plan, QueueObject replacement)
    {
        if (plan.KeepIndex == plan.ReplacedIndex) rows[plan.ReplacedIndex] = replacement;
        else rows.RemoveAt(plan.ReplacedIndex);

        for (var i = rows.Count - 1; i > plan.KeepIndex; i--)
            if (KeyOf(rows[i]) == plan.SavedHash) rows.RemoveAt(i);

        if (plan.RemovedHash != null) keys.Remove(plan.RemovedHash);
        keys.Add(plan.SavedHash);
        return new(rows[plan.KeepIndex], plan.RemovedHash, plan.DisplacedRows);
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
        Func<string?, string, string, Task> persistAsync,
        SemaphoreSlim gate,
        Func<bool>? isClosing = null)
    {
        if (isClosing?.Invoke() ?? false) return null;
        await gate.WaitAsync();
        try
        {
            if (isClosing?.Invoke() ?? false) return null;
            var index = rows.IndexOf(target);
            var plan = Plan(rows, index, replacement);
            if (plan == null) return null;

            var retainedCounter = plan.KeepIndex == plan.ReplacedIndex
                ? rows[index].QueueCounter ?? replacement.QueueCounter
                : plan.Retained.QueueCounter;
            var savedJson = plan.KeepIndex == plan.ReplacedIndex
                ? SerializeWithCounter(replacement, retainedCounter)
                : plan.Retained.ToString();

            await persistAsync(plan.RemovedHash, plan.SavedHash, savedJson);
            if (isClosing?.Invoke() ?? false) return null;

            if (plan.KeepIndex == plan.ReplacedIndex) replacement.QueueCounter = retainedCounter;
            return ApplyPlan(rows, keys, plan, replacement);
        }
        finally
        {
            gate.Release();
        }
    }
}
