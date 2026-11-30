using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels;

/// <summary>
/// WSL 3 containers and images (through wslc) and their backups. Without wslc the page explains how to get it
/// instead of showing errors, and still lists any container backups already on disk.
/// </summary>
public sealed partial class ContainersViewModel : PageViewModel
{
    /// <summary>
    /// Activity entry for a container or image backup check. Core doesn't record container verifies (in the sidecar
    /// or the history), so the app logs them and reads the latest one back for the "Last verified" column.
    /// </summary>
    public const string VerifyOperation = ContainerBackupService.VerifyOperation;

    public const string UpdateHint = "Container backups need WSL 3.0 or later, which comes with the wslc container tool. "
        + "Update with 'wsl --update', then press Check again.";

    public const string PolicyTitle = "Containers are turned off by policy";

    private readonly AppSession _session;
    private IReadOnlyList<ContainerInfo> _containerInfos = [];
    private IReadOnlyList<ImageInfo> _imageInfos = [];
    private IReadOnlyList<VolumeInfo> _volumeInfos = [];
    private Task? _refresh;
    private bool _refreshQueued;

    public ContainersViewModel(AppSession session) : base("Containers", ContainerGlyphs.Container)
    {
        _session = session;
        IsAvailable = session.Services.Containers.IsAvailable;
        IsLoading = true;
        Summary = "Loading…";
        BackupSummary = "";
        BackupRoot = session.Services.Containers.Catalog.Root;
    }

    public ObservableCollection<ContainerItemViewModel> Containers { get; } = [];
    public ObservableCollection<ImageItemViewModel> Images { get; } = [];
    public ObservableCollection<VolumeItemViewModel> Volumes { get; } = [];
    public ObservableCollection<ContainerBackupItemViewModel> Backups { get; } = [];

    /// <summary>True once the page has been shown: until then it stays out of app-wide refreshes (no wslc calls for nothing).</summary>
    public bool HasLoaded { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnavailablePage), nameof(ShowUnavailableBar), nameof(ShowBackupsSection), nameof(UnavailableTitle))]
    public partial bool IsAvailable { get; private set; }

    /// <summary>Why listing failed when wslc is installed but didn't answer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnavailableTitle))]
    public partial string? UnavailableDetail { get; private set; }

    /// <summary>An organization's policy (AllowWSLContainer, or AllowWSL) switched containers off: nothing to update or retry.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnavailableTitle), nameof(UnavailableMessage))]
    public partial string? PolicyBlock { get; private set; }

    /// <summary>"654 MB on disk": wslc's own disk, where images, containers and volumes live.</summary>
    [ObservableProperty]
    public partial string? StorageText { get; private set; }

    [ObservableProperty]
    public partial string? StorageToolTip { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnavailablePage), nameof(ShowContainersEmpty), nameof(ShowImagesEmpty), nameof(ShowVolumesEmpty), nameof(ShowBackupsEmpty))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; }

    [ObservableProperty]
    public partial string BackupSummary { get; private set; }

    [ObservableProperty]
    public partial string BackupRoot { get; private set; }

    /// <summary>The backup folder couldn't be scanned.</summary>
    [ObservableProperty]
    public partial string? LoadError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinText), nameof(PinGlyph), nameof(RestoreToolTip))]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand), nameof(VerifyCommand), nameof(TogglePinCommand), nameof(EditNotesCommand),
        nameof(DeleteCommand), nameof(ShowInExplorerCommand))]
    public partial ContainerBackupItemViewModel? Selected { get; set; }

    public string UnavailableTitle => PolicyBlock is not null ? PolicyTitle
        : UnavailableDetail is null ? "Containers need WSL 3"
        : "Containers aren't available right now";

    public string UnavailableMessage => PolicyBlock ?? UpdateHint;

    /// <summary>No wslc and nothing on disk: the whole page is a friendly explanation.</summary>
    public bool ShowUnavailablePage => !IsAvailable && !IsLoading && Backups.Count == 0;

    /// <summary>No wslc, but there are backups: list them under a short explanation.</summary>
    public bool ShowUnavailableBar => !IsAvailable && Backups.Count > 0;

    public bool ShowBackupsSection => IsAvailable || Backups.Count > 0;
    public bool ShowContainersEmpty => !IsLoading && Containers.Count == 0;
    public bool ShowImagesEmpty => !IsLoading && Images.Count == 0;
    public bool ShowVolumesEmpty => !IsLoading && Volumes.Count == 0;
    public bool ShowBackupsEmpty => !IsLoading && Backups.Count == 0 && LoadError is null;

    public string ContainerCount => Containers.Count == 0 ? "" : Containers.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string ImageCount => Images.Count == 0 ? "" : Images.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string VolumeCount => Volumes.Count == 0 ? "" : Volumes.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public string PinText => Selected?.Pinned == true ? "Unpin" : "Pin";
    public string PinGlyph => Selected?.Pinned == true ? "" : "";

    public string RestoreToolTip => Selected?.IsImage == true
        ? "Load this image back into wslc"
        : Selected?.IsVolume == true
            ? "Fill a volume with the files in this backup"
            : "Bring this container back as an image, and optionally as a new container";

    public override Task OnNavigatedToAsync() => RefreshAsync();

    public override void OnOperationStateChanged()
    {
        BackUpContainerCommand.NotifyCanExecuteChanged();
        BackUpImageCommand.NotifyCanExecuteChanged();
        BackUpVolumeCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        VerifyCommand.NotifyCanExecuteChanged();
        TogglePinCommand.NotifyCanExecuteChanged();
        EditNotesCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        CleanUpCommand.NotifyCanExecuteChanged();
    }

    /// <summary>For app-wide refreshes after an operation: only once the page has been opened.</summary>
    public Task RefreshIfLoadedAsync() => HasLoaded ? RefreshAsync() : Task.CompletedTask;

    /// <summary>Lists containers and images and rescans the backups. Overlapping calls share one pass (plus one more if needed).</summary>
    public Task RefreshAsync()
    {
        HasLoaded = true;
        if (_refresh is { IsCompleted: false })
        {
            _refreshQueued = true;
            return _refresh;
        }
        return _refresh = RefreshLoopAsync();
    }

    private sealed record Snapshot(
        bool Available,
        string? Problem,
        string? PolicyBlock,
        WslcStorageInfo? Storage,
        IReadOnlyList<ContainerInfo> Containers,
        IReadOnlyList<ImageInfo> Images,
        IReadOnlyList<VolumeInfo> Volumes,
        IReadOnlyList<ContainerBackupEntry>? Backups,
        string? ScanError,
        IReadOnlyDictionary<string, ActivityRecord> Verifies);

    private async Task RefreshLoopAsync()
    {
        try
        {
            do
            {
                _refreshQueued = false;
                var services = _session.Services;
                BackupRoot = services.Containers.Catalog.Root;
                var environment = _session.Environment;
                var snapshot = await Task.Run(() => LoadAsync(services, environment));
                Apply(snapshot);
            }
            while (_refreshQueued);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Refreshing containers");
            LoadError = $"Couldn't load container backups: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyStateChanged();
        }
    }

    private static async Task<Snapshot> LoadAsync(WbmServices services, AppEnvironment environment)
    {
        var available = services.Containers.IsAvailable;
        string? problem = null;
        string? policyBlock = null;
        WslcStorageInfo? storage = null;
        IReadOnlyList<ContainerInfo> containers = [];
        IReadOnlyList<ImageInfo> images = [];
        IReadOnlyList<VolumeInfo> volumes = [];
        if (available)
        {
            // Checked first: with the policy on, every wslc call fails, and the policy says why better than wslc does.
            if (WslcPolicyException.For(environment.ReadPolicy()) is { } block)
            {
                available = false;
                policyBlock = WslcPolicyException.MessageFor(block);
            }
        }
        if (available)
        {
            try
            {
                containers = await services.Wslc.ListContainersAsync();
                images = await services.Wslc.ListImagesAsync();
                volumes = await ListVolumesAsync(services);
                storage = FindStorage(environment, await services.Wslc.GetSystemInfoAsync());
            }
            catch (WslcPolicyException ex)
            {
                available = false;
                policyBlock = ex.Message;
            }
            catch (Exception ex)
            {
                // wslc is there but not answering (service not running, an older preview...): explain, don't error.
                if (ex is not WbmException)
                    ErrorLog.Write(ex, "Listing containers");
                available = false;
                problem = ex.Message;
                containers = [];
                images = [];
                volumes = [];
            }
        }

        IReadOnlyList<ContainerBackupEntry>? backups = null;
        string? scanError = null;
        try
        {
            backups = services.Containers.Catalog.Scan();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            scanError = $"Couldn't read the backup folder: {ex.Message}";
        }
        return new Snapshot(available, problem, policyBlock, storage, containers, images, volumes, backups, scanError, LastVerifies(services.Activity));
    }

    /// <summary>A wslc that can't list volumes (an older one) just shows none; the rest of the page still works.</summary>
    private static async Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(WbmServices services)
    {
        try
        {
            return await services.Wslc.ListVolumesAsync();
        }
        catch (Exception ex) when (ex is NotSupportedException or WslCommandException or WslcListException)
        {
            return [];
        }
    }

    private static WslcStorageInfo? FindStorage(AppEnvironment environment, WslcSystemInfo? info)
    {
        try
        {
            return environment.FindWslcStorage(info?.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The newest container-verify record per backup file.</summary>
    private static IReadOnlyDictionary<string, ActivityRecord> LastVerifies(ActivityLog activity) =>
        activity.ReadRecent(5000)
            .Where(r => r.Operation == VerifyOperation && r.Path is not null)
            .GroupBy(r => r.Path!, StringComparer.OrdinalIgnoreCase)
            // ReadRecent is newest first.
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private void Apply(Snapshot snapshot)
    {
        IsAvailable = snapshot.Available;
        UnavailableDetail = snapshot.Problem;
        PolicyBlock = snapshot.PolicyBlock;
        StorageText = snapshot.Storage is { } storage ? $"{Humanize.Bytes(storage.TotalBytes)} on disk" : null;
        StorageToolTip = snapshot.Storage is { } where
            ? $"wslc keeps images, containers and volumes in {Humanize.Plural(where.Disks.Count, "session disk")}:\n"
              + string.Join("\n", where.Disks.Select(d => $"{d.VhdPath} ({Humanize.Bytes(d.Bytes)})"))
              + (where.IsCustomLocation ? $"\nStorage location set in {where.SettingsFile}" : "")
            : null;
        _containerInfos = snapshot.Containers;
        _imageInfos = snapshot.Images;
        _volumeInfos = snapshot.Volumes;

        Containers.Clear();
        foreach (var container in snapshot.Containers.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            Containers.Add(new ContainerItemViewModel(container));
        Images.Clear();
        foreach (var image in snapshot.Images.OrderBy(i => i.Reference, StringComparer.OrdinalIgnoreCase))
            Images.Add(new ImageItemViewModel(image, ImageItemViewModel.CountUsers(image, snapshot.Containers)));

        var lastVolumeBackups = (snapshot.Backups ?? []).Where(b => b.Kind == ContainerBackupKind.Volume)
            .GroupBy(b => b.Source, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(b => b.CreatedUtc)!, StringComparer.Ordinal);
        Volumes.Clear();
        foreach (var volume in snapshot.Volumes.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            Volumes.Add(new VolumeItemViewModel(volume, lastVolumeBackups.TryGetValue(volume.Name, out var last) ? Humanize.Ago(last.CreatedUtc, _session.Time.GetUtcNow()) : null));

        var running = snapshot.Containers.Count(c => c.IsRunning);
        Summary = snapshot.PolicyBlock is not null ? "Turned off by policy"
            : !snapshot.Available ? "wslc isn't available"
            : $"{Humanize.Plural(snapshot.Containers.Count, "container")} · {running} running · {Humanize.Plural(snapshot.Images.Count, "image")} · {Humanize.Plural(snapshot.Volumes.Count, "volume")}"
              + (StorageText is { } size ? $" · {size}" : "");

        LoadError = snapshot.ScanError;
        if (snapshot.Backups is { } entries)
        {
            var now = _session.Time.GetUtcNow();
            var selectedPath = Selected?.FilePath;
            Backups.Clear();
            foreach (var entry in entries)
                Backups.Add(new ContainerBackupItemViewModel(entry, snapshot.Verifies.GetValueOrDefault(entry.FilePath), now));
            Selected = Backups.FirstOrDefault(b => string.Equals(b.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase));
            BackupSummary = Backups.Count == 0 ? "" : $"{Humanize.Plural(Backups.Count, "backup")} · {Humanize.Bytes(Backups.Sum(b => b.SizeBytes))}";
        }
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(ShowUnavailablePage));
        OnPropertyChanged(nameof(ShowUnavailableBar));
        OnPropertyChanged(nameof(ShowBackupsSection));
        OnPropertyChanged(nameof(ShowContainersEmpty));
        OnPropertyChanged(nameof(ShowImagesEmpty));
        OnPropertyChanged(nameof(ShowVolumesEmpty));
        OnPropertyChanged(nameof(ShowBackupsEmpty));
        OnPropertyChanged(nameof(ContainerCount));
        OnPropertyChanged(nameof(ImageCount));
        OnPropertyChanged(nameof(VolumeCount));
        OnOperationStateChanged();
    }

    private bool CanBackUpContainer(ContainerItemViewModel? item) => item is not null && IsAvailable && !_session.Operation.IsRunning;

    private bool CanBackUpImage(ImageItemViewModel? item) => item is not null && IsAvailable && !_session.Operation.IsRunning;

    private bool CanBackUpVolume(VolumeItemViewModel? item) => item is not null && IsAvailable && !_session.Operation.IsRunning;

    private bool CanOperateOnSelected() => Selected is not null && !_session.Operation.IsRunning;

    private bool CanRestore() => CanOperateOnSelected() && IsAvailable;

    private bool HasSelection() => Selected is not null;

    [RelayCommand]
    private Task Refresh() => RefreshAsync();

    private bool CanCleanUp() => !_session.Operation.IsRunning;

    /// <summary>The clean-up rules from Settings, applied to container and image backups, after a preview.</summary>
    [RelayCommand(CanExecute = nameof(CanCleanUp))]
    private async Task CleanUpAsync()
    {
        ContainerPrunePlan plan;
        try
        {
            plan = await Task.Run(() => _session.Services.Containers.PlanPrune(policy: _session.Settings.Retention));
        }
        catch (Exception ex)
        {
            _session.Dialogs.ShowError("Couldn't plan the clean-up", ex);
            return;
        }
        if (!_session.Dialogs.Show(new ContainerPruneDialogViewModel(plan, _session.Settings.Retention)))
            return;

        var result = await _session.Operation.RunAsync(
            new OperationSpec("Cleaning up old container and image backups", "Clean-up didn't finish") { CanCancel = false },
            (_, _) => Task.FromResult(_session.Services.Containers.ApplyPrune(plan)),
            outcomes =>
            {
                var failed = outcomes.Count(o => o.Error is not null);
                var freed = outcomes.Where(o => o.Error is null).Sum(o => o.Entry.SizeBytes);
                var deleted = outcomes.Count - failed;
                return failed == 0
                    ? new OperationOutcome($"Deleted {Humanize.Plural(deleted, "old backup")}, freeing {Humanize.Bytes(freed)}.")
                    : new OperationOutcome($"Deleted {deleted} of {outcomes.Count} old backups; {failed} couldn't be deleted.", MessageSeverity.Warning);
            });
        if (result is { Succeeded: true, Value: { } done } && done.Where(o => o.Error is not null).ToList() is { Count: > 0 } failures)
            _session.Dialogs.ShowMessage("Some backups weren't deleted", string.Join("\n", failures.Select(f => $"• {f.Entry.FileName}: {f.Error!.Message}")), MessageSeverity.Warning);
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanBackUpContainer))]
    private async Task BackUpContainerAsync(ContainerItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = ContainerBackupDialogViewModel.ForContainer(item.Info, _session.Services.Containers.Catalog);
        if (!_session.Dialogs.Show(dialog))
            return;
        await BackUpAsync(dialog.ToRequest(), $"Backing up container {item.Name}", $"Couldn't back up {item.Name}");
    }

    [RelayCommand(CanExecute = nameof(CanBackUpImage))]
    private async Task BackUpImageAsync(ImageItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = ContainerBackupDialogViewModel.ForImage(item.Info, _session.Services.Containers.Catalog);
        if (!_session.Dialogs.Show(dialog))
            return;
        await BackUpAsync(dialog.ToRequest(), $"Backing up image {item.Reference}", $"Couldn't back up {item.Reference}");
    }

    [RelayCommand(CanExecute = nameof(CanBackUpVolume))]
    private async Task BackUpVolumeAsync(VolumeItemViewModel? item)
    {
        if (item is null)
            return;
        IReadOnlyList<string> users;
        try
        {
            users = await Task.Run(() => _session.Services.Containers.RunningUsersOfAsync(item.Name));
        }
        catch (Exception ex) when (ex is WbmException or NotSupportedException)
        {
            users = [];
        }
        var dialog = ContainerBackupDialogViewModel.ForVolume(item.Info, _session.Services.Containers.Catalog, users);
        if (!_session.Dialogs.Show(dialog))
            return;
        await BackUpAsync(dialog.ToRequest(), $"Backing up volume {item.Name}", $"Couldn't back up {item.Name}");
    }

    private async Task BackUpAsync(ContainerBackupRequest request, string title, string failureTitle)
    {
        // Core starts a container it stopped again whatever happens, including on cancel.
        var restarts = request.WhenRunning == Core.Backups.RunningDistroPolicy.Stop;
        Core.Offsite.OffsiteAfterBackup? offsite = null;
        await _session.Operation.RunAsync(
            new OperationSpec(title, failureTitle) { MessagesOnly = true },
            async (progress, ct) =>
            {
                var result = await _session.Services.Containers.BackupAsync(request, progress, ct);
                if (result.Entry is not null && request.DestinationRoot is null)
                    offsite = await _session.CopyAfterBackupAsync(progress, ct);
                return result;
            },
            result => DistrosViewModel.WithOffsite(new OperationOutcome(restarts && result.Entry is not null
                ? $"{result.Message} {request.Source} was started again."
                : result.Message), offsite));
    }

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync()
    {
        if (Selected is not { } item)
            return;
        var service = _session.Services.Containers;
        if (item.IsVolume)
        {
            await RestoreVolumeAsync(item, service);
            return;
        }
        var dialog = new ContainerRestoreDialogViewModel(item.Entry, service.DefaultImageReference(item.Source), _containerInfos, _imageInfos, _session.Settings);
        if (!_session.Dialogs.Show(dialog))
            return;
        // What the restore would give beyond the backup's own files is asked about when the restore finds it (v0.14.5); the work runs off
        // the window's thread, so the question is put on it.
        var request = dialog.ToRequest() with { ConfirmHostAccess = items => System.Windows.Application.Current?.Dispatcher.Invoke(() => _session.Dialogs.Confirm(
            "Give the restored backup this access?",
            "Restoring it would give it:\n" + string.Concat(items.Select(i => "\n  \u2022 " + i)) +
            "\n\nThis comes from the backup's note or archive, which anyone who can write the backup folder could have changed. Go ahead only if it is what you expect.",
            "Restore")) == true };
        await _session.Operation.RunAsync(
            new OperationSpec(item.IsImage ? $"Loading image {item.Source}" : $"Restoring container {item.Source}", $"Couldn't restore {item.FileName}")
            {
                MessagesOnly = true,
            },
            (progress, ct) => service.RestoreAsync(request, progress, ct),
            result => new OperationOutcome(result.ContainerName is { } name
                ? $"{result.Message} Start it with 'wslc start {name}' when you're ready."
                : result.Message));
    }

    private async Task RestoreVolumeAsync(ContainerBackupItemViewModel item, ContainerBackupService service)
    {
        var dialog = new VolumeRestoreDialogViewModel(item.Entry, _volumeInfos, _session.Settings);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        await _session.Operation.RunAsync(
            new OperationSpec($"Restoring volume {request.VolumeName}", $"Couldn't restore {item.FileName}") { MessagesOnly = true },
            (progress, ct) => service.RestoreAsync(request, progress, ct),
            result => new OperationOutcome(result.Message));
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task VerifyAsync()
    {
        if (Selected is not { } item)
            return;
        var service = _session.Services.Containers;
        var result = await _session.Operation.RunAsync(
            new OperationSpec($"Checking {item.FileName}", $"Couldn't check {item.FileName}"),
            (progress, ct) => service.VerifyAsync(item.Entry, deep: true, progress, ct),
            v => v.Ok
                ? new OperationOutcome($"{item.FileName} looks good. {v.Summary}")
                : new OperationOutcome($"{item.FileName} failed verification. {v.Summary}", MessageSeverity.Error));

        if (result is { Succeeded: true, Value: { Ok: false } failed })
            _session.Dialogs.ShowMessage("Verification failed", $"{item.FileName}: {failed.Summary}", MessageSeverity.Error);
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private void TogglePin()
    {
        if (Selected is not { } item)
            return;
        UpdateMetadata(item, m => m with { Pinned = !item.Pinned }, item.Pinned ? "Couldn't unpin the backup" : "Couldn't pin the backup");
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private void EditNotes()
    {
        if (Selected is not { } item)
            return;
        var dialog = new NotesDialogViewModel(item.FileName, item.Notes);
        if (_session.Dialogs.Show(dialog))
            UpdateMetadata(item, m => m with { Notes = dialog.Result }, "Couldn't save the notes");
    }

    private void UpdateMetadata(ContainerBackupItemViewModel item, Func<ContainerBackupMetadata, ContainerBackupMetadata> change, string failureTitle)
    {
        try
        {
            ContainerCatalog.UpdateMetadata(item.Entry, change);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            _session.Dialogs.ShowError(failureTitle, ex);
        }
        _ = RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private void Delete()
    {
        if (Selected is not { } item)
            return;
        var message = $"{item.FileName} ({item.SizeText}), a backup of {item.KindText.ToLowerInvariant()} {item.Source}, will be deleted permanently. This can't be undone.";
        if (item.Pinned)
            message += "\n\nIt's pinned.";
        if (!_session.Dialogs.Confirm("Delete this backup?", message, "Delete", destructive: true))
            return;
        try
        {
            ContainerCatalog.Delete(item.Entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("Couldn't delete the backup", ex);
        }
        _session.NotifyDataChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ShowInExplorer()
    {
        if (Selected is { } item && !_session.Shell.ShowInExplorer(item.FilePath))
            _session.Dialogs.ShowMessage("File not found", $"{item.FilePath} no longer exists.", MessageSeverity.Warning);
    }

    [RelayCommand]
    private void OpenBackupFolder()
    {
        if (!_session.Shell.OpenFolder(BackupRoot))
            _session.Dialogs.ShowMessage("No container backups yet", $"The folder {BackupRoot} hasn't been created yet. It appears after your first container or image backup.");
    }
}
