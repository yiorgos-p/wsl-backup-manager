using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Scheduling;

/// <summary>Which schedules back up a given distro, and adding one to a schedule: "protected from day one" after an install.</summary>
public static class ScheduleCoverage
{
    /// <summary>
    /// The names of the enabled distro-backup schedules that include <paramref name="distro"/>: those that name it, and those for every
    /// distro (no list), unless the "back up all" exclusions leave it out (another app's distro). One with a problem (its program gone, say)
    /// doesn't count: it won't run. The exclusions are this data folder's; a schedule with a data folder of its own uses that one's, so for
    /// those the answer can be off.
    /// </summary>
    public static IReadOnlyList<string> Covering(IEnumerable<ScheduledBackup> schedules, string distro, IEnumerable<string> excludePatterns)
    {
        var excluded = Wildcard.MatchesAny(distro, excludePatterns);
        return schedules
            .Where(s => s.Enabled && s.Problem is null && s.Schedule is { Target: ScheduleTarget.Distros, Enabled: true } schedule
                && (schedule.Sources.Count == 0 ? !excluded : schedule.Sources.Contains(distro, StringComparer.OrdinalIgnoreCase)))
            .Select(s => s.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The enabled distro-backup schedules that name their distros (v0.15): the ones a new distro can be added to. A schedule for every
    /// distro needs nothing: it backs a new one up already.
    /// </summary>
    public static IReadOnlyList<string> Joinable(IEnumerable<ScheduledBackup> schedules) =>
        schedules
            .Where(s => s.Enabled && s.Problem is null && s.Schedule is { Target: ScheduleTarget.Distros, Enabled: true, Sources.Count: > 0 })
            .Select(s => s.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Adds <paramref name="distro"/> to the schedule's list of distros (Task Scheduler's task is written again, as a rename does, with the
    /// program it already runs). Nothing changes when the schedule backs it up already.
    /// </summary>
    public static async Task AddAsync(ScheduleService schedules, string scheduleName, string distro, CancellationToken ct = default)
    {
        var task = await schedules.FindAsync(scheduleName, ct) ?? throw new WbmException($"There's no schedule named {scheduleName}.");
        if (task.Schedule is not { Target: ScheduleTarget.Distros } schedule)
            throw new WbmException($"The schedule {task.Name} doesn't back up distros, so {distro} can't be added to it.");
        if (schedule.Sources.Count == 0 || schedule.Sources.Contains(distro, StringComparer.OrdinalIgnoreCase))
            return;
        await schedules.RewriteAsync(task, schedule with { Sources = [.. schedule.Sources, distro] }, ct);
    }
}
