using FluentDL.Contracts.Sources;
using FluentDL.Models;
using FluentDL.ViewModels;
using FluentDL.Services.Sources;

namespace FluentDL.Services;

internal sealed record QueueAlbumExpansionPlan(IReadOnlyList<QueueObject> Rows, int Skipped);

internal sealed class QueueAlbumExpansion(SourceRegistry sources)
{
    internal async Task<IReadOnlyList<SongSearchObject>> LoadAsync(QueueObject row)
    {
        if (!row.IsAlbum) throw new InvalidOperationException("This queue item is not an album.");
        if (!sources.TryGet<ICatalogSource>(row.Source, out var catalog))
            throw new InvalidOperationException("This source cannot list album tracks.");
        var album = (AlbumSearchObject)QueueObject.Unwrap(row);
        var tracks = await catalog.GetAlbumTracksAsync(album);
        Validate(row, tracks);
        return tracks;
    }

    private static void Validate(QueueObject row, IReadOnlyList<SongSearchObject> tracks)
    {
        if (!row.IsAlbum) throw new InvalidOperationException("This queue item is not an album.");
        if (tracks.Count == 0)
            throw new InvalidOperationException("The source returned no album tracks. The album was left unchanged.");
        if (tracks.Any(track => track == null || string.IsNullOrWhiteSpace(track.Id)
            || track.Source != row.Source || QueueObject.IsAlbumItem(track)))
            throw new InvalidOperationException("The source returned an invalid album track list. The album was left unchanged.");
    }

    internal static QueueAlbumExpansionPlan Plan(QueueObject album, IReadOnlyList<SongSearchObject> tracks, IEnumerable<QueueObject> queue)
    {
        Validate(album, tracks);
        var existing = queue.Where(row => !row.IsAlbum).Select(row => (row.Source, row.Id)).ToHashSet();
        var rows = new List<QueueObject>();
        var skipped = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (!existing.Add((track.Source, track.Id))) { skipped++; continue; }
            rows.Add(new QueueObject(track)
            {
                QueueCounter = album.QueueCounter + rows.Count,
                LocalBitmapImage = track.LocalBitmapImage ?? album.LocalBitmapImage,
            });
        }
        return new(rows, skipped);
    }

    /// <summary>
    /// Plans album-to-tracks replacement and awaits SQLite persistence while holding <paramref name="gate"/>,
    /// mutating the live collection and shifting counters only after storage succeeds.
    /// </summary>
    internal static async Task<QueueObject[]?> ApplyReplacementAsync(
        IList<QueueObject> source,
        ISet<string> keys,
        QueueObject album,
        IReadOnlyList<QueueObject> replacementRows,
        Func<string, int, int, IReadOnlyList<(string Hash, string Json)>, Task> persistAsync,
        SemaphoreSlim gate,
        Action<int, int>? onCountersShifted = null,
        Func<bool>? isClosing = null)
    {
        if (isClosing?.Invoke() ?? false) return null;
        await gate.WaitAsync();
        try
        {
            if (isClosing?.Invoke() ?? false) return null;
            var index = source.IndexOf(album);
            if (index < 0) return null;

            var position = album.QueueCounter ?? index;
            var candidateKeys = new HashSet<string>(keys, StringComparer.Ordinal);
            var accepted = replacementRows.Where(row => candidateKeys.Add(QueueTrackReplacement.KeyOf(row))).ToArray();
            var shift = Math.Max(0, accepted.Length - 1);
            var albumStorageHash = QueueTrackReplacement.StorageHashOf(album);
            var excluded = new[] { album };
            // Avoid colliding with the album hash being replaced or any surviving row's legacy PersistedHash.
            var reservedHashes = new HashSet<string>(StringComparer.Ordinal) { albumStorageHash };
            var allocatedHashes = new string[accepted.Length];
            var payload = new (string Hash, string Json)[accepted.Length];
            for (var i = 0; i < accepted.Length; i++)
            {
                var hash = QueueTrackReplacement.ResolveStorageHash(source, QueueTrackReplacement.KeyOf(accepted[i]), excluded, reservedHashes);
                reservedHashes.Add(hash);
                allocatedHashes[i] = hash;
                payload[i] = (hash, QueueTrackReplacement.SerializeWithCounter(accepted[i], position + i));
            }

            await persistAsync(albumStorageHash, position, shift, payload);
            if (isClosing?.Invoke() ?? false) return null;

            var albumKey = QueueTrackReplacement.KeyOf(album);
            keys.Remove(albumKey);
            source.RemoveAt(index);
            if (shift > 0)
            {
                foreach (var row in source)
                    if (row.QueueCounter > position) row.QueueCounter += shift;
                onCountersShifted?.Invoke(position, shift);
            }
            for (var i = 0; i < accepted.Length; i++)
            {
                var row = accepted[i];
                row.QueueCounter = position + i;
                row.PersistedHash = allocatedHashes[i];
                keys.Add(QueueTrackReplacement.KeyOf(row));
                source.Insert(index++, row);
            }
            return accepted;
        }
        finally
        {
            gate.Release();
        }
    }
}
