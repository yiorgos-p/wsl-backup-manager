using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.App.ViewModels;

/// <summary>
/// The "App" section: this copy's version and place, its updates, the Start menu shortcut and the 'wbm' command,
/// and taking it off the PC. The app is one portable exe, so these are switches rather than an installer's job.
/// </summary>
public sealed partial class SettingsViewModel
{
    private bool _applyingSwitch;

    /// <summary>Saved setting: where updates come from. Empty uses the update folder this build was made with.</summary>
    [ObservableProperty]
    public partial string UpdateFeed { get; set; } = "";

    /// <summary>Saved setting.</summary>
    [ObservableProperty]
    public partial bool CheckForUpdates { get; set; }

    [ObservableProperty]
    public partial string UpdateStatus { get; private set; } = "";

    [ObservableProperty]
    public partial string? UpdateDetail { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    public partial AvailableUpdate? FoundUpdate { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesNowCommand), nameof(InstallUpdateCommand))]
    public partial bool IsUpdating { get; private set; }

    /// <summary>Set when the rail's "a newer version is available" line is opened: the view brings the update into sight and clears it.</summary>
    [ObservableProperty]
    public partial bool ShowUpdateRequested { get; set; }

    /// <summary>The Start menu shortcut starts this copy. Applied as soon as it's ticked; not a setting to save.</summary>
    [ObservableProperty]
    public partial bool HasShortcut { get; set; }

    /// <summary>'wbm' works in terminals. Applied as soon as it's ticked; not a setting to save.</summary>
    [ObservableProperty]
    public partial bool HasCommand { get; set; }

    [ObservableProperty]
    public partial string? ShortcutNote { get; private set; }

    [ObservableProperty]
    public partial string? CommandNote { get; private set; }

    /// <summary>Schedules that run a copy of the app that isn't there any more (it was moved or deleted).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RepointSchedulesCommand))]
    public partial IReadOnlyList<ScheduledBackup> OrphanedSchedules { get; private set; } = [];

    [ObservableProperty]
    public partial string? OrphanedSchedulesText { get; private set; }

    public string VersionText => $"Version {WbmInfo.Version}";

    public string AppLocationText => $"Running from {_session.Environment.Host.AppExe}";

    public bool CanHaveCommand => _session.Environment.Host.CanMakeCommand;

    public string BuiltInFeedText => WbmInfo.BuiltInUpdateFeed is { } feed
        ? $"A web address or folder holding the releases. Empty uses the one this build was made with: {feed}"
        : "A web address or folder holding the releases. This build wasn't made with one.";

    /// <summary>A newer version was found (also by the check at startup), for the tray to mention.</summary>
    public event EventHandler<AvailableUpdate>? UpdateFound;

    /// <summary>The app should exit: a new copy of it (updated, or with another data folder) has been started.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>
    /// Once the window is up: refresh the 'wbm' command if an older version wrote it, look for schedules left pointing
    /// at a copy that's gone, and check for updates if the setting allows it.
    /// </summary>
    public async Task OnAppStartedAsync()
    {
        var host = _session.Environment.Host;
        try
        {
            host.RefreshCommand();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            ErrorLog.Write(ex, "Refreshing the wbm command");
        }
        ShowSwitches();
        await FindOrphanedSchedulesAsync();
        if (_session.Settings.CheckForUpdates && !_session.Environment.IsDemo && _session.Environment.FeedFor(_session.Settings) is not null)
            await CheckAsync(quiet: true);
        else if (UpdateStatus.Length == 0)
            ShowUpdateSource();
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesNowAsync() => CheckAsync(quiet: false);

    private bool CanCheckForUpdates() => !IsUpdating;

    private bool CanInstallUpdate() => FoundUpdate is not null && !IsUpdating && !_session.Operation.IsRunning;

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (FoundUpdate is not { } update || _session.Environment.FeedFor(_session.Settings) is not { } feed)
            return;
        if (!_session.Dialogs.Confirm($"Install version {update.Version}?",
                $"{WbmInfo.ProductName} downloads it, puts it in place of this exe and starts again. Backups, settings and schedules aren't changed, " +
                "and a scheduled backup that's running carries on.",
                "Install and restart"))
            return;

        var host = _session.Environment.Host;
        IsUpdating = true;
        try
        {
            UpdateDetail = null;
            await host.DownloadAsync(feed, update, new Progress<int>(p =>
                UpdateStatus = string.Create(CultureInfo.CurrentCulture, $"Downloading version {update.Version}… {p}%")));
            // Restarting now would cut short anything started during the download.
            if (_session.Operation.IsRunning)
            {
                UpdateStatus = $"Version {update.Version} is downloaded";
                UpdateDetail = $"It's installed when you click Install and restart again, once {_session.Operation.Title} has finished.";
                return;
            }
            if (!host.InstallAndRestart(feed))
            {
                UpdateStatus = $"Version {update.Version} downloaded";
                UpdateDetail = "Demo mode: nothing is installed.";
                return;
            }
            UpdateStatus = "Restarting…";
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            UpdateStatus = "The update wasn't installed";
            UpdateDetail = ex.Message;
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private async Task CheckAsync(bool quiet)
    {
        if (_session.Environment.FeedFor(_session.Settings) is not { } feed)
        {
            ShowUpdateSource();
            return;
        }
        IsUpdating = true;
        UpdateStatus = "Checking for updates…";
        UpdateDetail = null;
        try
        {
            var found = FoundUpdate = await _session.Environment.Host.CheckAsync(feed);
            var checkedAt = _session.Time.GetLocalNow().ToString("t", CultureInfo.CurrentCulture);
            if (found is null)
            {
                UpdateStatus = $"You have the latest version ({WbmInfo.Version}).";
                UpdateDetail = $"Checked {feed} at {checkedAt}.";
                return;
            }
            UpdateStatus = $"Version {found.Version} is available.";
            UpdateDetail = $"{Format.Bytes(found.SizeBytes)} to download. Installing restarts the app.";
            UpdateFound?.Invoke(this, found);
        }
        catch (WbmException ex)
        {
            // An update file that is refused (not signed by the publisher, broken) or can't be read offers nothing: not one found earlier either.
            FoundUpdate = null;
            UpdateStatus = quiet ? "" : "Couldn't check for updates";
            UpdateDetail = quiet ? null : ex.Message;
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private void ShowUpdateSource()
    {
        if (FoundUpdate is not null || IsUpdating)
            return;
        UpdateStatus = _session.Environment.FeedFor(_session.Settings) is null ? "No update folder is set. Enter one below." : "";
        UpdateDetail = null;
    }

    partial void OnHasShortcutChanged(bool value) => ApplySwitch(value, on => _session.Environment.Host.SetShortcut(on), "the Start menu shortcut");

    partial void OnHasCommandChanged(bool value) => ApplySwitch(value, on => _session.Environment.Host.SetCommand(on), "the wbm command");

    private void ApplySwitch(bool on, Action<bool> apply, string what)
    {
        if (_applyingSwitch || _loading)
            return;
        try
        {
            apply(on);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _session.Dialogs.ShowError($"Couldn't change {what}", ex);
        }
        ShowSwitches();
    }

    /// <summary>The switches as they really are on the PC, with a note when they belong to another copy.</summary>
    private void ShowSwitches()
    {
        var host = _session.Environment.Host;
        _applyingSwitch = true;
        try
        {
            HasShortcut = host.HasShortcut;
            HasCommand = host.HasCommand && !host.CommandIsFromAnotherCopy;
        }
        finally
        {
            _applyingSwitch = false;
        }
        ShortcutNote = host.OtherShortcutTarget is { } other
            ? $"The Start menu shortcut starts another copy ({other}). Ticking this points it here."
            : "Adds WSL Backup Manager to the Start menu, starting this copy.";
        CommandNote = !host.CanMakeCommand ? "A development build can't make the wbm command (it isn't one file); builds made with release.ps1 can."
            : host.CommandIsFromAnotherCopy ? "The wbm command belongs to another copy of the app. Ticking this makes it this copy's."
            : "Puts the wbm command on your PATH, for new terminals. It runs alongside this app and uses the same settings.";
    }

    private async Task FindOrphanedSchedulesAsync()
    {
        try
        {
            var tasks = await _session.Environment.CreateSchedules().ListAsync();
            OrphanedSchedules = tasks.Where(t => t.Schedule is not null && t.Command is { Length: > 0 } command
                && PortableApp.IsAppExe(command) && !File.Exists(command)).ToList();
        }
        catch (WbmException ex)
        {
            ErrorLog.Write(ex, "Listing schedules");
            OrphanedSchedules = [];
        }
        OrphanedSchedulesText = OrphanedSchedules.Count == 0 ? null
            : $"{Format.Plural(OrphanedSchedules.Count, "schedule")} ({string.Join(", ", OrphanedSchedules.Select(t => t.Name))}) run a copy of the app " +
              $"that isn't there any more ({OrphanedSchedules[0].Command}), so they'd fail. Point them at this copy?";
    }

    private bool CanRepointSchedules() => OrphanedSchedules.Count > 0;

    [RelayCommand(CanExecute = nameof(CanRepointSchedules))]
    private async Task RepointSchedulesAsync()
    {
        var schedules = _session.Environment.CreateSchedules();
        var failed = new List<string>();
        foreach (var task in OrphanedSchedules)
        {
            try
            {
                await schedules.CreateAsync(task.Schedule!, replace: true);
            }
            catch (WbmException ex)
            {
                failed.Add($"{task.Name}: {ex.Message}");
            }
        }
        await FindOrphanedSchedulesAsync();
        if (failed.Count > 0)
            _session.Dialogs.ShowMessage("Some schedules weren't changed",
                string.Join("\n", failed) + "\n\nSchedules that run with highest privileges or while you're signed out need the app run as administrator to change.",
                MessageSeverity.Warning);
    }

    [RelayCommand]
    private async Task RemoveFromPcAsync()
    {
        var host = _session.Environment.Host;
        var schedules = _session.Environment.CreateSchedules();
        IReadOnlyList<ScheduledBackup> ours;
        try
        {
            ours = (await schedules.ListAsync()).Where(t => string.Equals(t.Command, host.AppExe, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (WbmException)
        {
            ours = [];
        }
        var steps = new List<string> { "the Start menu shortcut, if it starts this copy", "the wbm command, if it's this copy's" };
        if (ours.Count > 0)
            steps.Add($"its schedules ({string.Join(", ", ours.Select(t => t.Name))}), if you say so next");
        if (!_session.Dialogs.Confirm($"Remove {WbmInfo.ProductName} from this PC?",
                "This removes:\n• " + string.Join("\n• ", steps) + "\n\nYour backups are never touched.", "Continue"))
            return;

        var problems = new List<string>();
        if (ours.Count > 0 && _session.Dialogs.Confirm($"Remove its {Format.Plural(ours.Count, "schedule")} too?",
                $"{string.Join(", ", ours.Select(t => t.Name))}: they run this copy, so they'd fail once it's deleted. " +
                "Keep them if you'll run the app from somewhere else; it offers to point them there.", "Remove them", destructive: true))
        {
            foreach (var task in ours)
            {
                try
                {
                    await schedules.RemoveAsync(task.Name);
                }
                catch (WbmException ex)
                {
                    problems.Add($"{task.Name}: {ex.Message}");
                }
            }
        }
        try
        {
            if (host.HasShortcut)
                host.SetShortcut(false);
            if (!host.CommandIsFromAnotherCopy)
                host.SetCommand(false);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            problems.Add(ex.Message);
        }

        var data = _session.Environment.Data;
        if (!data.IsOverridden && data.HasData && _session.Dialogs.Confirm("Delete your settings and history too?",
                $"They're in {data.Describe()}. Your backups stay either way. Keep them if you might use the app again.", "Delete them", destructive: true))
        {
            data.ForgetChoice();
            foreach (var file in new[] { data.SettingsFile, data.HistoryFile, Path.Combine(data.HistoryDirectory, DataFolder.ErrorLogFileName) })
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add(ex.Message);
                }
            }
        }
        ShowSwitches();
        _session.Dialogs.ShowMessage(problems.Count == 0 ? "Removed" : "Mostly removed",
            (problems.Count == 0 ? "" : "These didn't work:\n" + string.Join("\n", problems) + "\n\n") +
            $"To finish, close the app and delete {host.AppExe}.", problems.Count == 0 ? MessageSeverity.Success : MessageSeverity.Warning);
    }

    private static bool IsAppProperty(string? name) => name is nameof(UpdateStatus) or nameof(UpdateDetail) or nameof(FoundUpdate) or nameof(IsUpdating) or nameof(ShowUpdateRequested)
        or nameof(HasShortcut) or nameof(HasCommand) or nameof(ShortcutNote) or nameof(CommandNote) or nameof(OrphanedSchedules) or nameof(OrphanedSchedulesText);
}
