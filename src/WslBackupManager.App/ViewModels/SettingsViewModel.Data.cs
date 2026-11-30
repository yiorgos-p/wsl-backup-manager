using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.App.ViewModels;

/// <summary>The "Your data" section: where settings and history live, the copy kept with the backups, and moving to a new PC.</summary>
public sealed partial class SettingsViewModel
{
    private Task? _copyRefresh;

    /// <summary>Saved setting.</summary>
    [ObservableProperty]
    public partial bool KeepConfigCopy { get; set; }

    /// <summary>The refresh of the settings copy started by the last save or bundle (the self-test waits for it).</summary>
    public Task ConfigCopyRefresh => _copyRefresh ?? Task.CompletedTask;

    [ObservableProperty]
    public partial string DataFolderText { get; private set; } = "";

    [ObservableProperty]
    public partial string DataFolderNote { get; private set; } = "";

    public string ConfigCopyText => $"Kept as {ConfigBackup.CopyFileName} in the backup folder, and updated whenever settings or schedules change. " +
                                    "With the backups and this file, another PC is set up with \"Set this PC up from a bundle\" (it opens this file too).";

    private void ShowDataFolder()
    {
        var data = _session.Environment.Data;
        DataFolderText = data.Describe();
        DataFolderNote = data.IsOverridden ? "Set by --data-dir or WBM_DATA_DIR for this run."
            : data.Chosen is not null ? "A folder chosen with an earlier version. The app, wbm and scheduled backups all use it."
            : "The default folders. The app, wbm and scheduled backups all use them.";
    }

    private bool CanMoveToNewPc() => !_session.Operation.IsRunning;

    /// <summary>Everything on this PC in one file, to set a new PC up from.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveToNewPc))]
    private async Task MakeBundleAsync()
    {
        var hasSecrets = !PcBundleFile.CollectSecrets(_session.Settings, _session.Services.Offsite.Secrets).IsEmpty;
        var dialog = new BundleCreateDialogViewModel(hasSecrets,
            $"Settings, {Format.Plural((await SafeSchedulesAsync()).Count, "schedule")} and a list of the distros, containers and volumes here.");
        if (!_session.Dialogs.Show(dialog))
            return;
        var stamp = _session.Time.GetLocalNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (_session.Dialogs.PickSaveFile("Save the bundle", $"{Environment.MachineName}-{stamp}{PcBundle.FileExtension}", $"Bundles (*{PcBundle.FileExtension})|*{PcBundle.FileExtension}") is not { } file)
            return;
        var passphrase = dialog.Result;
        var result = await _session.Operation.RunAsync(
            new OperationSpec("Making the bundle", "The bundle wasn't made") { CanCancel = true },
            async (_, ct) =>
            {
                var (bundle, notes) = await _session.Services.Bundles.CreateAsync(await _session.Environment.CreateSchedules().ListAsync(ct), passphrase, ct);
                PcBundleFile.Write(file, bundle);
                return (bundle, notes);
            },
            r => new OperationOutcome($"Saved {Format.Plural(r.bundle.Items.Count, "item")} and {Format.Plural(r.bundle.Config.Schedules.Count, "schedule")} to {file}."
                + (r.notes.Count == 0 ? "" : $" {Format.Plural(r.notes.Count, "thing")} to look at: see the message that follows."),
                r.notes.Count == 0 ? MessageSeverity.Success : MessageSeverity.Warning));
        if (result is { Succeeded: true, Value: var made })
        {
            var text = "On the new PC: copy this file there, make the backups reachable (copy the backup folder, or point it at the off-site destination), then use \"Set this PC up from a bundle\" in Settings.";
            if (made.notes.Count > 0)
                text = string.Join("\n", made.notes.Select(n => "• " + n)) + "\n\n" + text;
            _session.Dialogs.ShowMessage("Bundle saved", text, made.notes.Count == 0 ? MessageSeverity.Success : MessageSeverity.Warning);
        }
    }

    /// <summary>Sets this PC up from a bundle made on another.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveToNewPc))]
    private async Task ApplyBundleAsync()
    {
        var dialog = new BundleImportDialogViewModel(_session.Dialogs, _session.Services.Bundles, _session.Settings.BackupRoot);
        if (!_session.Dialogs.Show(dialog) || dialog.Bundle is not { } bundle)
            return;
        var options = dialog.ToOptions() with { DataDirectory = _session.Environment.Data.IsOverridden ? _session.Environment.Data.SettingsDirectory : null };
        if (_session.Services.Bundles.ImportRisks(bundle, options) is { Count: > 0 } bundleRisks)
        {
            // Things that run or send data are never taken quietly from a file: they're listed, and need their own yes.
            if (!_session.Dialogs.Confirm("This bundle sets things that run or send data",
                    "Only go on if you made this bundle or trust whoever did:\n\n" + ImportReview.Describe(bundleRisks), "I trust it, set this PC up", destructive: true))
                return;
            options = options with { AcceptImportRisks = true };
        }
        // A container or image whose restore would give it this PC's folders, network or root is asked about as it comes (v0.14.5).
        options = options with
        {
            ConfirmContainerHostAccess = (what, items) => System.Windows.Application.Current?.Dispatcher.Invoke(() => _session.Dialogs.Confirm(
                $"Give {what} this access?",
                "Restoring it would give it:\n" + string.Concat(items.Select(i => "\n  \u2022 " + i)) +
                "\n\nThis comes from the backup's note or archive, which anyone who can write the backup folder could have changed. Go ahead only if it is what you expect.",
                "Restore")) == true,
        };
        var result = await _session.Operation.RunAsync(
            new OperationSpec("Setting this PC up", "This PC wasn't set up") { MessagesOnly = true },
            (progress, ct) => _session.Services.Bundles.ApplyAsync(bundle, options, _session.Environment.CreateSchedules(), progress, ct),
            r => new OperationOutcome(r.Succeeded
                ? $"Done: {Format.Plural(r.Restored.Count(i => i.Success), "item")} brought back."
                : $"Done, with problems: {r.Restored.Count(i => i.Success)} of {r.Restored.Count} brought back.", r.Succeeded ? MessageSeverity.Success : MessageSeverity.Warning));
        if (result is { Succeeded: true, Value: { } applied })
        {
            Load();
            _copyRefresh = RefreshConfigCopyAsync();
            _session.NotifyDataChanged();
            var lines = new List<string>(applied.Steps);
            lines.AddRange(applied.Restored.Select(i => $"{(i.Success ? "✔" : "✘")} {i.Item.Kind} {i.Item.Name}: {i.Message}"));
            lines.AddRange(applied.Problems.Select(p => "✘ " + p));
            _session.Dialogs.ShowMessage("This PC is set up", string.Join("\n", lines), applied.Succeeded ? MessageSeverity.Success : MessageSeverity.Warning);
        }
    }

    private async Task<IReadOnlyList<Core.Scheduling.ScheduledBackup>> SafeSchedulesAsync()
    {
        try
        {
            return await _session.Environment.CreateSchedules().ListAsync();
        }
        catch (WbmException)
        {
            return [];
        }
    }

    /// <summary>After a save: the copy in the backup folder follows, if the setting asks for one. Problems are logged, not shown.</summary>
    private async Task RefreshConfigCopyAsync()
    {
        try
        {
            if (await ConfigBackup.RefreshCopyAsync(_session.Settings, _session.Environment.CreateSchedules(), _session.Time.GetUtcNow(), default, _session.Services.Settings.WasUnreadable) is { } problem)
                ErrorLog.Write(new WbmException(problem), "Settings copy");
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(ex, "Settings copy");
        }
    }

    private static bool IsDataProperty(string? name) => name is nameof(DataFolderText) or nameof(DataFolderNote);
}
