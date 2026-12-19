using System.ComponentModel;
using System.Runtime.CompilerServices;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.ViewModels;

namespace FluentDL.Helpers;

/// <summary>
/// Shared observable busy state for all rollback buttons in one Conversion Summary dialog,
/// avoiding O(N) per-entry notifications during a rollback write.
/// </summary>
public sealed class ConversionRollbackState : INotifyPropertyChanged
{
    private bool _isBusy;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBusy)));
        }
    }
}

/// <summary>
/// One row in the Queue's Conversion Summary dialog: the resulting track (or album), the original queue row it
/// replaced when a 1:1 conversion or single-track download occurred, and its rollback state.
/// </summary>
public sealed class ConversionResultEntry : INotifyPropertyChanged
{
    private static readonly TimeSpan DurationMismatchThreshold = TimeSpan.FromSeconds(5);

    private bool _isRolledBack;
    private bool _mergedWithExisting;

    public ConversionResultEntry(
        StatusLevel level,
        SongSearchObject item,
        (int Queue, int Track) order,
        bool usedLlm = false)
    {
        Level = level;
        Item = item;
        Order = order;
        UsedLlm = usedLlm;
        DurationMismatchNote = string.Empty;
        KnownDisplacedRows = new List<QueueObject>();
        ActiveDisplacedRows = new List<QueueObject>();
        RollbackState = new ConversionRollbackState();
    }

    public ConversionResultEntry(
        StatusLevel level,
        QueueObject beforeItem,
        QueueObject afterQueueRow,
        (int Queue, int Track) order,
        bool mergedWithExisting = false,
        bool isLocalDownload = false,
        QueueObject? initialRetainedRow = null,
        IReadOnlyList<QueueObject>? displacedRows = null,
        ConversionRollbackState? rollbackState = null,
        bool usedLlm = false)
    {
        ArgumentNullException.ThrowIfNull(beforeItem);
        ArgumentNullException.ThrowIfNull(afterQueueRow);

        Level = level;
        Item = afterQueueRow;
        Order = order;
        BeforeItem = beforeItem;
        AfterQueueRow = afterQueueRow;
        InitialRetainedRow = initialRetainedRow;
        var initialDisplaced = displacedRows != null && displacedRows.Count > 0
            ? displacedRows.ToArray()
            : Array.Empty<QueueObject>();
        KnownDisplacedRows = new List<QueueObject>(initialDisplaced);
        ActiveDisplacedRows = new List<QueueObject>(initialDisplaced);
        RollbackState = rollbackState ?? new ConversionRollbackState();
        _mergedWithExisting = mergedWithExisting;
        IsLocalDownload = isLocalDownload;
        UsedLlm = usedLlm;
        HasDurationMismatch = ComputeDurationMismatch(beforeItem, afterQueueRow, out var durationMismatchNote);
        DurationMismatchNote = durationMismatchNote;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public StatusLevel Level { get; }
    public SongSearchObject Item { get; }
    public (int Queue, int Track) Order { get; }
    public QueueObject? BeforeItem { get; }
    public QueueObject? AfterQueueRow { get; }
    public QueueObject? InitialRetainedRow { get; }
    internal List<QueueObject> KnownDisplacedRows { get; }
    public IReadOnlyList<QueueObject> InitialDisplacedRows => KnownDisplacedRows;
    internal List<QueueObject> ActiveDisplacedRows { get; }
    internal bool AfterRowRemovedByUser { get; set; }
    public IReadOnlyList<QueueObject> DisplacedRows => ActiveDisplacedRows;
    public ConversionRollbackState RollbackState { get; }
    public bool IsLocalDownload { get; }
    public bool UsedLlm { get; }
    public bool HasDurationMismatch { get; }
    public string DurationMismatchNote { get; }

    public bool HasBefore => BeforeItem != null;
    public bool CanRollback => BeforeItem != null && AfterQueueRow != null;

    public bool MergedWithExisting
    {
        get => _mergedWithExisting;
        internal set
        {
            if (_mergedWithExisting == value) return;
            _mergedWithExisting = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusNote));
        }
    }

    public bool IsRolledBack
    {
        get => _isRolledBack;
        set
        {
            if (_isRolledBack == value) return;
            _isRolledBack = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusNote));
            OnPropertyChanged(nameof(IsCautionNote));
            OnPropertyChanged(nameof(RollbackToolTip));
            OnPropertyChanged(nameof(RollbackButtonName));
        }
    }

    public bool IsCautionNote => !_isRolledBack && HasDurationMismatch;

    public string StatusNote
    {
        get
        {
            if (_isRolledBack)
                return IsLocalDownload
                    ? "Restored online track (downloaded file kept on disk)"
                    : "Restored original track in queue";
            if (_mergedWithExisting && HasDurationMismatch)
                return $"Merged with existing queue item \u2022 {DurationMismatchNote}";
            if (_mergedWithExisting)
                return "Merged with existing queue item";
            return DurationMismatchNote;
        }
    }

    public string RollbackToolTip
    {
        get
        {
            if (_isRolledBack) return "Re-apply converted track in queue";
            return IsLocalDownload
                ? "Restore online track in queue (keeps downloaded file on disk)"
                : "Restore original track in queue";
        }
    }

    public string RollbackButtonName => _isRolledBack ? "Re-apply converted track" : "Restore original track";

    public override string ToString() => Item.Title;

    internal static bool ComputeDurationMismatch(SongSearchObject? before, SongSearchObject? after, out string note)
    {
        note = string.Empty;
        if (before == null || after == null) return false;
        if (!DurationParser.TryParse(before.Duration, out var beforeLength) || beforeLength <= TimeSpan.Zero) return false;
        if (!DurationParser.TryParse(after.Duration, out var afterLength) || afterLength <= TimeSpan.Zero) return false;
        if ((beforeLength - afterLength).Duration() <= DurationMismatchThreshold) return false;
        note = $"Length changed ({DurationConverterShort.Format(beforeLength)} to {DurationConverterShort.Format(afterLength)})";
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
