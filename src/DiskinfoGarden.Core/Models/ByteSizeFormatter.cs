using System.Globalization;

namespace DiskinfoGarden.Core.Models;

public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        if (bytes < 0)
        {
            return "-" + Format(bytes == long.MinValue ? long.MaxValue : -bytes);
        }

        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < Units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        string fmt = value >= 100 ? "F1" : "F2";
        return $"{value.ToString(fmt, CultureInfo.InvariantCulture)} {Units[unitIndex]}";
    }
}
