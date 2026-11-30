using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App;

/// <summary>The services the app runs against: the real system, or a demo sandbox backed by <see cref="FakeWsl"/> and <see cref="Core.Fakes.FakeWslc"/>.</summary>
public sealed class AppEnvironment
{
    public required WbmServices Services { get; init; }
    public bool IsDemo { get; init; }

    /// <summary>The demo's throwaway folder (backups, installs, settings and history all live here).</summary>
    public string? SandboxDirectory { get; init; }

    public FakeWsl? Fake { get; init; }

    /// <summary>The demo's containers and images.</summary>
    public FakeWslc? FakeWslc { get; init; }

    /// <summary>Demo mode's in-memory secret store (the self-test plays a new PC by taking the key out of it); null for the real system.</summary>
    public Core.Offsite.ISecretStore? Secrets { get; init; }

    /// <summary>Where unexpected errors are written, for bug reports.</summary>
    public required string ErrorLogPath { get; init; }

    /// <summary>The WSL machine policy the demo plays (none unless a test sets one).</summary>
    public WslPolicyState DemoPolicy { get; set; } = WslPolicyState.None;

    /// <summary>Reads WSL's Group Policy / Intune settings; the demo never looks at the real ones.</summary>
    public WslPolicyState ReadPolicy() => IsDemo ? DemoPolicy : WslPolicyState.Read();

    /// <summary>Where wslc keeps its images and containers, and how big that is; the demo shows made-up figures.</summary>
    public WslcStorageInfo FindWslcStorage(string? settingsFile) => IsDemo ? FakeWslc.DemoStorage : WslcStorage.Find(settingsFile);

    /// <summary>This copy of the app: updates, Start menu shortcut, 'wbm' command. The demo's never touches the PC.</summary>
    public required IPortableHost Host { get; init; }

    /// <summary>Where settings and history live, and the choice of folder made in Settings.</summary>
    public required DataFolder Data { get; init; }

    /// <summary>The update folder to look in: the setting, else the one this build was made with. Null when there's neither.</summary>
    public string? FeedFor(AppSettings settings) => IsDemo ? "https://updates.example/wbm/ (demo)" : Updater.FeedFor(settings);

    /// <summary>Sends a test report to an alert; the demo pretends, with no network. Returns the problem, or null when it went.</summary>
    public Task<string?> TestAlertAsync(Core.Alerts.AlertTarget target) =>
        IsDemo ? Task.FromResult<string?>(null) : new Core.Alerts.AlertSender().TestAsync(target);

    private FakeTaskScheduler? _demoScheduler;

    /// <summary>The scheduled tasks: Task Scheduler, or the demo's stand-in in the sandbox.</summary>
    public ScheduleService CreateSchedules()
    {
        if (!IsDemo)
            return new ScheduleService(new ProcessRunner(), ScheduleServiceOptions.ForCurrentUser(Host.AppExe));
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        // One for the whole run: it also remembers which tasks have run, as Task Scheduler does.
        var scheduler = _demoScheduler ??= new FakeTaskScheduler(Path.Combine(SandboxDirectory!, "tasks"));
        return new ScheduleService(scheduler, new ScheduleServiceOptions
        {
            // A program that's there, so the demo's schedules aren't flagged as pointing at a missing one.
            WbmExecutable = Environment.ProcessPath ?? Host.AppExe,
            UserId = identity.User?.Value,
            TempDirectory = Path.Combine(SandboxDirectory!, "tmp"),
            GetRunInfo = scheduler.GetRunInfo,
        });
    }

    public static async Task<AppEnvironment> CreateAsync(AppOptions options)
    {
        if (options.Demo)
            return await DemoData.CreateEnvironmentAsync();

        var host = new PortableHost(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, PortableApp.AppExeName));
        if (options.DataDirectory is { } dataDirectory)
        {
            var directory = Path.GetFullPath(dataDirectory);
            var data = new DataFolder(AppPaths.Choice, AppPaths.DefaultRoamingDirectory, AppPaths.DefaultLocalDirectory, directory);
            return new AppEnvironment
            {
                Services = WbmServices.Create(new WslClient(new ProcessRunner()), new WindowsDistroRegistry(),
                    new SettingsStore(data.SettingsFile), new ActivityLog(data.HistoryFile), TimeProvider.System,
                    new WslcClient(new ProcessRunner()), new WindowsCredentialStore(), WslPolicyState.Read),
                ErrorLogPath = Path.Combine(directory, DataFolder.ErrorLogFileName),
                Host = host,
                Data = data,
            };
        }

        // Throws DataFolderMissingException when the folder chosen in Settings isn't there; App offers the default instead.
        var services = WbmServices.CreateDefault();
        return new AppEnvironment
        {
            Services = services,
            ErrorLogPath = Path.Combine(AppPaths.LocalDirectory, DataFolder.ErrorLogFileName),
            Host = host,
            Data = AppPaths.Data,
        };
    }
}
