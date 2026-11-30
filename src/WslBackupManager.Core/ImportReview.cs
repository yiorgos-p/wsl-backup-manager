namespace WslBackupManager.Core;

/// <summary>
/// What settings brought in from somewhere else (a settings file, a bundle from another PC) would make this PC do that it didn't before,
/// and that matters if the file isn't one's own: commands that run as root inside a distro (also unattended, from a schedule), an update
/// address (the app updates itself from there), a place the backups are copied to, and addresses alerts are sent to. Imports show these
/// and need a yes; nothing here is applied quietly.
/// </summary>
public static class ImportReview
{
    /// <summary>One line for each thing in <paramref name="incoming"/> that is new or different from <paramref name="current"/>.</summary>
    public static IReadOnlyList<string> Risks(AppSettings current, AppSettings incoming)
    {
        var risks = new List<string>();
        foreach (var (distro, options) in incoming.Distros.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            var mine = current.OptionsFor(distro);
            if (!string.IsNullOrWhiteSpace(options.PreCommand) && !string.Equals(options.PreCommand, mine.PreCommand, StringComparison.Ordinal))
                risks.Add($"A command that runs as root inside {distro} before each backup (also from a schedule, with nobody there): {Short(options.PreCommand)}");
            if (!string.IsNullOrWhiteSpace(options.PostCommand) && !string.Equals(options.PostCommand, mine.PostCommand, StringComparison.Ordinal))
                risks.Add($"A command that runs as root inside {distro} after each backup (also from a schedule, with nobody there): {Short(options.PostCommand)}");
        }
        if (!string.IsNullOrWhiteSpace(incoming.UpdateFeed) && !string.Equals(incoming.UpdateFeed.Trim(), current.UpdateFeed?.Trim(), StringComparison.OrdinalIgnoreCase))
            risks.Add($"The app would update itself from {incoming.UpdateFeed.Trim()}");
        if (incoming.Offsite.Enabled && !string.Equals(incoming.Offsite.Describe(), current.Offsite.Enabled ? current.Offsite.Describe() : null, StringComparison.OrdinalIgnoreCase))
            risks.Add($"Backups would be copied to {incoming.Offsite.Describe()}");
        // The helper runs with every backed-up volume mounted (read-write when one is restored).
        if (!string.Equals(incoming.VolumeHelperImage?.Trim(), current.VolumeHelperImage?.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(incoming.VolumeHelperImage?.Trim(), AppSettings.DefaultVolumeHelperImage, StringComparison.OrdinalIgnoreCase))
            risks.Add($"Container volumes would be backed up and restored by the image {incoming.VolumeHelperImage}, which gets them mounted");
        foreach (var (schedule, targets) in incoming.ScheduleAlerts.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
        {
            var known = current.AlertsFor(schedule).Select(t => t.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets.Where(t => !known.Contains(t.Url)))
                risks.Add($"Alerts of the schedule {schedule} would be sent to {HostOf(target.Url)}");
        }
        // v0.14.1: an older bundle (or a settings copy) turned encryption off without a word.
        if (current.Encryption.Enabled && !incoming.Encryption.Enabled)
            risks.Add("Backup encryption would be turned off: new backups, and their off-site copies, would not be encrypted");
        // v0.14.2: or kept on, but with another key: one whoever made the file has.
        else if (current.Encryption.Enabled && incoming.Encryption.Enabled && !string.Equals(incoming.Encryption.KeyId, current.Encryption.KeyId, StringComparison.OrdinalIgnoreCase))
            risks.Add($"New backups would be encrypted with another key ({incoming.Encryption.KeyId}), which whoever made this file has");
        // Clean-up deletes backups: rules that keep fewer could take older ones away at the next backup (v0.14.2).
        if (KeepsFewer(incoming.Retention, current.Retention))
            risks.Add("The clean-up rules would keep fewer backups: older ones may be deleted at the next backup");
        return risks;
    }

    private static bool KeepsFewer(Backups.RetentionPolicy incoming, Backups.RetentionPolicy current) =>
        !incoming.KeepsEverything && (current.KeepsEverything || incoming.KeepLast < current.KeepLast || incoming.KeepDaily < current.KeepDaily
                                      || incoming.KeepWeekly < current.KeepWeekly || incoming.KeepMonthly < current.KeepMonthly);

    /// <summary>The same folder, written either way (case, a slash at the end).</summary>
    public static bool SamePath(string? a, string? b)
    {
        static string Normal(string? p) => string.IsNullOrWhiteSpace(p) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Trim()));
        return string.Equals(Normal(a), Normal(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A .wslconfig as one line: its settings, without comments, shortened.</summary>
    public static string Summarize(string wslConfig) =>
        Short(string.Join("; ", wslConfig.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] is not ('#' or ';'))));

    /// <summary>The risks as a message: what it would do, and what to do about it.</summary>
    public static string Describe(IReadOnlyList<string> risks) =>
        string.Join(Environment.NewLine, risks.Select(r => "• " + r));

    private static string Short(string command)
    {
        var line = command.Trim().ReplaceLineEndings(" ⏎ ");
        return line.Length > 240 ? line[..240] + "…" : line;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "an address you haven't used before";
}

/// <summary>An import would set things that run or send data (<see cref="ImportReview"/>) and hasn't been told they're trusted.</summary>
public sealed class ImportNeedsConfirmationException(IReadOnlyList<string> risks)
    : WbmException("This would set up the following, which run on this PC or send data elsewhere, and it wasn't confirmed:\n" + ImportReview.Describe(risks)
                   + "\nCheck them, then confirm (the app asks; on the command line add --trust). Or leave the settings out.")
{
    public IReadOnlyList<string> Risks { get; } = risks;
}
