using System.Globalization;

namespace WslBackupManager.App.Infrastructure;

/// <summary>Friendly text for sizes, times and durations.</summary>
public static class Humanize
{
    public static string Bytes(long bytes) => Core.Format.Bytes(bytes);

    public static string Speed(double bytesPerSecond) => Core.Format.Bytes((long)bytesPerSecond) + "/s";

    public static string LocalTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public static string Elapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var age = now - when;
        if (age < TimeSpan.FromMinutes(1))
            return "just now";
        if (age < TimeSpan.FromHours(1))
            return Plural((int)age.TotalMinutes, "minute") + " ago";
        if (age < TimeSpan.FromDays(1))
            return Plural((int)age.TotalHours, "hour") + " ago";
        if (age < TimeSpan.FromDays(2))
            return "yesterday";
        if (age < TimeSpan.FromDays(45))
            return Plural((int)age.TotalDays, "day") + " ago";
        return "on " + when.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}
