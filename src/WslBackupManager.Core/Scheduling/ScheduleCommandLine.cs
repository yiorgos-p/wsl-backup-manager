using System.Text;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Scheduling;

/// <summary>
/// The wbm.exe arguments a scheduled task runs, e.g. <c>backup --all --scheduled --running skip --prune</c>.
/// They carry the "what" of a schedule, so they are built and parsed here as a pair.
/// </summary>
public static class ScheduleCommandLine
{
    public static IReadOnlyList<string> BuildArguments(BackupSchedule schedule)
    {
        List<string> args = [];
        // wbm reads --data-dir only as its very first argument.
        if (schedule.DataDirectory is { } dataDirectory)
            args.AddRange(["--data-dir", dataDirectory]);

        switch (schedule.Target)
        {
            case ScheduleTarget.Containers:
                args.AddRange(["containers", "backup"]);
                if (schedule.All)
                    args.Add("--all");
                args.AddRange(["--scheduled", "--schedule", schedule.Name]);
                if (schedule.WhenRunning == RunningDistroPolicy.Skip)
                    args.Add("--skip-running");
                else if (schedule.WhenRunning == RunningDistroPolicy.Stop)
                    args.Add("--stop-if-running");
                break;
            case ScheduleTarget.Volumes:
                args.AddRange(["containers", "backup-volume"]);
                if (schedule.All)
                    args.Add("--all");
                args.AddRange(["--scheduled", "--schedule", schedule.Name]);
                if (schedule.WhenRunning == RunningDistroPolicy.Skip)
                    args.Add("--skip-running");
                else if (schedule.WhenRunning == RunningDistroPolicy.Stop)
                    args.Add("--stop-if-running");
                break;
            case ScheduleTarget.Images:
                args.AddRange(["containers", "backup-image", "--scheduled", "--schedule", schedule.Name]);
                break;
            case ScheduleTarget.RestoreTest:
                args.Add("restore-test");
                if (schedule.All)
                    args.Add("--all");
                args.AddRange(["--scheduled", "--schedule", schedule.Name]);
                if (schedule.FromOffsite)
                    args.Add("--offsite");
                break;
            default:
                args.Add("backup");
                if (schedule.All)
                    args.Add("--all");
                args.AddRange(["--scheduled", "--schedule", schedule.Name]);
                args.AddRange(["--running", schedule.WhenRunning.ToString().ToLowerInvariant()]);
                if (schedule.Format is { } format)
                    args.AddRange(["--format", format.WslFormatName()]);
                break;
        }
        if (schedule.PruneAfter && schedule.Target != ScheduleTarget.RestoreTest)
            args.Add("--prune");
        if (!schedule.All)
        {
            // A name starting with '-' would otherwise be read as an option.
            if (schedule.Sources.Any(d => d.StartsWith('-')))
                args.Add("--");
            args.AddRange(schedule.Sources);
        }
        return args;
    }

    /// <summary>The task says which schedule it is (--schedule NAME, v0.5 on), so its runs can send its alerts.</summary>
    public static bool NamesItsSchedule(string arguments) =>
        Split(arguments).Any(a => a.Equals("--schedule", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads back what <see cref="BuildArguments"/> wrote. Throws <see cref="FormatException"/> (with a
    /// user-facing message) for anything the model can't represent, e.g. options added by hand.
    /// </summary>
    public static BackupSchedule Parse(string arguments, string name, ScheduleTrigger trigger, bool enabled)
    {
        var args = Split(arguments).ToList();
        string? dataDirectory = null;
        if (args is ["--data-dir", var dir, ..])
        {
            dataDirectory = dir;
            args.RemoveRange(0, 2);
        }

        var (target, first) = args switch
        {
            [var a, ..] when Is(a, "backup") => (ScheduleTarget.Distros, 1),
            [var a, var b, ..] when Is(a, "containers") && Is(b, "backup") => (ScheduleTarget.Containers, 2),
            [var a, var b, ..] when Is(a, "containers") && Is(b, "backup-image") => (ScheduleTarget.Images, 2),
            [var a, var b, ..] when Is(a, "containers") && Is(b, "backup-volume") => (ScheduleTarget.Volumes, 2),
            [var a, ..] when Is(a, "restore-test") => (ScheduleTarget.RestoreTest, 1),
            _ => throw new FormatException("it doesn't run 'wbm backup', 'wbm containers backup', 'wbm containers backup-image', 'wbm containers backup-volume' or 'wbm restore-test'"),
        };

        var all = false;
        var scheduled = false;
        var prune = false;
        var fromOffsite = false;
        BackupFormat? format = null;
        // What each command does without a running option: 'wbm backup' and 'containers backup' fail.
        var running = target is ScheduleTarget.Images or ScheduleTarget.RestoreTest ? RunningDistroPolicy.Skip : RunningDistroPolicy.Fail;
        var sources = new List<string>();
        for (var i = first; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--all" when target != ScheduleTarget.Images:
                    all = true;
                    break;
                case "--scheduled":
                    scheduled = true;
                    break;
                case "--schedule":
                    // The run's own name (v0.5 on); tasks made before don't have it. It must be this task's name.
                    if (i + 1 >= args.Count || !string.Equals(args[++i], name, StringComparison.OrdinalIgnoreCase))
                        throw new FormatException("its --schedule name isn't the task's name");
                    break;
                case "--prune" when target != ScheduleTarget.RestoreTest:
                    prune = true;
                    break;
                case "--offsite" when target == ScheduleTarget.RestoreTest:
                    fromOffsite = true;
                    break;
                case "--running" when target == ScheduleTarget.Distros:
                    if (i + 1 >= args.Count || !Enum.TryParse(args[++i], ignoreCase: true, out running) || !Enum.IsDefined(running))
                        throw new FormatException("its --running value isn't fail, stop or skip");
                    break;
                case "--format" when target == ScheduleTarget.Distros:
                    if (i + 1 >= args.Count || !BackupFormatExtensions.TryParse(args[++i], out var parsed))
                        throw new FormatException("its --format value isn't a known backup format");
                    format = parsed;
                    break;
                case "--skip-running" when target is ScheduleTarget.Containers or ScheduleTarget.Volumes:
                    running = RunningDistroPolicy.Skip;
                    break;
                case "--stop-if-running" when target is ScheduleTarget.Containers or ScheduleTarget.Volumes:
                    running = RunningDistroPolicy.Stop;
                    break;
                case "--":
                    sources.AddRange(args.Skip(i + 1));
                    i = args.Count;
                    break;
                default:
                    if (arg.StartsWith('-'))
                        throw new FormatException($"it passes '{arg}', which schedules don't use");
                    sources.Add(arg);
                    break;
            }
        }

        if (!scheduled)
            throw new FormatException("it doesn't pass --scheduled");
        if (target == ScheduleTarget.Images ? sources.Count == 0 : all == (sources.Count > 0))
            throw new FormatException(target == ScheduleTarget.Images ? "it names no images" : "it must name either --all or specific ones");

        return new BackupSchedule
        {
            Name = name,
            Trigger = trigger,
            Target = target,
            Sources = sources,
            Format = format,
            WhenRunning = running,
            PruneAfter = prune,
            FromOffsite = fromOffsite,
            Enabled = enabled,
            DataDirectory = dataDirectory,
        };
    }

    private static bool Is(string arg, string word) => string.Equals(arg, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>Joins arguments into one command-line string using the Windows (CommandLineToArgvW) quoting rules.</summary>
    public static string Join(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"'))
            return arg;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Backslashes are literal unless they precede a quote, where they must be doubled.
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>Splits an argument string the way the C runtime (and .NET) does for a program's arguments.</summary>
    public static IReadOnlyList<string> Split(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var start = i;
                while (i < commandLine.Length && commandLine[i] == '\\')
                    i++;
                var count = i - start;
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1)
                        current.Append('"'); // escaped quote; the loop's i++ consumes it
                    else
                        i--; // the quote is a delimiter; handle it on the next iteration
                }
                else
                {
                    current.Append('\\', count);
                    i--;
                }
                hasToken = true;
            }
            else if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                hasToken = true;
            }
            else if (c is ' ' or '\t' && !inQuotes)
            {
                if (hasToken)
                    args.Add(current.ToString());
                current.Clear();
                hasToken = false;
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }
        if (hasToken)
            args.Add(current.ToString());
        return args;
    }
}
