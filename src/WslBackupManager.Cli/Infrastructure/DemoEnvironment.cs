using System.CommandLine;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using WslBackupManager.Core;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.Cli;

/// <summary>
/// Hidden demo mode (<c>--demo</c> or <c>WBM_DEMO=1</c>): a fake WSL and wslc, with settings, history,
/// backups, installs and scheduled tasks all inside a sandbox folder (<c>WBM_DEMO_DIR</c>, default
/// %TEMP%\WslBackupManager-demo). Nothing touches the real WSL, containers, Task Scheduler or app data.
/// The fakes' distros, containers and images are saved between runs so restore/clone results show up
/// in later commands.
/// </summary>
internal sealed class DemoEnvironment
{
    private FakeWsl? _wsl;
    private FakeWslc? _wslc;

    public DemoEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable("WBM_DEMO_DIR");
        Sandbox = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Path.GetTempPath(), "WslBackupManager-demo")
            : configured);
    }

    public string Sandbox { get; }

    /// <summary>WBM_DEMO_INTERACTIVE=1 makes prompts read stdin even when it's redirected, to script the confirmation.</summary>
    public bool? ForceInteractive => Environment.GetEnvironmentVariable("WBM_DEMO_INTERACTIVE") is "1" ? true : null;

    private string StatePath => Path.Combine(Sandbox, "demo-distros.json");

    private string ContainerStatePath => Path.Combine(Sandbox, "demo-containers.json");

    public static bool IsRequested(ParseResult parse) =>
        parse.GetValue(CliOptions.Demo)
        || Environment.GetEnvironmentVariable("WBM_DEMO") is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    public WbmServices CreateServices()
    {
        Directory.CreateDirectory(Sandbox);
        _wsl = LoadWsl();
        _wslc = LoadWslc();
        var settings = new SettingsStore(Path.Combine(Sandbox, "settings.json"));
        // The defaults point into the user's profile, and a missing, corrupt or blanked-out setting falls
        // back to them. Demo data must never land there, so pull those two folders back into the sandbox.
        var current = settings.Current;
        var sandboxed = current with
        {
            BackupRoot = IsSamePath(current.BackupRoot, AppSettings.DefaultBackupRoot) ? Path.Combine(Sandbox, "backups") : current.BackupRoot,
            InstallRoot = IsSamePath(current.InstallRoot, AppSettings.DefaultInstallRoot) ? Path.Combine(Sandbox, "installs") : current.InstallRoot,
        };
        if (!File.Exists(settings.FilePath) || sandboxed != current)
            settings.Save(sandboxed);
        // Whatever destination is configured, demo copies go to a folder in the sandbox: they last between commands and touch nothing real.
        return WbmServices.Create(_wsl, _wsl, settings, new ActivityLog(Path.Combine(Sandbox, "history.jsonl")), TimeProvider.System, _wslc, new MemorySecretStore(),
            openOffsite: _ => new FolderStore(Path.Combine(Sandbox, "offsite-destination")));
    }

    private static bool IsSamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public ScheduleService CreateSchedules(string wbmExecutable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var scheduler = new FakeTaskScheduler(Path.Combine(Sandbox, "tasks"));
        return new ScheduleService(
            scheduler,
            new ScheduleServiceOptions
            {
                WbmExecutable = wbmExecutable,
                UserId = identity.User?.Value,
                TempDirectory = Path.Combine(Sandbox, "tmp"),
                GetRunInfo = scheduler.GetRunInfo,
            });
    }

    public void SaveState()
    {
        if (_wsl is not null)
        {
            var running = _wsl.GetRunningAsync().GetAwaiter().GetResult();
            var defaultId = _wsl.GetDefaultId();
            var distros = _wsl.GetAll()
                .Select(d => new DemoDistro(d.Name, d.Version, d.DefaultUid, d.BasePath, d.PackageFamilyName, running.Contains(d.Name), d.Id == defaultId))
                .ToList();
            File.WriteAllText(StatePath, JsonSerializer.Serialize(distros, WbmJson.Options));
        }
        if (_wslc is not null)
        {
            _wslc.FailWhen = null;
            var state = new DemoContainers(
                _wslc.ListImagesAsync().GetAwaiter().GetResult().Select(i => new DemoImage(i.Repository, i.Tag, i.Size)).ToList(),
                _wslc.ListContainersAsync().GetAwaiter().GetResult().Select(c => new DemoContainer(c.Name, c.Image, c.IsRunning)).ToList());
            File.WriteAllText(ContainerStatePath, JsonSerializer.Serialize(state, WbmJson.Options));
        }
    }

    private FakeWsl LoadWsl()
    {
        FakeWsl wsl;
        if (TryRead<List<DemoDistro>>(StatePath) is { } saved)
        {
            wsl = new FakeWsl { OperationDelay = TimeSpan.FromSeconds(3), ArchivePaddingBytes = 4 * 1024 * 1024 };
            foreach (var d in saved)
                wsl.AddDistro(d.Name, d.Version, d.DefaultUid, d.Running, d.IsDefault, d.BasePath, d.PackageFamilyName);
        }
        else
        {
            wsl = FakeWsl.CreateDemo(Sandbox);
        }
        if (DelayOverride is { } delay)
            wsl.OperationDelay = delay;
        return wsl;
    }

    /// <summary>
    /// The fake wslc. Two switches reach its failure paths: <c>WBM_DEMO_WSLC=0</c> acts as if WSL were
    /// older than 3.0 (no wslc), and <c>WBM_DEMO_WSLC_FAIL=text</c> fails every wslc call whose text
    /// contains <c>text</c>, e.g. "export api" or "save postgres".
    /// </summary>
    private FakeWslc LoadWslc()
    {
        FakeWslc wslc;
        if (TryRead<DemoContainers>(ContainerStatePath) is { } saved)
        {
            wslc = new FakeWslc { OperationDelay = TimeSpan.FromSeconds(2) };
            foreach (var i in saved.Images)
                wslc.AddImage(i.Repository, i.Tag, i.Size);
            foreach (var c in saved.Containers)
                wslc.AddContainer(c.Name, c.Image, c.Running);
        }
        else
        {
            wslc = FakeWslc.CreateDemo();
        }
        if (DelayOverride is { } delay)
            wslc.OperationDelay = delay;
        if (Environment.GetEnvironmentVariable("WBM_DEMO_WSLC") is "0")
            wslc.IsInstalled = false;
        if (Environment.GetEnvironmentVariable("WBM_DEMO_WSLC_FAIL") is { Length: > 0 } failing)
        {
            wslc.FailWhen = call => call.Contains(failing, StringComparison.OrdinalIgnoreCase)
                ? new WslCommandException("wslc " + call, 1, "demo: forced failure (WBM_DEMO_WSLC_FAIL)")
                : null;
        }
        return wslc;
    }

    /// <summary>WBM_DEMO_DELAY: seconds each fake export/import takes (default 3 for distros, 2 for containers: enough to see progress).</summary>
    private static TimeSpan? DelayOverride =>
        double.TryParse(Environment.GetEnvironmentVariable("WBM_DEMO_DELAY"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static T? TryRead<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), WbmJson.Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private sealed record DemoDistro(string Name, int Version, int DefaultUid, string BasePath, string? PackageFamilyName, bool Running, bool IsDefault);

    private sealed record DemoContainers(List<DemoImage> Images, List<DemoContainer> Containers);

    private sealed record DemoImage(string Repository, string Tag, string Size);

    private sealed record DemoContainer(string Name, string Image, bool Running);
}
