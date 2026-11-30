using System.CommandLine;
using System.Globalization;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

internal static class ScheduleCommand
{
    public static Command Create()
    {
        var command = new Command("schedule", $@"Manage scheduled backups (Windows scheduled tasks in '{ScheduleService.FolderPath}').")
        {
            List(), Add(), Show(), Remove(), Run(), SetEnabled(true), SetEnabled(false), AlertAdd(), AlertRemove(), AlertTest(),
        };
        command.SetAction(WbmCli.ShowHelpForMissingCommand);
        return command;
    }

    private static Command List()
    {
        var json = CliOptions.Json();
        var command = new Command("list", "List schedules.") { json };
        return command.Handle(async ctx =>
        {
            var schedules = await ctx.Schedules.ListAsync(ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(schedules.Select(ToJson));
                return ExitCodes.Success;
            }
            if (schedules.Count == 0)
            {
                ctx.WriteLine("No schedules. Add one with 'wbm schedule add'.");
                return ExitCodes.Success;
            }
            var table = new TextTable("NAME", "BACKS UP", "WHEN", "LAST RUN", "RESULT", "NEXT RUN", "ENABLED");
            foreach (var task in schedules)
            {
                table.Add(task.Name, task.Schedule?.DescribeWhat() ?? "?", task.Schedule?.Trigger.ToString() ?? "?",
                    LastRunText(task.Runs), task.Runs?.ResultText ?? "?", NextRunText(task), task.Enabled ? "yes" : "no");
            }
            table.Write(ctx.Out);
            foreach (var task in schedules.Where(t => t.Problem is not null))
                ctx.Warn($"{task.Name}: {task.Problem}");
            return ExitCodes.Success;
        });
    }

    private static Command Add()
    {
        var name = new Argument<string>("name") { Description = "Name for the schedule (also the task name)." };
        var at = new Option<TimeOnly>("--at")
        {
            Description = "Time of day to run, 24-hour local time.",
            HelpName = "HH:mm",
            Required = true,
            CustomParser = result =>
            {
                var text = result.Tokens.Single().Value;
                if (TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    return time;
                result.AddError($"Use a 24-hour time like 02:30 for --at, not '{text}'.");
                return default;
            },
        };
        var days = new Option<IReadOnlyList<DayOfWeek>?>("--days")
        {
            Description = "Run weekly on these days instead of daily: e.g. mon,thu, or weekdays, or weekends.",
            HelpName = "days",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = true,
            CustomParser = result =>
            {
                var parsed = ParseDays(string.Join(',', result.Tokens.Select(t => t.Value)), out var error);
                if (error is not null)
                    result.AddError(error);
                return parsed;
            },
        };
        var distros = new Option<string[]>("--distro")
        {
            Description = "A distro to back up; repeat for more. Default: all (as 'backup --all', so new distros are included).",
            HelpName = "name",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var allContainers = new Option<bool>("--containers")
        {
            Description = "Back up containers instead of distros: all of them (as 'containers backup --all', so new ones are included).",
        };
        var containers = new Option<string[]>("--container")
        {
            Description = "Back up this container instead of distros; repeat for more.",
            HelpName = "name",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var images = new Option<string[]>("--image")
        {
            Description = "Back up this image (repository:tag) instead of distros; repeat for more.",
            HelpName = "ref",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var allVolumes = new Option<bool>("--volumes")
        {
            Description = "Back up the data in volumes instead of distros: all of them (as 'containers backup-volume --all', so new ones are included).",
        };
        var volumes = new Option<string[]>("--volume")
        {
            Description = "Back up the data in this volume instead of distros; repeat for more.",
            HelpName = "name",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var format = CliOptions.Format("Distros: backup format. Default: the defaultFormat setting when the backup runs.");
        var running = CliOptions.Running("What to do with a running distro or container: skip (default), stop it first, or fail.");
        var noPrune = new Option<bool>("--no-prune") { Description = "Don't delete old backups after each run (by default the retention settings are applied)." };
        var loggedOff = new Option<bool>("--logged-off")
        {
            Description = "Also run while you're signed out (Task Scheduler's \"run whether user is logged on or not\", no password stored). " +
                          "Needs an elevated prompt to create. For an administrator account, container schedules then see the containers an elevated window sees. " +
                          "While you're signed out it can't read Windows' Credential Manager: encrypted backups fail then.",
        };
        var restoreTest = new Option<bool>("--restore-test")
        {
            Description = "Make a restore test instead of a backup: the newest backup of each distro (the named ones, or all) is restored into a throwaway distro, " +
                          "which must start, and is removed again ('wbm restore-test'). Its result goes to the history and to the schedule's alerts.",
        };
        var offsiteTest = new Option<bool>("--offsite") { Description = "With --restore-test: test the off-site copy (downloaded and decrypted) instead of the one on this PC." };
        var disabled = new Option<bool>("--disabled") { Description = "Create the schedule turned off." };
        var replace = new Option<bool>("--replace") { Description = "Overwrite an existing schedule with the same name." };
        var json = CliOptions.Json();
        var command = new Command("add",
            "Create a schedule: a scheduled task that runs 'wbm backup', 'wbm containers backup', 'wbm containers backup-image' or 'wbm containers backup-volume' with --scheduled " +
            "at the given time, while you're signed in (or also signed out, with --logged-off). " +
            "Runs missed while the PC was off or asleep happen at the next chance; it also runs on battery. " +
            "A schedule backs up one kind of thing: make one for distros and another for containers.")
        {
            name, at, days, distros, allContainers, containers, images, allVolumes, volumes, format, running, noPrune, loggedOff, restoreTest, offsiteTest, disabled, replace, json,
        };
        return command.Handle(async ctx =>
        {
            var distroNames = Names(ctx.Get(distros));
            var containerNames = Names(ctx.Get(containers));
            var imageNames = Names(ctx.Get(images));
            var volumeNames = Names(ctx.Get(volumes));
            var anyVolumes = ctx.Get(allVolumes) || volumeNames.Count > 0;
            var kinds = (distroNames.Count > 0 ? 1 : 0) + (ctx.Get(allContainers) || containerNames.Count > 0 ? 1 : 0) + (imageNames.Count > 0 ? 1 : 0) + (anyVolumes ? 1 : 0);
            if (kinds > 1)
                throw new UsageException("A schedule backs up distros, containers, images or volumes. Make one schedule for each.");
            if (ctx.Get(allContainers) && containerNames.Count > 0)
                throw new UsageException("Use --containers for all containers, or --container for some, not both.");
            if (ctx.Get(allVolumes) && volumeNames.Count > 0)
                throw new UsageException("Use --volumes for all volumes, or --volume for some, not both.");
            if (ctx.Get(restoreTest) && (ctx.Get(allContainers) || containerNames.Count > 0 || imageNames.Count > 0 || anyVolumes))
                throw new UsageException("A restore test is for distros: leave out --containers, --container, --image, --volumes and --volume.");
            if (ctx.Get(offsiteTest) && !ctx.Get(restoreTest))
                throw new UsageException("--offsite goes with --restore-test.");
            var target = ctx.Get(restoreTest) ? ScheduleTarget.RestoreTest
                : imageNames.Count > 0 ? ScheduleTarget.Images
                : anyVolumes ? ScheduleTarget.Volumes
                : ctx.Get(allContainers) || containerNames.Count > 0 ? ScheduleTarget.Containers
                : ScheduleTarget.Distros;
            if (target == ScheduleTarget.Images && ctx.Get(running) is not null)
                throw new UsageException("--running is for distros and containers; image backups don't stop anything.");

            var weekdays = ctx.Get(days);
            var schedule = new BackupSchedule
            {
                Name = ctx.Get(name),
                Trigger = weekdays is { Count: > 0 and < 7 }
                    ? ScheduleTrigger.Weekly(ctx.Get(at), weekdays)
                    : ScheduleTrigger.Daily(ctx.Get(at)),
                Target = target,
                Sources = target switch
                {
                    ScheduleTarget.Containers => containerNames,
                    ScheduleTarget.Images => imageNames,
                    ScheduleTarget.Volumes => volumeNames,
                    _ => distroNames,
                },
                Format = ctx.Get(format),
                WhenRunning = ctx.Get(running) ?? RunningDistroPolicy.Skip,
                PruneAfter = target != ScheduleTarget.RestoreTest && !ctx.Get(noPrune),
                FromOffsite = ctx.Get(offsiteTest),
                Enabled = !ctx.Get(disabled),
                RunWhenLoggedOff = ctx.Get(loggedOff),
                // The containers this prompt sees are the ones to back up: an elevated prompt has its own wslc session.
                Elevated = target is ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes && ctx.IsElevated,
                DataDirectory = AppPaths.DataDirectoryOverride,
            };
            if (schedule.Validate() is { } error)
                throw new UsageException(error);
            if (target is ScheduleTarget.Distros or ScheduleTarget.RestoreTest)
            {
                foreach (var distro in schedule.Sources.Where(d => ctx.Services.Registry.Find(d) is null))
                    ctx.Warn($"There's no distro named '{distro}' right now; the scheduled {(target == ScheduleTarget.RestoreTest ? "test" : "backup")} will fail for it until there is.");
            }
            else
            {
                if (!ctx.Services.Containers.IsAvailable)
                    ctx.Warn(ContainerCommands.NotAvailableMessage + " Until then the schedule will fail.");
                if (WslcSessionNote(schedule) is { } note)
                    ctx.Info(note);
            }

            ScheduledBackup created;
            try
            {
                created = await ctx.Schedules.CreateAsync(schedule, ctx.Get(replace), ctx.Cancellation);
            }
            catch (WbmException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal) && !ctx.Get(replace))
            {
                throw new WbmException(ex.Message + " Use --replace to overwrite it, or pick another name.", ex);
            }
            catch (WbmException ex) when (schedule.RunWhenLoggedOff && !ctx.IsElevated)
            {
                throw new WbmException(ex.Message + " A schedule that runs while you're signed out has to be created from an elevated prompt (Run as administrator).", ex);
            }
            if (ctx.Schedules.ProgramWarning(schedule) is { } programWarning)
                ctx.Warn(programWarning);

            await ctx.RefreshConfigCopyAsync();
            if (ctx.Get(json))
            {
                ctx.WriteJson(ToJson(created));
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Created schedule '{schedule.Name}': {Describe(schedule)}.");
            ctx.WriteLine($"  Runs: \"{created.Command}\" {created.Arguments}");
            if (created.Problem is { } problem)
                ctx.Warn(problem);
            return ExitCodes.Success;
        });
    }

    private static Command Show()
    {
        var name = new Argument<string>("name") { Description = "The schedule." };
        var xml = new Option<bool>("--xml") { Description = "Print the scheduled task's XML as Task Scheduler holds it." };
        var json = CliOptions.Json();
        var command = new Command("show", "Show one schedule in detail.") { name, xml, json };
        return command.Handle(async ctx =>
        {
            var task = await ctx.Schedules.FindAsync(ctx.Get(name), ctx.Cancellation)
                ?? throw new WbmException($"There's no schedule named '{ctx.Get(name)}'.");
            if (ctx.Get(xml))
            {
                ctx.WriteLine(await ctx.Schedules.GetXmlAsync(task.Name, ctx.Cancellation) ?? "");
                return ExitCodes.Success;
            }
            if (ctx.Get(json))
            {
                ctx.WriteJson(ToJson(task));
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Name:       {task.Name}");
            ctx.WriteLine($"Task:       {task.TaskPath}");
            ctx.WriteLine($"Enabled:    {(task.Enabled ? "yes" : "no")}");
            if (task.Schedule is { } s)
            {
                ctx.WriteLine($"Schedule:   {Describe(s)}");
                ctx.WriteLine($"Runs:       {(s.RunWhenLoggedOff ? "whether you're signed in or not" : "only while you're signed in")}" +
                              (s.Elevated ? ", with highest privileges" : ""));
                if (s.UsesContainers)
                    ctx.WriteLine($"Containers: those in wslc session {s.WslcSessionFor(Environment.UserName, WslBackupManager.Core.Wsl.WslEnvironment.IsAdministratorAccount())}");
                if (s.DataDirectory is { } dataDirectory)
                    ctx.WriteLine($"Data:       {dataDirectory}");
            }
            ctx.WriteLine($"Last run:   {LastRunText(task.Runs)}{(task.Runs is { LastRun: not null } runs ? $", {runs.ResultText}" : "")}");
            ctx.WriteLine($"Next run:   {NextRunText(task)}");
            var alerts = ctx.LoadSettings().AlertsFor(task.Name);
            ctx.WriteLine($"Alerts:     {(alerts.Count == 0 ? "none" : string.Join("; ", alerts.Select(DescribeAlert)))}");
            ctx.WriteLine($"Command:    \"{task.Command}\" {task.Arguments}");
            if (task.Problem is { } problem)
                ctx.Warn(problem);
            return ExitCodes.Success;
        });
    }

    private static Command Remove()
    {
        var name = new Argument<string>("name") { Description = "The schedule to delete." };
        var command = new Command("remove", "Delete a schedule (its scheduled task). Existing backups are kept.") { name };
        return command.Handle(async ctx =>
        {
            await ctx.Schedules.RemoveAsync(ctx.Get(name), ctx.Cancellation);
            // Its alerts go with it.
            var settings = ctx.LoadSettings();
            if (settings.AlertsFor(ctx.Get(name)).Count > 0)
                ctx.Services.Settings.Save(settings with { ScheduleAlerts = Without(settings.ScheduleAlerts, ctx.Get(name)) });
            await ctx.RefreshConfigCopyAsync();
            ctx.WriteLine($"Removed schedule '{ctx.Get(name)}'.");
            return ExitCodes.Success;
        });
    }

    private static Command Run()
    {
        var name = new Argument<string>("name") { Description = "The schedule to run." };
        var command = new Command("run", "Start a schedule now, through Task Scheduler, exactly as it would run on time. Doesn't wait for it to finish.") { name };
        return command.Handle(async ctx =>
        {
            await ctx.Schedules.RunAsync(ctx.Get(name), ctx.Cancellation);
            ctx.WriteLine($"Started schedule '{ctx.Get(name)}'. Its results will appear in 'wbm history'.");
            return ExitCodes.Success;
        });
    }

    private static Command SetEnabled(bool enabled)
    {
        var name = new Argument<string>("name") { Description = "The schedule." };
        var command = new Command(enabled ? "enable" : "disable", enabled ? "Turn a schedule back on." : "Turn a schedule off without deleting it.") { name };
        return command.Handle(async ctx =>
        {
            await ctx.Schedules.SetEnabledAsync(ctx.Get(name), enabled, ctx.Cancellation);
            await ctx.RefreshConfigCopyAsync();
            ctx.WriteLine($"{(enabled ? "Enabled" : "Disabled")} schedule '{ctx.Get(name)}'.");
            return ExitCodes.Success;
        });
    }

    private static Command AlertAdd()
    {
        var name = new Argument<string>("name") { Description = "The schedule." };
        var webhook = new Option<string?>("--webhook") { Description = "POST a JSON report to this URL.", HelpName = "url" };
        var ntfy = new Option<string?>("--ntfy") { Description = "Notify this ntfy topic URL (e.g. https://ntfy.sh/your-topic, or your own server).", HelpName = "url" };
        var healthchecks = new Option<string?>("--healthchecks") { Description = "Ping this Healthchecks-style URL: start, then success or fail. It notices when runs stop.", HelpName = "url" };
        var onSuccess = new Option<bool>("--on-success") { Description = "Also report runs that worked (Healthchecks always gets them)." };
        var token = new Option<string?>("--token") { Description = "Sent as 'Authorization: Bearer' (an ntfy access token, say).", HelpName = "token" };
        var command = new Command("alert-add", "Report a schedule's runs somewhere: failures by default, every run with --on-success.")
        {
            name, webhook, ntfy, healthchecks, onSuccess, token,
        };
        return command.Handle(async ctx =>
        {
            var given = new (Option<string?> Option, Core.Alerts.AlertKind Kind)[] { (webhook, Core.Alerts.AlertKind.Webhook), (ntfy, Core.Alerts.AlertKind.Ntfy), (healthchecks, Core.Alerts.AlertKind.Healthchecks) }
                .Where(o => ctx.Get(o.Option) is not null).ToList();
            if (given.Count != 1)
                throw new UsageException("Give one of --webhook, --ntfy or --healthchecks.");
            var task = await ctx.Schedules.FindAsync(ctx.Get(name), ctx.Cancellation) ?? throw new WbmException($"There's no schedule named '{ctx.Get(name)}'.");
            var target = new Core.Alerts.AlertTarget { Kind = given[0].Kind, Url = ctx.Get(given[0].Option)!.Trim(), OnSuccess = ctx.Get(onSuccess), Token = ctx.Get(token) };
            if (target.Validate() is { } error)
                throw new UsageException(error);
            var settings = ctx.LoadSettings();
            var alerts = settings.AlertsFor(task.Name).Where(a => !string.Equals(a.Url, target.Url, StringComparison.Ordinal)).Append(target).ToList();
            ctx.Services.Settings.Save(settings with { ScheduleAlerts = With(settings.ScheduleAlerts, task.Name, alerts) });
            await ctx.RefreshConfigCopyAsync();
            ctx.WriteLine($"'{task.Name}' reports to {DescribeAlert(target)}. Try it with 'wbm schedule alert-test \"{task.Name}\"'.");
            if (task.Schedule is not null && !ScheduleCommandLine.NamesItsSchedule(task.Arguments!))
                ctx.Warn("This schedule was made before v0.5, so its runs don't say which schedule they are. Make it again (schedule add --replace) for its alerts to be sent.");
            return ExitCodes.Success;
        });
    }

    private static Command AlertRemove()
    {
        var name = new Argument<string>("name") { Description = "The schedule." };
        var url = new Argument<string?>("url") { Arity = ArgumentArity.ZeroOrOne, Description = "The alert's URL. Without it, all of the schedule's alerts go." };
        var command = new Command("alert-remove", "Stop reporting a schedule's runs somewhere.") { name, url };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings();
            var before = settings.AlertsFor(ctx.Get(name));
            var after = ctx.Get(url) is { } u ? before.Where(a => !string.Equals(a.Url, u.Trim(), StringComparison.Ordinal)).ToList() : [];
            if (after.Count == before.Count)
                throw new WbmException(before.Count == 0 ? $"'{ctx.Get(name)}' has no alerts." : $"'{ctx.Get(name)}' has no alert to {ctx.Get(url)}.");
            ctx.Services.Settings.Save(settings with { ScheduleAlerts = With(settings.ScheduleAlerts, ctx.Get(name), after) });
            await ctx.RefreshConfigCopyAsync();
            ctx.WriteLine($"Removed {Text.Plural(before.Count - after.Count, "alert")} from '{ctx.Get(name)}'.");
            return ExitCodes.Success;
        });
    }

    private static Command AlertTest()
    {
        var name = new Argument<string>("name") { Description = "The schedule." };
        var command = new Command("alert-test", "Send a test report to each of a schedule's alerts, marked as a test.") { name };
        return command.Handle(async ctx =>
        {
            var alerts = ctx.LoadSettings().AlertsFor(ctx.Get(name));
            if (alerts.Count == 0)
                throw new WbmException($"'{ctx.Get(name)}' has no alerts. Add one with 'wbm schedule alert-add'.");
            var sender = new Core.Alerts.AlertSender();
            var failed = 0;
            foreach (var alert in alerts)
            {
                if (await sender.TestAsync(alert, ctx.Cancellation) is { } problem)
                {
                    failed++;
                    ctx.Error($"{DescribeAlert(alert)}: not sent: {problem}");
                }
                else
                {
                    ctx.WriteLine($"{DescribeAlert(alert)}: sent.");
                }
            }
            return ExitCodes.ForBatch(alerts.Count - failed, failed, 0);
        });
    }

    private static string DescribeAlert(Core.Alerts.AlertTarget a) =>
        $"{a.Kind.ToString().ToLowerInvariant()} {a.Url}{(a.WantsSuccess ? " (every run)" : " (failures)")}";

    private static Dictionary<string, List<Core.Alerts.AlertTarget>> With(Dictionary<string, List<Core.Alerts.AlertTarget>> all, string schedule, List<Core.Alerts.AlertTarget> alerts)
    {
        var copy = Without(all, schedule);
        if (alerts.Count > 0)
            copy[schedule] = alerts;
        return copy;
    }

    private static Dictionary<string, List<Core.Alerts.AlertTarget>> Without(Dictionary<string, List<Core.Alerts.AlertTarget>> all, string schedule) =>
        new(all.Where(a => !string.Equals(a.Key, schedule, StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);

    /// <summary>"mon,thu", "monday tuesday", "weekdays", "weekends", "daily". Null with no error means every day.</summary>
    internal static IReadOnlyList<DayOfWeek>? ParseDays(string text, out string? error)
    {
        error = null;
        var days = new HashSet<DayOfWeek>();
        foreach (var word in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            switch (word.ToLowerInvariant())
            {
                case "daily" or "everyday" or "all":
                    days.UnionWith(Enum.GetValues<DayOfWeek>());
                    continue;
                case "weekdays":
                    days.UnionWith([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);
                    continue;
                case "weekends":
                    days.UnionWith([DayOfWeek.Saturday, DayOfWeek.Sunday]);
                    continue;
            }
            var match = Enum.GetValues<DayOfWeek>().Where(d => word.Length >= 2 && d.ToString().StartsWith(word, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count != 1)
            {
                error = $"Unknown day '{word}' for --days. Use mon, tue, wed, thu, fri, sat, sun, weekdays or weekends.";
                return null;
            }
            days.Add(match[0]);
        }
        if (days.Count == 0)
            error = "Name at least one day for --days.";
        return days.Count is 0 or 7 ? null : days.ToList();
    }

    private static string Describe(BackupSchedule s)
    {
        var parts = new List<string> { s.Trigger.ToString(), s.DescribeWhat() };
        if (s.Target == ScheduleTarget.RestoreTest)
            return string.Join(", ", s.Enabled ? parts : [.. parts, "disabled"]);
        if (s.Target == ScheduleTarget.Distros)
            parts.Add($"format {FormatText(s.Format)}");
        if (s.Target != ScheduleTarget.Images)
            parts.Add($"{CliOptions.PolicyName(s.WhenRunning)} running {(s.Target == ScheduleTarget.Containers ? "containers" : s.Target == ScheduleTarget.Volumes ? "containers using the volumes" : "distros")}");
        parts.Add(s.PruneAfter ? "prune after" : "no pruning");
        if (!s.Enabled)
            parts.Add("disabled");
        return string.Join(", ", parts);
    }

    private static List<string> Names(string[]? values) =>
        (values ?? []).SelectMany(d => d.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();

    /// <summary>Which containers a container schedule will see, when that differs from a normal window's.</summary>
    private static string? WslcSessionNote(BackupSchedule schedule)
    {
        var admin = WslBackupManager.Core.Wsl.WslEnvironment.IsAdministratorAccount();
        var session = schedule.WslcSessionFor(Environment.UserName, admin);
        if (session == WslBackupManager.Core.Wsl.WslEnvironment.WslcSessionFor(Environment.UserName, elevated: false))
            return null;
        return schedule.Elevated
            ? $"This prompt runs as administrator, so the schedule will too, and back up the containers an elevated window sees (wslc session {session}), not a normal window's."
            : $"Running while you're signed out gives an administrator account its full rights, so the schedule will back up the containers an elevated window sees (wslc session {session}), not a normal window's.";
    }

    private static string LastRunText(TaskRunInfo? runs) =>
        runs is null ? "?" : runs.LastRun is { } last ? Text.LocalTime(last) : "never";

    private static string NextRunText(ScheduledBackup task) =>
        task.Runs is null ? "?" : task.Runs.NextRun is { } next ? Text.LocalTime(next) : task.Enabled ? "none" : "none (disabled)";

    private static string FormatText(BackupFormat? format) => format?.WslFormatName() ?? "default";

    private static ScheduleJson ToJson(ScheduledBackup task) => new(
        task.Name, task.TaskPath, task.Enabled,
        task.Schedule is { } s
            ? new ScheduleDetailsJson(
                s.Trigger.Frequency.ToString().ToLowerInvariant(),
                s.Trigger.At.ToString("HH:mm", CultureInfo.InvariantCulture),
                s.Trigger.Days.Select(d => d.ToString()).ToList(),
                s.Target.ToString().ToLowerInvariant(), s.All, s.Sources, s.Format?.WslFormatName(),
                s.Target == ScheduleTarget.Images ? null : CliOptions.PolicyName(s.WhenRunning), s.PruneAfter,
                s.RunWhenLoggedOff, s.Elevated, s.DataDirectory,
                s.UsesContainers ? s.WslcSessionFor(Environment.UserName, WslBackupManager.Core.Wsl.WslEnvironment.IsAdministratorAccount()) : null)
            : null,
        task.Runs is { } r ? new RunsJson(r.LastRun, r.LastResult, r.ResultText, r.NextRun, r.IsRunning) : null,
        task.Command, task.Arguments, task.Problem);

    private sealed record ScheduleJson(
        string Name, string TaskPath, bool Enabled, ScheduleDetailsJson? Schedule, RunsJson? Runs, string? Command, string? Arguments, string? Problem);

    private sealed record ScheduleDetailsJson(
        string Frequency, string At, IReadOnlyList<string> Days, string Target, bool All, IReadOnlyList<string> Sources, string? Format,
        string? WhenRunning, bool PruneAfter, bool RunWhenLoggedOff, bool Elevated, string? DataDirectory, string? WslcSession);

    private sealed record RunsJson(DateTimeOffset? LastRun, int? LastResult, string LastResultText, DateTimeOffset? NextRun, bool Running);
}
