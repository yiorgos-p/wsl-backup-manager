using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Scheduling;

/// <summary>
/// Task Scheduler XML for schedules, as pure functions. XML is used both ways because schtasks'
/// table and list output is localized, while the task XML schema is not.
/// </summary>
public static class ScheduleTaskXml
{
    public const string Namespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Plenty for a large distro written to a slow USB drive; a hung wsl.exe still gets stopped eventually.</summary>
    public static TimeSpan ExecutionTimeLimit { get; } = TimeSpan.FromHours(12);

    private static readonly XNamespace Ns = Namespace;

    // The schema lists the weekday elements in this order.
    private static readonly DayOfWeek[] SchemaDayOrder =
        [DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday];

    /// <param name="wbmExecutable">Full path of the wbm.exe the task runs.</param>
    /// <param name="userId">The account to run as (SID or DOMAIN\user); null leaves it to Task Scheduler (the registering user).</param>
    /// <param name="startDate">First day the trigger can fire; only the time of day is part of the schedule.</param>
    public static string Build(BackupSchedule schedule, string wbmExecutable, string? userId, DateOnly startDate)
    {
        if (schedule.Validate() is { } error)
            throw new ArgumentException(error, nameof(schedule));

        var trigger = schedule.Trigger;
        var start = startDate.ToDateTime(trigger.At).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var recurrence = trigger.Frequency == ScheduleFrequency.Daily
            ? new XElement(Ns + "ScheduleByDay", new XElement(Ns + "DaysInterval", 1))
            : new XElement(Ns + "ScheduleByWeek",
                new XElement(Ns + "DaysOfWeek", SchemaDayOrder.Where(trigger.Days.Contains).Select(d => new XElement(Ns + d.ToString()))),
                new XElement(Ns + "WeeksInterval", 1));

        var task = new XElement(Ns + "Task", new XAttribute("version", "1.4"),
            new XElement(Ns + "RegistrationInfo",
                new XElement(Ns + "Author", WbmInfo.ProductName),
                new XElement(Ns + "Description", Describe(schedule)),
                new XElement(Ns + "URI", ScheduleService.TaskPathFor(schedule.Name))),
            new XElement(Ns + "Triggers",
                new XElement(Ns + "CalendarTrigger",
                    new XElement(Ns + "StartBoundary", start),
                    new XElement(Ns + "Enabled", "true"),
                    recurrence)),
            new XElement(Ns + "Principals",
                new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                    userId is null ? null : new XElement(Ns + "UserId", userId),
                    // Normally the user's own logon session: WSL distros belong to the user. S4U ("whether the user is
                    // logged on or not", no stored password) runs as the same user without one.
                    new XElement(Ns + "LogonType", schedule.RunWhenLoggedOff ? "S4U" : "InteractiveToken"),
                    new XElement(Ns + "RunLevel", schedule.Elevated ? "HighestAvailable" : "LeastPrivilege"))),
            new XElement(Ns + "Settings",
                // A run still going (big distro, slow disk) makes the next trigger a no-op instead of a second export.
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                new XElement(Ns + "AllowHardTerminate", "true"),
                // Laptops are often asleep or off at backup time; catch up at the next chance instead of skipping.
                new XElement(Ns + "StartWhenAvailable", "true"),
                new XElement(Ns + "RunOnlyIfNetworkAvailable", "false"),
                new XElement(Ns + "IdleSettings",
                    new XElement(Ns + "StopOnIdleEnd", "false"),
                    new XElement(Ns + "RestartOnIdle", "false")),
                new XElement(Ns + "AllowStartOnDemand", "true"),
                new XElement(Ns + "Enabled", schedule.Enabled ? "true" : "false"),
                new XElement(Ns + "Hidden", "false"),
                new XElement(Ns + "RunOnlyIfIdle", "false"),
                new XElement(Ns + "WakeToRun", "false"),
                new XElement(Ns + "ExecutionTimeLimit", XmlConvert.ToString(ExecutionTimeLimit)),
                new XElement(Ns + "Priority", 7)),
            new XElement(Ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(Ns + "Exec",
                    new XElement(Ns + "Command", wbmExecutable),
                    new XElement(Ns + "Arguments", ScheduleCommandLine.Join(ScheduleCommandLine.BuildArguments(schedule))),
                    Path.GetDirectoryName(wbmExecutable) is { Length: > 0 } dir ? new XElement(Ns + "WorkingDirectory", dir) : null)));

        // StringWriter is UTF-16, matching the encoding the file is written in for schtasks /XML.
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, IndentChars = "  " }))
            new XDocument(task).Save(writer);
        return text.ToString();
    }

    /// <summary>A sentence for the task's Description field, so the task makes sense in Task Scheduler too.</summary>
    public static string Describe(BackupSchedule schedule)
    {
        if (schedule.Target == ScheduleTarget.RestoreTest)
            return $"Tests that backups restore: {schedule.DescribeWhat()} {schedule.Trigger}. Each is imported into a throwaway distro, which must start, and is then removed. " +
                   $"Created by {WbmInfo.ProductName}; change it with 'wbm schedule'.";
        var what = schedule.Target == ScheduleTarget.Distros && schedule.All ? "all WSL distros" : schedule.DescribeWhat();
        var format = schedule.Target != ScheduleTarget.Distros ? ""
            : schedule.Format is { } f ? $" as {f.WslFormatName()}"
            : " as the default format";
        var kind = schedule.Target == ScheduleTarget.Containers ? "containers" : schedule.Target == ScheduleTarget.Volumes ? "containers using the volumes" : "distros";
        var running = schedule.Target == ScheduleTarget.Images ? "" : schedule.WhenRunning switch
        {
            RunningDistroPolicy.Skip => $"; running {kind} are skipped",
            RunningDistroPolicy.Stop => $"; running {kind} are stopped first",
            _ => $"; running {kind} fail",
        };
        return $"Backs up {what} {schedule.Trigger}{format}{running}{(schedule.PruneAfter ? "; old backups are pruned" : "")}. " +
               $"Created by {WbmInfo.ProductName}; change it with 'wbm schedule'.";
    }

    /// <summary>
    /// Splits the output of <c>schtasks /Query /XML ONE</c>: a &lt;Tasks&gt; root where each &lt;Task&gt;
    /// is preceded by a comment holding its path.
    /// </summary>
    /// <param name="queriedPath">The task asked for, if one was: a single task comes back as a bare &lt;Task&gt; document with no path comment.</param>
    public static IReadOnlyList<(string Path, XElement Task)> SplitQueryOutput(string output, string? queriedPath = null)
    {
        var root = XDocument.Parse(output.Trim()).Root;
        if (root is { Name.LocalName: "Task" })
            return PathOf(root, queriedPath) is { } single ? [(single, root)] : [];

        var result = new List<(string, XElement)>();
        string? pendingPath = null;
        foreach (var node in root?.Nodes() ?? [])
        {
            switch (node)
            {
                case XComment comment:
                    pendingPath = comment.Value.Trim();
                    break;
                case XElement { Name.LocalName: "Task" } task:
                    if (PathOf(task, pendingPath) is { } path)
                        result.Add((path, task));
                    pendingPath = null;
                    break;
            }
        }
        return result;
    }

    private static string? PathOf(XElement task, string? knownPath)
    {
        var path = knownPath ?? task.Element(task.Name.Namespace + "RegistrationInfo")?.Element(task.Name.Namespace + "URI")?.Value;
        return string.IsNullOrWhiteSpace(path) ? null : path.Trim();
    }

    /// <summary>Reads a task back into a schedule. Never throws for odd tasks; they come back with a <see cref="ScheduledBackup.Problem"/>.</summary>
    public static ScheduledBackup Parse(string taskPath, XElement task)
    {
        var ns = task.Name.Namespace;
        var enabled = ParseBool(task.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value, fallback: true);
        var execs = task.Element(ns + "Actions")?.Elements(ns + "Exec").ToList() ?? [];
        var command = execs.FirstOrDefault()?.Element(ns + "Command")?.Value.Trim().Trim('"');
        var arguments = execs.FirstOrDefault()?.Element(ns + "Arguments")?.Value ?? "";
        var entry = new ScheduledBackup
        {
            Name = taskPath[(taskPath.LastIndexOf('\\') + 1)..],
            TaskPath = taskPath,
            Enabled = enabled,
            Command = command,
            Arguments = arguments,
        };

        try
        {
            if (task.Element(ns + "Actions")?.Elements().Count() != 1 || execs.Count != 1)
                throw new FormatException("it doesn't run exactly one program");
            if (!IsWbm(command))
                throw new FormatException($"it runs '{command}' instead of the app or wbm.exe");
            var trigger = ParseTrigger(task, ns);
            var principal = task.Element(ns + "Principals")?.Element(ns + "Principal");
            var logonType = principal?.Element(ns + "LogonType")?.Value.Trim();
            var runLevel = principal?.Element(ns + "RunLevel")?.Value.Trim();
            var schedule = ScheduleCommandLine.Parse(arguments, entry.Name, trigger, enabled) with
            {
                // "Password" is the same choice made in Task Scheduler with a stored password.
                RunWhenLoggedOff = logonType is not null && (logonType.Equals("S4U", StringComparison.OrdinalIgnoreCase) || logonType.Equals("Password", StringComparison.OrdinalIgnoreCase)),
                Elevated = string.Equals(runLevel, "HighestAvailable", StringComparison.OrdinalIgnoreCase),
            };
            if (logonType is not null && !schedule.RunWhenLoggedOff && !string.Equals(logonType, "InteractiveToken", StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"it logs on as '{logonType}'");
            return entry with { Schedule = schedule };
        }
        catch (FormatException ex)
        {
            return entry with { Problem = $"This task was changed outside {WbmInfo.ProductName} ({ex.Message}), so it can't be shown as a schedule." };
        }
    }

    /// <summary>
    /// A program that runs wbm's commands: the app exe (what schedules run, without a window), wbm.exe, or wbmw.exe
    /// (the windowless runner of v0.4 and earlier).
    /// </summary>
    public static bool IsWbm(string? command) =>
        Path.GetFileName(command) is { } file
        && (file.Equals("wbm.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("wbmw.exe", StringComparison.OrdinalIgnoreCase)
            || Portable.PortableApp.IsAppExe(file));

    private static ScheduleTrigger ParseTrigger(XElement task, XNamespace ns)
    {
        var triggers = task.Element(ns + "Triggers")?.Elements().ToList() ?? [];
        if (triggers is not [{ Name.LocalName: "CalendarTrigger" } calendar])
            throw new FormatException("it doesn't have exactly one daily or weekly trigger");

        var boundary = calendar.Element(ns + "StartBoundary")?.Value
            ?? throw new FormatException("its trigger has no start time");
        // A trailing offset means "synchronize across time zones" was ticked; show it in local time.
        if (!DateTimeOffset.TryParse(boundary, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start))
            throw new FormatException($"its start time '{boundary}' can't be read");
        var at = TimeOnly.FromDateTime(start.LocalDateTime);

        if (calendar.Element(ns + "ScheduleByDay") is { } byDay)
        {
            if (ParseInt(byDay.Element(ns + "DaysInterval")?.Value, 1) != 1)
                throw new FormatException("it runs every few days rather than daily");
            return ScheduleTrigger.Daily(at);
        }
        if (calendar.Element(ns + "ScheduleByWeek") is { } byWeek)
        {
            if (ParseInt(byWeek.Element(ns + "WeeksInterval")?.Value, 1) != 1)
                throw new FormatException("it runs every few weeks rather than weekly");
            var days = byWeek.Element(ns + "DaysOfWeek")?.Elements()
                .Select(e => Enum.TryParse<DayOfWeek>(e.Name.LocalName, out var day) ? day : throw new FormatException($"unknown weekday '{e.Name.LocalName}'"))
                .ToList() ?? [];
            if (days.Count == 0)
                throw new FormatException("its weekly trigger has no days");
            return ScheduleTrigger.Weekly(at, days);
        }
        throw new FormatException("its trigger isn't daily or weekly");
    }

    private static bool ParseBool(string? value, bool fallback) =>
        value is null ? fallback : string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase) || value.Trim() == "1";

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    /// <summary>The text schtasks /Create /XML expects: UTF-16 with a byte-order mark, like Task Scheduler's own exports.</summary>
    public static Encoding FileEncoding { get; } = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
}
