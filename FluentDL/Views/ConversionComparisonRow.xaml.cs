using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentDL.Views;

public sealed partial class ConversionComparisonRow : UserControl
{
    private const double StackedComparisonBreakpoint = 640;

    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(ConversionResultEntry), typeof(ConversionComparisonRow), new PropertyMetadata(null));
    public static readonly DependencyProperty CachedArtworkOnlyProperty = DependencyProperty.Register(
        nameof(CachedArtworkOnly), typeof(bool), typeof(ConversionComparisonRow), new PropertyMetadata(false));

    private bool isStackedLayout;

    public ConversionComparisonRow() => InitializeComponent();

    public ConversionResultEntry? Entry { get => (ConversionResultEntry?)GetValue(EntryProperty); set => SetValue(EntryProperty, value); }
    public bool CachedArtworkOnly { get => (bool)GetValue(CachedArtworkOnlyProperty); set => SetValue(CachedArtworkOnlyProperty, value); }

    public event RoutedEventHandler? RollbackClick;

    private void RollbackButton_Click(object sender, RoutedEventArgs e) => RollbackClick?.Invoke(sender, e);

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        if (!double.IsInfinity(availableSize.Width) && availableSize.Width > 0)
            UpdateComparisonLayout(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0) UpdateComparisonLayout(e.NewSize.Width);
    }

    private void UpdateComparisonLayout(double width)
    {
        var stacked = width < StackedComparisonBreakpoint;
        if (stacked == isStackedLayout) return;
        isStackedLayout = stacked;
        ApplyComparisonLayout(stacked);
    }

    private void ApplyComparisonLayout(bool stacked)
    {
        if (stacked)
        {
            BeforeColumn.Width = new GridLength(1, GridUnitType.Star);
            ArrowColumn.Width = new GridLength(0);
            AfterColumn.Width = new GridLength(0);
            ComparisonArrow.Visibility = Visibility.Collapsed;
            StackedFromLabel.Visibility = Visibility.Visible;
            Grid.SetRow(AfterPanel, 0);
            Grid.SetColumn(AfterPanel, 0);
            Grid.SetColumnSpan(AfterPanel, 3);
            Grid.SetRow(BeforePanel, 1);
            Grid.SetColumn(BeforePanel, 0);
            Grid.SetColumnSpan(BeforePanel, 3);
            Grid.SetRowSpan(RollbackButton, 2);
        }
        else
        {
            BeforeColumn.Width = new GridLength(1, GridUnitType.Star);
            ArrowColumn.Width = GridLength.Auto;
            AfterColumn.Width = new GridLength(1, GridUnitType.Star);
            ComparisonArrow.Visibility = Visibility.Visible;
            StackedFromLabel.Visibility = Visibility.Collapsed;
            Grid.SetRow(BeforePanel, 0);
            Grid.SetColumn(BeforePanel, 0);
            Grid.SetColumnSpan(BeforePanel, 1);
            Grid.SetRow(AfterPanel, 0);
            Grid.SetColumn(AfterPanel, 2);
            Grid.SetColumnSpan(AfterPanel, 1);
            Grid.SetRowSpan(RollbackButton, 1);
        }
    }

    public static Visibility RollbackVisibility(bool canRollback) => canRollback ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility LlmBadgeVisibility(bool usedLlm) => usedLlm ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility NormalNoteVisibility(string? note, bool isCaution) =>
        !string.IsNullOrWhiteSpace(note) && !isCaution ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility CautionNoteVisibility(string? note, bool isCaution) =>
        !string.IsNullOrWhiteSpace(note) && isCaution ? Visibility.Visible : Visibility.Collapsed;
    public static bool CanClickRollback(bool canRollback, bool busy) => canRollback && !busy;
    public static double BeforeOpacity(bool rolledBack) => rolledBack ? 1.0 : 0.78;
    public static double AfterOpacity(bool rolledBack) => rolledBack ? 0.45 : 1.0;
    public static string RollbackGlyph(bool rolledBack) => rolledBack ? "\uE7A6" : "\uE7A7";
    public static Brush SourceBrush(SongSearchObject? item) => SourceBrushes.For(item?.Source);
    public static string SourceLabel(SongSearchObject? item) =>
        item == null ? string.Empty : SourceCatalog.Find(item.Source)?.DisplayName ?? item.Source ?? string.Empty;
    public static string TrackTooltip(SongSearchObject? item)
    {
        if (item == null) return string.Empty;
        var source = SourceLabel(item);
        return string.IsNullOrWhiteSpace(item.AlbumName) ? source : $"{source} \u2022 {item.AlbumName}";
    }
}
