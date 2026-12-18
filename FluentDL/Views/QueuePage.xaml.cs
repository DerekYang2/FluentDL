using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Windows.Storage.Pickers;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Contracts.Sources;
using FluentDL.Services;
using FluentDL.Services.Sources;
using FluentDL.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using FluentDL.Contracts.Services;
using FluentDL.Core.Services;
using FluentDL.Helpers;
using FluentDL.Models;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using FileSavePicker = Windows.Storage.Pickers.FileSavePicker;
using Symbol = Microsoft.UI.Xaml.Controls.Symbol;
namespace FluentDL.Views;

public partial class PathToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value == null ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotImplementedException();
}

public sealed partial class QueuePage : Page
{
    private sealed record BackupOption(string DisplayName, FileInfo? File);
    private const string BackupFileSuffix = ".zip";
    private readonly DataTemplate _regularQueueItemTemplate;
    private readonly Style? _regularQueueItemContainerStyle;
    public delegate void QueueRunCallback(InfoBarSeverity severity, string message);

    // Create callback
    private QueueRunCallback queueRunCallback;

    // Create dispatcher queue
    private DispatcherQueue dispatcherQueue;
    private DispatcherTimer dispatcherTimer;
    private CancellationTokenSource? cancellationTokenSource;
    private readonly ConversionService conversions;
    private readonly DownloadService downloads = App.GetService<DownloadService>();
    private readonly DispatcherTimer queueFilterTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<CheckBox> queueFilterSourceBoxes = [];
    private readonly List<CheckBox> queueFilterStatusBoxes = [];
    private QueueFilterView? queueFilterView;
    private (string Text, double FontSize, double Width) queueInfoTextWidth;
    private bool resettingQueueFilter;
    private bool suppressSelectionChange;
    private const double SplitButtonMinPrimaryWidth = 35d;
    private const double SplitButtonSecondaryWidth = 36d; // 1 px separator + 35 px WinUI SplitButton secondary column
    private bool modalDialogOpen;
    private bool queueOperationBusy;
    private bool playlistDialogOpen;
    private bool albumExpansionBusy;
    private bool updatingPreviewLayout;

    // Session ledger of the latest conversion or download results for all currently badged queue rows.
    private readonly QueueConversionHistory conversionResults = new();
    private readonly ConversionRollbackState conversionRollbackState = new();
    private readonly HashSet<QueueObject> pendingConversionRows = new(ReferenceEqualityComparer.Instance);

    // One checkbox per source in the clear and conversion dialogs, in catalog order.
    public IReadOnlyList<SourceOption> ClearOptions { get; } = SourceCatalog.All.Select(s => new SourceOption(s) { IsChecked = true }).ToList();
    public IReadOnlyList<SourceOption> ConversionOptions { get; } = SourceCatalog.All.Select(s => new SourceOption(s) { IsChecked = false }).ToList();
    private bool IsQueueBusy => queueOperationBusy || albumExpansionBusy || playlistDialogOpen || QueueViewModel.IsBulkAdding;
    private bool IsQueueFiltered => queueFilterView != null;
    private bool IsShown(QueueObject row) => queueFilterView?.IsShown(row) ?? true;
    private IReadOnlyList<QueueObject> ShownQueueRows => (IReadOnlyList<QueueObject>?)queueFilterView?.Visible ?? QueueViewModel.Source;
    private QueueObject[]? filteredClearRows;

    private static readonly object _lock = new object();
    private static bool _isConverting = false;

    public static bool IsConverting
    {
        get
        {
            lock (_lock)
            {
                return _isConverting;
            }
        }
        set
        {
            lock (_lock)
            {
                _isConverting = value;
            }
        }
    }

    public QueueViewModel ViewModel
    {
        get;
    }

    public QueuePage() : this(App.GetService<ConversionService>()) { }

    internal QueuePage(ConversionService conversions)
    {
        this.conversions = conversions;
        ViewModel = App.GetService<QueueViewModel>();
        InitializeComponent();
        // Detach ConversionResultsDialog from QueueLayout so WinUI hosts its Popup at XamlRoot and re-centers it cleanly on live window resize.
        QueueLayout.Children.Remove(ConversionResultsDialog);
        ConversionTabView.DataContext = this;
        _regularQueueItemTemplate = CustomListView.ItemTemplate;
        _regularQueueItemContainerStyle = CustomListView.ItemContainerStyle;
        // The page is cached and the preference loads at startup, so one subscription keeps the layout current.
        ViewModel.QueueDisplay.PropertyChanged += QueueDisplay_PropertyChanged;
        ApplyQueueLayout();
        dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        dispatcherTimer = new DispatcherTimer();
        dispatcherTimer.Tick += DispatcherTimer_Tick;

        CustomListView.ItemsSource = QueueViewModel.Source;
        InitializeQueueFilter();
        InitPreviewPanelButtons();
        InitializeAnimations();
        OutputComboBox.ItemsSource = SourceCatalog.All.Select(s => s.DisplayName).ToList();

        foreach (var option in ClearOptions)
        {
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SourceOption.IsChecked))
                {
                    UpdateClearSourcesAllState();
                }
            };
        }

        QueueViewModel.Source.CollectionChanged += (sender, e) =>
        {
            if (QueueViewModel.Source.Count == 0 && !IsConverting && !conversionResults.IsEmpty)
                ClearConversionSummary();
            OnQueueSourceChange();
        };
        QueueViewModel.QueueCountersShifted += OnQueueCountersShifted;
        QueueViewModel.BulkAddProgressChanged += UpdateBulkAddProgress;
        UpdateBulkAddProgress();
        RefreshQueueSummary();

        // Create callback
        queueRunCallback = (severity, message) =>
        {
            dispatcherQueue.TryEnqueue(() =>
            {
                ShowInfoBar(severity, message);
                SettingsViewModel.GetSetting<bool?>(SettingsViewModel.Notifications).ContinueWith((task) =>
                {
                    var showNotif = task.Result ?? false;

                    if (showNotif)
                    {
                        App.GetService<IAppNotificationService>().Show(string.Format("QueueCompletePayload".GetLocalized(), AppContext.BaseDirectory));
                    }
                });
            });
        };
    }

    private void InitializeAnimations()
    {
        AnimationHelper.AttachSpringDownAnimation(DownloadAllButton, DownloadAllButtonIcon);
        AnimationHelper.AttachSpringRightAnimation(ConvertDialogOpenButton, ConvertDialogOpenIcon);
        AnimationHelper.AttachScaleAnimation(ClearButton, ClearIcon);
    }

    protected async override void OnNavigatedTo(NavigationEventArgs e)
    {
        OnQueueSourceChange();
        UpdateQueuePreviewLayout();

        // Get the selected item
        var selectedSong = (SongSearchObject)CustomListView.SelectedItem;
        if (selectedSong != null)
        {
            PreviewPanel.Show();
            if (selectedSong.Source == SourceIds.Local)
            {
                await PreviewPanel.Update(selectedSong, LocalExplorerViewModel.GetMetadataObject(selectedSong.Id));
            }
            else
            {
                await PreviewPanel.Update(QueueObject.Unwrap(selectedSong));
            }
        }
        
        await QueueViewModel.UpdateShortcutVisibility(); // Initialize the settings for shortcut buttons
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // Clear preview 
        PreviewPanel.Clear();
    }

    private void QueueDisplay_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueueDisplaySettings.IsCompact))
        {
            ApplyQueueLayout();
        }
    }

    private void ApplyQueueLayout()
    {
        var template = ViewModel.QueueDisplay.IsCompact
            ? (DataTemplate)Resources["CompactQueueItemTemplate"]
            : _regularQueueItemTemplate;
        if (CustomListView.ItemTemplate != template)
        {
            var firstVisibleIndex = (CustomListView.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? -1;
            var anchor = firstVisibleIndex > 0 && firstVisibleIndex < CustomListView.Items.Count
                ? CustomListView.Items[firstVisibleIndex]
                : null;
            CustomListView.ItemContainerStyle = ViewModel.QueueDisplay.IsCompact
                ? (Style)Resources["CompactQueueItemStyle"]
                : _regularQueueItemContainerStyle;
            CustomListView.ItemTemplate = template;
            if (anchor is not null)
            {
                CustomListView.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
            }
        }
    }

    private void CustomListView_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (!ViewModel.QueueDisplay.IsCompact) return;
        // Mouse requests start inside the row and keyboard requests start on the focused item,
        // so both resolve to the row that asked rather than the selected one.
        var container = FindQueueItemContainer(e.OriginalSource as DependencyObject);
        if (container is null || CustomListView.ItemFromContainer(container) is not QueueObject song) return;

        foreach (var item in CompactQueueRowMenu.Items)
        {
            item.Tag = song;
        }
        var localVisibility = song.Source == SourceIds.Local ? Visibility.Visible : Visibility.Collapsed;
        CompactQueueLocalSeparator.Visibility = localVisibility;
        CompactQueueOpenSpekItem.Visibility = localVisibility;
        CompactQueueOpenLocalItem.Visibility = localVisibility;
        var outputVisibility = song.ResultString is null ? Visibility.Collapsed : Visibility.Visible;
        CompactQueueOutputSeparator.Visibility = outputVisibility;
        CompactQueueOutputItem.Visibility = outputVisibility;
        CompactQueueExpandAlbumItem.Visibility = song.IsAlbum ? Visibility.Visible : Visibility.Collapsed;
        CompactQueueExpandAlbumItem.IsEnabled = !song.IsRunning && !IsQueueBusy;

        if (e.TryGetPosition(container, out var position))
        {
            CompactQueueRowMenu.ShowAt(container, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = position });
        }
        else
        {
            CompactQueueRowMenu.ShowAt(container);
        }
        e.Handled = true;
    }

    private ListViewItem? FindQueueItemContainer(DependencyObject? element)
    {
        while (element is not null && element != CustomListView)
        {
            if (element is ListViewItem container) return container;
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private async void CompactQueueButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.QueueDisplay.SetCompactAsync(CompactQueueButton.IsChecked == true);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Could not save the queue display preference");
            CompactQueueButton.IsChecked = ViewModel.QueueDisplay.IsCompact;
            ShowInfoBar(InfoBarSeverity.Error, "Could not save the queue display preference. The previous layout is still active.", 5);
        }
    }

    private async void OutputButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueObject queueObject })
        {
            OutputDialog.XamlRoot = this.XamlRoot;
            OutputMessage.Text = $"Terminal output for track \"{queueObject.Title}\":";
            OutputTextBox.Document.SetText(Microsoft.UI.Text.TextSetOptions.None, queueObject.ResultString);
            await OutputDialog.ShowAsync();
        }
    }
    
    private void InitializeQueueFilter()
    {
        queueFilterTimer.Tick += (_, _) =>
        {
            if (QueueViewModel.IsClosing) { queueFilterTimer.Stop(); return; }
            ApplyPendingQueueFilter();
        };
        QueueFilterText.TextChanged += (_, _) =>
        {
            if (QueueViewModel.IsClosing || resettingQueueFilter || !QueueFilterButton.IsEnabled) return;
            queueFilterTimer.Stop();
            queueFilterTimer.Start();
        };
        foreach (var source in SourceCatalog.All)
        {
            var box = new CheckBox { Content = source.DisplayName, Tag = source.Id };
            AutomationProperties.SetAutomationId(box, $"QueueFilterSource_{source.Id}");
            box.Checked += QueueFilterOption_Changed;
            box.Unchecked += QueueFilterOption_Changed;
            queueFilterSourceBoxes.Add(box);
            QueueFilterSources.Children.Add(box);
        }

        QueueFilterStatusSuccess.Tag = QueueConversionStatus.Success;
        QueueFilterStatusWarning.Tag = QueueConversionStatus.Warning;
        QueueFilterStatusError.Tag = QueueConversionStatus.Error;
        QueueFilterStatusNone.Tag = QueueConversionStatus.None;
        queueFilterStatusBoxes.AddRange(new[] { QueueFilterStatusSuccess, QueueFilterStatusWarning, QueueFilterStatusError, QueueFilterStatusNone });
    }

    private void QueueFilterOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!QueueViewModel.IsClosing && !resettingQueueFilter && QueueFilterButton.IsEnabled) ApplyQueueFilter();
    }

    private void QueueFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if (QueueViewModel.IsClosing || !QueueFilterButton.IsEnabled) return;
        resettingQueueFilter = true;
        try
        {
            QueueFilterText.Text = "";
            foreach (var box in queueFilterSourceBoxes) box.IsChecked = false;
            foreach (var box in queueFilterStatusBoxes) box.IsChecked = false;
        }
        finally { resettingQueueFilter = false; }
        ApplyQueueFilter();
        if (ReferenceEquals(sender, QueueFilterEmptyClear)) QueueFilterButton.Focus(FocusState.Programmatic);
    }

    private void ApplyPendingQueueFilter()
    {
        if (QueueViewModel.IsClosing) { queueFilterTimer.Stop(); return; }
        if (queueFilterTimer.IsEnabled) ApplyQueueFilter();
    }

    private void ApplyQueueFilter()
    {
        queueFilterTimer.Stop();
        if (QueueViewModel.IsClosing) return;
        var sources = queueFilterSourceBoxes.Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToHashSet();
        var statuses = queueFilterStatusBoxes.Where(box => box.IsChecked == true).Select(box => (QueueConversionStatus)box.Tag).ToHashSet();
        var filter = new QueueFilter(QueueFilterText.Text, sources, statuses);

        if (filter.IsEmpty)
        {
            if (queueFilterView == null) return;
            ((INotifyCollectionChanged)queueFilterView.Visible).CollectionChanged -= QueueFilterVisible_CollectionChanged;
            SwapListItemsSource(QueueViewModel.Source, row => QueueViewModel.Source.Contains(row));
            queueFilterView.Dispose();
            queueFilterView = null;
        }
        else
        {
            if (queueFilterView != null && queueFilterView.Filter.Equals(filter)) return;
            if (queueFilterView == null)
            {
                queueFilterView = new QueueFilterView(QueueViewModel.Source, filter);
                ((INotifyCollectionChanged)queueFilterView.Visible).CollectionChanged += QueueFilterVisible_CollectionChanged;
                SwapListItemsSource(queueFilterView.Visible, queueFilterView.IsShown);
            }
            else
            {
                queueFilterView.SetFilter(filter);
            }
        }

        QueueFilterBadge.Value = filter.ActiveCount;
        QueueFilterBadge.Visibility = filter.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetHelpText(QueueFilterButton, filter.IsEmpty ? "" : $"Active filters: {filter.ActiveCount}");
        ToolTipService.SetToolTip(ConvertDialogOpenButton,
            filter.IsEmpty
                ? "Convert tracks to other sources or view conversion summary"
                : "Convert shown tracks to other sources or view conversion summary");
        ToolTipService.SetToolTip(DownloadAllButton, filter.IsEmpty ? "Download all tracks in queue" : "Download shown tracks");
        CreatePlaylistMenuItem.Text = filter.IsEmpty ? "Upload playlist" : "Upload shown tracks";
        ToolTipService.SetToolTip(ClearButton, filter.IsEmpty ? "Clear the queue" : "Clear shown items");
        RefreshQueueSummary();
        UpdateQueueToolbarLayout();
    }

    private void QueueFilterVisible_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (QueueViewModel.IsClosing) return;
        OnQueueSourceChange();
    }

    private void SwapListItemsSource(object itemsSource, Func<QueueObject, bool> keepsSelection)
    {
        var selected = CustomListView.SelectedItem as QueueObject;
        var keep = selected != null && keepsSelection(selected);
        suppressSelectionChange = keep;
        try
        {
            CustomListView.ItemsSource = itemsSource;
            if (keep)
            {
                CustomListView.SelectedItem = selected;
                CustomListView.ScrollIntoView(selected);
            }
        }
        finally { suppressSelectionChange = false; }
        if (keep && !ReferenceEquals(CustomListView.SelectedItem, selected))
        {
            UpdateQueuePreviewLayout();
            PreviewPanel.Clear();
        }
    }

    private void UpdateQueueActionAvailability()
    {
        if (QueueViewModel.IsClosing) return;
        var idle = !IsQueueBusy;
        if (!idle)
        {
            ApplyPendingQueueFilter();
            QueueFilterFlyout.Hide();
            ConvertHistoryFlyout.Hide();
            QueueMoreActionsFlyout.Hide();
        }
        QueueFilterButton.IsEnabled = QueueFilterEmptyClear.IsEnabled = idle;
        ConvertDialogOpenButton.IsEnabled = DownloadAllButton.IsEnabled = MoreActionsButton.IsEnabled = idle;
        CreatePlaylistMenuItem.IsEnabled = RestoreQueueMenuItem.IsEnabled = idle;
        UpdateLastResultsMenuState();
        ClearButton.IsEnabled = ShownQueueRows.Count > 0 && idle;
        OnQueueSourceChange();
    }

    private void ClearConversionSummary()
    {
        conversionResults.Clear();
        pendingConversionRows.Clear();
        ConversionListView.ItemsSource = null;
        ConversionRestoredText.Visibility = Visibility.Collapsed;
        ConversionRollbackErrorBar.IsOpen = false;
        UpdateLastResultsMenuState();
    }

    private void OnQueueCountersShifted(int position, int shift)
    {
        if (shift <= 0 || (conversionResults.IsEmpty && pendingConversionRows.Count == 0)) return;
        var liveRows = new HashSet<QueueObject>(QueueViewModel.Source, ReferenceEqualityComparer.Instance);
        var shifted = new HashSet<QueueObject>(ReferenceEqualityComparer.Instance);
        foreach (var row in pendingConversionRows)
            ShiftDetachedCounter(row, position, shift, liveRows, shifted);
        foreach (var entry in conversionResults.Values)
        {
            ShiftDetachedCounter(entry.BeforeItem, position, shift, liveRows, shifted);
            ShiftDetachedCounter(entry.AfterQueueRow, position, shift, liveRows, shifted);
            foreach (var displaced in entry.DisplacedRows)
                ShiftDetachedCounter(displaced, position, shift, liveRows, shifted);
        }
    }

    private static void ShiftDetachedCounter(
        QueueObject? row, int position, int shift, HashSet<QueueObject> liveRows, HashSet<QueueObject> shifted)
    {
        if (row == null || liveRows.Contains(row) || !shifted.Add(row)) return;
        if (row.QueueCounter > position) row.QueueCounter += shift;
    }

    private void UpdateLastResultsMenuState()
    {
        var hasResults = !conversionResults.IsEmpty;
        LastConversionResultsMenuItem.IsEnabled = hasResults && !IsQueueBusy;
        LastConversionResultsMenuItem.Text = hasResults ? "Conversion summary" : "No conversion summary";
    }

    private void RefreshQueueSummary()
    {
        SetCountText();
        var queueEmpty = QueueViewModel.Source.Count == 0;
        var hasRows = ShownQueueRows.Count > 0;
        NoItemsText.Text = IsQueueFiltered
            ? (queueEmpty ? "Queue is empty. A filter is still active." : "No tracks match the filter.")
            : "Add tracks through Search or Local.";
        NoItemsText.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        QueueFilterEmptyClear.Visibility = IsQueueFiltered && !hasRows ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = hasRows && !IsQueueBusy;
    }

    private void SetCountText()
    {
        var albums = QueueViewModel.Source.Count(q => q.IsAlbum);
        var tracks = QueueViewModel.Source.Count - albums;
        if (!IsQueueFiltered || QueueViewModel.Source.Count == 0)
        {
            CountText.Text = FormatQueueCount(tracks, albums);
            return;
        }

        var shownAlbums = ShownQueueRows.Count(q => q.IsAlbum);
        CountText.Text = FormatQueueCount(ShownQueueRows.Count - shownAlbums, shownAlbums, (tracks, albums));
    }

    internal static string FormatQueueCount(int tracks, int albums, (int Tracks, int Albums)? totals = null)
    {
        if (totals is { } total)
        {
            var tracksText = $"{tracks} of {total.Tracks} {(total.Tracks == 1 ? "track" : "tracks")}";
            var albumsText = $"{albums} of {total.Albums} {(total.Albums == 1 ? "album" : "albums")}";
            if (total.Albums == 0) return tracksText;
            return total.Tracks == 0 ? albumsText : $"{tracksText}, {albumsText}";
        }

        if (tracks == 0 && albums == 0) return "No tracks";
        var parts = new List<string>();
        if (tracks > 0) parts.Add(tracks == 1 ? "1 track" : $"{tracks} tracks");
        if (albums > 0) parts.Add(albums == 1 ? "1 album" : $"{albums} albums");
        return string.Join(", ", parts);
    }

    private bool queueRefreshPending;
    private bool showingBulkAdd;

    private void OnQueueSourceChange()
    {
        if (QueueViewModel.IsClosing) return;
        if (queueRefreshPending) return;
        queueRefreshPending = true;
        dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (QueueViewModel.IsClosing) return;
            queueRefreshPending = false;
            RefreshQueueSummary();
            UpdateQueueToolbarLayout();
        });
    }

    private void UpdateBulkAddProgress()
    {
        if (QueueViewModel.IsClosing) return;
        UpdateQueueActionAvailability();
        if (queueOperationBusy) return;
        OnQueueSourceChange();
        if (QueueViewModel.IsBulkAdding)
        {
            showingBulkAdd = true;
            ProgressTextButton.Visibility = Visibility.Visible;
            CountTextButton.Visibility = Visibility.Collapsed;
            ProgressText.Text = QueueViewModel.BulkAddText;
            QueueProgress.Value = QueueViewModel.BulkAddProgress;
        }
        else if (showingBulkAdd)
        {
            showingBulkAdd = false;
            ProgressTextButton.Visibility = Visibility.Collapsed;
            CountTextButton.Visibility = Visibility.Visible;
            QueueProgress.Value = 0;
            ShowInfoBar(QueueViewModel.BulkAddSeverity, QueueViewModel.BulkAddText, 5);
        }
    }

    private void QueueToolbar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateQueueToolbarLayout();

    private void QueueLayout_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateQueuePreviewLayout();

    private void UpdateQueuePreviewLayout()
    {
        if (updatingPreviewLayout || QueueLayout == null || PreviewPanel == null || CustomListView == null
            || QueueListRow == null || QueuePreviewRow == null || QueueLayout.ActualWidth <= 0) return;
        updatingPreviewLayout = true;
        try
        {
            var layout = QueuePreviewLayout.ForWidth(QueueLayout.ActualWidth);
            var showPreview = !layout.IsStacked || CustomListView.SelectedItem != null;
            Grid.SetRow(PreviewPanel, layout.IsStacked ? 4 : 0);
            Grid.SetRowSpan(PreviewPanel, layout.IsStacked ? 1 : 4);
            Grid.SetColumn(PreviewPanel, layout.IsStacked ? 0 : 1);
            Grid.SetColumnSpan(PreviewPanel, layout.IsStacked ? 2 : 1);
            PreviewPanel.Margin = layout.IsStacked ? new Thickness(0, 12, 0, 12) : new Thickness(12, -2, 0, 12);
            PreviewPanel.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;
            QueueListRow.Height = new GridLength(1, GridUnitType.Star);
            QueuePreviewRow.Height = layout.IsStacked && showPreview ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            PreviewPanel.SetResponsiveLayout(layout.IsStacked, layout.AvailablePreviewWidth);
        }
        finally { updatingPreviewLayout = false; }
    }
    private bool updatingQueueToolbar;
    private readonly Dictionary<ContentControl, Thickness> queueActionPadding = [];
    private readonly Dictionary<ContentControl, (string Text, double FontSize, double Width)> queueLabelWidths = [];

    internal static (bool IconOnly, bool Stacked) ComputeToolbarLayout(
        double availableWidth, double infoWidth, double fullActionsWidth, double compactActionsWidth)
    {
        const double gap = 8;
        if (availableWidth >= infoWidth + fullActionsWidth + gap) return (false, false);
        if (availableWidth >= infoWidth + compactActionsWidth + gap) return (true, false);
        return (true, true);
    }

    private double MeasureToolbarInfoWidth()
    {
        var textButton = ProgressTextButton.Visibility == Visibility.Visible ? ProgressTextButton : CountTextButton;
        var label = ProgressTextButton.Visibility == Visibility.Visible ? ProgressText : CountText;
        var text = label.Text ?? "";
        if (queueInfoTextWidth.Text != text || queueInfoTextWidth.FontSize != label.FontSize)
        {
            var sample = new TextBlock { Text = text, FontSize = label.FontSize, FontFamily = label.FontFamily, FontWeight = label.FontWeight };
            sample.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            queueInfoTextWidth = (text, label.FontSize, Math.Ceiling(sample.DesiredSize.Width));
        }
        var toggleWidth = CompactQueueButton.ActualWidth > 0 ? CompactQueueButton.ActualWidth : 34;
        var textChrome = textButton.Padding.Left + textButton.Padding.Right + textButton.BorderThickness.Left + textButton.BorderThickness.Right;
        return Math.Ceiling(toggleWidth + 4 + textChrome + queueInfoTextWidth.Width);
    }

    private void UpdateQueueToolbarLayout()
    {
        if (QueueToolbarInfo == null || QueueToolbarActions == null || QueueToolbar.ActualWidth <= 0) return;
        if (updatingQueueToolbar) return;
        updatingQueueToolbar = true;
        try
        {
            var countWidth = Math.Max(0, QueueToolbar.ActualWidth - (CompactQueueButton.ActualWidth > 0 ? CompactQueueButton.ActualWidth : 34) - 8);
            CountTextButton.MaxWidth = countWidth;
            ProgressTextButton.MaxWidth = countWidth;
            var actions = QueueToolbarActions.Children.OfType<ContentControl>().Where(child => child.Visibility == Visibility.Visible).ToList();
            var fullWidth = 0d;
            var compactWidth = 0d;
            var showFilterBadge = QueueFilterBadge is { Visibility: Visibility.Visible } && actions.Contains(QueueFilterButton);
            var badgeWidth = showFilterBadge ? 8 + (QueueFilterBadge.ActualWidth > 0 ? QueueFilterBadge.ActualWidth : 16) : 0d;
            foreach (var button in actions)
            {
                if (!queueActionPadding.ContainsKey(button)) queueActionPadding.Add(button, button.Padding);
                var padding = queueActionPadding[button];
                var border = button.BorderThickness.Left + button.BorderThickness.Right;
                var minPrimary = button is SplitButton ? SplitButtonMinPrimaryWidth : 32d;
                var splitSecondary = button is SplitButton ? SplitButtonSecondaryWidth : 0d;
                if (button.Content is not StackPanel panel || panel.Children.OfType<TextBlock>().FirstOrDefault() is not { } label)
                {
                    var iconWidth = Math.Ceiling(Math.Max(minPrimary, button.ActualWidth > 0 ? button.ActualWidth : padding.Left + padding.Right + border + 16 + splitSecondary));
                    fullWidth += iconWidth;
                    compactWidth += iconWidth;
                    continue;
                }
                if (!queueLabelWidths.TryGetValue(button, out var measured) || measured.Text != label.Text || measured.FontSize != label.FontSize)
                {
                    var measure = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontFamily = label.FontFamily, FontWeight = label.FontWeight };
                    measure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    measured = (label.Text, label.FontSize, measure.DesiredSize.Width);
                    queueLabelWidths[button] = measured;
                }
                var glyph = panel.Children.OfType<FontIcon>().FirstOrDefault();
                var glyphWidth = glyph?.ActualWidth is > 0 ? glyph.ActualWidth : 16d;
                fullWidth += Math.Ceiling(Math.Max(minPrimary, padding.Left + padding.Right + border + glyphWidth + 8 + measured.Width + 4) + splitSecondary);
                compactWidth += Math.Ceiling(Math.Max(minPrimary, 16 + border + glyphWidth + (button == QueueFilterButton && showFilterBadge ? badgeWidth : 0)) + splitSecondary);
                AutomationProperties.SetAutomationId(button, button.Name);
                if (string.IsNullOrEmpty(AutomationProperties.GetName(button)))
                    AutomationProperties.SetName(button, label.Text);
            }
            var spacingWidth = Math.Max(0, actions.Count - 1) * 8;
            fullWidth += badgeWidth + spacingWidth;
            compactWidth += spacingWidth;
            var infoWidth = MeasureToolbarInfoWidth();
            var (iconOnly, stacked) = ComputeToolbarLayout(QueueToolbar.ActualWidth, infoWidth, fullWidth, compactWidth);
            foreach (var button in actions)
            {
                if (button.Content is not StackPanel panel) continue;
                var padding = queueActionPadding[button];
                foreach (var label in panel.Children.OfType<TextBlock>()) label.Visibility = iconOnly ? Visibility.Collapsed : Visibility.Visible;
                foreach (var icon in panel.Children.OfType<FontIcon>()) icon.Margin = new Thickness(0);
                panel.Spacing = iconOnly && !(button == QueueFilterButton && showFilterBadge) ? 0 : 8;
                button.Padding = iconOnly ? new Thickness(8, padding.Top, 8, padding.Bottom) : padding;
                button.MinWidth = 32;
            }
            var row = stacked ? 1 : 0;
            QueueToolbarActions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            if (Grid.GetRow(QueueToolbarActions) == row) return;
            // Keep icon-only actions together below the count if the first row still cannot fit them.
            Grid.SetRow(QueueToolbarActions, row);
            Grid.SetColumn(QueueToolbarActions, stacked ? 0 : 1);
            Grid.SetColumnSpan(QueueToolbarActions, stacked ? 2 : 1);
            Grid.SetColumnSpan(QueueToolbarInfo, stacked ? 2 : 1);
            QueueToolbarActions.Margin = new Thickness(0, stacked ? 8 : 0, 0, 0);
        }
        finally { updatingQueueToolbar = false; }
    }

    private async void CreatePlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (albumExpansionBusy) { ShowInfoBar(InfoBarSeverity.Warning, "Wait for the album expansion to finish."); return; }
        if (playlistDialogOpen) return;
        if (QueueViewModel.IsBulkAdding || queueOperationBusy)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Wait for the queue task to finish before creating a playlist.");
            return;
        }
        ApplyPendingQueueFilter();
        if (IsQueueFiltered && ShownQueueRows.Count == 0)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "No shown tracks to upload.", 3);
            return;
        }
        playlistDialogOpen = true;
        try
        {
            UpdateQueueActionAvailability();
            var model = new PlaylistDialogViewModel(App.GetService<SourceRegistry>().All<IPlaylistWriter>(), ShownQueueRows.ToArray());
            var dialog = new CreatePlaylistDialog(model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
            await dialog.ShowAsync();
        }
        finally
        {
            playlistDialogOpen = false;
            UpdateQueueActionAvailability();
        }
    }

    private void InitPreviewPanelButtons()
    {
        var shareLinkButton = new AppBarButton() { Icon = new SymbolIcon(Symbol.Link), Label = "Link" };
        shareLinkButton.Click += (sender, e) => CopySongLink(PreviewPanel.GetSong());

        var downloadCoverButton = new AppBarButton() { Icon = new FontIcon { Glyph = "\uEE71" }, Label = "Save Cover" };
        downloadCoverButton.Click += async (sender, e) => await DownloadSongCover(PreviewPanel.GetSong());

        var removeButton = new AppBarButton() { Icon = new FontIcon { Glyph = "\uECC9" }, Label = "Remove" };
        removeButton.Click += async (sender, e) => await RemoveSongFromQueue(PreviewPanel.GetSong());

        AnimationHelper.AttachScaleAnimation(shareLinkButton);
        AnimationHelper.AttachSpringUpAnimation(downloadCoverButton);
        AnimationHelper.AttachScaleAnimation(removeButton);

        PreviewPanel.SetAppBarButtons(new List<AppBarButton> { downloadCoverButton, shareLinkButton, removeButton });
    }

    private async void ExpandAlbumButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not QueueObject { IsAlbum: true } album || albumExpansionBusy) return;
        if (IsQueueBusy || album.IsRunning || ApplicationActivity.Gate.IsInstalling)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Finish the current queue task or app update before expanding an album.");
            return;
        }
        albumExpansionBusy = true;
        UpdateQueueActionAvailability();
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Expand album into tracks?",
                Content = $"Replace \"{album.Title}\" with its individual tracks. Tracks already in the queue stay where they are and won't be added again. This does not download audio.",
                PrimaryButtonText = "Expand album", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            album.IsRunning = true;
            ShowInfoBarPermanent(InfoBarSeverity.Informational, "Loading album tracks...");
            IReadOnlyList<SongSearchObject> tracks;
            using (ApplicationActivity.Gate.EnterWork())
                tracks = await new QueueAlbumExpansion(App.GetService<SourceRegistry>()).LoadAsync(album);

            var selected = ReferenceEquals(CustomListView.SelectedItem, album);
            var content = App.MainWindow.Content as Control;
            var enabled = content?.IsEnabled ?? true;
            QueueAlbumExpansionPlan? plan;
            if (content != null) content.IsEnabled = false;
            try { plan = await QueueViewModel.ExpandAlbumAsync(album, tracks); }
            finally { if (content != null) content.IsEnabled = enabled; }
            if (plan == null)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "The album was removed while its tracks were loading. No tracks were added.");
                return;
            }
            conversionResults.OnRowsRemoved(new[] { album });
            UpdateLastResultsMenuState();
            if (selected && plan.Rows.FirstOrDefault(IsShown) is { } firstShown)
            {
                CustomListView.SelectedItem = firstShown;
                CustomListView.ScrollIntoView(firstShown);
            }
            ShowInfoBar(InfoBarSeverity.Success, $"Expanded album. Added {plan.Rows.Count} tracks; skipped {plan.Skipped} already queued or repeated tracks.", 8);
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Could not expand a queued album");
            ShowInfoBar(InfoBarSeverity.Error, error is InvalidOperationException ? error.Message : "Could not expand or save the album. Restart FluentDL to reload the saved queue.", 8);
        }
        finally
        {
            album.IsRunning = false;
            albumExpansionBusy = false;
            UpdateQueueActionAvailability();
            RefreshQueueSummary();
        }
    }

    private void ShareLinkButton_OnClick(object sender, RoutedEventArgs e)
    {
        var button = sender as FrameworkElement;
        var song = button?.Tag as SongSearchObject;

        CopySongLink(song);
    }

    private async void DownloadCoverButton_OnClick(object sender, RoutedEventArgs e)
    {
        var button = sender as FrameworkElement;
        var song = button?.Tag as SongSearchObject;

        await DownloadSongCover(song);
    }

    private async void RemoveButton_OnClick(object sender, RoutedEventArgs e)
    {
        var button = sender as FrameworkElement;
        var song = button?.Tag as SongSearchObject;

        await RemoveSongFromQueue(song);
    }

    private void OpenLocalButton_Click(object sender, RoutedEventArgs e)
    {
        var button = sender as FrameworkElement;
        var song = button?.Tag as SongSearchObject;

        if (song == null) return;
        if (!File.Exists(song.Id))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Track does not exist locally", 3);
            return;
        }

        var argument = $"/select, \"{song.Id}\"";
        System.Diagnostics.Process.Start("explorer.exe", argument);
    }

    private async void OpenSpekButton_Click(object sender, RoutedEventArgs e)
    {
        var button = sender as FrameworkElement;
        var song = button?.Tag as SongSearchObject;
        if (song == null || song.Source != SourceIds.Local || !File.Exists(song.Id))  // SongSearchObject.id for local tracks is the file path
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Track does not exist locally", 3);
            return;
        }
        await SpectrogramDialog.OpenSpectrogramDialog(song, this.XamlRoot);
    }

    private void CopySongLink(SongSearchObject? song)
    {
        if (song == null)
        {
            ShowInfoBar(InfoBarSeverity.Error, "Failed to copy source to clipboard");
            return;
        }

        var uri = ApiHelper.GetUrl(QueueObject.Unwrap(song));

        Clipboard.CopyToClipboard(uri);
        ShowInfoBar(InfoBarSeverity.Success, "Copied link to clipboard");
    }

    private async Task RemoveSongFromQueue(SongSearchObject? selectedSong)
    {
        if (selectedSong == null)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Error removing track from queue", 3);
            return;
        }

        if (queueOperationBusy || albumExpansionBusy || playlistDialogOpen)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Cannot remove track while queue is running", 3);
            return;
        }

        var removedRow = await QueueViewModel.Remove(selectedSong);
        if (removedRow != null)
        {
            conversionResults.OnRowsRemoved(new[] { removedRow });
            UpdateLastResultsMenuState();
        }
        if (QueueViewModel.Source.Count == 0) ClearConversionSummary();
        PreviewPanel.Clear();
    }

    private async Task DownloadSongCover(SongSearchObject? songObj)
    {
        // Check if the image is null
        if (songObj == null)
        {
            ShowInfoBar(InfoBarSeverity.Error, "Failed to download cover");
            return;
        }

        if (songObj.Source == SourceIds.Local && !File.Exists(songObj.Id))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Track does not exist locally", 3);
            return;
        }

        // Create file name
        var firstArtist = songObj.Artists.Split(",")[0].Trim();
        var isrcStr = !string.IsNullOrWhiteSpace(songObj.Isrc) ? $" [{songObj.Isrc}] " : "";
        var safeFileName = ApiHelper.GetSafeFilename(QueueObject.IsAlbumItem(songObj)
            ? $"{firstArtist} - {songObj.Title}{isrcStr}Cover Art.jpg" // an album has no track number; its code is a UPC
            : $"{songObj.TrackPosition}. {firstArtist} - {songObj.Title}{isrcStr}Cover Art.jpg");

        // Create a file save picker
        FileSavePicker savePicker = new() { SuggestedStartLocation = PickerLocationId.Downloads, SuggestedFileName = safeFileName, };
        savePicker.FileTypeChoices.Add("Image", new List<string>() { ".jpg", ".png" });

        // Retrieve the window handle (HWND) of the current WinUI 3 window
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

        // Initialize the file picker with the window handle (HWND)
        WinRT.Interop.InitializeWithWindow.Initialize(savePicker, hWnd);

        var file = await savePicker.PickSaveFileAsync();

        // Save bitmap image as jpg/png
        if (file != null)
        {
            byte[]? coverBytes;
            if (songObj.Source == SourceIds.Local)
            {
                coverBytes = await Task.Run(() => LocalExplorerViewModel.GetAlbumArtBytes(songObj.Id));
                if (coverBytes == null && !File.Exists(songObj.Id))
                {
                    ShowInfoBar(InfoBarSeverity.Warning, "Track does not exist locally", 3);
                    return;
                }
            }
            else
            {
                coverBytes = null;
                var coverUri = GetCoverUri(songObj);
                if (coverUri != null)
                {
                    try
                    {
                        coverBytes = await WebDownloads.GetBytesAsync(coverUri.AbsoluteUri);
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "Cover download failed");
                    }
                }
            }

            if (coverBytes == null)
            {
                ShowInfoBar(InfoBarSeverity.Error, "Failed to save cover", 5);
                return;
            }

            await File.WriteAllBytesAsync(file.Path, coverBytes);
            ShowInfoBar(InfoBarSeverity.Success, StatusMarkup.Format($"Cover saved to <a href='{file.Path}'>{file.Name}</a>"), 5, isMarkup: true);
        }

    }

    // The preview loads a larger cover than the queue thumbnail, so use it when it shows this track.
    private Uri? GetCoverUri(SongSearchObject song)
    {
        if (PreviewPanel.GetSong() is { } shown && shown.Id == song.Id && shown.Source == song.Source
            && PreviewPanel.GetImage()?.UriSource is { } previewUri)
        {
            return previewUri;
        }

        return Uri.TryCreate(song.ImageLocation, UriKind.Absolute, out var location)
            && (location.Scheme == Uri.UriSchemeHttp || location.Scheme == Uri.UriSchemeHttps)
                ? location
                : null;
    }

    private async void CustomListView_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSelectionChange) return;
        UpdateQueuePreviewLayout();
        // Get the selected item
        var selectedSong = (SongSearchObject)CustomListView.SelectedItem;
        if (selectedSong == null)
        {
            PreviewPanel.Clear();
            return;
        }

        PreviewPanel.Show();
        if (selectedSong.Source == SourceIds.Local)
        {
            await PreviewPanel.Update(selectedSong, LocalExplorerViewModel.GetMetadataObject(selectedSong.Id));
        }
        else
        {
            await PreviewPanel.Update(QueueObject.Unwrap(selectedSong));
        }
    }

    private async void ClearButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (modalDialogOpen || IsQueueBusy) return;
        ApplyPendingQueueFilter();
        if (ShownQueueRows.Count == 0) return;

        queueOperationBusy = true;
        UpdateQueueActionAvailability();
        try
        {
            var isFiltered = IsQueueFiltered;
            var candidateRows = ShownQueueRows.ToArray();
            var selectedSources = await ConfirmClearQueueAsync(isFiltered ? candidateRows : null);
            if (selectedSources == null || selectedSources.Count == 0)
            {
                return;
            }

            var autoBackupEnabled = await SettingsViewModel.GetSetting<bool?>(SettingsViewModel.AutoBackupEnabled) ?? true;
            bool onlyLocal = selectedSources.Count == 1 && selectedSources.Contains(SourceIds.Local);
            var rowsToRemove = QueueFilterView.SelectRowsToClear(candidateRows, selectedSources);

            if (autoBackupEnabled && !onlyLocal && rowsToRemove.Length > 0)  // Don't create backup if only clearing up local sources
            {
                var keep = await SettingsViewModel.GetSetting<int?>(SettingsViewModel.BackupRetentionCount) ?? 5;
                await DatabaseService.CreateBackup(keep);
            }

            var deletionCount = await QueueViewModel.RemoveRowsAsync(rowsToRemove);
            conversionResults.OnRowsRemoved(rowsToRemove);
            UpdateLastResultsMenuState();
            if (QueueViewModel.Source.Count == 0) ClearConversionSummary();
            ShowInfoBar(InfoBarSeverity.Informational, $"Cleared {deletionCount} items");
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, $"Failed to clear queue: {ex.Message}", 5);
        }
        finally
        {
            queueOperationBusy = false;
            UpdateQueueActionAvailability();
        }
    }

    private async Task<HashSet<string>?> ConfirmClearQueueAsync(QueueObject[]? shownRows)
    {
        ClearQueueDialog.XamlRoot = this.XamlRoot;
        ClearQueueDialog.Title = shownRows == null ? "Clear Sources" : "Clear shown items?";
        FilteredClearCountText.Visibility = shownRows == null ? Visibility.Collapsed : Visibility.Visible;
        filteredClearRows = shownRows;
        try
        {
            var shownSources = shownRows?.Select(row => row.Source).ToHashSet();
            foreach (var option in ClearOptions)
            {
                option.IsEnabled = shownSources == null || shownSources.Contains(option.Id);
                option.IsChecked = option.IsEnabled;
            }
            UpdateClearSourcesAllState();

            if (await ClearQueueDialog.ShowAsync() != ContentDialogResult.Primary) return null;
            var selectedSources = GetSelectedClearSources();
            return selectedSources.Count == 0 ? null : selectedSources;
        }
        finally { filteredClearRows = null; }
    }

    private HashSet<string> GetSelectedClearSources()
    {
        return ClearOptions.Where(option => option.IsChecked == true).Select(option => option.Id).ToHashSet();
    }

    private void ClearSourcesAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        var states = ClearOptions.Where(option => option.IsEnabled).Select(option => option.IsChecked).ToList();
        if (states.Count == 0)
        {
            return;
        }

        if (states.All(state => state == false))
        {
            SetClearSourceSelections(true);
            ClearSourcesAllCheckBox.IsChecked = true;
        }
        else
        {
            SetClearSourceSelections(false);
            ClearSourcesAllCheckBox.IsChecked = false;
        }
    }

    private void SetClearSourceSelections(bool isChecked)
    {
        foreach (var option in ClearOptions)
        {
            option.IsChecked = option.IsEnabled && isChecked;
        }
    }

    private void UpdateClearSourcesAllState()
    {
        var states = ClearOptions.Where(option => option.IsEnabled).Select(option => option.IsChecked).ToList();
        if (filteredClearRows is { } rows)
        {
            var selectedSources = GetSelectedClearSources();
            var count = rows.Count(row => selectedSources.Contains(row.Source));
            FilteredClearCountText.Text = $"Remove {count} shown {(count == 1 ? "item" : "items")} from the queue? Hidden items will stay in the queue.";
            ClearQueueDialog.IsPrimaryButtonEnabled = count > 0;
        }
        else
        {
            ClearQueueDialog.IsPrimaryButtonEnabled = true;
        }
        if (states.Count == 0)
        {
            ClearSourcesAllCheckBox.IsChecked = false;
            return;
        }

        if (states.All(state => state == true))
        {
            ClearSourcesAllCheckBox.IsChecked = true;
        }
        else if (states.All(state => state == false))
        {
            ClearSourcesAllCheckBox.IsChecked = false;
        }
        else
        {
            ClearSourcesAllCheckBox.IsChecked = null;
        }
    }

    private async void RestoreQueueButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (modalDialogOpen || IsQueueBusy) return;
        modalDialogOpen = true;
        try
        {
            var backups = DatabaseService.GetBackups();
            var backupOptions = BuildBackupOptions(backups, null);

            RestoreQueueDialog.XamlRoot = this.XamlRoot;
            RestoreQueueDialog.Title = "Restore queue";
            RestoreQueueDialog.CloseButtonText = "Cancel";
            RestoreQueueDialog.PrimaryButtonText = "Restore";
            RestoreQueueDialog.SecondaryButtonText = "Export";
            RestoreQueueDialog.DefaultButton = ContentDialogButton.Primary;
            RestoreQueueBackupComboBox.ItemsSource = backupOptions;
            RestoreQueueBackupComboBox.SelectedIndex = -1;
            UrlParser.ParseTextBlock(QueueBackupNoticeText,
                "Restore an automatic backup or import a user-created backup. Configure automatic backups at "
                + SettingsNavigation.Link(SettingsSection.Backups)
                + ".\nUse Browse to import a backup, or Export to save the current queue.", section =>
                {
                    if (queueOperationBusy) return;
                    RestoreQueueDialog.Hide();
                    SettingsNavigation.Open(section);
                });

            await RestoreQueueDialog.ShowAsync();
        }
        finally { modalDialogOpen = false; }
    }

    private void RestoreQueueDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (queueOperationBusy && !QueueViewModel.IsClosing) args.Cancel = true;
    }

    private async void RestoreQueueDialog_OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (IsQueueBusy) return;
        if (RestoreQueueBackupComboBox.SelectedItem is not BackupOption { File: not null } option)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Select a backup to restore", 3);
            return;
        }

        var deferral = args.GetDeferral();
        queueOperationBusy = true;
        RestoreQueueDialog.IsPrimaryButtonEnabled = RestoreQueueDialog.IsSecondaryButtonEnabled = false;
        ImportBackupButton.IsEnabled = RestoreQueueBackupComboBox.IsEnabled = false;
        UpdateQueueActionAvailability();
        try
        {
            var result = await QueueViewModel.RestoreFromBackupAsync(option.File.FullName);
            if (!result.Succeeded)
            {
                if (result.StorageReplaced)
                {
                    ClearConversionSummary();
                    ShowInfoBar(InfoBarSeverity.Error, $"Backup replaced the queue database, but reloading it failed: {result.ErrorMessage}. Restart FluentDL to reload.", 8);
                }
                else
                {
                    ShowInfoBar(InfoBarSeverity.Error, $"Failed to restore backup: {result.ErrorMessage}", 5);
                }
                return;
            }
            ClearConversionSummary();
            if (result.SkippedCount > 0)
                ShowInfoBar(InfoBarSeverity.Warning, $"Queue restored with {result.LoadedCount} items ({result.SkippedCount} skipped)", 5);
            else
                ShowInfoBar(InfoBarSeverity.Success, "Queue restored from backup", 3);
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, $"Failed to restore backup: {ex.Message}", 5);
        }
        finally
        {
            RestoreQueueDialog.IsPrimaryButtonEnabled = RestoreQueueDialog.IsSecondaryButtonEnabled = true;
            ImportBackupButton.IsEnabled = RestoreQueueBackupComboBox.IsEnabled = true;
            queueOperationBusy = false;
            UpdateQueueActionAvailability();
            deferral.Complete();
        }
    }

    private async void ImportBackupButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (queueOperationBusy) return;
        var file = await StoragePickerHelper.PickFileAsync([".zip"]);
        if (file == null)
        {
            return;
        }

        var fileInfo = new FileInfo(file.Path);
        if (!fileInfo.Exists)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Backup file not found", 3);
            return;
        }

        var backups = DatabaseService.GetBackups();
        var options = BuildBackupOptions(backups, fileInfo);
        RestoreQueueBackupComboBox.ItemsSource = options;
        RestoreQueueBackupComboBox.SelectedItem = options.FirstOrDefault(option =>
            option.File != null && option.File.FullName == fileInfo.FullName);
    }

    private async void RestoreQueueDialog_OnSecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (IsQueueBusy) return;
        var deferral = args.GetDeferral();
        queueOperationBusy = true;
        RestoreQueueDialog.IsPrimaryButtonEnabled = RestoreQueueDialog.IsSecondaryButtonEnabled = false;
        ImportBackupButton.IsEnabled = RestoreQueueBackupComboBox.IsEnabled = false;
        UpdateQueueActionAvailability();
        try
        {
            var suggestedName = $"{DatabaseService.BackupFilePrefix}{DateTime.UtcNow:yyyyMMdd_HHmmss}{BackupFileSuffix}";
            var file = await StoragePickerHelper.FileSavePickerAsync([".zip"], suggestedName);
            if (file == null)
            {
                args.Cancel = true;
                return;
            }

            await DatabaseService.CreateBackupAtPath(file.Path);
            ShowInfoBar(InfoBarSeverity.Success, "Backup exported", 3);
            RefreshBackupOptions();
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, $"Failed to export backup: {ex.Message}", 5);
        }
        finally
        {
            RestoreQueueDialog.IsPrimaryButtonEnabled = RestoreQueueDialog.IsSecondaryButtonEnabled = true;
            ImportBackupButton.IsEnabled = RestoreQueueBackupComboBox.IsEnabled = true;
            queueOperationBusy = false;
            UpdateQueueActionAvailability();
            deferral.Complete();
        }
    }

    private void RefreshBackupOptions()
    {
        var backups = DatabaseService.GetBackups();
        var options = BuildBackupOptions(backups, null);
        RestoreQueueBackupComboBox.ItemsSource = options;
        RestoreQueueBackupComboBox.SelectedIndex = -1;
    }

    private static List<BackupOption> BuildBackupOptions(List<FileInfo> backups, FileInfo? imported)
    {
        var options = backups
            .Select(backup => new BackupOption(GetBackupDisplayName(backup), backup))
            .ToList();

        if (imported != null && options.All(option => option.File?.FullName != imported.FullName))
        {
            options.Insert(0, new BackupOption(GetBackupDisplayName(imported), imported));
        }

        return options;
    }

    private static string GetBackupDisplayName(FileInfo backup)
    {
        var localTime = TryParseBackupTimestamp(backup.Name, out var parsed)
            ? parsed.ToLocalTime().ToString("g")
            : backup.LastWriteTime.ToString("g");
        return $"{localTime} - {backup.Name}";
    }

    private static bool TryParseBackupTimestamp(string fileName, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!fileName.StartsWith(DatabaseService.BackupFilePrefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(BackupFileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var core = fileName.Substring(DatabaseService.BackupFilePrefix.Length,
            fileName.Length - DatabaseService.BackupFilePrefix.Length - BackupFileSuffix.Length);
        return DateTimeOffset.TryParseExact(
            core,
            "yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private void CommandInput_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var suitableItems = new List<string>();
            var inputLower = sender.Text.ToLower().Trim();

            foreach (var command in LocalCommands.GetCommandList())
            {
                if (suitableItems.Count >= 10) // Limit the number of suggestions to 10
                {
                    break;
                }

                if (command.ToLower().Trim().StartsWith(inputLower))
                {
                    suitableItems.Add(command);
                }
            }

            if (suitableItems.Count == 0)
            {
                suitableItems.Add("No command found");
            }

            sender.ItemsSource = suitableItems;
        }
    }

    private void CommandInput_OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        sender.Text = args.SelectedItem.ToString(); // Set the text to the chosen suggestion
    }

    private void DirectoryInput_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var suitableItems = new List<string>();
            var inputLower = sender.Text.ToLower();
            // Remove everything except letters and numbers
            inputLower = Regex.Replace(inputLower, "[^a-zA-Z0-9]", "");

            foreach (var command in LocalCommands.GetPathList())
            {
                if (suitableItems.Count >= 10) // Limit the number of suggestions to 10
                {
                    break;
                }

                if (Regex.Replace(command.ToLower(), "[^a-zA-Z0-9]", "").Contains(inputLower)) // Compare only alphanumeric characters
                {
                    suitableItems.Add(command);
                }
            }

            if (suitableItems.Count == 0)
            {
                suitableItems.Add("No directory found");
            }

            sender.ItemsSource = suitableItems;
        }
    }

    private void DirectoryInput_OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        sender.Text = args.SelectedItem.ToString(); // Set the text to the chosen suggestion
    }

    // Required for animation to work
    private void PageInfoBar_OnCloseButtonClick(InfoBar sender, object args)
    {
        PageInfoBar.Opacity = 0;
    }

    private void ShowInfoBar(InfoBarSeverity severity, string message, int seconds = 2, string title = "", bool isMarkup = false)
    {
        title = StatusMarkup.Text(title.Trim());
        message = isMarkup ? message.Trim() : StatusMarkup.Text(message.Trim());
        dispatcherQueue.TryEnqueue(() =>
        {
            if (QueueViewModel.IsClosing) return;
            dispatcherTimer.Stop();
            PageInfoBar.IsOpen = true;
            PageInfoBar.Opacity = 1;
            PageInfoBar.Severity = severity;
            PageInfoBar.ActionButton = null;
            InfoBarWidth.Update(InfobarContent, hold: false);
            //PageInfoBar.Title = title;

            if (!string.IsNullOrWhiteSpace(title))
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, $"<b>{title}</b>   {message}");
            }
            else
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, message);
            }
            dispatcherTimer.Interval = TimeSpan.FromSeconds(seconds);
            dispatcherTimer.Start();
        });
    }

    private void ShowInfoBarPermanent(InfoBarSeverity severity, string message, string title = "", string buttonText = "", bool isMarkup = false)
    {
        title = StatusMarkup.Text(title.Trim());
        message = isMarkup ? message.Trim() : StatusMarkup.Text(message.Trim());
        dispatcherQueue.TryEnqueue(() =>
        {
            if (QueueViewModel.IsClosing) return;
            dispatcherTimer.Stop();
            PageInfoBar.IsOpen = true;
            PageInfoBar.Opacity = 1;
            PageInfoBar.Severity = severity;
            PageInfoBar.ActionButton = null;
            InfoBarWidth.Update(InfobarContent, hold: IsConverting); // progress text changes during a run

            //PageInfoBar.Title = title;
            if (!string.IsNullOrWhiteSpace(title))
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, $"<b>{title}</b>    {message}");
            }
            else
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, message);
            }
        });
    }

    private void ForceHideInfoBar()
    {
        dispatcherQueue.TryEnqueue(() =>
        {
            PageInfoBar.Opacity = 0;
            if (dispatcherTimer.IsEnabled)
            {
                dispatcherTimer.Stop();
            }

            // Set IsOpen to false after 0.25 seconds
            Task.Factory.StartNew(() =>
            {
                System.Threading.Thread.Sleep(250);
                try
                {
                    dispatcherQueue.TryEnqueue(() =>
                    {
                        PageInfoBar.IsOpen = false;
                    });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.Message);
                }
            });
        });
    }

    private void ShowSignInRequired(SourceSignInRequiredException error)
    {
        if (SettingsNavigation.ForSource(error.SourceId) is not { } section) return;
        ShowSettingsNotice(error.Message, section);
    }

    private void ShowSettingsNotice(string message, SettingsSection section)
    {
        ShowInfoBarPermanent(InfoBarSeverity.Warning, SettingsNavigation.WithLink(message, section), isMarkup: true);
        dispatcherQueue.TryEnqueue(() =>
        {
            InfobarProgress.Visibility = Visibility.Collapsed;
        });
    }

    // Event handler to close the info bar and stop the timer (only ticks once)
    private void DispatcherTimer_Tick(object? sender, object? e)
    {
        var timer = sender as DispatcherTimer;
        if (timer == null || !timer.IsEnabled) return; // Already closed

        PageInfoBar.Opacity = 0;
        timer.Stop();

        Task.Factory.StartNew(() =>
        {
            System.Threading.Thread.Sleep(250);
            try // Can crash if app is closed
            {
                dispatcherQueue.TryEnqueue(() =>
                {
                    PageInfoBar.IsOpen = false;
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
            }
        });
    }

    private void OutputDialog_OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string text;
        OutputTextBox.Document.GetText(Microsoft.UI.Text.TextGetOptions.None, out text); // Get the text from the RichEditBox
        Clipboard.CopyToClipboard(text);
        ShowInfoBar(InfoBarSeverity.Success, "Copied to clipboard");
    }

    private string? GetOutputSource()
    {
        return OutputComboBox.SelectedItem as string;
    }

    // The output list shows display names; this maps the selected one back to its source id.
    private string? GetOutputSourceId()
    {
        var displayName = GetOutputSource();
        return SourceCatalog.All.FirstOrDefault(s => s.DisplayName == displayName)?.Id;
    }

    private async void ConvertDialogOpenButton_OnClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (modalDialogOpen || IsQueueBusy) return;
        ApplyPendingQueueFilter();
        if (ShownQueueRows.Count == 0)
        {
            ShowInfoBar(InfoBarSeverity.Warning, IsQueueFiltered ? "No shown tracks match the active filter." : "No tracks to convert.", 3);
            return;
        }
        // Pre-select existing sources
        var sources = new HashSet<string>();
        foreach (var song in ShownQueueRows)
        {
            sources.Add(song.Source);
        }

        // Only sources that are in the queue can be selected
        foreach (var option in ConversionOptions)
        {
            option.IsChecked = sources.Contains(option.Id);
            option.IsEnabled = option.IsChecked == true;
        }

        // Show conversion dialog
        modalDialogOpen = true;
        try
        {
            ConversionDialog.XamlRoot = this.XamlRoot;
            await ConversionDialog.ShowAsync();
        }
        finally { modalDialogOpen = false; }
    }

    private async void LastConversionResultsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (modalDialogOpen || IsQueueBusy || conversionResults.IsEmpty) return;
        queueOperationBusy = true;
        UpdateQueueActionAvailability();
        try
        {
            await ShowConversionDialog();
        }
        finally
        {
            queueOperationBusy = false;
            UpdateQueueActionAvailability();
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!QueueViewModel.IsClosing) action();
            }
            catch (Exception error) { done.TrySetException(error); return; }
            done.TrySetResult();
        }))
        {
            done.TrySetResult();
        }
        return done.Task;
    }

    /// <summary>
    /// Downloads a queued album, then replaces its row with one row per track in album order: the local file for each
    /// downloaded track, or the streaming track with an error badge for one that failed, so it can be retried. Each
    /// result is reported with its place in the album.
    /// </summary>
    private async Task<bool> DownloadQueuedAlbumAsync(QueueObject row, string directory, IProgress<ProgressData> progress, int queueIndex)
    {
        var album = (AlbumSearchObject)QueueObject.Unwrap(row);
        List<AlbumTrackDownloadOutcome> outcomes;
        try
        {
            outcomes = await downloads.DownloadAlbumWithOutcomesAsync(album, directory, progress);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Queued album download failed");
            conversionResults.Record(row, new ConversionResultEntry(StatusLevel.Error, row, (queueIndex, 0)), liveRow: row);
            await RunOnUiAsync(() =>
            {
                row.ConversionStatus = QueueConversionStatus.Error;
                ShowInfoBar(InfoBarSeverity.Error, $"{row.Title}: {ex.Message}", 5);
            });
            return true;
        }

        var recorded = false;
        var done = new TaskCompletionSource();
        if (!dispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var entries = new List<(int Order, StatusLevel Level, SongSearchObject Song, QueueConversionStatus Status)>();
                foreach (var resolved in QueueAlbumDownload.Resolve(outcomes, LocalExplorerViewModel.ParseFile))
                {
                    if (resolved.Song.Source == SourceIds.Local)
                        resolved.Song.LocalBitmapImage = await LocalExplorerViewModel.GetBitmapImageAsync(resolved.Song.Id);
                    var status = QueueObject.ToConversionStatus(resolved.Level);
                    entries.Add((resolved.Order, resolved.Level, resolved.Song, status));
                }
                if (entries.Count == 0)
                {
                    row.ConversionStatus = QueueConversionStatus.Error;
                    conversionResults.Record(row, new ConversionResultEntry(StatusLevel.Error, row, (queueIndex, 0)), liveRow: row);
                    recorded = true;
                    return;
                }

                var createdItems = new List<(int Order, StatusLevel Level, QueueObject Row)>();
                foreach (var entry in entries.OrderBy(e => e.Order))
                {
                    // ReplaceWithMany gives each track its own position.
                    var created = await QueueViewModel.CreateQueueObject(entry.Song, row.QueueCounter) ?? new QueueObject(entry.Song);
                    created.ConversionStatus = entry.Status;
                    createdItems.Add((entry.Order, entry.Level, created));
                }
                var rows = createdItems.Select(item => item.Row).ToList();
                if (queueFilterView != null && queueFilterView.IsShown(row))
                    queueFilterView.PinRows(rows);
                var accepted = await QueueViewModel.ReplaceWithMany(row, rows);
                if (accepted != null)
                {
                    var acceptedSet = new HashSet<QueueObject>(accepted, ReferenceEqualityComparer.Instance);
                    var trackEntries = new List<(ConversionResultEntry Entry, QueueObject? TrackedRow)>(createdItems.Count);
                    foreach (var item in createdItems)
                    {
                        var trackedRow = acceptedSet.Contains(item.Row)
                            ? item.Row
                            : QueueViewModel.Source.FirstOrDefault(existing => QueueTrackReplacement.KeyOf(existing) == QueueTrackReplacement.KeyOf(item.Row));
                        trackEntries.Add((new ConversionResultEntry(item.Level, item.Row, (queueIndex, item.Order)), trackedRow));
                    }
                    conversionResults.RecordAlbumDownload(row, trackEntries);
                    recorded = trackEntries.Count > 0;
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Could not show the downloaded album's tracks in the queue");
                row.ConversionStatus = QueueConversionStatus.Warning;
                conversionResults.Record(row, new ConversionResultEntry(StatusLevel.Warning, row, (queueIndex, 0)), liveRow: row);
                recorded = true;
                ShowInfoBar(InfoBarSeverity.Error, $"Could not update the downloaded album in the queue: {ex.Message}. Restart FluentDL to reload the saved queue.", 10);
            }
            finally
            {
                done.TrySetResult();
            }
        })) throw new InvalidOperationException("The queue window is no longer available.");
        await done.Task;
        return recorded;
    }

    private Task ConversionTask(IEnumerable<string> selectedSources, string outputSource) =>
        UiOperation.RunAsync(async () =>
        {
            if (IsQueueBusy) return;
            ApplyPendingQueueFilter();
            queueOperationBusy = true;
            try
            {
                UpdateQueueActionAvailability();
                await ConversionTaskCoreAsync(selectedSources, outputSource);
            }
            finally
            {
                if (queueFilterView != null) queueFilterView.Pinned = false;
                queueOperationBusy = false;
                UpdateQueueActionAvailability();
            }
        }, error =>
        {
            if (error is SourceSignInRequiredException signIn) ShowSignInRequired(signIn);
            else ShowInfoBar(InfoBarSeverity.Error, $"Could not start or complete the queue operation: {error.Message}", 10);
        });

    private async Task ConversionTaskCoreAsync(IEnumerable<string> selectedSources, string outputSource)
    {
        if (albumExpansionBusy) { ShowInfoBar(InfoBarSeverity.Warning, "Wait for the album expansion to finish."); return; }
        if (ApplicationActivity.Gate.IsInstalling) { ShowInfoBar(InfoBarSeverity.Warning, "Wait for the app update to finish."); return; }
        using var activity = ApplicationActivity.Gate.EnterWork();
        var songsToConvert = QueueFilterView.SelectRowsToConvert(QueueViewModel.Source, IsShown, selectedSources, outputSource);

        int totalCount = songsToConvert.Count();
        if (totalCount == 0)
        {
            ShowInfoBar(InfoBarSeverity.Warning, $"No tracks to {(outputSource == SourceIds.Local ? "download" : "convert")}", 3);
            return;
        }

        if (outputSource == SourceIds.Local)
        {
            try { await downloads.EnsureDownloadAccessAsync(songsToConvert.Select(item => (SongSearchObject)item.Song)); }
            catch (SourceSignInRequiredException error) { ShowSignInRequired(error); return; }
        }

        // Set download location if output is local and ask before download is enabled or download directory is not set
        var directory = await SettingsViewModel.GetSetting<string>(SettingsViewModel.DownloadDirectory);
        if (outputSource == SourceIds.Local && (await SettingsViewModel.GetSetting<bool>(SettingsViewModel.AskBeforeDownload) || string.IsNullOrWhiteSpace(directory)))
        {
            directory = await StoragePickerHelper.GetDirectory();
            if (directory == null)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "Download cancelled. No folder selected.");
                return;
            }
        }

        // Clear preview pane when source is being edited
        PreviewPanel.Clear();

        // Pin the active filter and snapshot initially hidden rows so merged hidden targets stay protected across the whole run.
        var protectedHiddenRows = queueFilterView != null
            ? new HashSet<QueueObject>(QueueViewModel.Source.Where(row => !queueFilterView.IsShown(row)), ReferenceEqualityComparer.Instance)
            : null;
        if (queueFilterView != null) queueFilterView.Pinned = true;
        var rowsToProcess = songsToConvert.Select(item => item.Song).ToList();

        // Clear queue command running progress only for rows in this run.
        QueueViewModel.Reset(rowsToProcess);
        // Reset back to normal
        ProgressTextButton.Visibility = Visibility.Collapsed;
        CountTextButton.Visibility = Visibility.Visible;
        QueueProgress.Value = 0;

        using var conversionCancellation = new CancellationTokenSource();
        cancellationTokenSource = conversionCancellation;

        // Keep active badged results from earlier runs in the session summary, dropping only already-undone entries.
        conversionResults.BeginRun(QueueViewModel.Source);
        var recordedInRun = 0;
        pendingConversionRows.Clear();
        ConversionRollbackErrorBar.IsOpen = false;
        UpdateLastResultsMenuState();

        void conversionUpdateCallback(QueueObject sourceRow, StatusLevel level, SongSearchObject item, (int Queue, int Track) order, bool usedLlm = false)
        {
            if (level is not (StatusLevel.Success or StatusLevel.Warning or StatusLevel.Error))
                throw new Exception("Unspecified severity in callback");
            conversionResults.Record(sourceRow, new ConversionResultEntry(level, item, order, usedLlm), liveRow: sourceRow);
            Interlocked.Exchange(ref recordedInRun, 1);
        }

        // For to local output. Each album counts as its tracks.
        var trackTotal = songsToConvert.Sum(x => x.Song.AlbumTracksCount is > 0 and var n ? n : 1);
        using var downloadHelper = new DownloadProgressHelper(StatusMarkup.Format($"Queue to <a href='{directory}'>{directory}</a>"), trackTotal);
        downloadHelper.ProgressUpdated += (sender, args) =>
        {
            var finalStr = args.DisplayString;
            var progress = args.ProgressValue;
            var preparing = args.Preparing;
            dispatcherQueue.TryEnqueue(() =>
            {
                if (!downloadHelper.IsRunning) return;
                QueueProgress.IsIndeterminate = preparing;
                QueueProgress.Value = Math.Clamp(progress * 100, 0, 100);
                ShowInfoBarPermanent(InfoBarSeverity.Informational, finalStr, title: "Downloading", isMarkup: true);
            });
        };
        var progress = new Progress<ProgressData>(downloadHelper.UpdateProgressLoop);

        try
        {
            // Infobar notification
            if (outputSource == SourceIds.Local)
            {
                ShowInfoBarPermanent(InfoBarSeverity.Informational, StatusMarkup.Format($"Saving {trackTotal} tracks to <a href='{directory}'>{directory}</a>"), title: "Download in Progress", isMarkup: true);
            }
            else
            {
                ShowInfoBarPermanent(InfoBarSeverity.Informational, $"Converting selected input sources to {GetOutputSource()}", title: "Conversion in Progress");
            }

            // Prepare UI
            DownloadAllButton.Visibility = ConvertDialogOpenButton.Visibility = ClearButton.Visibility = MoreActionsButton.Visibility = Visibility.Collapsed; // Hide buttons
            ConvertStopButton.Visibility = Visibility.Visible; // Show stop button
            UpdateQueueToolbarLayout();

            // Other initialization
            if (outputSource == SourceIds.Local)
            {
                downloadHelper.StartLoop();
            }
            IsConverting = true;
            int processedCount = 0;
            var token = conversionCancellation.Token;
            var conversionClock = Stopwatch.StartNew();
            var conversionEta = new EtaEstimator();

            var downloadThreads = await SettingsViewModel.GetSetting<int?>(SettingsViewModel.ConversionThreads) ?? 1;
            await QueueConversionBatch.RunAsync(songsToConvert, Math.Max(1, downloadThreads), async (x, workerToken) =>
            {
                var song = x.Song;
                var index = x.OriginalIndex;
                void Report(StatusLevel level, SongSearchObject result, string? location = null) =>
                    conversionUpdateCallback(song, level, result, (index, 0));
                var outcome = new QueueConversionOutcome(Report);
                try
                {
                    workerToken.ThrowIfCancellationRequested();
                    dispatcherQueue.TryEnqueue(() =>
                    {
                        if (!QueueViewModel.IsClosing && !workerToken.IsCancellationRequested) song.IsRunning = true;
                    });

                    SongSearchObject? newSongObj = null;
                    MatchKind? matchKind = null;
                    var usedLlm = false;
                    string? fileLocation = null;
                    if (outputSource == SourceIds.Local && song.IsAlbum)
                    {
                        if (await DownloadQueuedAlbumAsync(song, directory, progress, index))
                            Interlocked.Exchange(ref recordedInRun, 1);
                        return;
                    }
                    if (outputSource == SourceIds.Local)
                    {
                        fileLocation = await downloads.DownloadObject(song, directory, progress, outcome.Report, outcome.MarkLlmUsed);
                        newSongObj = song;
                    }
                    else
                    {
                        var match = await conversions.FindEquivalentAsync(QueueObject.Unwrap(song), outputSource, workerToken);
                        workerToken.ThrowIfCancellationRequested();
                        matchKind = match.Kind;
                        usedLlm = match.UsedLlm;
                        newSongObj = match.Track;
                    }

                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!dispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            if (QueueViewModel.IsClosing) return;
                            // Completed downloads still need their queue/file bookkeeping after Stop.
                            if (outputSource != SourceIds.Local && workerToken.IsCancellationRequested) return;
                            Func<QueueObject, bool>? isProtectedHidden = protectedHiddenRows != null
                                ? row => protectedHiddenRows.Contains(row) || (queueFilterView != null && !queueFilterView.IsShown(row))
                                : null;
                            if (newSongObj != null)
                            {
                                if (outputSource == SourceIds.Local)
                                {
                                    var badgeLevel = outcome.Level;
                                    var localSong = LocalExplorerViewModel.ParseFile(fileLocation);

                                    if (localSong != null)
                                    {
                                        localSong.LocalBitmapImage = await LocalExplorerViewModel.GetBitmapImageAsync(fileLocation);
                                        var created = await QueueViewModel.CreateQueueObject(localSong, song.QueueCounter);
                                        QueueTrackReplacement.Result? replacement;
                                        pendingConversionRows.Add(song);
                                        if (created != null) pendingConversionRows.Add(created);
                                        try
                                        {
                                            replacement = await QueueViewModel.ReplaceAsync(song, created, isProtectedHidden);
                                        }
                                        finally
                                        {
                                            pendingConversionRows.Remove(song);
                                            if (created != null) pendingConversionRows.Remove(created);
                                        }

                                        if (replacement != null && created != null)
                                        {
                                            var merged = !ReferenceEquals(replacement.Row, created);
                                            if (replacement.KeptProtectedHidden) protectedHiddenRows?.Add(replacement.Row);
                                            if (merged) queueFilterView?.PinAndShow(replacement.Row);
                                            else created.ConversionStatus = QueueObject.ToConversionStatus(badgeLevel);
                                            // List the downloaded file with its embedded cover alongside the original online track.
                                            conversionResults.Record(
                                                song,
                                                new ConversionResultEntry(
                                                    badgeLevel,
                                                    beforeItem: song,
                                                    afterQueueRow: created,
                                                    order: (index, 0),
                                                    mergedWithExisting: merged,
                                                    isLocalDownload: true,
                                                    initialRetainedRow: merged ? replacement.Row : null,
                                                    displacedRows: replacement.DisplacedRows,
                                                    rollbackState: conversionRollbackState,
                                                    usedLlm: outcome.UsedLlm),
                                                liveRow: merged ? null : created);
                                            Interlocked.Exchange(ref recordedInRun, 1);
                                        }
                                    }
                                    else // Can happen when trying to parse opus files or when download failed
                                    {
                                        song.ConversionStatus = QueueObject.ToConversionStatus(badgeLevel);
                                    }
                                }
                                else
                                {
                                    var badgeLevel = matchKind == MatchKind.Exact ? StatusLevel.Success : StatusLevel.Warning;
                                    var created = await QueueViewModel.CreateQueueObject(newSongObj, song.QueueCounter);
                                    QueueTrackReplacement.Result? replacement;
                                    pendingConversionRows.Add(song);
                                    if (created != null) pendingConversionRows.Add(created);
                                    try
                                    {
                                        replacement = await QueueViewModel.ReplaceAsync(song, created, isProtectedHidden);
                                    }
                                    finally
                                    {
                                        pendingConversionRows.Remove(song);
                                        if (created != null) pendingConversionRows.Remove(created);
                                    }

                                    if (replacement != null && created != null)
                                    {
                                        var merged = !ReferenceEquals(replacement.Row, created);
                                        if (replacement.KeptProtectedHidden) protectedHiddenRows?.Add(replacement.Row);
                                        if (merged) queueFilterView?.PinAndShow(replacement.Row);
                                        else created.ConversionStatus = QueueObject.ToConversionStatus(badgeLevel);
                                        conversionResults.Record(
                                            song,
                                            new ConversionResultEntry(
                                                badgeLevel,
                                                beforeItem: song,
                                                afterQueueRow: created,
                                                order: (index, 0),
                                                mergedWithExisting: merged,
                                                isLocalDownload: false,
                                                initialRetainedRow: merged ? replacement.Row : null,
                                                displacedRows: replacement.DisplacedRows,
                                                rollbackState: conversionRollbackState,
                                                usedLlm: usedLlm),
                                            liveRow: merged ? null : created);
                                        Interlocked.Exchange(ref recordedInRun, 1);
                                    }
                                    else
                                    {
                                        conversionUpdateCallback(song, badgeLevel, created ?? newSongObj, (index, 0), usedLlm);
                                    }
                                }
                            }
                            else
                            {
                                if (outputSource != SourceIds.Local) outcome.Report(StatusLevel.Error, song);
                                song.ConversionStatus = QueueConversionStatus.Error;
                            }
                        }
                        catch (Exception error) { tcs.TrySetException(error); }
                        finally { tcs.TrySetResult(); }
                    })) tcs.TrySetException(new InvalidOperationException("The queue UI is no longer available."));

                    // Keep each worker's slot until its UI and persistence work has drained.
                    await tcs.Task;
                }
                catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
                {
                    // Stop is not a failed conversion. Leave the queued track and its badge unchanged.
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Queued track conversion failed");
                    outcome.Report(StatusLevel.Error, song);
                    await RunOnUiAsync(() => song.SetConversionStatus(QueueConversionStatus.Error, Windows.UI.Color.FromArgb(255, 255, 0, 0)));
                }
                finally
                {
                    var processCaptured = Interlocked.Increment(ref processedCount);
                    var elapsedCaptured = conversionClock.Elapsed;
                    dispatcherQueue.TryEnqueue(() =>
                    {
                        if (QueueViewModel.IsClosing) return;
                        song.IsRunning = false;
                        if (outputSource != SourceIds.Local && IsConverting && !workerToken.IsCancellationRequested)
                        {
                            QueueProgress.Value = 100.0 * processCaptured / totalCount;
                            var eta = conversionEta.Update((double)processCaptured / totalCount, elapsedCaptured);
                            ShowInfoBarPermanent(InfoBarSeverity.Informational,
                                $"Converting to {GetOutputSource()} \u2022 {DownloadProgressHelper.FormatCountedPercent(QueueProgress.Value, processCaptured, totalCount)}{(eta != null ? " \u2022 " + eta : "")}",
                                title: "Conversion in Progress");
                        }
                    });
                }
            }, token);

            if (!token.IsCancellationRequested && (await SettingsViewModel.GetSetting<bool?>(SettingsViewModel.Notifications) ?? false))
            {
                App.GetService<IAppNotificationService>().Show(string.Format("QueueCompletePayload".GetLocalized(), AppContext.BaseDirectory));
            }
        }
        finally
        {
            // Resetting UI
            dispatcherQueue.TryEnqueue(() =>
            {
                QueueProgress.IsIndeterminate = false;
                QueueProgress.Value = 0;  // Ensures this happens after currently queued progress changes
            });

            DownloadAllButton.Visibility = ConvertDialogOpenButton.Visibility = ClearButton.Visibility = MoreActionsButton.Visibility = Visibility.Visible; // Show buttons
            ConvertStopText.Text = "Stop"; // Reset stop button text
            ConvertStopButton.IsEnabled = true;
            ConvertStopButton.Visibility = Visibility.Collapsed; // Hide stop button
            IsConverting = false;
            if (queueFilterView != null) queueFilterView.Pinned = false;
            RefreshQueueSummary();
            UpdateQueueToolbarLayout();

            if (outputSource == SourceIds.Local)
            {
                downloadHelper.StopLoop();
            }

            ForceHideInfoBar();
            UpdateLastResultsMenuState();

            if (!conversionResults.IsEmpty && Volatile.Read(ref recordedInRun) != 0)
                await ShowConversionDialog();
        }
    }

    private async void DownloadAllButton_Click(object sender, RoutedEventArgs e)
    {
        string outputSource = SourceIds.Local;
        var selectedSources = SourceCatalog.All.Where(s => s.Id != SourceIds.Local).Select(s => s.Id).ToList(); // All sources except local

        await ConversionTask(selectedSources, outputSource);
    }

    private async void ConversionDialog_OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Check for valid input
        if (GetOutputSource() == null)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Please select an output source.", 3);
            return;
        }

        if (ConversionOptions.All(option => option.IsChecked == false))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "Please select at least one input source.", 3);
            return;
        }

        var outputSource = GetOutputSourceId()!;
        var selectedSources = ConversionOptions.Where(option => option.IsChecked == true).Select(option => option.Id).ToHashSet();

        await ConversionTask(selectedSources, outputSource);
    }

    private void ConvertStopButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsConverting) // If currently converting
        {
            ConvertStopText.Text = "Stopping ...";
            ConvertStopButton.IsEnabled = false;
            cancellationTokenSource?.Cancel();
        }
    }

    private void ConversionTabView_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        => RefreshConversionResults();

    private void ConversionResultsDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (conversionRollbackState.IsBusy && !QueueViewModel.IsClosing) args.Cancel = true;
    }

    private void ShowConversionRollbackError(InfoBarSeverity severity, string message)
    {
        ConversionRollbackErrorBar.Severity = severity;
        ConversionRollbackErrorBar.Message = message;
        ConversionRollbackErrorBar.IsOpen = true;
    }

    private async void ConversionRollbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (conversionRollbackState.IsBusy || (sender as FrameworkElement)?.Tag is not ConversionResultEntry entry || !entry.CanRollback) return;
        if (!conversionResults.Contains(entry)) return;
        if (QueueViewModel.IsBulkAdding)
        {
            ShowConversionRollbackError(InfoBarSeverity.Warning, "Wait for tracks to finish being added to the queue.");
            return;
        }
        conversionRollbackState.IsBusy = true;
        ConversionRollbackErrorBar.IsOpen = false;
        try
        {
            var allEntries = conversionResults.Values.ToList();
            Func<QueueObject, bool>? isProtectedHidden = queueFilterView != null ? row => !queueFilterView.IsShown(row) : null;
            var (succeeded, errorMessage) = await QueueViewModel.ToggleConversionRollbackAsync(entry, allEntries, isProtectedHidden);
            if (!succeeded)
            {
                if (!QueueViewModel.IsClosing)
                    ShowConversionRollbackError(InfoBarSeverity.Warning, errorMessage ?? "Could not update this track in the queue.");
                return;
            }
            if (conversionResults.OnRollbackToggled(QueueViewModel.Source))
            {
                var values = conversionResults.Values;
                ViewModel.SuccessCount = values.Count(item => item.Level == StatusLevel.Success);
                ViewModel.WarningCount = values.Count(item => item.Level == StatusLevel.Warning);
                ViewModel.ErrorCount = values.Count(item => item.Level == StatusLevel.Error);
                UpdateLastResultsMenuState();
                RefreshConversionResults();
            }
            UpdateConversionRestoredBanner();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not roll back conversion result");
            if (!QueueViewModel.IsClosing)
                ShowConversionRollbackError(InfoBarSeverity.Error, $"Could not roll back track: {ex.Message}");
        }
        finally
        {
            conversionRollbackState.IsBusy = false;
        }
    }

    private void UpdateConversionRestoredBanner()
    {
        var restored = conversionResults.Values.Count(entry => entry.IsRolledBack);
        if (restored == 0)
        {
            ConversionRestoredText.Visibility = Visibility.Collapsed;
            return;
        }
        var anyLocal = conversionResults.Values.Any(entry => entry.IsRolledBack && entry.IsLocalDownload);
        ConversionRestoredText.Text = (restored == 1
            ? "1 track restored to its original queue item."
            : $"{restored} tracks restored to their original queue items.")
            + (anyLocal ? " Downloaded audio files remain on disk." : "");
        ConversionRestoredText.Visibility = Visibility.Visible;
    }

    internal static double ComputeConversionDialogWidth(double xamlRootWidth, bool hasComparisons)
    {
        var targetWidth = hasComparisons ? 880d : 520d;
        if (xamlRootWidth <= 0) return targetWidth;
        var available = Math.Max(0, xamlRootWidth - 96);
        return Math.Min(targetWidth, available);
    }

    private void RefreshConversionResults()
    {
        var selectedItem = ConversionTabView.SelectedItem as TabViewItem;
        // Set items source based on selected tab
        if (selectedItem == SuccessTab)
        {
            var items = conversionResults.GetOrdered(QueueViewModel.Source, StatusLevel.Success);
            var llmCount = items.Count(entry => entry.UsedLlm);
            ConversionListView.ItemsSource = items;
            TabInfoBar.Severity = InfoBarSeverity.Success;
            TabInfoBar.Content = llmCount > 0
                ? $"Exact conversions using ISRC or other ids ({llmCount} matched with LLM fallback)"
                : "Exact conversions using ISRC or other ids";
            NoConversionText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (selectedItem == WarningTab)
        {
            var items = conversionResults.GetOrdered(QueueViewModel.Source, StatusLevel.Warning);
            var llmCount = items.Count(entry => entry.UsedLlm);
            ConversionListView.ItemsSource = items;
            TabInfoBar.Severity = InfoBarSeverity.Warning;
            TabInfoBar.Content = llmCount > 0
                ? $"Attempted conversions using metadata ({llmCount} matched with LLM fallback)"
                : "Attempted conversions using metadata";
            NoConversionText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (selectedItem == ErrorTab)
        {
            var items = conversionResults.GetOrdered(QueueViewModel.Source, StatusLevel.Error);
            ConversionListView.ItemsSource = items;
            TabInfoBar.Severity = InfoBarSeverity.Error;
            TabInfoBar.Content = "Failed conversions";
            NoConversionText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal static IReadOnlyList<ConversionResultEntry> OrderedConversionResults(
        IEnumerable<ConversionResultEntry> results, StatusLevel? level = null) =>
        results.Where(entry => level == null || entry.Level == level.Value)
            .OrderBy(entry => entry.Order.Queue)
            .ThenBy(entry => entry.Order.Track)
            .ToList();

    private async Task ShowConversionDialog()
    {
        ConversionResultsDialog.XamlRoot = this.XamlRoot;
        ConversionResultsDialog.RequestedTheme = this.ActualTheme;

        // Set the counts
        ViewModel.SuccessCount = conversionResults.Values.Count(entry => entry.Level == StatusLevel.Success);
        ViewModel.WarningCount = conversionResults.Values.Count(entry => entry.Level == StatusLevel.Warning);
        ViewModel.ErrorCount = conversionResults.Values.Count(entry => entry.Level == StatusLevel.Error);

        if (ViewModel.SuccessCount > 0)
        {
            ConversionTabView.SelectedItem = SuccessTab;
        }
        else if (ViewModel.WarningCount > 0)
        {
            ConversionTabView.SelectedItem = WarningTab;
        }
        else if (ViewModel.ErrorCount > 0)
        {
            ConversionTabView.SelectedItem = ErrorTab;
        }
        else
        {
            ConversionTabView.SelectedItem = SuccessTab;
        }

        var hasComparisons = conversionResults.Values.Any(entry => entry.HasBefore);
        void UpdateDialogWidth()
        {
            var width = ComputeConversionDialogWidth(XamlRoot?.Size.Width ?? 0, hasComparisons);
            if (width > 0) ConversionResultsContent.Width = width;
        }
        void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateDialogWidth();

        ConversionRollbackErrorBar.IsOpen = false;
        QueueViewModel.SyncConversionMergedFlags(conversionResults.Values.ToList());
        UpdateDialogWidth();
        UpdateConversionRestoredBanner();
        RefreshConversionResults();

        var root = this.XamlRoot;
        if (root != null) root.Changed += OnXamlRootChanged;
        try
        {
            // Show the dialog
            await ConversionResultsDialog.ShowAsync();
        }
        catch (Exception e)
        {
            Debug.WriteLine("Queue conversion dialog fail: " + e.Message);
        }
        finally
        {
            if (root != null) root.Changed -= OnXamlRootChanged;
        }
    }
}
