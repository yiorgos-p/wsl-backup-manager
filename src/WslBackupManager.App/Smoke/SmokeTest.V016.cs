using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.16: updating a distro's packages, after a safety backup; one that doesn't start afterwards is offered its way back.</summary>
internal sealed partial class SmokeTest
{
    private async Task V016Async()
    {
        var services = _main.Session.Services;
        _main.CurrentPage = _main.Distros;
        _fake.SetRunning("Debian", true);
        await RefreshAsync();

        _log.Step("Distros: update a running distro's packages");
        _dialogs.Expect<UpdateDialogViewModel>(d =>
        {
            Check("the dialog is for that distro, with a safety backup ticked", d.Title == "Update Debian's packages" && d.SafetyBackup && !d.IsBatch);
            Check("it is running, so its safety backup needs a yes to stop it", d.NeedsStop && !d.CanAccept);
            d.SafetyBackup = false;
            Check("without a safety backup, it is updated as it runs: no stop needed", !d.NeedsStop && d.CanAccept);
            d.SafetyBackup = true;
            d.StopAndContinue = true;
            Check("with the yes, it can go ahead", d.CanAccept);
        });
        await Distros.UpdateCommand.ExecuteAsync(Require("Debian"));
        Check("it is updated with apt, and the result says what changed", Result.StartsWith("Debian is up to date (apt-get: 2 upgraded", StringComparison.Ordinal), Operation.ResultMessage);
        Check("a safety backup was taken first", services.Catalog.ScanDistro("Debian").Any(b => b.Kind == BackupKind.Safety && b.FileName.Contains("pre-update", StringComparison.Ordinal)));

        _log.Step("Distros: an update after which the distro doesn't start");
        _fake.SetRunning("Throwaway", false);
        if (Item("Throwaway") is null)
            _fake.AddDistro("Throwaway", diskBytes: 1 << 20);
        await RefreshAsync();
        var answer = _fake.OnRunInDistro;
        _fake.OnRunInDistro = (distro, script) =>
        {
            if (distro == "Throwaway" && script == PackageManager.Apt.Script)
                _fake.VmFailures["Throwaway"] = "Failed to start: /sbin/init: error while loading shared libraries: libsystemd-shared.so";
            return answer?.Invoke(distro, script);
        };
        _dialogs.Expect<UpdateDialogViewModel>(d => Check("a stopped distro needs no yes to stop", !d.NeedsStop && d.CanAccept));
        _dialogs.Expect<MessageDialogViewModel>(d =>
        {
            Check("it says it doesn't start, and offers to put it back from the safety backup", d.Title == "Put Throwaway back as it was?"
                && d.Message.Contains("pre-update", StringComparison.Ordinal) && d.IsDestructive, d.Message);
            _fake.VmFailures.Remove("Throwaway"); // the backup from before the update starts
        });
        await Distros.UpdateCommand.ExecuteAsync(Require("Throwaway"));
        Check("put back from the safety backup", Result == "Throwaway is back as it was before the update."
            && _fake.Calls.Any(c => c.StartsWith("import Throwaway", StringComparison.Ordinal) || c.StartsWith("import-in-place Throwaway", StringComparison.Ordinal)), Operation.ResultMessage);
        _fake.OnRunInDistro = answer;

        _log.Step("Distros: update all");
        _dialogs.Expect<UpdateDialogViewModel>(d =>
        {
            Check("every distro that can be is listed, one after the other", d.IsBatch && d.Heading.Contains("Debian", StringComparison.Ordinal));
            Check("another app's distro is left out, and says why", d.LeftOut.Any(l => l.Contains("Docker Desktop", StringComparison.Ordinal)), string.Join(" | ", d.LeftOut));
        }, accept: false);
        await Distros.UpdateAllCommand.ExecuteAsync(null);
        Check("cancelled, nothing is updated", !_fake.Calls.Skip(Math.Max(0, _fake.Calls.Count - 3)).Any(c => c.Contains("apt-get update", StringComparison.Ordinal)));

        _fake.SetRunning("Debian", true);
        await RefreshAsync();
    }
}
