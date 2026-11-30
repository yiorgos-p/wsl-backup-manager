using System.Globalization;

namespace WslBackupManager.Core.Backups;

/// <summary>
/// Grandfather-father-son retention, applied per distro. A backup survives if any rule keeps it;
/// pinned backups and each distro's newest backup are always kept.
/// </summary>
public sealed record RetentionPolicy
{
    public int KeepLast { get; set; } = 3;
    public int KeepDaily { get; set; } = 7;
    public int KeepWeekly { get; set; } = 4;
    public int KeepMonthly { get; set; } = 6;

    // A fresh instance each time: the properties are settable, so a shared one could be changed by accident.
    public static RetentionPolicy Default => new();

    public bool KeepsEverything => KeepLast <= 0 && KeepDaily <= 0 && KeepWeekly <= 0 && KeepMonthly <= 0;
}

public sealed record RetentionDecision(BackupEntry Entry, bool Keep, IReadOnlyList<string> Reasons);

/// <summary>
/// The clean-up rules (keep the last N, one a day, a week, a month) applied to a list of backups: which are kept, and why.
/// </summary>
public static class RetentionPlanner
{
    /// <summary>Plans one distro's backups. Pass all backups of a single distro.</summary>
    public static IReadOnlyList<RetentionDecision> Plan(IEnumerable<BackupEntry> backups, RetentionPolicy policy, TimeZoneInfo? zone = null) =>
        Plan(backups, b => b.CreatedUtc, b => b.Pinned, policy, zone).Select(d => new RetentionDecision(d.Entry, d.Keep, d.Reasons)).ToList();

    /// <summary>Plans one source's backups of any kind (a distro, a container, an image), newest first.</summary>
    public static IReadOnlyList<(T Entry, bool Keep, IReadOnlyList<string> Reasons)> Plan<T>(
        IEnumerable<T> backups, Func<T, DateTimeOffset> created, Func<T, bool> pinned, RetentionPolicy policy, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var ordered = backups.OrderByDescending(created).ToList();
        var reasons = ordered.Select(_ => new List<string>()).ToList();

        if (policy.KeepsEverything)
        {
            reasons.ForEach(r => r.Add("policy keeps everything"));
        }
        else
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                if (pinned(ordered[i]))
                    reasons[i].Add("pinned");
                if (i < policy.KeepLast)
                    reasons[i].Add($"last {policy.KeepLast}");
            }
            var times = ordered.Select(created).ToList();
            KeepNewestPerBucket(times, reasons, policy.KeepDaily, "daily", local => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), zone);
            KeepNewestPerBucket(times, reasons, policy.KeepWeekly, "weekly", local => $"{ISOWeek.GetYear(local)}-W{ISOWeek.GetWeekOfYear(local)}", zone);
            KeepNewestPerBucket(times, reasons, policy.KeepMonthly, "monthly", local => local.ToString("yyyy-MM", CultureInfo.InvariantCulture), zone);
            if (ordered.Count > 0 && reasons[0].Count == 0)
                reasons[0].Add("newest");
        }

        return ordered.Select((b, i) => (b, reasons[i].Count > 0, (IReadOnlyList<string>)reasons[i])).ToList();
    }

    private static void KeepNewestPerBucket(List<DateTimeOffset> ordered, List<List<string>> reasons, int buckets, string label,
        Func<DateTime, string> bucketOf, TimeZoneInfo zone)
    {
        if (buckets <= 0)
            return;
        var seen = new HashSet<string>();
        for (var i = 0; i < ordered.Count && seen.Count < buckets; i++)
        {
            var local = TimeZoneInfo.ConvertTime(ordered[i], zone).DateTime;
            if (seen.Add(bucketOf(local)))
                reasons[i].Add(label);
        }
    }
}

public sealed record PrunePlan(IReadOnlyList<RetentionDecision> Decisions)
{
    public IReadOnlyList<BackupEntry> ToDelete => Decisions.Where(d => !d.Keep).Select(d => d.Entry).ToList();
    public long BytesFreed => ToDelete.Sum(e => e.SizeBytes);
}

public sealed record PruneOutcome(BackupEntry Entry, Exception? Error);

/// <summary>
/// Applies the clean-up rules to the backup folder: plans what goes (safety snapshots, failed checks and unreadable notes never do) and
/// deletes it, chains whole.
/// </summary>
public sealed class PruneService(Func<AppSettings> settings, ActivityLog? activity = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public PrunePlan Plan(string? distroName = null, RetentionPolicy? policy = null, string? backupRoot = null)
    {
        var catalog = new BackupCatalog(backupRoot ?? settings().BackupRoot);
        var decisions = catalog.Scan()
            .Where(e => distroName is null || string.Equals(e.DistroName, distroName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                // Only good, ordinary backups take part in "keep the last N" and the rest. A safety snapshot (the way back from a replace) and a
                // backup that failed its last check are never removed by the rules, and never use up a place a good backup should have.
                // A chain (a full backup and its increments) is one thing here: it is kept or removed whole, and counts once.
                // So is one whose note couldn't be read (damaged, or written by a newer version): it may say pinned, a safety snapshot or
                // part of a chain, and without it that can't be told (v0.14.1).
                // Nor does what can't be restored, or can't be placed in time (v0.16.3): a chain with a link missing, an increment's file
                // without its note, and a backup dated more than a day ahead (a wrong clock, a changed note). Each would take the place of
                // a backup that restores, and with "keep the last 1" that one would be the one removed.
                var chains = BackupChains.Group(group);
                var tooLate = _time.GetUtcNow().AddDays(1);
                string? Apart(BackupChain c) =>
                    c.IsSafety ? "safety snapshot (delete it yourself when you no longer need it)"
                    : c.Members.Any(m => m.MetadataError is not null) ? "its note couldn't be read (kept so you can look at it)"
                    : c.FailedCheck ? c.IsChain ? "a backup in this chain failed its last check (kept so you can look at it)" : "failed its last check (kept so you can look at it)"
                    : c.Members.Any(m => m.NamedLikeAnIncrementWithoutChain) ? "an increment without its note: it can't be restored (kept so you can look at it)"
                    : c.IsChain && !BackupChains.Resolve(c.Tip, c.Members).Ok ? "this chain can't be restored: a backup in it is missing or changed (kept so you can look at it)"
                    : c.Members.Any(m => m.CreatedUtc > tooLate) ? "dated in the future (its note may have been changed): kept, not counted"
                    : null;
                var apart = chains.Where(c => Apart(c) is not null).ToList();
                var counted = chains.Except(apart).ToList();
                var set = apart.SelectMany(c => c.Members.Select(e => new RetentionDecision(e, true, [Apart(c)!])));
                // The chain that the next increment will be added to is never removed.
                var active = counted.Where(c => c.IsChain).OrderByDescending(c => c.Tip.CreatedUtc).FirstOrDefault();
                var decisions = RetentionPlanner.Plan(counted, c => c.CreatedUtc, c => c.Pinned, policy ?? settings().Retention)
                    .SelectMany(d => d.Entry.Members.Select(m => new RetentionDecision(m,
                        d.Keep || ReferenceEquals(d.Entry, active),
                        d.Keep ? Describe(d.Reasons, d.Entry) : ReferenceEquals(d.Entry, active) ? ["the chain still being added to"] : d.Reasons)));
                return decisions.Concat(set);
            })
            .ToList();
        return new PrunePlan(decisions);
    }

    private static IReadOnlyList<string> Describe(IReadOnlyList<string> reasons, BackupChain chain) =>
        chain.IsChain ? reasons.Select(r => r + $" (part of a chain of {chain.Members.Count})").ToList() : reasons;

    public IReadOnlyList<PruneOutcome> Apply(PrunePlan plan)
    {
        var outcomes = new List<PruneOutcome>();
        // A chain pinned since the plan was made (from another window or the command line) stays whole.
        var pinnedNow = plan.ToDelete.Where(e => e.Chain is not null && BackupCatalog.Load(e.FilePath) is { Pinned: true }).Select(e => e.Chain!.Id).ToHashSet(StringComparer.Ordinal);
        // A chain goes from its newest increment back to its full backup, and stops at the first that can't go (open in an upload, say):
        // what is left is then still a chain that restores, never increments without the full backup they need.
        var stopped = new HashSet<string>(StringComparer.Ordinal);
        var ordered = plan.ToDelete.OrderBy(e => e.Chain?.Id ?? "", StringComparer.Ordinal).ThenByDescending(e => e.Chain?.Level ?? 0).ToList();
        foreach (var entry in ordered)
        {
            if (entry.Chain is { } stoppedChain && stopped.Contains(stoppedChain.Id))
            {
                outcomes.Add(new PruneOutcome(entry, new WbmException("A later backup of its chain couldn't be deleted, so this one was kept: the chain still restores.")));
                continue;
            }
            try
            {
                // Pinned since the plan was made? Then it stays.
                if (BackupCatalog.Load(entry.FilePath) is { Pinned: true } || entry.Chain is { } chain && pinnedNow.Contains(chain.Id))
                {
                    outcomes.Add(new PruneOutcome(entry, new WbmException("It was pinned after the plan was made, so it was kept.")));
                    continue;
                }
                BackupCatalog.Delete(entry);
                outcomes.Add(new PruneOutcome(entry, null));
                activity?.Append(new ActivityRecord(_time.GetUtcNow(), "prune", entry.DistroName, true, $"Deleted {entry.FileName}.", entry.FilePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outcomes.Add(new PruneOutcome(entry, ex));
                if (entry.Chain is { } failedChain)
                    stopped.Add(failedChain.Id);
                activity?.Append(new ActivityRecord(_time.GetUtcNow(), "prune", entry.DistroName, false, ex.Message, entry.FilePath));
            }
        }
        return outcomes;
    }
}
