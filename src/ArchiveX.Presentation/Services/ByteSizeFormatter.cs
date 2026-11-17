using System.Globalization;

namespace ArchiveX.App.Services;

/// <summary>Formats byte counts with binary units (1 KB = 1024 B), like Windows Explorer.</summary>
public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (bytes < 1024)
        {
            return bytes.ToString("N0", culture) + " B";
        }

        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(value >= 100 ? "N0" : "N1", culture) + " " + Units[unit];
    }
}
