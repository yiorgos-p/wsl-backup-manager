using System.Text.RegularExpressions;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>A backup format as offered in a picker, possibly greyed out with the reason.</summary>
public sealed record FormatChoice(BackupFormat Format, bool IsEnabled = true, string? Note = null)
{
    public string Label => Format.DisplayName();

    public string Description => Note ?? Format switch
    {
        BackupFormat.Tar => "Quick to create, but as big as the distro's files.",
        BackupFormat.TarGz => "A good balance of size and speed. Works everywhere.",
        BackupFormat.TarXz => "The smallest file, but takes noticeably longer.",
        BackupFormat.Vhd => "A copy of the whole virtual disk. Fastest to back up and restore, but the largest.",
        _ => "",
    };

    /// <summary>
    /// The formats this WSL can produce (tar.gz always: Core compresses in-process when wsl.exe can't). Plain tar and tar.xz only with the
    /// advanced options on (v0.14), or when <paramref name="keep"/> is one of them (the default someone already chose).
    /// </summary>
    public static IReadOnlyList<FormatChoice> For(WslCapabilities capabilities, int? wslVersion = null, bool advanced = true, BackupFormat? keep = null) =>
        BackupFormatExtensions.All
            .Where(capabilities.CanCreate)
            .Where(f => advanced || IsEveryday(f) || f == keep)
            .Select(f => f == BackupFormat.Vhd && wslVersion is < 2
                ? new FormatChoice(f, false, "Not available: WSL 1 distros have no virtual disk.")
                : new FormatChoice(f))
            .ToList();

    /// <summary>tar.gz and VHDX: what most people need. Plain tar is large and tar.xz can't be browsed.</summary>
    public static bool IsEveryday(BackupFormat format) => format is BackupFormat.TarGz or BackupFormat.Vhd;

    public static FormatChoice Preferred(IReadOnlyList<FormatChoice> choices, BackupFormat preferred) =>
        choices.FirstOrDefault(c => c.Format == preferred && c.IsEnabled)
        ?? choices.FirstOrDefault(c => c.Format == BackupFormat.TarGz && c.IsEnabled)
        ?? choices.First(c => c.IsEnabled);
}

public static partial class NewDistroName
{
    /// <summary>A user-facing problem with <paramref name="name"/> as a new distro name, or null if it's fine.</summary>
    public static string? Problem(string? name, IEnumerable<string> existing)
    {
        var trimmed = name?.Trim();
        if (DistroNames.Validate(trimmed) is { } error)
            return error;
        return existing.Contains(trimmed!, StringComparer.OrdinalIgnoreCase) ? $"There's already a distro named '{trimmed}'." : null;
    }

    /// <summary><paramref name="baseName"/> made valid and unique: Debian-restored, Debian-restored-2...</summary>
    public static string Suggest(string baseName, IEnumerable<string> existing)
    {
        var taken = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cleaned = InvalidChars().Replace(baseName, "-").Trim('-');
        if (cleaned.Length == 0)
            cleaned = "distro";
        if (cleaned.Length > 60)
            cleaned = cleaned[..60];
        if (!taken.Contains(cleaned))
            return cleaned;
        for (var i = 2; ; i++)
        {
            var candidate = $"{cleaned}-{i}";
            if (!taken.Contains(candidate))
                return candidate;
        }
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex InvalidChars();
}

public static class RetentionText
{
    public static string Describe(RetentionPolicy policy)
    {
        if (policy.KeepsEverything)
            return "Your clean-up rules keep every backup. You can change them in Settings.";
        var parts = new List<string>();
        if (policy.KeepLast > 0)
            parts.Add(policy.KeepLast == 1 ? "the newest backup" : $"the newest {policy.KeepLast}");
        if (policy.KeepDaily > 0)
            parts.Add($"one a day for {Humanize.Plural(policy.KeepDaily, "day")}");
        if (policy.KeepWeekly > 0)
            parts.Add($"one a week for {Humanize.Plural(policy.KeepWeekly, "week")}");
        if (policy.KeepMonthly > 0)
            parts.Add($"one a month for {Humanize.Plural(policy.KeepMonthly, "month")}");
        var list = parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1];
        return $"For each distro, keeps {list}. Pinned backups and each distro's newest backup are always kept.";
    }
}
