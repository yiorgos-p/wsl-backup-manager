using WslBackupManager.App.ViewModels.Dialogs;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.12: renaming a distro (its backups follow), and its wsl.conf as settings.</summary>
internal sealed partial class SmokeTest
{
    private async Task V012Async()
    {
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();

        _log.Step("Distros: another app's distro can't be renamed, and says why");
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Rename);
            Check("the reason is shown, and nothing can go ahead", !d.IsRename && !d.CanAccept && d.Description.Contains("Docker Desktop", StringComparison.Ordinal), d.Description);
        }, accept: false);
        await Distros.ManageCommand.ExecuteAsync(Require("docker-desktop"));

        _log.Step("Distros: rename Debian");
        var before = BackupsOf("Debian").Count;
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Rename);
            Check("rename is offered, with its name to change", d.IsRename && d.NewName == "Debian" && !d.CanAccept);
            d.StopAndContinue = true;
            d.NewName = "AlmaLinux-10";
            Check("a taken name is refused", !d.CanAccept && d.ValidationMessage?.Contains("already a distro", StringComparison.Ordinal) == true, d.ValidationMessage);
            d.NewName = "Debian Work";
            Check("an invalid one is refused", !d.CanAccept, d.ValidationMessage);
            d.NewName = "Debian-work";
            Check("a free one goes ahead", d.CanAccept, d.ValidationMessage);
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        await RefreshAsync();
        Check("it is renamed", Item("Debian-work") is not null && Item("Debian") is null, Operation.ResultMessage);
        Check("all its backups follow it", before > 0 && BackupsOf("Debian-work").Count == before && BackupsOf("Debian").Count == 0
            && Result.Contains("backup", StringComparison.Ordinal), $"{before} before, {BackupsOf("Debian-work").Count} now: {Operation.ResultMessage}");

        _log.Step("Distros: its wsl.conf");
        _fake.SetWslConf("Debian-work", "# mine\n[boot]\nsystemd=true\n[custom]\nkeep = me\n");
        _dialogs.Expect<WslConfDialogViewModel>(d =>
        {
            var systemd = d.Rows.Single(r => r.Name == "boot.systemd");
            var hostname = d.Rows.Single(r => r.Name == "network.hostname");
            Check("its settings are shown", systemd.Choice == "true" && hostname.Text == "" && d.HasFile);
            Check("nothing changed, nothing to save", !d.CanAccept);
            hostname.Text = "not valid!";
            Check("a bad host name is refused", !d.CanAccept && d.ValidationMessage?.Contains("host name", StringComparison.Ordinal) == true, d.ValidationMessage);
            hostname.Text = "work";
            systemd.Choice = systemd.DefaultOption;
            Check("changes can be saved", d.CanAccept && d.Changes.Count == 2, d.ValidationMessage);
        });
        await Distros.EditWslConfCommand.ExecuteAsync(Require("Debian-work"));
        var file = _fake.WslConfOf("Debian-work") ?? "";
        Check("the file changed, the rest kept", file.Contains("hostname = work", StringComparison.Ordinal) && !file.Contains("systemd", StringComparison.Ordinal)
            && file.Contains("# mine", StringComparison.Ordinal) && file.Contains("keep = me", StringComparison.Ordinal), file);
        Check("the old file was kept", Result.Contains("/etc/wsl.conf.wbm-", StringComparison.Ordinal), Operation.ResultMessage);
    }
}
