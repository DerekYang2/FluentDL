using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using FluentDL.Core.Matching;
using FluentDL.ViewModels;

namespace FluentDL.Helpers;

/// <summary>What the Queue filter shows: rows whose title, artists or album contain every word of the text, from one
/// of the chosen sources and with one of the chosen conversion statuses. An empty filter shows everything.</summary>
internal sealed class QueueFilter : IEquatable<QueueFilter>
{
    public static readonly QueueFilter None = new("", Array.Empty<string>(), Array.Empty<QueueConversionStatus>());

    private readonly string[] words;
    private readonly HashSet<string> sources;
    private readonly HashSet<QueueConversionStatus> statuses;

    public QueueFilter(string? text, IEnumerable<string> sources, IEnumerable<QueueConversionStatus>? statuses = null)
    {
        this.sources = new HashSet<string>(sources, StringComparer.Ordinal);
        this.statuses = statuses != null ? new HashSet<QueueConversionStatus>(statuses) : new HashSet<QueueConversionStatus>();
        words = Normalize(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    public bool IsEmpty => words.Length == 0 && sources.Count == 0 && statuses.Count == 0;
    public bool HasStatusFilter => statuses.Count > 0;

    /// <summary>The number shown on the Filter button's badge: one each for active text, source, and status filters.</summary>
    public int ActiveCount => (words.Length > 0 ? 1 : 0) + (sources.Count > 0 ? 1 : 0) + (statuses.Count > 0 ? 1 : 0);

    public bool Matches(QueueObject row)
    {
        if (sources.Count > 0 && !sources.Contains(row.Source)) return false;
        if (statuses.Count > 0 && !statuses.Contains(row.ConversionStatus)) return false;
        if (words.Length == 0) return true;
        var haystack = row.SearchHaystack;
        return words.All(haystack.Contains);
    }

    // Case, accents and Cyrillic spelling don't matter: "beyonce" finds "Beyoncé", "tsoy" finds "Цой".
    internal static string Normalize(string? text) => TextNormalization.NormalizeSearchText(text);

    public bool Equals(QueueFilter? other) =>
        other != null
        && words.SequenceEqual(other.words, StringComparer.Ordinal)
        && sources.SetEquals(other.sources)
        && statuses.SetEquals(other.statuses);

    public override bool Equals(object? obj) => Equals(obj as QueueFilter);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var word in words) hash.Add(word, StringComparer.Ordinal);
        var sourceHash = 0;
        foreach (var source in sources) sourceHash ^= StringComparer.Ordinal.GetHashCode(source);
        hash.Add(sourceHash);
        var statusMask = 0;
        foreach (var status in statuses) statusMask |= 1 << (int)status;
        hash.Add(statusMask);
        return hash.ToHashCode();
    }
}

/// <summary>
/// The rows of the queue that the filter shows, in queue order. The queue itself is never changed, so its order,
/// counters, duplicate checks and saving don't depend on the filter. Status updates are expected to occur during pinned
/// runs and are reconciled when <see cref="Pinned"/> returns to false. While pinned, shown rows stay shown when
/// replaced, and rows explicitly pinned by the run (such as album-download replacements) stay shown while unrelated
/// additions still follow the filter.
/// </summary>
internal sealed class QueueFilterView : IDisposable
{
    private readonly ObservableCollection<QueueObject> source;
    private readonly ObservableCollection<QueueObject> visible = new();
    private readonly HashSet<QueueObject> shown = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<QueueObject> pinnedRows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<QueueObject> observed = new(ReferenceEqualityComparer.Instance);
    private QueueFilter filter;
    private bool pinned;

    public QueueFilterView(ObservableCollection<QueueObject> source, QueueFilter initialFilter)
    {
        this.source = source;
        filter = initialFilter;
        Visible = new ReadOnlyObservableCollection<QueueObject>(visible);
        source.CollectionChanged += Source_CollectionChanged;
        ObserveAllSourceRows();
        Reconcile();
    }

    public ReadOnlyObservableCollection<QueueObject> Visible { get; }
    public QueueFilter Filter => filter;

    public bool Pinned
    {
        get => pinned;
        set
        {
            if (pinned == value) return;
            pinned = value;
            if (!pinned)
            {
                pinnedRows.Clear();
                Reconcile();
            }
        }
    }

    /// <summary>Marks rows produced by the active queue run (for example downloaded album tracks) to stay visible while pinned.</summary>
    public void PinRows(IEnumerable<QueueObject> rows)
    {
        if (!pinned) return;
        foreach (var row in rows) pinnedRows.Add(row);
    }

    /// <summary>Pins and shows an existing queue row (such as a hidden target merged during a filtered run) until unpinned.</summary>
    public void PinAndShow(QueueObject row)
    {
        if (!pinned || source.IndexOf(row) < 0) return;
        pinnedRows.Add(row);
        if (!shown.Contains(row)) Show(row, -1);
    }

    public void SetFilter(QueueFilter value)
    {
        if (filter.Equals(value)) return;
        filter = value;
        if (!pinned) Reconcile();
    }

    public bool IsShown(QueueObject row) => shown.Contains(row);

    public void Dispose()
    {
        source.CollectionChanged -= Source_CollectionChanged;
        UnobserveAllRows();
        pinnedRows.Clear();
        shown.Clear();
    }

    /// <summary>Selects the rows to process in a Convert or Download run, preserving original queue indices.</summary>
    internal static List<(QueueObject Song, int OriginalIndex)> SelectRowsToConvert(
        IReadOnlyList<QueueObject> source, Func<QueueObject, bool> isShown, IEnumerable<string> selectedSources, string outputSource)
    {
        var allowed = selectedSources as IReadOnlySet<string> ?? selectedSources.ToHashSet(StringComparer.Ordinal);
        var result = new List<(QueueObject Song, int OriginalIndex)>();
        for (var i = 0; i < source.Count; i++)
        {
            var row = source[i];
            if (isShown(row) && allowed.Contains(row.Source) && row.Source != outputSource)
                result.Add((row, i));
        }
        return result;
    }

    /// <summary>Selects the shown rows matching the chosen sources in a Clear operation.</summary>
    internal static QueueObject[] SelectRowsToClear(IReadOnlyList<QueueObject> rows, IReadOnlySet<string> selectedSources) =>
        rows.Where(row => selectedSources.Contains(row.Source)).ToArray();

    private void Reconcile()
    {
        var target = new List<QueueObject>();
        var targetSet = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var row in source)
        {
            if (!filter.Matches(row)) continue;
            target.Add(row);
            targetSet.Add(row);
        }

        if (target.Count == 0)
        {
            if (visible.Count > 0)
            {
                shown.Clear();
                visible.Clear();
            }
            return;
        }

        if (visible.Count == target.Count)
        {
            var identical = true;
            for (var i = 0; i < target.Count; i++)
            {
                if (!ReferenceEquals(visible[i], target[i])) { identical = false; break; }
            }
            if (identical) return;
        }

        // Remove rows that no longer match so surviving rows keep their relative order and ListView selection.
        for (var i = visible.Count - 1; i >= 0; i--)
        {
            if (!targetSet.Contains(visible[i]))
            {
                shown.Remove(visible[i]);
                visible.RemoveAt(i);
            }
        }

        for (var i = 0; i < target.Count; i++)
        {
            var row = target[i];
            if (i < visible.Count && ReferenceEquals(visible[i], row)) continue;
            var existing = shown.Contains(row) ? visible.IndexOf(row) : -1;
            if (existing >= 0)
            {
                visible.Move(existing, i);
            }
            else
            {
                shown.Add(row);
                visible.Insert(i, row);
            }
        }
    }

    private void ObserveRow(QueueObject row)
    {
        if (observed.Add(row)) row.PropertyChanged += Row_PropertyChanged;
    }

    private void UnobserveRow(QueueObject row)
    {
        if (observed.Remove(row)) row.PropertyChanged -= Row_PropertyChanged;
    }

    private void ObserveAllSourceRows()
    {
        foreach (var row in source) ObserveRow(row);
    }

    private void UnobserveAllRows()
    {
        foreach (var row in observed) row.PropertyChanged -= Row_PropertyChanged;
        observed.Clear();
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (pinned || !filter.HasStatusFilter || args.PropertyName != nameof(QueueObject.ConversionStatus)) return;
        if (sender is not QueueObject row) return;
        if (filter.Matches(row)) Show(row, -1);
        else Hide(row);
    }

    private void Source_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add when args.NewItems != null:
                for (var i = 0; i < args.NewItems.Count; i++)
                {
                    var row = (QueueObject)args.NewItems[i]!;
                    ObserveRow(row);
                    if ((pinned && pinnedRows.Contains(row)) || filter.Matches(row)) Show(row, args.NewStartingIndex + i);
                }
                break;
            case NotifyCollectionChangedAction.Remove when args.OldItems != null:
                foreach (QueueObject row in args.OldItems)
                {
                    UnobserveRow(row);
                    pinnedRows.Remove(row);
                    Hide(row);
                }
                break;
            case NotifyCollectionChangedAction.Replace when args.OldItems is [QueueObject old] && args.NewItems is [QueueObject replacement]:
                UnobserveRow(old);
                ObserveRow(replacement);
                pinnedRows.Remove(old);
                if (shown.Contains(old) && (pinned || filter.Matches(replacement)))
                {
                    var at = visible.IndexOf(old);
                    shown.Remove(old);
                    shown.Add(replacement);
                    visible[at] = replacement;
                }
                else
                {
                    var wasShown = shown.Contains(old);
                    Hide(old);
                    if (!pinned && !wasShown && filter.Matches(replacement)) Show(replacement, args.NewStartingIndex);
                }
                break;
            case NotifyCollectionChangedAction.Move when args.NewItems != null:
                foreach (QueueObject row in args.NewItems)
                {
                    if (!shown.Contains(row)) continue;
                    var oldVisibleIndex = visible.IndexOf(row);
                    if (oldVisibleIndex < 0) continue;
                    var sourceIndex = source.IndexOf(row);
                    if (sourceIndex < 0) continue;
                    var targetVisibleIndex = 0;
                    for (var i = 0; i < sourceIndex; i++)
                    {
                        if (shown.Contains(source[i])) targetVisibleIndex++;
                    }
                    if (oldVisibleIndex != targetVisibleIndex)
                        visible.Move(oldVisibleIndex, targetVisibleIndex);
                }
                break;
            default:
                // Reset (clear or restore) and multi-row replaces.
                UnobserveAllRows();
                ObserveAllSourceRows();
                pinnedRows.Clear();
                if (source.Count == 0)
                {
                    if (visible.Count > 0)
                    {
                        shown.Clear();
                        visible.Clear();
                    }
                }
                else if (!pinned)
                {
                    Reconcile();
                }
                break;
        }
    }

    private void Hide(QueueObject row)
    {
        if (!shown.Remove(row)) return;
        // Batch removals delete backward from Source, so scanning backward hits the removed row immediately.
        for (var i = visible.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(visible[i], row))
            {
                visible.RemoveAt(i);
                return;
            }
        }
    }

    // Puts a row at the queue position it has in the source: after the nearest shown row before it.
    private void Show(QueueObject row, int sourceIndex)
    {
        if (!shown.Add(row)) return;
        if (sourceIndex < 0 || sourceIndex >= source.Count || !ReferenceEquals(source[sourceIndex], row))
        {
            sourceIndex = source.IndexOf(row);
        }
        if (sourceIndex < 0)
        {
            shown.Remove(row);
            return;
        }
        if (sourceIndex == source.Count - 1)
        {
            visible.Add(row);
            return;
        }
        for (var i = sourceIndex - 1; i >= 0; i--)
        {
            if (shown.Contains(source[i]))
            {
                visible.Insert(visible.IndexOf(source[i]) + 1, row);
                return;
            }
        }
        visible.Insert(0, row);
    }
}
