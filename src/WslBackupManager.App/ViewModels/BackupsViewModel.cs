using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

public sealed partial class BackupsViewModel : PageViewModel
{
    public const string AllDistros = "All distros";

    private readonly AppSession _session;
    private IReadOnlyList<BackupItemViewModel> _all = [];
    private Task? _refresh;
    private bool _refreshQueued;
    private bool _syncingFilter;

    public BackupsViewModel(AppSession session) : base("Backups", "")
    {
        _session = session;
        SelectedDistro = AllDistros;
        Summary = "";
        BackupRoot = session.Settings.BackupRoot;
    }

    public ObservableCollection<BackupItemViewModel> Backups { get; } = [];
    public ObservableCollection<string> DistroFilter { get; } = [AllDistros];

    [ObservableProperty]
    public partial string SelectedDistro { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinText), nameof(PinGlyph), nameof(CanVerify))]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand), nameof(ReplaceCommand), nameof(VerifyQuickCommand), nameof(VerifyDeepCommand), nameof(TogglePinCommand),
        nameof(EditNotesCommand), nameof(DeleteCommand), nameof(ShowInExplorerCommand), nameof(BrowseCommand))]
    public partial BackupItemViewModel? Selected { get; set; }

    [ObservableProperty]
    public partial string Summary { get; private set; }

    [ObservableProperty]
    public partial string BackupRoot { get; private set; }

    [ObservableProperty]
    public partial string? LoadError { get; private set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    /// <summary>Encrypted backups whose key isn't on this PC, said for the banner with its Unlock button; null when there are none.</summary>
    [ObservableProperty]
    public partial string? LockedText { get; private set; }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        if (SettingsViewModel.Unlock(_session))
            await RefreshAsync();
    }

    public string PinText => Selected?.Pinned == true ? "Unpin" : "Pin";
    public string PinGlyph => Selected?.Pinned == true ? "" : "";

    /// <summary>Enables the Verify drop-down button, which opens a menu rather than running a command.</summary>
    public bool CanVerify => CanOperateOnSelected();

    public override Task OnNavigatedToAsync() => RefreshAsync();

    public override void OnOperationStateChanged()
    {
        RestoreCommand.NotifyCanExecuteChanged();
        ReplaceCommand.NotifyCanExecuteChanged();
        VerifyQuickCommand.NotifyCanExecuteChanged();
        VerifyDeepCommand.NotifyCanExecuteChanged();
        TogglePinCommand.NotifyCanExecuteChanged();
        EditNotesCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        CleanUpCommand.NotifyCanExecuteChanged();
        TestRestoreCommand.NotifyCanExecuteChanged();
        BrowseCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanVerify));
    }

    /// <summary>Rescans the backup folder. Overlapping calls share one pass (plus one more if needed).</summary>
    public Task RefreshAsync()
    {
        if (_refresh is { IsCompleted: false })
        {
            _refreshQueued = true;
            return _refresh;
        }
        return _refresh = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        try
        {
            do
            {
                _refreshQueued = false;
                var catalog = _session.Services.Catalog;
                BackupRoot = catalog.Root;
                var keys = _session.Services.Encryption;
                var (entries, locked) = await Task.Run(() =>
                {
                    var scanned = catalog.Scan();
                    // The key a backup needs: its note says, else its first bytes.
                    var here = new Dictionary<string, bool>(StringComparer.Ordinal);
                    var lockedCount = scanned.Count(e => e.IsEncrypted
                        && (e.Metadata?.EncryptionKeyId ?? BackupEncryption.KeyIdOf(e.FilePath)) is { } id
                        && !(here.TryGetValue(id, out var found) ? found : here[id] = keys.Find(id) is not null));
                    return (scanned, lockedCount);
                });
                var now = _session.Time.GetUtcNow();
                _all = entries.Select(e => new BackupItemViewModel(e, now)).ToList();
                LockedText = locked == 0 ? null
                    : $"{Humanize.Plural(locked, "backup")} {(locked == 1 ? "is" : "are")} encrypted with a key this PC doesn't have. Unlock with the recovery key or the password to restore, check or browse {(locked == 1 ? "it" : "them")}.";
                LoadError = null;
                ApplyFilter();
            }
            while (_refreshQueued);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Scanning backups");
            LoadError = $"Couldn't read the backup folder: {ex.Message}";
        }
    }

    partial void OnSelectedDistroChanged(string value)
    {
        // Rebuilding the filter list makes the bound ComboBox write null back; ApplyFilter restores the choice.
        if (!_syncingFilter)
            ApplyFilter();
    }

    private void ApplyFilter()
    {
        var names = _all.Select(b => b.Distro).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var wanted = new[] { AllDistros }.Concat(names).ToList();
        if (!wanted.SequenceEqual(DistroFilter))
        {
            var keep = SelectedDistro;
            _syncingFilter = true;
            try
            {
                DistroFilter.Clear();
                foreach (var name in wanted)
                    DistroFilter.Add(name);
                SelectedDistro = keep is not null && wanted.Contains(keep) ? keep : AllDistros;
            }
            finally
            {
                _syncingFilter = false;
            }
            // The value may be unchanged while the ComboBox lost its selection; make it look again.
            OnPropertyChanged(nameof(SelectedDistro));
        }

        var filter = SelectedDistro ?? AllDistros;
        var visible = filter == AllDistros ? _all : _all.Where(b => string.Equals(b.Distro, filter, StringComparison.OrdinalIgnoreCase)).ToList();
        var selectedPath = Selected?.FilePath;
        Backups.Clear();
        foreach (var item in visible)
            Backups.Add(item);
        Selected = Backups.FirstOrDefault(b => b.FilePath == selectedPath);

        var total = visible.Sum(b => b.SizeBytes);
        Summary = visible.Count == 0 ? "" : $"{Humanize.Plural(visible.Count, "backup")} · {Humanize.Bytes(total)}";
        IsEmpty = _all.Count == 0 && LoadError is null;
    }

    private string? FilterDistro => SelectedDistro == AllDistros ? null : SelectedDistro;

    private bool CanOperateOnSelected() => Selected is not null && !_session.Operation.IsRunning;

    private bool HasSelection() => Selected is not null;

    private bool CanCleanUp() => !_session.Operation.IsRunning;

    [RelayCommand]
    private Task Refresh() => RefreshAsync();

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task RestoreAsync()
    {
        if (Selected is not { } item)
            return;
        var dialog = new RestoreDialogViewModel(item.Entry, _session.DistroNames(), _session.Settings, _session.Dialogs);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        await _session.Operation.RunAsync(
            new OperationSpec($"Restoring {item.Distro} as {request.DistroName}", $"Couldn't restore {item.FileName}"),
            (progress, ct) => _session.Services.Restore.RestoreAsNewWithNoteAsync(request, progress, ct),
            outcome => new OperationOutcome($"Restored {item.Distro} as a new distro, {outcome.Distro.Name}.{(outcome.Note is { } note ? " " + note : "")}"));
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task BrowseAsync()
    {
        if (Selected is not { } item)
            return;
        if (BackupBrowser.WhyNot(item.Entry) is { } why)
        {
            _session.Dialogs.ShowMessage("This backup can't be browsed", why, MessageSeverity.Warning);
            return;
        }
        var opened = await _session.Operation.RunAsync(
            new OperationSpec($"Reading {item.FileName}", $"Couldn't read {item.FileName}"),
            (progress, ct) => _session.Services.Browser.OpenAsync(item.Entry, progress, ct),
            index => new OperationOutcome($"{item.FileName} holds {Humanize.Plural(index.Count, "item")}."));
        if (opened is not { Succeeded: true, Value: { } index })
            return;

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var suggestion = Path.Combine(documents, "Restored from WSL backups", $"{item.Distro}-{item.Entry.CreatedUtc.ToLocalTime():yyyyMMdd-HHmm}");
        var dialog = new BrowseDialogViewModel(item.Entry, index, _session.DistroNames(), suggestion, _session.Dialogs, _session.Advanced);
        if (!_session.Dialogs.Show(dialog))
            return;

        if (dialog.ToDistro)
        {
            var request = dialog.ToPutBack();
            await _session.Operation.RunAsync(
                new OperationSpec($"Putting files back into {request.Distro}", $"Couldn't put the files back into {request.Distro}"),
                (progress, ct) => _session.Services.Browser.PutBackAsync(request, progress, ct),
                result => new OperationOutcome(result.Summary, result.Skipped.Count > 0 ? MessageSeverity.Warning : MessageSeverity.Success));
        }
        else
        {
            var request = dialog.ToExtract();
            var done = await _session.Operation.RunAsync(
                new OperationSpec($"Taking files out of {item.FileName}", $"Couldn't take the files out of {item.FileName}"),
                (progress, ct) => _session.Services.Browser.ExtractAsync(request, progress, ct),
                result => new OperationOutcome(result.Summary, result.Skipped.Count + result.Renamed.Count > 0 ? MessageSeverity.Warning : MessageSeverity.Success));
            if (done is { Succeeded: true, Value: { } extracted })
                _session.Shell.OpenFolder(extracted.Destination);
        }
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task ReplaceAsync()
    {
        if (Selected is not { } item)
            return;
        IReadOnlyList<DistroInfo> distros;
        try
        {
            distros = await Task.Run(() => _session.Services.Distros.ListAsync());
        }
        catch (Exception ex)
        {
            _session.Dialogs.ShowError("Couldn't list your distros", ex);
            return;
        }
        if (distros.Count == 0)
        {
            _session.Dialogs.ShowMessage("Nothing to replace", "There are no distros to replace. Use Restore as new instead.");
            return;
        }

        var dialog = new ReplaceDialogViewModel(item.Entry, distros, _session.Settings);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        var target = request.TargetDistro;
        var spec = new OperationSpec($"Replacing {target}", $"Couldn't replace {target}")
        {
            PointOfNoReturnNote = request.SafetySnapshot
                ? $"The old {target} has been removed and the backup is going in. This can't be cancelled now; if it fails, the safety snapshot is put back automatically."
                : $"The old {target} has been removed and the backup is going in. This can't be cancelled now.",
        };
        var result = await _session.Operation.RunAsync(spec,
            (progress, ct) => _session.Services.Restore.ReplaceAsync(request, progress, ct),
            r => r.Warning is null
                ? new OperationOutcome(r.SafetySnapshot is { } snapshot
                    ? $"Replaced {target} with {item.FileName}. The previous state was saved as {snapshot.FileName}."
                    : $"Replaced {target} with {item.FileName}.")
                : new OperationOutcome($"Replaced {target}, with a warning: {r.Warning}", MessageSeverity.Warning));

        if (result is { Succeeded: true, Value.Warning: { } warning })
            _session.Dialogs.ShowMessage($"Replaced {target}", warning, MessageSeverity.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private Task VerifyQuick() => Selected is { } item ? VerifyCoreAsync(item, deep: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private Task VerifyDeep() => Selected is { } item ? VerifyCoreAsync(item, deep: true) : Task.CompletedTask;

    private async Task VerifyCoreAsync(BackupItemViewModel item, bool deep)
    {
        var result = await _session.Operation.RunAsync(
            new OperationSpec($"{(deep ? "Deep-checking" : "Verifying")} {item.FileName}", $"Couldn't verify {item.FileName}"),
            (progress, ct) => _session.Services.Verifier.VerifyAsync(item.Entry, deep, progress, ct),
            v => v.NotChecked ? new OperationOutcome($"{item.FileName}: {v.Summary}", MessageSeverity.Warning)
                : v.Ok
                ? new OperationOutcome($"{item.FileName} looks good. {v.Summary}")
                : new OperationOutcome($"{item.FileName} failed verification. {v.Summary}", MessageSeverity.Error));

        if (result is { Succeeded: true, Value: { Ok: false } failed })
            _session.Dialogs.ShowMessage("Verification failed", $"{item.FileName}: {failed.Summary}", MessageSeverity.Error);
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task TogglePinAsync()
    {
        if (Selected is not { } item)
            return;
        try
        {
            // Every backup of a chain, so that none of it is cleaned up; off the UI thread (a chain on a NAS takes a while to read).
            await Task.Run(() => BackupCatalog.SetPinned(item.Entry, !item.Pinned));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            _session.Dialogs.ShowError(item.Pinned ? "Couldn't unpin the backup" : "Couldn't pin the backup", ex);
        }
        await RefreshAsync();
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

    private void UpdateMetadata(BackupItemViewModel item, Func<BackupMetadata, BackupMetadata> change, string failureTitle)
    {
        try
        {
            BackupCatalog.UpdateMetadata(item.Entry, change);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            _session.Dialogs.ShowError(failureTitle, ex);
        }
        _ = RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanOperateOnSelected))]
    private async Task DeleteAsync()
    {
        if (Selected is not { } item)
            return;
        var members = await Task.Run(() => BackupCatalog.ChainMembers(item.Entry));
        var message = members.Count > 1
            ? $"{item.FileName} is part of a chain of {members.Count} backups ({Humanize.Bytes(members.Sum(m => m.SizeBytes))}). They can't be restored without each other, so all of them will be deleted permanently. This can't be undone."
            : $"{item.FileName} ({item.SizeText}) will be deleted permanently. This can't be undone.";
        if (item.Pinned)
            message += "\n\nIt's pinned, so automatic clean-up would have kept it.";
        if (item.IsSafety)
            message += "\n\nIt's a safety snapshot taken before a restore replaced the distro.";
        if (!_session.Dialogs.Confirm(members.Count > 1 ? "Delete this chain of backups?" : "Delete this backup?", message, "Delete", destructive: true))
            return;
        try
        {
            await Task.Run(() => BackupCatalog.DeleteWithChain(item.Entry));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            _session.Dialogs.ShowError("Couldn't delete the backup", ex);
        }
        _session.NotifyDataChanged();
        await RefreshAsync();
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
            _session.Dialogs.ShowMessage("No backups yet", $"The backup folder {BackupRoot} hasn't been created yet. It appears after your first backup.");
    }

    /// <summary>Restores each chosen distro's newest backup into a throwaway distro, checks it starts, and removes it.</summary>
    [RelayCommand(CanExecute = nameof(CanCleanUp))]
    private async Task TestRestoreAsync() => await OffsiteViewModel.RunRestoreTestAsync(fromOffsite: false, _session);

    [RelayCommand(CanExecute = nameof(CanCleanUp))]
    private async Task CleanUpAsync()
    {
        var distro = FilterDistro;
        PrunePlan plan;
        try
        {
            plan = await Task.Run(() => _session.Services.Prune.Plan(distro));
        }
        catch (Exception ex)
        {
            _session.Dialogs.ShowError("Couldn't plan the clean-up", ex);
            return;
        }

        var dialog = new PruneDialogViewModel(plan, _session.Settings.Retention, distro);
        if (!_session.Dialogs.Show(dialog))
            return;

        var result = await _session.Operation.RunAsync(
            new OperationSpec("Cleaning up old backups", "Clean-up didn't finish") { CanCancel = false },
            (_, _) => Task.FromResult(_session.Services.Prune.Apply(plan)),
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
        {
            var lines = failures.Select(f => $"• {f.Entry.FileName}: {f.Error!.Message}");
            _session.Dialogs.ShowMessage("Some backups weren't deleted", string.Join("\n", lines), MessageSeverity.Warning);
        }
    }
}
