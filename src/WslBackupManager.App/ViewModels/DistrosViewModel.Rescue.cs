using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

/// <summary>v0.13: Diagnose a distro that won't start, and the fix chosen in its dialog.</summary>
public sealed partial class DistrosViewModel
{
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task DiagnoseAsync(DistroItemViewModel? item) => item is null ? Task.CompletedTask : DiagnoseByNameAsync(item.Name);

    internal async Task DiagnoseByNameAsync(string name)
    {
        var run = await _session.Operation.RunAsync(
            new OperationSpec($"Diagnosing {name}", $"Couldn't diagnose {name}") { MessagesOnly = true },
            (_, ct) => _session.Services.Rescue.DiagnoseAsync(name, ct),
            d => new OperationOutcome(d.Summary, d.IsHealthy ? MessageSeverity.Success : d.Starts ? MessageSeverity.Warning : MessageSeverity.Error));
        if (run is not { Succeeded: true, Value: { } diagnosis })
            return;

        var dialog = new RescueDialogViewModel(diagnosis, _session.Dialogs);
        if (!_session.Dialogs.Show(dialog) || dialog.Selected is not { } chosen)
        {
            await RefreshAsync();
            return;
        }
        switch (chosen.Fix.Kind)
        {
            case RescueFixKind.RootTerminal:
                if (!_session.Shell.OpenRootTerminal(name, diagnosis.RootShell ?? ["/bin/sh"]))
                    _session.Dialogs.ShowMessage("Couldn't open a terminal",
                        $"Windows couldn't start one. Open it yourself with: wsl -d {name} -u root --exec {string.Join(' ', diagnosis.RootShell ?? ["/bin/sh"])}", MessageSeverity.Warning);
                break;
            case RescueFixKind.RestoreBackup when diagnosis.NewestBackup is { } backup:
                var restore = new RestoreDialogViewModel(backup, _session.DistroNames(), _session.Settings, _session.Dialogs);
                if (!_session.Dialogs.Show(restore))
                    break;
                var restoreRequest = restore.ToRequest();
                await _session.Operation.RunAsync(
                    new OperationSpec($"Restoring {name} as {restoreRequest.DistroName}", $"Couldn't restore {backup.FileName}"),
                    (progress, ct) => _session.Services.Restore.RestoreAsNewAsync(restoreRequest, progress, ct),
                    distro => new OperationOutcome($"Restored {name} as a new distro, {distro.Name}."));
                break;
            default:
                if (dialog.ToRequest() is not { } request)
                    break;
                await _session.Operation.RunAsync(
                    new OperationSpec($"Fixing {name}", $"Couldn't fix {name}"),
                    (progress, ct) => _session.Services.Rescue.FixAsync(request, progress, ct),
                    result => new OperationOutcome(
                        result.Message
                            + (result.SafetyCopy is { } copy ? $" A copy of the disk was made first ({copy.FileName})." : "")
                            + (result.Warning is { } warning ? " " + warning : ""),
                        result.StartsNow == false ? MessageSeverity.Warning : MessageSeverity.Success));
                break;
        }
        await RefreshAsync();
    }

    /// <summary>After a start failed: offer Diagnose, which says why.</summary>
    private async Task OfferDiagnoseAsync(Exception? error)
    {
        if (error is not DistroWontStartException wontStart)
            return;
        if (_session.Dialogs.Confirm($"{wontStart.DistroName} didn't start",
                $"WSL said: {wontStart.WslMessage}\n\nDiagnose looks at why, and says what can be done. It changes nothing by itself.", "Diagnose"))
            await DiagnoseByNameAsync(wontStart.DistroName);
    }
}
