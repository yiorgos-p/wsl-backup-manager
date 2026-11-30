using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly TimeSpan RunningStateInterval = TimeSpan.FromSeconds(10);
    private readonly DispatcherTimer _runningStateTimer;
    private bool _initialized;

    public MainViewModel(AppSession session)
    {
        Session = session;
        Distros = new DistrosViewModel(session);
        Backups = new BackupsViewModel(session);
        Containers = new ContainersViewModel(session);
        Schedules = new SchedulesViewModel(session);
        Offsite = new OffsiteViewModel(session);
        Activity = new ActivityViewModel(session);
        Settings = new SettingsViewModel(session);
        // A new page is one more entry here plus its view; see PageViewModel.
        Pages = [Distros, Backups, Containers, Schedules, Offsite, Activity, Settings];
        ShowPages();
        CurrentPage = Distros;
        WslStatus = "Checking WSL…";

        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.FoundUpdate))
            {
                OnPropertyChanged(nameof(UpdateNotice));
                OnPropertyChanged(nameof(UpdateNoticeName));
            }
        };
        Operation.PropertyChanged += OnOperationPropertyChanged;
        Operation.Completed += (_, _) => session.NotifyDataChanged();
        session.Services.Settings.Changed += (_, _) => session.NotifyDataChanged();
        session.DataChanged += async (_, _) =>
        {
            await RefreshPagesAsync();
            await RefreshAllAsync();
        };

        _runningStateTimer = new DispatcherTimer { Interval = RunningStateInterval };
        _runningStateTimer.Tick += async (_, _) => await RefreshRunningStateAsync();
    }

    public AppSession Session { get; }
    public OperationViewModel Operation => Session.Operation;
    public DistrosViewModel Distros { get; }
    public BackupsViewModel Backups { get; }
    public ContainersViewModel Containers { get; }
    public SchedulesViewModel Schedules { get; }
    public OffsiteViewModel Offsite { get; }
    public ActivityViewModel Activity { get; }
    public SettingsViewModel Settings { get; }
    public IReadOnlyList<PageViewModel> Pages { get; }

    /// <summary>The pages on the rail: all of them, but Containers only when it's switched on or there are container backups (v0.14).</summary>
    public System.Collections.ObjectModel.ObservableCollection<PageViewModel> ShownPages { get; } = [];

    /// <summary>Puts the rail in line with the switches; a page that goes while it is open hands over to Distros.</summary>
    public void ShowPages()
    {
        var wanted = Pages.Where(p => p != Containers || Session.ShowsContainers).ToList();
        if (wanted.SequenceEqual(ShownPages))
            return;
        ShownPages.Clear();
        foreach (var page in wanted)
            ShownPages.Add(page);
        if (!ShownPages.Contains(CurrentPage))
            CurrentPage = Distros;
    }

    /// <summary>Looks for container backups (off the UI thread: the backup folder may be a slow share), then puts the rail in line.</summary>
    public async Task RefreshPagesAsync()
    {
        var root = Session.Settings.BackupRoot;
        Session.HasContainerBackups = await Task.Run(() => HasContainerBackups(root));
        ShowPages();
    }

    private static bool HasContainerBackups(string root)
    {
        try
        {
            return new Core.Containers.ContainerCatalog(root).Scan().Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public bool IsDemo => Session.Environment.IsDemo;
    public string? DemoSandbox => Session.Environment.SandboxDirectory;
    public string DemoTooltip => $"Demo mode: everything here is simulated and nothing touches your real WSL.\nSandbox: {DemoSandbox}";
    public string AppTitle => IsDemo ? $"{WbmInfo.ProductName} (demo)" : WbmInfo.ProductName;
    public string AppVersion => $"Version {WbmInfo.Version}";

    /// <summary>
    /// The line under the version on the rail, on every page, while a newer version is on offer (found at startup or by "Check for updates").
    /// Null when there is none: also when the update file was refused or couldn't be read.
    /// </summary>
    public string? UpdateNotice => Settings.FoundUpdate is { } update ? $"Version {update.Version} is available" : null;

    /// <summary>What a screen reader says for that line: what it is and what opening it does.</summary>
    public string? UpdateNoticeName => UpdateNotice is { } notice ? $"{notice}. Open Settings to install it." : null;

    /// <summary>Opens Settings where "Install and restart" is. Nothing is installed from here.</summary>
    [RelayCommand]
    private void ShowUpdate()
    {
        CurrentPage = Settings;
        Settings.ShowUpdateRequested = true;
    }

    [ObservableProperty]
    public partial PageViewModel CurrentPage { get; set; }

    [ObservableProperty]
    public partial string WslStatus { get; private set; }

    [ObservableProperty]
    public partial bool WslAvailable { get; private set; }

    /// <summary>Set by the window: the periodic refresh only runs while it's on screen.</summary>
    [ObservableProperty]
    public partial bool IsWindowVisible { get; set; }

    public async Task InitializeAsync()
    {
        var services = Session.Services;
        var environment = Session.Environment;
        // Version, features and policy come from separate wsl.exe calls and the registry; run them alongside the
        // first listing. wslc is left alone until the Containers page or About section needs it.
        var probe = Task.Run(() => WslEnvironment.ProbeAsync(services.Wsl, services.Wslc, environment.ReadPolicy,
            environment.FindWslcStorage, includeContainers: false));

        await Distros.RefreshAsync();
        await RefreshPagesAsync();
        var wslEnvironment = await probe;
        Session.WslEnvironment = wslEnvironment;
        Session.Capabilities = wslEnvironment.Capabilities;
        var wslVersion = wslEnvironment.Version;
        // A disk image exported for encryption and never sealed (the app or the PC stopped half way) is a distro in the clear: removed now.
        _ = Task.Run(() =>
        {
            Core.Backups.BackupCatalog.SweepPlainLeftoversUnder(services.Settings.Current.BackupRoot);
            // And an encrypted image or container decrypted for wslc where the backup folder had no room for it (v0.12.3).
            services.Containers.SweepWorkFolder();
        });
        var problem = wslEnvironment.VersionError;

        // A wsl.exe that answers --help with real commands is installed, even if --version failed and there are no distros yet.
        WslAvailable = problem is null && (wslVersion is not null || Distros.Distros.Count > 0
            || !ReferenceEquals(wslEnvironment.Capabilities, WslCapabilities.Minimal));
        WslStatus = wslVersion is not null ? $"WSL {wslVersion.WslVersion}{(wslVersion.IsNewerThanTested ? " (newer than the app was tested with)" : "")}"
            : WslAvailable ? "WSL (version unknown)"
            : "WSL not found";
        if (wslEnvironment.WslProblem is { } blocked)
        {
            // AllowWSL = 0: the distros are still listed (from the registry), but nothing can be done with them.
            WslStatus += " (turned off by policy)";
            Distros.WslProblem = blocked;
        }
        if (!WslAvailable)
        {
            Distros.WslProblem = "WSL doesn't seem to be installed, or it isn't working. To install it, open Terminal as administrator, run "
                + "\"wsl --install\", restart Windows, then reopen this app." + (problem is null ? "" : $"\n\nDetails: {problem}");
        }
        Settings.Load();
        _initialized = true;
        _runningStateTimer.Start();
    }

    partial void OnCurrentPageChanged(PageViewModel value)
    {
        // The constructor selects the first page; InitializeAsync does the first load itself.
        if (_initialized)
            _ = NavigatedAsync(value);
    }

    private static async Task NavigatedAsync(PageViewModel page)
    {
        try
        {
            await page.OnNavigatedToAsync();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, $"Opening {page.Title}");
        }
    }

    private async Task RefreshAllAsync()
    {
        try
        {
            // Containers only once its page has been opened, so people who don't use containers never wait on wslc.
            await Task.WhenAll(Distros.RefreshAsync(), Backups.RefreshAsync(), Activity.RefreshAsync(), Containers.RefreshIfLoadedAsync());
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Refreshing");
        }
    }

    /// <summary>Running/stopped badges go stale as distros start and stop outside the app; poll gently.</summary>
    private async Task RefreshRunningStateAsync()
    {
        if (!IsWindowVisible || Operation.IsRunning)
            return;
        await Distros.RefreshAsync(includeBackups: false);
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OperationViewModel.IsRunning))
            return;
        foreach (var page in Pages)
            page.OnOperationStateChanged();
    }
}
