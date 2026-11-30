using System.Globalization;

namespace WslBackupManager.Core;

/// <summary>Sizes, durations and counts as the app writes them for people ("1.2 GB", "3 backups").</summary>
public static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>"45 seconds", "10 minutes", "1 hour 30 minutes".</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
            return Plural((int)Math.Round(span.TotalSeconds), "second");
        if (span < TimeSpan.FromHours(1))
            return Plural((int)Math.Round(span.TotalMinutes), "minute");
        var minutes = span.Minutes;
        return Plural((int)span.TotalHours, "hour") + (minutes > 0 ? " " + Plural(minutes, "minute") : "");
    }

    /// <summary>"1 schedule", "3 schedules".</summary>
    public static string Plural(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";

    public static string Bytes(long bytes)
    {
        double value = bytes;
        var unit = 0;
        while (Math.Abs(value) >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes} B"
            : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + Units[unit];
    }
}
