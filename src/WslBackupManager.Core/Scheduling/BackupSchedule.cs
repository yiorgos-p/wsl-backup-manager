using System.Globalization;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Scheduling;

public enum ScheduleFrequency
{
    Daily,
    Weekly,
}

/// <summary>What a schedule backs up. Each kind runs one wbm command, so a schedule is one kind.</summary>
public enum ScheduleTarget
{
    /// <summary><c>wbm backup</c>.</summary>
    Distros,

    /// <summary><c>wbm containers backup</c>.</summary>
    Containers,

    /// <summary><c>wbm containers backup-image</c>.</summary>
    Images,

    /// <summary><c>wbm restore-test</c>: restores the newest backup of each distro into a throwaway distro and checks it starts.</summary>
    RestoreTest,

    /// <summary><c>wbm containers backup-volume</c>: the files in named volumes.</summary>
    Volumes,
}

/// <summary>When a scheduled backup runs: every day, or on chosen weekdays, at a local time.</summary>
public sealed record ScheduleTrigger
{
    /// <summary>Monday first, the way people read a week (DayOfWeek itself starts on Sunday).</summary>
    public static IReadOnlyList<DayOfWeek> WeekOrder { get; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public ScheduleFrequency Frequency { get; init; }

    /// <summary>Local time of day, to the minute.</summary>
    public TimeOnly At { get; init => field = new TimeOnly(value.Hour, value.Minute); }

    /// <summary>Weekly only. Kept sorted (Monday first) and without duplicates so equal triggers compare equal.</summary>
    public IReadOnlyList<DayOfWeek> Days
    {
        get;
        init => field = WeekOrder.Where(value.Contains).ToList();
    } = [];

    public static ScheduleTrigger Daily(TimeOnly at) => new() { Frequency = ScheduleFrequency.Daily, At = at };

    public static ScheduleTrigger Weekly(TimeOnly at, IEnumerable<DayOfWeek> days) =>
        new() { Frequency = ScheduleFrequency.Weekly, At = at, Days = days.ToList() };

    public string? Validate() => Frequency switch
    {
        ScheduleFrequency.Daily when Days.Count > 0 => "A daily schedule can't have weekdays.",
        ScheduleFrequency.Weekly when Days.Count == 0 => "Pick at least one day for a weekly schedule.",
        ScheduleFrequency.Daily or ScheduleFrequency.Weekly => null,
        _ => "Unknown schedule frequency.",
    };

    public override string ToString()
    {
        var time = At.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (Frequency == ScheduleFrequency.Daily || Days.Count == 7)
            return $"daily at {time}";
        return $"{string.Join(", ", Days.Select(ShortName))} at {time}";
    }

    public static string ShortName(DayOfWeek day) => day.ToString()[..3];

    /// <summary>The first time this trigger fires after <paramref name="local"/> (local time).</summary>
    public DateTime NextAfter(DateTime local)
    {
        for (var day = 0; day <= 7; day++)
        {
            var candidate = local.Date.AddDays(day) + At.ToTimeSpan();
            if (candidate > local && (Frequency == ScheduleFrequency.Daily || Days.Contains(candidate.DayOfWeek)))
                return candidate;
        }
        throw new InvalidOperationException("A weekly trigger needs at least one day.");
    }

    public bool Equals(ScheduleTrigger? other) =>
        other is not null && Frequency == other.Frequency && At == other.At && Days.SequenceEqual(other.Days);

    public override int GetHashCode() => HashCode.Combine(Frequency, At, Days.Aggregate(0, (h, d) => h * 8 + (int)d + 1));
}

/// <summary>
/// A recurring backup, stored as a Windows scheduled task. Everything here is recoverable from the
/// task itself (its trigger, logon settings and the wbm.exe arguments), so the task is the only source of truth.
/// </summary>
public sealed partial record BackupSchedule
{
    public required string Name { get; init; }

    public required ScheduleTrigger Trigger { get; init; }

    public ScheduleTarget Target { get; init; } = ScheduleTarget.Distros;

    /// <summary>
    /// Distros, containers or images to back up, per <see cref="Target"/>. Empty means "all": whatever
    /// <c>backup --all</c> (or <c>containers backup --all</c>) selects when the task runs, so ones added
    /// later are included. Image schedules always name their images.
    /// </summary>
    public IReadOnlyList<string> Sources
    {
        get;
        // Exact: wslc's container and volume names differ by case ("Data" and "data" are two volumes).
        init => field = value.Select(d => d.Trim()).Where(d => d.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    } = [];

    /// <summary>Distros only. Null uses the default format from settings at the time the backup runs.</summary>
    public BackupFormat? Format { get; init; }

    /// <summary>Distros and containers. Unattended runs shouldn't stop something someone is using, hence Skip.</summary>
    public RunningDistroPolicy WhenRunning { get; init; } = RunningDistroPolicy.Skip;

    /// <summary>Apply the retention policy to each distro, container or image after backing it up.</summary>
    public bool PruneAfter { get; init; } = true;

    /// <summary>Restore tests only: test the copy at the off-site destination (downloaded and decrypted) instead of the one on this PC.</summary>
    public bool FromOffsite { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>
    /// "Run whether the user is logged on or not" (an S4U logon, no stored password) instead of only while
    /// signed in. Registering one needs an elevated prompt. For an administrator account it runs with the full
    /// administrator token, so its containers are the ones an elevated window sees (measured on WSL 3.0.3).
    /// </summary>
    public bool RunWhenLoggedOff { get; init; }

    /// <summary>
    /// Run with the highest privileges ("HighestAvailable"). Container and image schedules made from an elevated
    /// prompt use it, so they back up the containers that prompt sees rather than those of a normal window.
    /// </summary>
    public bool Elevated { get; init; }

    /// <summary>A portable data folder (<c>--data-dir</c>) the task passes on, or null for the default one.</summary>
    public string? DataDirectory
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public bool All => Sources.Count == 0;

    public bool UsesContainers => Target is ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes;

    /// <summary>Returns a user-facing error, or null when the schedule can be saved.</summary>
    public string? Validate() =>
        ValidateName(Name)
        ?? Trigger.Validate()
        // Task Scheduler expands %NAME% in a task's arguments when it runs it: a data folder with a '%' in it would come out changed.
        ?? (DataDirectory?.Contains('%', StringComparison.Ordinal) == true ? $"The data folder '{DataDirectory}' has a '%' in its name, which Task Scheduler would read as a variable. Use a folder without one." : null)
        ?? Target switch
        {
            ScheduleTarget.Distros when FromOffsite => "Only restore tests can test the off-site copy.",
            ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes when FromOffsite => "Only restore tests can test the off-site copy.",
            ScheduleTarget.RestoreTest when Format is not null => "A restore test uses the backups as they are; leave out the format.",
            ScheduleTarget.RestoreTest when PruneAfter => "A restore test doesn't clean up backups.",
            ScheduleTarget.RestoreTest when WhenRunning != RunningDistroPolicy.Skip => "A restore test never stops a distro, so leave out the running option.",
            ScheduleTarget.RestoreTest => null,
            ScheduleTarget.Distros => null,
            ScheduleTarget.Containers when Format is not null => "Backup formats are for distros; container backups are always tar files.",
            ScheduleTarget.Volumes when Format is not null => "Backup formats are for distros; volume backups are always tar files.",
            ScheduleTarget.Images when Format is not null => "Backup formats are for distros; image backups are always tar files.",
            ScheduleTarget.Images when All => "Name the images an image schedule backs up.",
            ScheduleTarget.Images when WhenRunning != RunningDistroPolicy.Skip => "Image backups don't stop or skip anything, so leave out the running option.",
            ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes => null,
            _ => "Unknown schedule target.",
        };

    /// <summary>Returns a user-facing error, or null when <paramref name="name"/> can be a schedule (task) name.</summary>
    public static string? ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Enter a schedule name.";
        if (!ValidName().IsMatch(name))
            return "Use 1-64 letters, digits, spaces, '.', '_' or '-' for the schedule name, starting with a letter or digit.";
        return null;
    }

    /// <summary>"all distros", "containers web, db", "images alpine:latest".</summary>
    public string DescribeWhat() => Target switch
    {
        ScheduleTarget.Containers => All ? "all containers" : $"containers {string.Join(", ", Sources)}",
        ScheduleTarget.Volumes => All ? "all volumes" : $"{(Sources.Count == 1 ? "volume" : "volumes")} {string.Join(", ", Sources)}",
        ScheduleTarget.Images => $"{(Sources.Count == 1 ? "image" : "images")} {string.Join(", ", Sources)}",
        ScheduleTarget.RestoreTest => $"restore test of {(All ? "all distros" : string.Join(", ", Sources))}{(FromOffsite ? ", from the off-site copies" : "")}",
        _ => All ? "all distros" : string.Join(", ", Sources),
    };

    /// <summary>
    /// The wslc session the task's container commands land in. wslc keeps a separate session for elevated callers,
    /// and a task gets an elevated token when it asks for one or, for an administrator account, when it runs whether
    /// the user is logged on or not.
    /// </summary>
    public string WslcSessionFor(string userName, bool administratorAccount) =>
        Wsl.WslEnvironment.WslcSessionFor(userName, administratorAccount && (Elevated || RunWhenLoggedOff));

    public bool Equals(BackupSchedule? other) =>
        other is not null
        && Name == other.Name
        && Trigger.Equals(other.Trigger)
        && Target == other.Target
        && Sources.SequenceEqual(other.Sources)
        && Format == other.Format
        && WhenRunning == other.WhenRunning
        && PruneAfter == other.PruneAfter
        && FromOffsite == other.FromOffsite
        && Enabled == other.Enabled
        && RunWhenLoggedOff == other.RunWhenLoggedOff
        && Elevated == other.Elevated
        && DataDirectory == other.DataDirectory;

    public override int GetHashCode() =>
        HashCode.Combine(Name, Trigger, Target, Sources.Count, Format, WhenRunning, HashCode.Combine(PruneAfter, Enabled, RunWhenLoggedOff, Elevated, DataDirectory, FromOffsite));

    // Task Scheduler forbids \ / : * ? " < > |; this is stricter so names also work unquoted in scripts.
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9 ._-]{0,62}[A-Za-z0-9_-])?$")]
    private static partial Regex ValidName();
}

/// <summary>What Task Scheduler knows about a task's runs.</summary>
public sealed record TaskRunInfo
{
    /// <summary>Null when it has never run.</summary>
    public DateTimeOffset? LastRun { get; init; }

    /// <summary>The last run's result: wbm's exit code, or a Task Scheduler status code. Null when it has never run.</summary>
    public int? LastResult { get; init; }

    /// <summary>Null when it won't run again on its own (disabled, or no trigger left).</summary>
    public DateTimeOffset? NextRun { get; init; }

    public bool IsRunning { get; init; }

    // Task Scheduler's own status codes (SCHED_S_* and SCHED_E_*), as LastTaskResult reports them.
    private const int TaskRunning = 0x41301;
    private const int TaskHasNotRun = 0x41303;
    private const int TaskTerminated = 0x41306;
    private const int AlreadyRunning = unchecked((int)0x8004131F);
    private const int RequestRefused = unchecked((int)0x800710E0);
    private const int ControlCExit = unchecked((int)0xC000013A);

    /// <summary>The last run's result in words: "succeeded", "partly failed (3)", "hasn't run yet"...</summary>
    public string ResultText => IsRunning ? "running"
        : LastRun is null || LastResult is null or TaskHasNotRun ? "hasn't run yet"
        : DescribeResult(LastResult.Value);

    public static string DescribeResult(int code) => code switch
    {
        0 => "succeeded",
        1 => "failed (1)",
        2 => "usage error (2)",
        3 => "partly failed (3)",
        TaskRunning => "running",
        TaskHasNotRun => "hasn't run yet",
        TaskTerminated => "stopped before it finished",
        AlreadyRunning => "skipped: the previous run was still going",
        RequestRefused => "Windows refused to start it",
        ControlCExit => "stopped before it finished",
        _ => string.Create(CultureInfo.InvariantCulture, $"failed (0x{code:X8})"),
    };

    public bool Succeeded => !IsRunning && LastRun is not null && LastResult == 0;
}

/// <summary>A task found in the WSL Backup Manager task folder.</summary>
public sealed record ScheduledBackup
{
    public required string Name { get; init; }

    /// <summary>Full Task Scheduler path, e.g. <c>\WSL Backup Manager\Nightly</c>.</summary>
    public required string TaskPath { get; init; }

    /// <summary>Null when the task was changed in a way this app can't represent; <see cref="Problem"/> says why.</summary>
    public BackupSchedule? Schedule { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>The program the task runs (normally wbm.exe).</summary>
    public string? Command { get; init; }

    public string? Arguments { get; init; }

    /// <summary>Something that will stop the task working as intended, for the user to see.</summary>
    public string? Problem { get; init; }

    /// <summary>Last and next run, when Task Scheduler could be asked.</summary>
    public TaskRunInfo? Runs { get; init; }
}
