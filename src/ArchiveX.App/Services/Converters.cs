using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace ArchiveX.App.Services;

public sealed partial class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value is not true;
}

public sealed partial class InverseVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary><c>#RRGGBB</c> to a brush; null or invalid values use a neutral gray that reads in both themes.</summary>
public sealed partial class HexColorToBrushConverter : IValueConverter
{
    private static readonly Windows.UI.Color Neutral = Windows.UI.Color.FromArgb(255, 0x8A, 0x8A, 0x8A);

    public static Windows.UI.Color Parse(string? hex)
    {
        if (hex is { Length: 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return Windows.UI.Color.FromArgb(255, r, g, b);
        }

        return Neutral;
    }

    public object Convert(object value, Type targetType, object parameter, string language) =>
        new Microsoft.UI.Xaml.Media.SolidColorBrush(Parse(value as string));

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>Passes values through unchanged (lets typed view-model properties bind two-way to <c>SelectedItem</c>).</summary>
public sealed partial class IdentityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value;
}

/// <summary>Non-empty text becomes " · text" so it can follow another run; empty stays empty.</summary>
public sealed partial class SeparatorPrefixConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string { Length: > 0 } s ? " · " + s : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>Visible when the value is null (for "no image" placeholders).</summary>
public sealed partial class NullToVisibleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary><c>bool?</c> to visibility (true is visible).</summary>
public sealed partial class NullableBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}

/// <summary>Collapsed for null or empty text.</summary>
public sealed partial class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>Health status to a theme brush (success / caution / critical / neutral). Color is never the only signal: a glyph and text accompany it.</summary>
public sealed partial class HealthToBrushConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        var key = value is ArchiveX.Domain.Integrity.HealthStatus status
            ? status switch
            {
                ArchiveX.Domain.Integrity.HealthStatus.Healthy => "SystemFillColorSuccessBrush",
                ArchiveX.Domain.Integrity.HealthStatus.Warning => "SystemFillColorCautionBrush",
                ArchiveX.Domain.Integrity.HealthStatus.Error => "SystemFillColorCriticalBrush",
                _ => "TextFillColorSecondaryBrush",
            }
            : "TextFillColorSecondaryBrush";
        return Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out var brush) ? brush : null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>
/// A view-model image (typed <c>object</c> so view models stay free of XAML types) as an <see cref="Microsoft.UI.Xaml.Media.ImageSource"/>.
/// Used instead of an x:Bind function: the generated code skips a function call when its argument becomes null, so a cleared image
/// (another item selected, a recycled row) kept showing the previous picture. A converter is also called for null.
/// </summary>
public sealed partial class ImageSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language) => value as Microsoft.UI.Xaml.Media.ImageSource;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
