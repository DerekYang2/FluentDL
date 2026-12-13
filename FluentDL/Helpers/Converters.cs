using ABI.Microsoft.UI.Xaml;
using AngleSharp.Dom;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using System;
using System.Drawing;
using System.Globalization;
using Color = Windows.UI.Color;

namespace FluentDL.Helpers;

internal class DateToYearConverter : IValueConverter
{
    // Converts YYYY-MM-DD to YYYY
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (string.IsNullOrWhiteSpace((string?)value)) return "";
        return value.ToString().Substring(0, 4);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class DateVerboseConverter : IValueConverter
{
    // Converts YYYY-MM-DD to Month DD, YYYY
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (string.IsNullOrWhiteSpace((string?)value)) return "";
        if (value.ToString().Length == 4) return value.ToString();
        return DateTime.Parse(value.ToString()).ToString("MMMM %d, yyyy", CultureInfo.InvariantCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class DurationConverter : IValueConverter
{
    // Converts a duration to H hr, M min, S sec
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (!DurationParser.TryParse(value, out var ts)) return "";
        return (ts.Hours > 0 ? ts.Hours + " hr " : "") + (ts.Minutes > 0 ? ts.Minutes + " min " : "") + ts.Seconds + " sec";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class DurationConverterShort : IValueConverter
{
    // Converts a duration to H:MM:SS, or M:SS when under an hour
    internal static string Format(TimeSpan ts) =>
        ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";

    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (!DurationParser.TryParse(value, out var ts)) return "";
        return Format(ts);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class VisibilityConverter : IValueConverter
{
    // Converts bool to Visibility
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return (bool)value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class CollapsedConverter : IValueConverter
{
    // Converts bool to Visibility (inverted)
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return (bool)value ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class NullVisibilityConverter : IValueConverter
{
    // Converts imagelocation path to Visibility
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        return (value != null) ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

// SongSearchObject.LocalBitmapImage is typed object (the model lives in Core); the views bind it as an ImageSource.
internal class ObjectToImageSourceConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, string language) => value as Microsoft.UI.Xaml.Media.ImageSource;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class InverseNullVisibilityConverter : IValueConverter
{
    // Converts imagelocation path to Visibility (inverted)
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        return (value == null) ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class StringNullorEmptyVisibilityConverter : IValueConverter
{
    // Converts imagelocation path to Visibility
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        return !string.IsNullOrEmpty(value?.ToString()) ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal static class SourceBrushes
{
    private static readonly Windows.UI.Color Fallback = Windows.UI.Color.FromArgb(255, 255, 255, 255);

    // The source's accent color, or white for an unknown source.
    public static SolidColorBrush For(string? sourceId)
    {
        var source = SourceCatalog.Find(sourceId);
        return new SolidColorBrush(source == null ? Fallback : Windows.UI.Color.FromArgb(255, source.R, source.G, source.B));
    }
}

internal class SourceToColorConverter : IValueConverter
{
    // Converts source to color
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));

        return SourceBrushes.For((string)value);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class LocalSourceToVisibilityConverter : IValueConverter 
{
    // Converts source to Visibility
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));

        return ((string)value) switch
        {
            SourceIds.Local => Microsoft.UI.Xaml.Visibility.Visible,
            _ => Microsoft.UI.Xaml.Visibility.Collapsed,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class AlbumCountConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        var count = value switch
        {
            AlbumSearchObject album => (int?)album.TracksCount,
            ViewModels.QueueObject { IsAlbum: true } row => row.AlbumTracksCount,
            _ => null,
        };
        if (count != null)
        {
            string retStr = $"{(char)160}{(char)0x2022}{(char)160}{(char)0xfeff}{count} Track";
            if (count != 1) retStr += "s";
            return retStr;
        }
        else
        {
            return "";
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class BooleanInverterConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
        => value is bool b ? !b : value;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is bool b ? !b : value;
}

/// <summary>
/// If the string contains only ASCII characters, return Visible; otherwise, return Collapsed.
/// </summary>
internal class ASCIIVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (value is string str)
        {
            foreach (char c in str)
            {
                if (c > 127) // Non-ASCII character
                {
                    return Microsoft.UI.Xaml.Visibility.Collapsed;
                }
            }
            return Microsoft.UI.Xaml.Visibility.Visible;
        }
        return Microsoft.UI.Xaml.Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

internal class ASCIIInvertedVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        if (value is string str)
        {
            foreach (char c in str)
            {
                if (c > 127) // Non-ASCII character
                {
                    return Microsoft.UI.Xaml.Visibility.Visible;
                }
            }
            return Microsoft.UI.Xaml.Visibility.Collapsed;
        }
        return Microsoft.UI.Xaml.Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// The compact queue's Album column: the album name for a track, and the track count for an album row, whose own
/// album name is just its title.
/// </summary>
internal class AlbumColumnConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language) => value switch
    {
        ViewModels.QueueObject { IsAlbum: true } row => row.AlbumTracksCount == 1 ? "1 track" : $"{row.AlbumTracksCount} tracks",
        SongSearchObject song => song.AlbumName,
        _ => "",
    };

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotImplementedException();
}

internal class AlbumToVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        // Returns Visible if it IS an AlbumSearchObject
        return ViewModels.QueueObject.IsAlbumItem(value) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotImplementedException();
}

internal class AlbumToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, string language)
    {
        // Returns Collapsed if it IS an AlbumSearchObject (showing the ellipse for everything else)
        return ViewModels.QueueObject.IsAlbumItem(value) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotImplementedException();
}