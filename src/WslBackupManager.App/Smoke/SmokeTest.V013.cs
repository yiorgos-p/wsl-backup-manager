using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Attention;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.13: rescue. A distro that won't start is diagnosed from a failed Start, and from Needs attention, and fixed.</summary>
internal sealed partial class SmokeTest
{
    private async Task V013Async()
    {
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();
        var shell = (RecordingShell)_main.Session.Shell;

        _log.Step("Distros: a distro whose user's shell is gone doesn't start; Diagnose says why");
        _fake.PasswdOf["Debian-work"] = [(0, "root", "/bin/sh"), (1000, "user", "/bin/zsh")];
        _fake.MissingInside["Debian-work"] = ["/bin/zsh"];
        _fake.SetRunning("Debian-work", false);
        _fake.SetDefaultUid(_fake.Get("Debian-work").Id, 1000);
        // Start starts it as it opens, so it fails, and offers Diagnose.
        _dialogs.Expect<MessageDialogViewModel>(d => Check("Start fails, with WSL's words, and offers Diagnose", d.Title == "Debian-work didn't start"
            && d.Message.Contains("execvpe(/bin/zsh) failed", StringComparison.Ordinal), d.Message));
        _dialogs.Expect<RescueDialogViewModel>(d =>
        {
            Check("it says what is wrong, in WSL's words too", d.Headline == "Debian-work can't start as its default user: a shell is missing."
                && d.WslMessage?.Contains("execvpe(/bin/zsh) failed", StringComparison.Ordinal) == true && d.Severity == MessageSeverity.Error, d.Headline);
            Check("the finding names the user and the shell", d.Findings.Any(f => f.Title == "user's shell, /bin/zsh, isn't there"));
            var root = d.Fixes.Single(f => f.Fix.Kind == RescueFixKind.OpenAsRoot);
            Check("root as the default user is offered, first, and chosen", root.Recommended && root.IsSelected && d.PrimaryButtonText == "Fix it");
            Check("it changes nothing inside, so no copy is offered", !d.OffersCopy);
            Check("a root terminal is offered too", d.Fixes.Any(f => f.Fix.Kind == RescueFixKind.RootTerminal));
        });
        await Distros.StartCommand.ExecuteAsync(Require("Debian-work"));
        Check("it opens as root now, and starts", _fake.Get("Debian-work").DefaultUid == 0
            && Operation.ResultMessage?.Contains("Debian-work starts now.", StringComparison.Ordinal) == true, Operation.ResultMessage);

        _log.Step("Distros: a root terminal, from Diagnose");
        _dialogs.Expect<RescueDialogViewModel>(d =>
        {
            Check("nothing stops it starting now", d.Diagnosis.Starts, d.Headline);
            d.Fixes.Single(f => f.Fix.Kind == RescueFixKind.RootTerminal).IsSelected = true;
            Check("the button says what it does", d.PrimaryButtonText == "Open terminal");
        });
        await Distros.DiagnoseCommand.ExecuteAsync(Require("Debian-work"));
        Check("a terminal opens as root, past the login", shell.Terminals.LastOrDefault() == "Debian-work as root, /bin/sh", shell.Terminals.LastOrDefault());
        _fake.MissingInside.Remove("Debian-work");
        _fake.PasswdOf.Remove("Debian-work");

        _log.Step("Distros: a disk file moved away needs attention, and is pointed at");
        var vhd = Require("Debian-work").Info.Registration.VhdPath!;
        var moved = Path.Combine(_main.Session.Environment.SandboxDirectory!, "moved-disk", "ext4.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(vhd, moved);
        await Distros.RefreshAttentionAsync();
        var missing = Distros.Attention.FirstOrDefault(a => a.Item.Kind == AttentionKind.DiskMissing);
        Check("it is among the most urgent, with Diagnose", missing is { HasAction: true, ActionText: "Diagnose…", Severity: MessageSeverity.Error } && missing.Item.Rank == 0, missing?.Item.Title);
        // The demo's disks are blank: make this one a (tiny) VHDX, which is what is checked, of 256 GB.
        File.WriteAllBytes(moved, Core.Fakes.FakeWsl.BuildVhdx(256L << 30));
        _dialogs.NextFile = moved;
        _dialogs.Expect<RescueDialogViewModel>(d =>
        {
            Check("the disk file isn't there, and nothing was started", d.Diagnosis.Problem == StartProblem.DiskMissing && d.WslMessage is null, d.Headline);
            Check("pointing at it is chosen, and needs the file", d.NeedsDisk && !d.CanAccept, d.ValidationMessage);
            d.ChooseDiskCommand.Execute(null);
            Check("once chosen, it can go ahead", d.DiskPath == moved && d.CanAccept, d.ValidationMessage);
        });
        await Distros.AttentionActionCommand.ExecuteAsync(missing);
        Check("it uses the disk where it is now, and starts", string.Equals(_fake.Get("Debian-work").VhdPath, moved, StringComparison.OrdinalIgnoreCase)
            && Operation.ResultMessage?.Contains("starts now", StringComparison.Ordinal) == true, Operation.ResultMessage);
        Check("and it doesn't need attention any more", Distros.Attention.All(a => a.Item.Kind != AttentionKind.DiskMissing), string.Join(" | ", Distros.Attention.Select(a => a.Item.Title)));

        _log.Step("Distros: Start fails on a damaged disk, offers Diagnose, and WSL repairs it");
        _fake.DamagedDisks.Add("Debian-work");
        _fake.SetRunning("Debian-work", false);
        _dialogs.Expect<MessageDialogViewModel>(d => Check("the failed start offers Diagnose, with WSL's words", d.Title == "Debian-work didn't start"
            && d.Message.Contains("WSL_E_DISK_CORRUPTED", StringComparison.Ordinal), d.Message));
        _dialogs.Expect<RescueDialogViewModel>(d =>
        {
            var repair = d.Fixes.Single(f => f.Fix.Kind == RescueFixKind.RepairFileSystem);
            Check("the repair is offered first, and chosen", repair.Recommended && repair.IsSelected, d.Headline);
            Check("a copy of the disk is offered, on", d.OffersCopy && d.SafetyCopy);
        });
        await Distros.StartCommand.ExecuteAsync(Require("Debian-work"));
        Check("WSL repaired it after a copy, and it starts", Operation.ResultMessage?.Contains("repaired 2 problems", StringComparison.Ordinal) == true
            && Operation.ResultMessage.Contains("A copy of the disk was made first", StringComparison.Ordinal), Operation.ResultMessage);

        _log.Step("Distros: a healthy distro, diagnosed");
        _dialogs.Expect<RescueDialogViewModel>(d =>
            Check("it says so, and nothing is chosen", d.Diagnosis.IsHealthy && d.Selected is null && d.PrimaryButtonText == "Close" && d.Severity == MessageSeverity.Success, d.Headline));
        await Distros.DiagnoseCommand.ExecuteAsync(Require("Ubuntu-24.04"));

        // Debian again, as the snapshots that follow expect (its backups follow it back).
        await _main.Session.Services.Rename.RenameAsync(new RenameRequest { Distro = "Debian-work", NewName = "Debian", StopIfRunning = true });
        await RefreshAsync();
    }
}
