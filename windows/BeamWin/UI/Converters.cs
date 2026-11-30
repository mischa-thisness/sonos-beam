using System.Globalization;
using System.Windows;
using System.Windows.Data;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace BeamWin.UI;

public static class CornerProps
{
    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached(
            "Radius",
            typeof(CornerRadius),
            typeof(CornerProps),
            new FrameworkPropertyMetadata(new CornerRadius(8), FrameworkPropertyMetadataOptions.Inherits));

    public static CornerRadius GetRadius(DependencyObject obj) => (CornerRadius)obj.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject obj, CornerRadius value) => obj.SetValue(RadiusProperty, value);
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool b = value is bool bv && bv;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToBrushConverter : IValueConverter
{
    public MediaBrush TrueBrush { get; set; } = new SolidColorBrush(MediaColor.FromRgb(0x00, 0x78, 0xD4));
    public MediaBrush FalseBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value is bool b && b) ? TrueBrush : FalseBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class IntEqualsToBrushConverter : IValueConverter
{
    public MediaBrush MatchBrush { get; set; } = new SolidColorBrush(MediaColor.FromRgb(0x00, 0x78, 0xD4));
    public MediaBrush NormalBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int iv && parameter != null && int.TryParse(parameter.ToString(), out var target))
            return iv == target ? MatchBrush : NormalBrush;
        return NormalBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StringEqualsToBrushConverter : IMultiValueConverter
{
    public MediaBrush MatchBrush { get; set; } = new SolidColorBrush(MediaColor.FromRgb(0x00, 0x78, 0xD4));
    public MediaBrush NormalBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 &&
            values[0] is string a &&
            values[1] is string b &&
            !string.IsNullOrEmpty(a) &&
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return MatchBrush;
        }
        return NormalBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SleepMatchToBrushConverter : IValueConverter
{
    public MediaBrush MatchBrush { get; set; } = new SolidColorBrush(MediaColor.FromRgb(0x00, 0x78, 0xD4));
    public MediaBrush NormalBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var cur = (value as string ?? "").Trim();
        var param = (parameter as string ?? "").Trim();
        if (string.IsNullOrEmpty(param))
            return string.IsNullOrEmpty(cur) ? MatchBrush : NormalBrush;

        if (string.IsNullOrEmpty(cur)) return NormalBrush;

        if (TimeSpan.TryParse(cur, CultureInfo.InvariantCulture, out var rem) && rem > TimeSpan.Zero)
        {
            double mins = rem.TotalMinutes;
            bool match = param switch
            {
                "00:15:00" => mins <= 15.5,
                "00:30:00" => mins > 15.5 && mins <= 30.5,
                "01:00:00" => mins > 30.5,
                _ => string.Equals(cur, param, StringComparison.Ordinal)
            };
            return match ? MatchBrush : NormalBrush;
        }

        return string.Equals(cur, param, StringComparison.Ordinal) ? MatchBrush : NormalBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
