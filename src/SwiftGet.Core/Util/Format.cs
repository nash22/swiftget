using System.Globalization;

namespace SwiftGet.Core.Util;

/// <summary>Text for the list columns, in the classic style: "6.10 GB", "8.40 MB/sec", "7 min 12 sec".</summary>
public static class Format
{
    private static readonly string[] Units = ["Bytes", "KB", "MB", "GB", "TB"];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Size(long bytes)
    {
        if (bytes < 0) return "";
        if (bytes < 1024) return bytes.ToString(Inv) + " Bytes";
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return v.ToString("0.00", Inv) + " " + Units[u];
    }

    public static string Rate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "";
        if (bytesPerSecond < 1024) return bytesPerSecond.ToString("0", Inv) + " Bytes/sec";
        double v = bytesPerSecond / 1024;
        if (v < 1024) return v.ToString("0.00", Inv) + " KB/sec";
        return (v / 1024).ToString("0.00", Inv) + " MB/sec";
    }

    public static string TimeLeft(double? seconds)
    {
        if (seconds is not double s || double.IsNaN(s) || double.IsInfinity(s) || s < 0) return "";
        var total = (long)Math.Ceiling(s);
        if (total < 60) return $"{total} sec";
        var t = TimeSpan.FromSeconds(total);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} day {t.Hours} hour";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} hour {t.Minutes} min";
        return $"{t.Minutes} min {t.Seconds} sec";
    }

    public static string Percent(double fraction) => (fraction * 100).ToString("0.00", Inv) + "%";

    /// <summary>"Dec 24 01:20", like the Last Try Date column.</summary>
    public static string ShortDate(DateTimeOffset? when)
        => when is { } w ? w.ToLocalTime().ToString("MMM dd HH:mm", Inv) : "";
}
