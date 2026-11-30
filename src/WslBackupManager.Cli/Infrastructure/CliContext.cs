using System.CommandLine;
using System.Text.Json;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli;

/// <summary>
/// One command invocation: parsed options, services (real or demo), and the console. Results go to
/// stdout; progress, warnings and errors go to stderr so output can be piped or parsed.
/// </summary>
internal sealed class CliContext(ParseResult parse, CancellationToken cancellation)
{
    private readonly Lock _gate = new();
    private ConsoleProgress? _progress;
    private WbmServices? _services;
    private ScheduleService? _schedules;
    private bool _demoAnnounced;

    public ParseResult Parse { get; } = parse;
    public CancellationToken Cancellation { get; } = cancellation;
    public bool Verbose => Parse.GetValue(CliOptions.Verbose);
    public DemoEnvironment? Demo { get; } = DemoEnvironment.IsRequested(parse) ? new DemoEnvironment() : null;

    public TextWriter Out => Console.Out;
    public TextWriter Err => Console.Error;

    public WbmServices Services => _services ??= CreateServices();

    public ScheduleService Schedules => _schedules ??= CreateSchedules();

    /// <summary>Where settings and history live; in demo mode, the sandbox.</summary>
    public DataFolder DataFolder => Demo is null
        ? AppPaths.Data
        : new DataFolder(DemoChoice, Demo.Sandbox, Demo.Sandbox, overrideDirectory: null);

    private static readonly MemoryDataFolderChoice DemoChoice = new();

    /// <summary>
    /// The app this wbm belongs to: itself when wbm runs inside WslBackupManager.exe, or the one that wrote this
    /// 'wbm' command out. Null for a wbm.exe on its own (a development build).
    /// </summary>
    public string? AppExe =>
        PortableApp.ScheduleProgram(Environment.ProcessPath ?? "") is { } program && PortableApp.IsAppExe(program) ? program : null;

    /// <summary>
    /// A backup run with the alerts of the schedule it belongs to, if any: Healthchecks' start ping first, then the
    /// result. A run that fails outright (wslc missing, WSL not answering...) is reported as failed too: those are the
    /// runs alerts are for.
    /// </summary>
    public async Task<int> ReportedRunAsync(string? schedule, Func<Task<RunOutcome>> body)
    {
        Core.Alerts.RunReport? run = null;
        RunOutcome outcome;
        try
        {
            if (schedule is not null)
                RequireOwnSettings();
            run = await BeginRunAsync(schedule);
            outcome = await body();
        }
        catch (Exception ex) when (schedule is not null)
        {
            var why = ex is OperationCanceledException ? "The run was cancelled." : $"The run failed: {ex.Message}";
            NoteStoppedRun(schedule, why);
            if (run is not null)
                await FinishRunAsync(run, new RunOutcome(ExitCodes.Failure, false, [why]));
            throw;
        }
        if (schedule is not null && outcome.NothingRan)
            NoteStoppedRun(schedule, outcome.Summary.FirstOrDefault() ?? "Nothing was backed up.");
        if (run is not null)
            await FinishRunAsync(run, outcome);
        return outcome.ExitCode;
    }

    /// <summary>The operation name of <see cref="NoteStoppedRun"/>'s history line; the Activity page reads it as "Scheduled run".</summary>
    internal const string ScheduledRunOperation = "scheduled-run";

    /// <summary>
    /// A scheduled run that stopped before it backed anything up (v0.16.5): each backup writes its own line to the history, and a run
    /// that never got to one left none, so Activity showed nothing for that night and the reason was only in Task Scheduler's result
    /// code. Never into a data folder that isn't there: making it would let the next run back up with default settings.
    /// </summary>
    private void NoteStoppedRun(string schedule, string why)
    {
        try
        {
            if (Path.GetDirectoryName(Services.Activity.FilePath) is { } folder && Directory.Exists(folder))
                Services.Activity.Append(new ActivityRecord(DateTimeOffset.UtcNow, ScheduledRunOperation, schedule, false, why));
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            // The reason is on stderr and in the exit code as before.
        }
    }

    /// <summary>
    /// A scheduled run must use the settings it was set up with. Without them it would back up with defaults: the default folder, no
    /// encryption, no exclusions, no commands, the default clean-up rules, and say it worked. So it stops, and says why, when its data
    /// folder (--data-dir, a drive that isn't plugged in) isn't there, or the settings file is there but can't be read. The settings are
    /// read first: whether they could be is only known once they have been (v0.14.1; before, the check ran too early to see it).
    /// </summary>
    internal void RequireOwnSettings()
    {
        if (DataFolder.IsOverridden && !Directory.Exists(DataFolder.SettingsDirectory))
            throw new WbmException($"The data folder {DataFolder.SettingsDirectory} isn't there (a drive that isn't plugged in, or a letter that changed?), " +
                                   "so this scheduled run stopped instead of backing up with default settings (the default folder, no encryption, the default clean-up rules). " +
                                   "Make the folder available again, or change the schedule.");
        LoadSettings();
        if (Services.Settings.WasUnreadable)
            throw new WbmException("The settings file couldn't be read, so this scheduled run stopped instead of backing up with default settings (the default folder, no encryption, no exclusions, the default clean-up rules). " +
                                   "Repair settings.json (a copy of the damaged file was kept next to it as settings.json.bad), or bring back the copy of your settings from your backup folder with 'wbm bundle import <backup folder>\\WslBackupManager-config-<PC>.json --no-schedules --yes'.");
    }

    private async Task<Core.Alerts.RunReport?> BeginRunAsync(string? schedule)
    {
        if (schedule is null || LoadSettings().AlertsFor(schedule) is not { Count: > 0 } targets)
            return null;
        var run = new Core.Alerts.RunReport { Schedule = schedule, Success = true, Summary = "", Started = DateTimeOffset.UtcNow };
        foreach (var problem in await new Core.Alerts.AlertSender().StartAsync(targets, run, Cancellation))
            Warn("Alert not sent: " + problem);
        return run;
    }

    /// <summary>At the end of a scheduled run: its alerts. Problems are warnings and go to the history.</summary>
    private async Task FinishRunAsync(Core.Alerts.RunReport run, RunOutcome outcome)
    {
        var report = run with
        {
            Success = outcome.Succeeded,
            ExitCode = outcome.ExitCode,
            Summary = string.Join("\n", outcome.Summary),
            Finished = DateTimeOffset.UtcNow,
        };
        var problems = await new Core.Alerts.AlertSender().FinishAsync(LoadSettings().AlertsFor(run.Schedule), report, CancellationToken.None);
        foreach (var problem in problems)
        {
            Warn("Alert not sent: " + problem);
            Services.Activity.Append(new ActivityRecord(DateTimeOffset.UtcNow, "alert", run.Schedule, false, problem));
        }
    }

    /// <summary>After settings or schedules change: the copy in the backup folder follows. Problems are warnings.</summary>
    public async Task RefreshConfigCopyAsync()
    {
        if (await ConfigBackup.RefreshCopyAsync(LoadSettings(), Schedules, TimeProvider.System.GetUtcNow(), Cancellation, Services.Settings.WasUnreadable) is { } problem)
            Warn(problem);
    }

    /// <summary>This process runs as administrator (elevated), and so uses wslc's separate admin session.</summary>
    public bool IsElevated { get; } = Core.Wsl.WslEnvironment.IsProcessElevated();

    /// <summary>A person can answer a prompt: input and the prompt's output (stderr) are both a console.</summary>
    public bool CanPrompt => Demo?.ForceInteractive ?? (!Console.IsInputRedirected && !Console.IsErrorRedirected);

    public T Get<T>(Option<T> option) => Parse.GetValue(option)!;

    public T Get<T>(Argument<T> argument) => Parse.GetValue(argument)!;

    /// <summary>A progress display for one operation; dispose it (or write a result) to clear the line.</summary>
    public ConsoleProgress StartProgress()
    {
        lock (_gate)
        {
            _progress?.Clear();
            return _progress = new ConsoleProgress(Err, ConsoleProgress.DetectMode(), TimeProvider.System);
        }
    }

    public void WriteLine(string text = "")
    {
        ClearProgress();
        Out.WriteLine(text);
    }

    public void WriteJson<T>(T value)
    {
        ClearProgress();
        Out.WriteLine(JsonSerializer.Serialize(value, WbmJson.Options));
    }

    /// <summary>Status for the person watching (stderr), e.g. which distro of a batch is next.</summary>
    public void Info(string text)
    {
        ClearProgress();
        Err.WriteLine(text);
    }

    public void Warn(string text) => Info("Warning: " + text);

    public void Error(string text) => Info(text);

    /// <summary>Reports a failure the way the top level does: user-facing messages as-is, anything else briefly.</summary>
    public void ReportException(Exception ex) => Info(Describe(ex, Verbose));

    public static string Describe(Exception ex, bool verbose) => ex switch
    {
        DistroRunningException when !verbose => ex.Message + " To allow that, add --stop-if-running (for 'wbm backup': --running stop).",
        WbmException when verbose => ex.Message + Environment.NewLine + ex,
        WbmException => ex.Message,
        // The usual ways a path or a disk goes wrong: said plainly, without a stack trace.
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException when !verbose =>
            "Couldn't do that: " + System.Text.RegularExpressions.Regex.Replace(ex.Message, @"\s*\(Parameter '[^']*'\)", "", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)),
        _ when verbose => $"Unexpected error: {ex.Message}{Environment.NewLine}{ex}",
        _ => $"Unexpected error: {ex.Message}{Environment.NewLine}Run the command again with --verbose to see the stack trace.",
    };

    /// <summary>Asks for a secret (a passphrase): what is typed isn't shown.</summary>
    public string PromptSecret(string text)
    {
        ClearProgress();
        Err.Write(text);
        Err.Flush();
        var typed = new System.Text.StringBuilder();
        while (true)
        {
            // Ctrl+C is taken by the app's own handler (it cancels): looked for while waiting, so it ends the prompt too.
            while (!Console.KeyAvailable)
            {
                Cancellation.ThrowIfCancellationRequested();
                Thread.Sleep(50);
            }
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0)
                    typed.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }
        Err.WriteLine();
        return typed.ToString();
    }

    public string? Prompt(string text)
    {
        ClearProgress();
        Err.Write(text);
        Err.Flush();
        return Console.In.ReadLine();
    }

    /// <summary>Surfaces a settings file that had to be replaced by defaults.</summary>
    public AppSettings LoadSettings()
    {
        var settings = Services.Settings.Current;
        if (Services.Settings.LoadWarning is { } warning)
            Warn(warning);
        return settings;
    }

    /// <summary>A backup given on the command line: a path, or a file name as 'wbm backups' shows it.</summary>
    public BackupEntry ResolveBackup(string fileOrName)
    {
        if (File.Exists(fileOrName))
        {
            var path = Path.GetFullPath(fileOrName);
            if (BackupFormatExtensions.FromPath(path) is null)
                throw new WbmException($"'{fileOrName}' isn't a backup file (backups are .tar, .tar.gz, .tar.xz or .vhdx).");
            // A container backup's sidecar isn't distro metadata: verify would overwrite it, restore would import a container as a distro.
            if (BackupCatalog.TryReadMetadata(path, out _) is null && ContainerCatalog.Load(path).Metadata is not null)
                throw new WbmException($"{Path.GetFileName(path)} is a container or image backup. Use 'wbm containers restore' or 'wbm containers verify' for it.");
            return BackupCatalog.Load(path);
        }
        if (fileOrName.IndexOfAny(['\\', '/']) < 0)
        {
            var matches = Services.Catalog.Scan()
                .Where(e => string.Equals(e.FileName, fileOrName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 1)
                return matches[0];
            if (matches.Count > 1)
                throw new WbmException($"More than one backup is called '{fileOrName}'. Give its full path.");
        }
        throw new WbmException($"There's no backup file '{fileOrName}'. Give a path, or a file name from 'wbm backups'.");
    }

    public void Complete()
    {
        ClearProgress();
        Demo?.SaveState();
    }

    private void ClearProgress()
    {
        lock (_gate)
            _progress?.Clear();
    }

    private WbmServices CreateServices()
    {
        if (Demo is null)
            return WbmServices.CreateDefault();
        AnnounceDemo();
        return Demo.CreateServices();
    }

    private ScheduleService CreateSchedules()
    {
        if (Demo is null)
            return new ScheduleService(new ProcessRunner(), ScheduleServiceOptions.ForCurrentUser(CurrentWbmPath()));
        AnnounceDemo();
        return Demo.CreateSchedules(CurrentWbmPath());
    }

    private void AnnounceDemo()
    {
        if (!_demoAnnounced)
            Info($"[demo] Fake WSL, wslc and Task Scheduler; all data is in {Demo!.Sandbox}");
        _demoAnnounced = true;
    }

    /// <summary>The program scheduled tasks should run: the app, which runs wbm's commands without a window, when there is one.</summary>
    private static string CurrentWbmPath() =>
        PortableApp.ScheduleProgram(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, PortableApp.WbmExeName));
}
