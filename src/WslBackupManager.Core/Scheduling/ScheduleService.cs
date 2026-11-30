using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Scheduling;

public sealed record ScheduleServiceOptions
{
    /// <summary>The wbm.exe that scheduled tasks run.</summary>
    public required string WbmExecutable { get; init; }

    /// <summary>Tells whether a program can be changed without administrator rights; <see cref="Infrastructure.ProgramFolderAccess"/> by default.</summary>
    public Func<string, bool> ChangeableWithoutAdmin { get; init; } = Infrastructure.ProgramFolderAccess.ChangeableWithoutAdmin;

    /// <summary>The account tasks run as (a SID or DOMAIN\user); null lets Task Scheduler use the registering user.</summary>
    public string? UserId { get; init; }

    public string SchtasksPath { get; init; } = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>Where the task XML is written briefly for <c>schtasks /Create /XML</c>.</summary>
    public string TempDirectory { get; init; } = Path.GetTempPath();

    /// <summary>
    /// Removes the task folder once its last task is gone (schtasks can't delete folders). Returns
    /// whether it did. Null skips the clean-up, as tests and demo mode do.
    /// </summary>
    public Func<string, bool>? DeleteFolderIfEmpty { get; init; }

    /// <summary>Asks Task Scheduler about a task's last and next run, by full task path. Null skips it.</summary>
    public Func<string, TaskRunInfo?>? GetRunInfo { get; init; }

    /// <summary>
    /// Reads the XML of the tasks in a folder from Task Scheduler itself (v0.14.1): schtasks writes it in the console's code page, which
    /// can't hold every letter, so a path with Greek or accented letters (C:\Users\Χρήστης) came back garbled. Null when it can't be asked
    /// (then schtasks is); null here, as in tests, uses schtasks.
    /// </summary>
    public Func<string, IReadOnlyList<(string Path, string Xml)>?>? ReadFolder { get; init; }

    /// <summary>
    /// Makes the data folder a schedule names (--data-dir), if it isn't there yet: a scheduled run whose data folder is missing stops
    /// rather than back up with default settings (v0.14.1), so it has to be there from the start. Null (tests, demo mode) skips it.
    /// </summary>
    public Action<string>? EnsureDataDirectory { get; init; }

    /// <summary>Options for the signed-in user, running <paramref name="wbmExecutable"/>.</summary>
    public static ScheduleServiceOptions ForCurrentUser(string wbmExecutable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new ScheduleServiceOptions
        {
            WbmExecutable = Path.GetFullPath(wbmExecutable),
            // A SID never needs translating and also works for Microsoft accounts.
            UserId = identity.User?.Value,
            DeleteFolderIfEmpty = TaskSchedulerApi.TryDeleteFolderIfEmpty,
            GetRunInfo = TaskSchedulerApi.TryGetRunInfo,
            ReadFolder = TaskSchedulerApi.TryReadFolder,
            EnsureDataDirectory = directory => Directory.CreateDirectory(directory),
        };
    }
}

/// <summary>
/// Creates, lists, runs and removes the Windows scheduled tasks behind backup schedules, all in the
/// <c>\WSL Backup Manager\</c> task folder, by calling schtasks.exe with task XML.
/// </summary>
public sealed class ScheduleService(IProcessRunner runner, ScheduleServiceOptions options, TimeProvider? time = null)
{
    public const string FolderPath = @"\WSL Backup Manager\";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static string TaskPathFor(string name) => FolderPath + name;

    public async Task<IReadOnlyList<ScheduledBackup>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (ReadFromTaskScheduler() is { } read)
            return read.Where(t => IsDirectChild(t.Path))
                .Select(t => WithChecks(ScheduleTaskXml.Parse(t.Path, t.Task)))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        var result = await SchtasksAsync(["/Query", "/TN", FolderPath, "/XML", "ONE"], cancellationToken);
        if (result.ExitCode != 0)
        {
            // This fails when the folder doesn't exist yet. The error text is localized, so rather than
            // parse it, look through every task (slower) to tell "no folder" apart from a real failure.
            result = await SchtasksAsync(["/Query", "/XML", "ONE"], cancellationToken);
            if (result.ExitCode != 0)
                throw Failure("list the scheduled tasks", result);
            if (!result.StandardOutput.Contains("<!-- " + FolderPath, StringComparison.OrdinalIgnoreCase))
                return [];
        }

        return ParseTasks(result.StandardOutput)
            .Where(t => IsDirectChild(t.Path))
            .Select(t => WithChecks(ScheduleTaskXml.Parse(t.Path, t.Task)))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The schedule called <paramref name="name"/>, or null if there's no such task.</summary>
    public async Task<ScheduledBackup?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        if (await QueryTaskAsync(name, cancellationToken) is not { } task)
            return null;
        return WithChecks(ScheduleTaskXml.Parse(task.Path, task.Task));
    }

    /// <summary>The task's XML as Task Scheduler holds it, or null if there's no such task.</summary>
    public async Task<string?> GetXmlAsync(string name, CancellationToken cancellationToken = default) =>
        (await QueryTaskAsync(name, cancellationToken))?.Task.ToString();

    /// <summary>Registers <paramref name="schedule"/> as a task; with <paramref name="replace"/>, an existing one of the same name is overwritten.</summary>
    /// <summary>
    /// For a schedule that runs with full administrator rights (highest privileges, or signed out, which for an administrator means the same),
    /// a warning when the program it runs can be changed without them (v0.14.2): whatever replaced it, or put a file beside it, would run
    /// with those rights at the next run. Null otherwise. A warning, not a refusal: where the app is kept is the person's choice.
    /// </summary>
    public string? ProgramWarning(BackupSchedule schedule) =>
        (schedule.Elevated || schedule.RunWhenLoggedOff) && options.ChangeableWithoutAdmin(options.WbmExecutable)
            ? $"'{schedule.Name}' runs {(schedule.Elevated ? "with highest privileges" : "while you're signed out, which for an administrator account means with full rights")}, " +
              $"but {options.WbmExecutable} is in a folder that programs without administrator rights can change: one that replaced it, or put a file " +
              "beside it, would run with those rights at the next run. Keep the app in a folder only administrators can change (such as " +
              @"C:\Program Files\WSL Backup Manager) and make the schedule again from there."
            : null;

    public Task<ScheduledBackup> CreateAsync(BackupSchedule schedule, bool replace = false, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(schedule, replace, options.WbmExecutable, cancellationToken);

    /// <summary>
    /// Writes an existing schedule again as <paramref name="changed"/> (another list of distros, after a rename or an install), keeping the
    /// program it runs (v0.15). <see cref="CreateAsync"/> writes this copy of the app's, which would quietly move a schedule made from
    /// Program Files to wherever this copy runs from. A program that is no longer there is replaced by this copy's: the schedule couldn't
    /// run as it was.
    /// </summary>
    public Task<ScheduledBackup> RewriteAsync(ScheduledBackup existing, BackupSchedule changed, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(changed, replace: true,
            existing.Command is { Length: > 0 } own && Path.IsPathFullyQualified(own) && File.Exists(own) ? own : options.WbmExecutable,
            cancellationToken);

    private async Task<ScheduledBackup> CreateCoreAsync(BackupSchedule schedule, bool replace, string program, CancellationToken cancellationToken)
    {
        if (schedule.Validate() is { } error)
            throw new WbmException(error);
        if (!replace && await QueryTaskAsync(schedule.Name, cancellationToken) is not null)
            throw new WbmException($"A schedule named '{schedule.Name}' already exists.");
        if (schedule.DataDirectory is { Length: > 0 } dataDirectory && options.EnsureDataDirectory is { } ensure)
        {
            try
            {
                ensure(dataDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                throw new WbmException($"The data folder the schedule would use, {dataDirectory}, can't be made: {ex.Message}", ex);
            }
        }

        var now = _time.GetLocalNow().DateTime;
        // Start from the next occurrence so registering never looks like a missed run to catch up on.
        var startDate = DateOnly.FromDateTime(TimeOnly.FromDateTime(now) < schedule.Trigger.At ? now : now.AddDays(1));
        var xml = ScheduleTaskXml.Build(schedule, program, options.UserId, startDate);

        Directory.CreateDirectory(options.TempDirectory);
        var file = Path.Combine(options.TempDirectory, $"wbm-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, xml, ScheduleTaskXml.FileEncoding, cancellationToken);
            // /F replaces without asking; without it schtasks would prompt, which can't work here.
            var result = await SchtasksAsync(["/Create", "/TN", TaskPathFor(schedule.Name), "/XML", file, "/F"], cancellationToken);
            if (result.ExitCode != 0)
                throw Failure($"create the schedule '{schedule.Name}'", result);
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        return await FindAsync(schedule.Name, cancellationToken)
            ?? throw new WbmException($"Task Scheduler accepted '{schedule.Name}' but it can't be found afterwards.");
    }

    public async Task RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        await RequireAsync(name, cancellationToken);
        var result = await SchtasksAsync(["/Delete", "/TN", TaskPathFor(name), "/F"], cancellationToken);
        if (result.ExitCode != 0)
            throw Failure($"remove the schedule '{name}'", result);
        options.DeleteFolderIfEmpty?.Invoke(FolderPath);
    }

    /// <summary>
    /// Removes every schedule whose program lives in <paramref name="directory"/>, e.g. a copy of the app being
    /// uninstalled, whose tasks could only fail afterwards. Others are left alone. Returns what was removed and
    /// what couldn't be (a task made from an elevated prompt can need one to remove it).
    /// </summary>
    public async Task<(IReadOnlyList<string> Removed, IReadOnlyList<string> Failed)> RemoveRunningFromAsync(string directory, CancellationToken cancellationToken = default)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var removed = new List<string>();
        var failed = new List<string>();
        foreach (var task in await ListAsync(cancellationToken))
        {
            if (task.Command is not { Length: > 0 } command || !Path.IsPathFullyQualified(command)
                || !Path.GetFullPath(command).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;
            var result = await SchtasksAsync(["/Delete", "/TN", task.TaskPath, "/F"], cancellationToken);
            (result.ExitCode == 0 ? removed : failed).Add(task.Name);
        }
        if (removed.Count > 0)
            options.DeleteFolderIfEmpty?.Invoke(FolderPath);
        return (removed, failed);
    }

    /// <summary>Starts the task now, through Task Scheduler (so it runs exactly as it would on schedule). Doesn't wait for it.</summary>
    public async Task RunAsync(string name, CancellationToken cancellationToken = default)
    {
        var task = await RequireAsync(name, cancellationToken);
        if (!task.Enabled)
            throw new WbmException($"The schedule '{name}' is disabled. Enable it first.");
        var result = await SchtasksAsync(["/Run", "/TN", TaskPathFor(name)], cancellationToken);
        if (result.ExitCode != 0)
            throw Failure($"start the schedule '{name}'", result);
    }

    public async Task SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken = default)
    {
        await RequireAsync(name, cancellationToken);
        var result = await SchtasksAsync(["/Change", "/TN", TaskPathFor(name), enabled ? "/ENABLE" : "/DISABLE"], cancellationToken);
        if (result.ExitCode != 0)
            throw Failure($"{(enabled ? "enable" : "disable")} the schedule '{name}'", result);
    }

    private async Task<ScheduledBackup> RequireAsync(string name, CancellationToken cancellationToken) =>
        await FindAsync(name, cancellationToken) ?? throw new WbmException($"There's no schedule named '{name}'.");

    private async Task<(string Path, XElement Task)?> QueryTaskAsync(string name, CancellationToken cancellationToken)
    {
        if (BackupSchedule.ValidateName(name) is not null)
            return null; // Can't be one of ours, and odd characters would confuse schtasks.
        var path = TaskPathFor(name);
        if (ReadFromTaskScheduler() is { } read)
            return read.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)) is { Task: not null } fromScheduler ? fromScheduler : null;
        var result = await SchtasksAsync(["/Query", "/TN", path, "/XML", "ONE"], cancellationToken);
        if (result.ExitCode != 0)
            return null;
        return ParseTasks(result.StandardOutput, path).FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)) is { Task: not null } found
            ? found
            : null;
    }

    private ScheduledBackup WithChecks(ScheduledBackup task)
    {
        task = task with { Runs = options.GetRunInfo?.Invoke(task.TaskPath) };
        if (task.Problem is null && task.Command is { Length: > 0 } command && Path.IsPathFullyQualified(command) && !File.Exists(command))
            return task with { Problem = $"The program it runs, '{command}', no longer exists. Recreate the schedule to fix it." };
        return task;
    }

    /// <summary>The folder's tasks as Task Scheduler holds them (<see cref="ScheduleServiceOptions.ReadFolder"/>); null to ask schtasks instead.</summary>
    private IReadOnlyList<(string Path, XElement Task)>? ReadFromTaskScheduler()
    {
        if (options.ReadFolder?.Invoke(FolderPath) is not { } tasks)
            return null;
        try
        {
            return tasks.Select(t => (t.Path, XDocument.Parse(t.Xml).Root!)).ToList();
        }
        catch (XmlException ex)
        {
            throw new WbmException($"Task Scheduler returned XML that couldn't be read: {ex.Message}", ex);
        }
    }

    private static bool IsDirectChild(string path) =>
        path.StartsWith(FolderPath, StringComparison.OrdinalIgnoreCase) && path.IndexOf('\\', FolderPath.Length) < 0;

    private static IReadOnlyList<(string Path, XElement Task)> ParseTasks(string output, string? queriedPath = null)
    {
        try
        {
            return ScheduleTaskXml.SplitQueryOutput(output, queriedPath);
        }
        catch (XmlException ex)
        {
            throw new WbmException($"Task Scheduler returned XML that couldn't be read: {ex.Message}", ex);
        }
    }

    private Task<ProcessResult> SchtasksAsync(IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        runner.RunAsync(new ProcessSpec(options.SchtasksPath, args), cancellationToken);

    private static WbmException Failure(string what, ProcessResult result)
    {
        var detail = string.Join(" ", result.CombinedOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new WbmException(detail.Length == 0
            ? $"Couldn't {what}: schtasks exited with code {result.ExitCode}."
            : $"Couldn't {what}: {detail}");
    }
}

/// <summary>What schtasks.exe can't do or can't report in a language-neutral way, via the Task Scheduler COM API.</summary>
public static class TaskSchedulerApi
{
    /// <summary>Deletes the folder at <paramref name="folderPath"/> if it holds no tasks or subfolders. Best effort.</summary>
    public static bool TryDeleteFolderIfEmpty(string folderPath)
    {
        var trimmed = folderPath.Trim('\\');
        if (trimmed.Length == 0 || trimmed.Contains('\\'))
            return false;
        return Use(scheduler =>
        {
            dynamic folder = scheduler.GetFolder("\\" + trimmed);
            // 1 = TASK_ENUM_HIDDEN: hidden tasks count as content too.
            if ((int)folder.GetTasks(1).Count > 0 || (int)folder.GetFolders(0).Count > 0)
                return false;
            scheduler.GetFolder("\\").DeleteFolder(trimmed, 0);
            return true;
        }, fallback: false); // An empty folder left behind is harmless.
    }

    /// <summary>
    /// The path and XML of each task in <paramref name="folderPath"/> (hidden ones too), as UTF-16 strings from Task Scheduler: every letter
    /// comes through. None when the folder isn't there; null when Task Scheduler can't be asked.
    /// </summary>
    public static IReadOnlyList<(string Path, string Xml)>? TryReadFolder(string folderPath) =>
        Use<IReadOnlyList<(string Path, string Xml)>?>(scheduler =>
        {
            dynamic folder;
            try
            {
                folder = scheduler.GetFolder(folderPath.TrimEnd('\\') is { Length: > 0 } trimmed ? trimmed : "\\");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                                           || ex is COMException { HResult: unchecked((int)0x80070002) or unchecked((int)0x80070003) })
            {
                return []; // No such folder (.NET says file or path not found): no schedules yet.
            }
            var found = new List<(string, string)>();
            // 1 = TASK_ENUM_HIDDEN.
            foreach (dynamic task in folder.GetTasks(1))
                found.Add(((string)task.Path, (string)task.Xml));
            return found;
        }, fallback: null);

    /// <summary>The task's last result and its last and next run times, or null if it can't be read.</summary>
    public static TaskRunInfo? TryGetRunInfo(string taskPath)
    {
        var split = taskPath.LastIndexOf('\\');
        if (split < 0)
            return null;
        var folderPath = split == 0 ? "\\" : taskPath[..split];
        var name = taskPath[(split + 1)..];
        return Use<TaskRunInfo?>(scheduler =>
        {
            dynamic task = scheduler.GetFolder(folderPath).GetTask(name);
            DateTime last = task.LastRunTime;
            DateTime next = task.NextRunTime;
            int result = task.LastTaskResult;
            int state = task.State;
            return new TaskRunInfo
            {
                LastRun = Time(last),
                LastResult = Time(last) is null ? null : result,
                NextRun = Time(next),
                IsRunning = state == 4, // TASK_STATE_RUNNING
            };
        }, fallback: null);
    }

    // "Never" comes back as the COM zero date, 1899-12-30.
    private static DateTimeOffset? Time(DateTime local) =>
        local.Year < 1980 ? null : new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local));

    private static T Use<T>(Func<dynamic, T> action, T fallback)
    {
        if (Type.GetTypeFromProgID("Schedule.Service") is not { } type)
            return fallback;
        object? service = null;
        try
        {
            service = Activator.CreateInstance(type);
            dynamic scheduler = service!;
            scheduler.Connect();
            return action(scheduler);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException or FileNotFoundException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or System.Reflection.TargetInvocationException)
        {
            return fallback;
        }
        finally
        {
            if (service is not null && Marshal.IsComObject(service))
                Marshal.FinalReleaseComObject(service);
        }
    }
}
