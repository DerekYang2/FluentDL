using FluentDL.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentDL.Views;

public sealed class ConversionResultTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SingleTemplate { get; set; }
    public DataTemplate? ComparisonTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item) =>
        item is ConversionResultEntry { HasBefore: true } ? ComparisonTemplate! : SingleTemplate!;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
