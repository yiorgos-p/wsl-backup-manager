using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.App.ViewModels;

/// <summary>A copy at the destination, as listed.</summary>
public sealed class OffsiteCopyViewModel(RemoteBackup backup)
{
    public RemoteBackup Backup { get; } = backup;
    public string Source => Backup.Manifest.Source;
    public string KindText => Backup.Manifest.Kind switch { "container" => "container", "image" => "image", "volume" => "volume", _ => "distro" };
    public string Created => Humanize.LocalTime(Backup.Manifest.CreatedUtc);
    public string Size => Humanize.Bytes(Backup.Manifest.RemoteSize);
    public string FileName => Backup.Manifest.FileName;
    public string Badges => string.Join(" · ", new[] { Backup.Manifest.Encrypted ? "encrypted" : null, Backup.Manifest.Pinned ? "pinned" : null }.Where(b => b is not null));
}

/// <summary>
/// The Off-site page: the second copy of the backups in a folder or on a share. What it's set to, whether it is up to date,
/// the copies that are there (this PC's or another's), and bringing one back.
/// </summary>
public sealed partial class OffsiteViewModel(AppSession session) : PageViewModel("Off-site", "")
{
    private readonly AppSession _session = session;

    public ObservableCollection<OffsiteCopyViewModel> Copies { get; } = [];

    /// <summary>The PC folders at the destination; this PC's is first.</summary>
    public ObservableCollection<string> Machines { get; } = [];

    [ObservableProperty]
    public partial string? SelectedMachine { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopy), nameof(IsSetUp))]
    public partial bool IsEnabled { get; private set; }

    /// <summary>A destination has been chosen (even if the copies are switched off).</summary>
    public bool IsSetUp => IsEnabled || !string.IsNullOrWhiteSpace(_session.Settings.Offsite.Location);

    [ObservableProperty]
    public partial string Headline { get; private set; } = "";

    [ObservableProperty]
    public partial string Detail { get; private set; } = "";

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial string? Warnings { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string EncryptionText { get; private set; } = "";

    public bool ShowsMachines => Machines.Count > 1;

    private static string Copies_(int count) => count == 1 ? "1 copy" : $"{count:N0} copies";

    public bool IsEmpty => IsEnabled && Copies.Count == 0 && Error is null && !IsLoading;

    public bool CanCopy => IsEnabled && !_session.Operation.IsRunning;

    public override Task OnNavigatedToAsync() => RefreshAsync();

    public override void OnOperationStateChanged()
    {
        OnPropertyChanged(nameof(CanCopy));
        CopyNowCommand.NotifyCanExecuteChanged();
        BringBackCommand.NotifyCanExecuteChanged();
        CleanUpCommand.NotifyCanExecuteChanged();
        TestRestoreCommand.NotifyCanExecuteChanged();
    }

    // Each refresh's number: an older one that answers late (a slow share) is dropped instead of overwriting a newer one.
    private int _generation;
    private bool _settingMachine;

    partial void OnSelectedMachineChanged(string? value)
    {
        // A pick made while a list loads counts too (it starts the newer refresh); only the page's own setting of it doesn't.
        if (!_settingMachine && value is not null)
            _ = RefreshAsync(keepMachine: true);
    }

    [RelayCommand]
    public async Task RefreshAsync() => await RefreshAsync(keepMachine: false);

    private async Task RefreshAsync(bool keepMachine)
    {
        var settings = _session.Settings.Offsite;
        IsEnabled = settings.Enabled && settings.Validate() is null;
        EncryptionText = _session.Services.Offsite.OldEncryptionProblem
                         ?? (!_session.Settings.Encryption.Enabled ? "Not encrypted: the copies are the backups as they are"
                             : settings.Encrypt ? "Encrypted: the backups are, so their copies are. Ones made before encryption was turned on aren't copied."
                             : "Encrypted: the backups are, so their copies are");
        OnPropertyChanged(nameof(IsSetUp));
        if (!IsEnabled)
        {
            Copies.Clear();
            Machines.Clear();
            Error = Warnings = null;
            Headline = IsSetUp ? "Off-site copies are switched off" : "No second copy yet";
            Detail = IsSetUp
                ? $"Set to go to the {settings.Describe()}. Set up again to switch them on."
                : "Keep a second copy of your backups on a NAS, a share or another disk, so a failed disk or a stolen PC doesn't take the backups with it.";
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowsMachines));
            return;
        }

        var generation = ++_generation;
        IsLoading = true;
        Headline = $"Copies go to the {settings.Describe()}";
        Detail = "Looking…";
        try
        {
            var offsite = _session.Services.Offsite;
            var status = await Task.Run(() => offsite.StatusAsync());
            if (generation != _generation)
                return;
            if (status.Error is not null)
            {
                Copies.Clear();
                Error = status.Error;
                Detail = "Couldn't reach it.";
                return;
            }
            Error = null;
            Warnings = status.Problems.Count == 0 ? null : string.Join("\n", status.Problems);
            var machine = keepMachine && SelectedMachine is not null ? SelectedMachine : settings.FolderName;
            var listing = string.Equals(machine, settings.FolderName, StringComparison.OrdinalIgnoreCase) && status.Listing is not null
                ? status.Listing
                : await Task.Run(() => offsite.ListAsync(machine));
            var names = (await Task.Run(() => offsite.MachinesAsync())).ToList();
            if (generation != _generation)
                return;
            if (!names.Contains(settings.FolderName, StringComparer.OrdinalIgnoreCase))
                names.Insert(0, settings.FolderName);
            Machines.Clear();
            foreach (var name in names.OrderBy(n => string.Equals(n, settings.FolderName, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase))
                Machines.Add(name);
            _settingMachine = true;
            try
            {
                SelectedMachine = Machines.FirstOrDefault(m => string.Equals(m, machine, StringComparison.OrdinalIgnoreCase)) ?? Machines.FirstOrDefault();
            }
            finally
            {
                _settingMachine = false;
            }
            Copies.Clear();
            foreach (var backup in listing.Backups)
                Copies.Add(new OffsiteCopyViewModel(backup));
            var own = string.Equals(machine, settings.FolderName, StringComparison.OrdinalIgnoreCase);
            Detail = own
                ? $"{Copies_(status.Copies)} ({Humanize.Bytes(status.Bytes)})"
                  + (status.Newest is { } newest ? $", the newest from {Humanize.LocalTime(newest)}" : "")
                  + (status.NotCopied > 0 ? $". {status.NotCopied} not copied yet." : ". Everything is copied.")
                : $"The copies of {machine}: {Copies_(listing.Backups.Count)} ({Humanize.Bytes(listing.Bytes)}).";
        }
        catch (Exception ex) when (generation == _generation)
        {
            // Whatever it was (not only what Core words as WbmException), the page says so instead of staying on "Looking…".
            if (ex is not WbmException)
                Infrastructure.ErrorLog.Write(ex, "Off-site page");
            Error = ex.Message;
            Detail = "Couldn't reach it.";
        }
        catch (Exception)
        {
            // A refresh that a newer one replaced: what it ran into is no news.
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoading = false;
            }
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowsMachines));
            OnPropertyChanged(nameof(CanCopy));
        }
    }

    // ---- setting up ----

    [RelayCommand]
    private async Task SetUpAsync()
    {
        var current = _session.Settings.Offsite;
        var dialog = new OffsiteSettingsDialogViewModel(current, _session.Services.Offsite, _session.Dialogs, _session.Settings.Encryption.Enabled);
        if (!_session.Dialogs.Show(dialog))
            return;
        try
        {
            _session.Services.Settings.Save(_session.Settings with { Offsite = dialog.Result() });
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("The off-site settings weren't saved", ex);
            return;
        }
        _ = RefreshConfigCopyAsync();
        await RefreshAsync();
    }

    private async Task RefreshConfigCopyAsync()
    {
        if (await ConfigBackup.RefreshCopyAsync(_session.Settings, _session.Environment.CreateSchedules(), _session.Time.GetUtcNow(), default, _session.Services.Settings.WasUnreadable) is { } problem)
            ErrorLog.Write(new WbmException(problem), "Settings copy");
    }

    // ---- copying ----

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private async Task CopyNowAsync()
    {
        var result = await _session.Operation.RunAsync(
            new OperationSpec("Copying off-site", "The off-site copy didn't finish"),
            (progress, ct) => _session.Services.Offsite.CopyAsync(prune: true, progress, ct),
            r => new OperationOutcome(r.Summary, r.Succeeded ? MessageSeverity.Success : MessageSeverity.Warning));
        if (result is { Succeeded: true, Value: { } sync } && !sync.Succeeded)
        {
            var problems = sync.Failed.Select(f => $"{f.Item}: {f.Message}").Concat(sync.PruneFailed.Select(f => $"clean-up {f.Item}: {f.Message}"));
            _session.Dialogs.ShowMessage("Some copies didn't go", string.Join("\n\n", problems), MessageSeverity.Warning);
        }
        await RefreshAsync(keepMachine: true);
    }

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private async Task CleanUpAsync()
    {
        IReadOnlyList<RetentionDecision<RemoteBackup>> plan;
        try
        {
            plan = await Task.Run(() => _session.Services.Offsite.PlanPruneAsync());
        }
        catch (WbmException ex)
        {
            _session.Dialogs.ShowError("The off-site copies couldn't be checked", ex);
            return;
        }
        var doomed = plan.Where(d => !d.Keep).ToList();
        if (doomed.Count == 0)
        {
            _session.Dialogs.ShowMessage("Nothing to remove", "The off-site copy's retention rules keep every copy there.", MessageSeverity.Info);
            return;
        }
        var size = Humanize.Bytes(doomed.Sum(d => d.Entry.Manifest.RemoteSize));
        if (!_session.Dialogs.Confirm($"Remove {doomed.Count} old {(doomed.Count == 1 ? "copy" : "copies")} from off-site?",
                $"{string.Join("\n", doomed.Take(8).Select(d => $"• {d.Entry.Description}"))}{(doomed.Count > 8 ? $"\n…and {doomed.Count - 8} more" : "")}\n\nThat frees {size} at the destination. " +
                "Backups on this PC are not touched. Removed copies can't be recovered.", "Remove", destructive: true))
            return;
        await _session.Operation.RunAsync(
            new OperationSpec("Cleaning up off-site", "The off-site clean-up didn't finish"),
            (_, ct) => _session.Services.Offsite.PruneAsync(null, ct),
            r => new OperationOutcome($"Removed {r.Removed.Count} off-site {(r.Removed.Count == 1 ? "copy" : "copies")}." + (r.Failed.Count > 0 ? $" {r.Failed.Count} couldn't be removed." : ""),
                r.Failed.Count == 0 ? MessageSeverity.Success : MessageSeverity.Warning));
        await RefreshAsync(keepMachine: true);
    }

    // ---- bringing back ----

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private async Task BringBackAsync(OffsiteCopyViewModel? item)
    {
        if (item is null)
            return;
        var result = await _session.Operation.RunAsync(
            new OperationSpec($"Bringing back {item.FileName}", $"{item.FileName} couldn't be brought back"),
            (progress, ct) => _session.Services.Offsite.FetchAsync(item.Backup, null, progress, ct),
            r => new OperationOutcome(r.AlreadyThere ? $"{item.FileName} is already on this PC." : $"Brought back {item.FileName}. It's on the Backups page now."));
        if (result is { Succeeded: true })
            _session.NotifyDataChanged();
    }

    // ---- testing a restore ----

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private async Task TestRestoreAsync() => await RunRestoreTestAsync(fromOffsite: true, _session);

    /// <summary>Asks which distros, then restores each one's newest backup into a throwaway distro. Also used by the Backups page.</summary>
    public static async Task RunRestoreTestAsync(bool fromOffsite, AppSession session)
    {
        var distros = new BackupCatalog(session.Settings.BackupRoot).Scan().Where(e => e.Kind != BackupKind.Safety).Select(e => e.DistroName)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (distros.Count == 0 && fromOffsite)
        {
            try
            {
                distros = (await Task.Run(() => session.Services.Offsite.ListAsync())).Backups.Where(b => b.Manifest.Kind == "distro").Select(b => b.Manifest.Source)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (WbmException)
            {
                // the dialog says there's nothing to test
            }
        }
        if (distros.Count == 0)
        {
            session.Dialogs.ShowMessage("Nothing to test", "There is no backup of a distro yet.", MessageSeverity.Info);
            return;
        }
        var dialog = new RestoreTestDialogViewModel(distros, session.Services.Offsite.IsReady, fromOffsite);
        if (!session.Dialogs.Show(dialog))
            return;
        var request = new RestoreTestRequest { Distros = dialog.Chosen, FromOffsite = dialog.FromOffsite };
        var result = await session.Operation.RunAsync(
            new OperationSpec("Testing a restore", "The restore test didn't finish"),
            (progress, ct) => session.Services.RestoreTests.RunAsync(request, progress, ct),
            results =>
            {
                var failed = results.Count(r => !r.Success);
                return new OperationOutcome(failed == 0 ? $"Restore test passed for {Humanize.Plural(results.Count, "distro")}." : $"{failed} of {results.Count} restore tests failed.",
                    failed == 0 ? MessageSeverity.Success : MessageSeverity.Error);
            });
        if (result is { Succeeded: true, Value: { } results })
        {
            session.Dialogs.ShowMessage(results.All(r => r.Success) ? "Restore test passed" : "Restore test failed",
                string.Join("\n\n", results.Select(r => $"{(r.Success ? "✔" : "✘")} {r.Distro}: {r.Message}")),
                results.All(r => r.Success) ? MessageSeverity.Success : MessageSeverity.Error);
            session.NotifyDataChanged();
        }
    }
}
