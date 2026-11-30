namespace WslBackupManager.Core.Backups;

/// <summary>
/// The words next to the incremental-backup options, in the app and on the command line, so that both say the same thing.
/// </summary>
public static class IncrementHelp
{
    public const string Incremental =
        "After a full backup, later backups only hold what changed, so they are quick and small. To restore one, the full backup and every "
        + "increment after it up to that one are used together (they are kept together as a chain). Works with live backups only, and needs "
        + "GNU tar inside the distro. Backups made with wsl --export (and VHDX disk images) are always full.";

    public const string NewFull =
        "A full backup starts a new chain. Longer chains save more space, but restoring needs more files, and if one file in a chain is "
        + "damaged, the backups after it can't be restored (the ones before it still can). A new full backup is also started whenever the "
        + "chain can't be continued, for instance after the distro was restored. Retention keeps or removes whole chains.";

    public const string ExportAlwaysFull = "Backups made with wsl --export (including VHDX disk images) are always full backups; only live backups can be incremental.";

    public const string StartNewFullNow = "Make this backup a new full backup and start a new chain, even if an increment would have been made.";

    public const string RuleBackups = "every N backups (the full backup counts as the first)";
    public const string RuleDays = "every N days (counted from the chain's full backup)";
    public const string RuleMonthly = "at the first backup of each month";
    public const string RuleNever = "only when I ask for one (or the chain can't be continued)";

    public static string Describe(BackupEntry entry) => entry.Chain switch
    {
        null => "",
        { Level: 0 } c => $"full backup, start of chain {c.Id}",
        var c => $"increment {c.Level} of chain {c.Id}",
    };
}
