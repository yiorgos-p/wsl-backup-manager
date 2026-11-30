using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Alerts;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

/// <summary>A schedule, as listed: what, when, and how its last run went.</summary>
public sealed class ScheduleItemViewModel(ScheduledBackup task, int alertCount)
{
    public ScheduledBackup Task { get; } = task;
    public string Name => Task.Name;
    public string What => Task.Schedule?.DescribeWhat() ?? "(changed outside the app)";
    public string When => Task.Schedule?.Trigger.ToString() ?? "";
    public bool Enabled => Task.Enabled;
    public string EnabledText => Task.Enabled ? "On" : "Off";
    public string? Problem => Task.Problem;
    public bool CanEdit => Task.Schedule is not null;

    public string LastRun => Task.Runs is not { } runs ? "" : runs.LastRun is { } last ? Humanize.LocalTime(last) : "Not yet";
    public string Result => Task.Runs is { LastRun: not null } runs ? runs.ResultText : "";
    public bool LastFailed => Task.Runs is { LastRun: not null, IsRunning: false } runs && !runs.Succeeded && runs.ResultText != "hasn't run yet";

    public string NextRun => Task.Runs is not { } runs ? "" : runs.NextRun is { } next ? Humanize.LocalTime(next) : Task.Enabled ? "None" : "Off";

    /// <summary>"Runs while signed out · 2 alerts".</summary>
    public string Details => string.Join(" · ", new[]
    {
        Task.Schedule?.RunWhenLoggedOff == true ? "also while signed out" : null,
        Task.Schedule?.Elevated == true ? "with highest privileges" : null,
        alertCount > 0 ? Humanize.Plural(alertCount, "alert") : null,
    }.Where(s => s is not null));
}

/// <summary>
/// The Schedules page: the scheduled tasks that back up distros, containers or images, with their last and next run.
/// The same tasks 'wbm schedule' manages; the app adds the dialog to make and change them, and their alerts.
/// </summary>
public sealed partial class SchedulesViewModel(AppSession session) : PageViewModel("Schedules", "")
{
    private readonly AppSession _session = session;

    public ObservableCollection<ScheduleItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial string? LoadError { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    public bool IsEmpty => Items.Count == 0 && LoadError is null && !IsLoading;

    public override Task OnNavigatedToAsync() => RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var schedules = _session.Environment.CreateSchedules();
            var tasks = await Task.Run(() => schedules.ListAsync());
            var settings = _session.Settings;
            Items.Clear();
            foreach (var task in tasks)
                Items.Add(new ScheduleItemViewModel(task, settings.AlertsFor(task.Name).Count));
            LoadError = null;
        }
        catch (WbmException ex)
        {
            LoadError = ex.Message;
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    [RelayCommand]
    private async Task AddAsync() => await EditAsync(null);

    [RelayCommand]
    private async Task EditAsync(ScheduleItemViewModel? item)
    {
        if (item is not null && !item.CanEdit)
            return;
        var existing = item?.Task.Schedule;
        var (containers, images, volumes) = await ContainerNamesAsync();
        var dialog = new ScheduleDialogViewModel(existing, existing is null ? [] : _session.Settings.AlertsFor(existing.Name),
            Items.Select(i => i.Name).ToList(), _session.DistroNames(), containers, images,
            target => _session.Environment.TestAlertAsync(target), WslEnvironment.IsProcessElevated(), volumes, _session.ShowsContainers, _session.Advanced);
        if (!_session.Dialogs.Show(dialog))
            return;
        var (schedule, alerts) = dialog.Result();
        var schedules = _session.Environment.CreateSchedules();
        try
        {
            await schedules.CreateAsync(schedule, replace: existing is not null);
        }
        catch (WbmException ex)
        {
            var hint = schedule.RunWhenLoggedOff && !WslEnvironment.IsProcessElevated()
                ? " A schedule that also runs while you're signed out has to be made from the app run as administrator."
                : "";
            _session.Dialogs.ShowError($"The schedule wasn't {(existing is null ? "created" : "changed")}", new WbmException(ex.Message + hint, ex));
            return;
        }
        SaveAlerts(schedule.Name, alerts);
        await RefreshAsync();
        if (schedules.ProgramWarning(schedule) is { } warning)
            _session.Dialogs.ShowMessage($"'{schedule.Name}' was {(existing is null ? "created" : "changed")}, but…", warning, MessageSeverity.Warning);
    }

    [RelayCommand]
    private async Task RunNowAsync(ScheduleItemViewModel? item)
    {
        if (item is null)
            return;
        try
        {
            await _session.Environment.CreateSchedules().RunAsync(item.Name);
            _session.Dialogs.ShowMessage("Started", $"'{item.Name}' is running in the background, without a window. Its results go to Activity.");
        }
        catch (WbmException ex)
        {
            _session.Dialogs.ShowError($"'{item.Name}' didn't start", ex);
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(ScheduleItemViewModel? item)
    {
        if (item is null)
            return;
        try
        {
            await _session.Environment.CreateSchedules().SetEnabledAsync(item.Name, !item.Enabled);
        }
        catch (WbmException ex)
        {
            _session.Dialogs.ShowError($"'{item.Name}' wasn't changed", ex);
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RemoveAsync(ScheduleItemViewModel? item)
    {
        if (item is null || !_session.Dialogs.Confirm($"Remove '{item.Name}'?",
                "Its scheduled task is deleted, and with it its alerts. Backups it made are kept.", "Remove", destructive: true))
            return;
        try
        {
            await _session.Environment.CreateSchedules().RemoveAsync(item.Name);
            SaveAlerts(item.Name, []);
        }
        catch (WbmException ex)
        {
            _session.Dialogs.ShowError($"'{item.Name}' wasn't removed", ex);
        }
        await RefreshAsync();
    }

    private void SaveAlerts(string schedule, List<AlertTarget> alerts)
    {
        var settings = _session.Settings;
        if (alerts.Count == 0 && !settings.ScheduleAlerts.Keys.Contains(schedule, StringComparer.OrdinalIgnoreCase))
            return;
        var all = new Dictionary<string, List<AlertTarget>>(
            settings.ScheduleAlerts.Where(a => !string.Equals(a.Key, schedule, StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        if (alerts.Count > 0)
            all[schedule] = alerts;
        try
        {
            _session.Services.Settings.Save(settings with { ScheduleAlerts = all });
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("The alerts weren't saved", ex);
            return;
        }
        _ = RefreshConfigCopyAsync();
    }

    private async Task RefreshConfigCopyAsync()
    {
        if (await ConfigBackup.RefreshCopyAsync(_session.Settings, _session.Environment.CreateSchedules(), _session.Time.GetUtcNow(), default, _session.Services.Settings.WasUnreadable) is { } problem)
            ErrorLog.Write(new WbmException(problem), "Settings copy");
    }

    /// <summary>The containers and images there are now, to choose from; none when wslc isn't there or doesn't answer.</summary>
    private async Task<(IReadOnlyList<string> Containers, IReadOnlyList<string> Images, IReadOnlyList<string> Volumes)> ContainerNamesAsync()
    {
        var wslc = _session.Services.Wslc;
        if (!wslc.IsInstalled)
            return ([], [], []);
        try
        {
            var containers = await wslc.ListContainersAsync();
            var images = await wslc.ListImagesAsync();
            var volumes = await wslc.ListVolumesAsync();
            return (containers.Select(c => c.Name).ToList(), images.Select(i => i.Reference).ToList(), volumes.Select(v => v.Name).ToList());
        }
        catch (Exception ex) when (ex is WbmException or IOException or InvalidOperationException or NotSupportedException)
        {
            return ([], [], []);
        }
    }
}
