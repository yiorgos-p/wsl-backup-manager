using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.10: installing distros, protected from day one; Recently deleted; files and VS Code; other apps' distros; WSL Settings.</summary>
internal sealed partial class SmokeTest
{
    private async Task V010Async()
    {
        var services = _main.Session.Services;
        var shell = (RecordingShell)_main.Session.Shell;
        var sandbox = _main.Session.Environment.SandboxDirectory!;
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();

        _log.Step("Distros: install from WSL's list");
        var schedules = _main.Session.Environment.CreateSchedules();
        await schedules.CreateAsync(new BackupSchedule { Name = "every-distro", Trigger = ScheduleTrigger.Daily(new TimeOnly(2, 0)), Target = ScheduleTarget.Distros });
        _dialogs.Expect<InstallDialogViewModel>(d =>
        {
            Check("the dialog shows WSL's list, with Ubuntu chosen", d.Distros.Count >= 5 && d.FromList && d.SelectedDistro?.Name == "Ubuntu" && !d.HasListProblem);
            d.Search = "deb";
            Check("the search narrows the list", d.ShownDistros.Count == 1 && d.ShownDistros[0].Name == "Debian", string.Join(", ", d.ShownDistros.Select(x => x.Name)));
            d.SelectedDistro = d.ShownDistros[0];
            Check("the name follows the choice, and a taken one gets a number", d.Name.StartsWith("Debian-", StringComparison.Ordinal), d.Name);
            d.Name = "Debian";
            Check("a taken name is refused as it is typed", !d.CanAccept && d.ValidationMessage == "There's already a distro named Debian.", d.ValidationMessage);
            d.Name = "Work";
            Check("a free name can go ahead, into the install folder", d.CanAccept && d.InstallDirectory == Path.Combine(_main.Session.Settings.InstallRoot, "Work"), d.InstallDirectory);
            d.LimitDisk = true;
            d.DiskSize = "lots";
            Check("a disk size has to be one", !d.CanAccept && d.ValidationMessage?.Contains("such as 40GB", StringComparison.Ordinal) == true, d.ValidationMessage);
            d.DiskSize = "64GB";
            Check("the dialog says the schedule for every distro backs it up, and offers nothing to join", d.IsCovered && !d.CanJoinSchedule
                && d.ProtectionNote.Contains("every-distro", StringComparison.Ordinal), d.ProtectionNote);
        });
        await Distros.InstallCommand.ExecuteAsync(null);
        await RefreshAsync();
        var work = Require("Work");
        Check("it is installed, never opened, with its setup still to come", work.SetupPending && work.OsText == "Debian 13"
            && _fake.Calls.Any(c => c.StartsWith("install Debian --name Work", StringComparison.Ordinal) && c.Contains("--vhd-size 65536MB", StringComparison.Ordinal)), Operation.ResultMessage);
        Check("and the result says the schedule for every distro backs it up", Result.Contains("The schedule every-distro backs it up", StringComparison.Ordinal), Operation.ResultMessage);
        Distros.FinishSetupCommand.Execute(work);
        Check("Finish setup opens a terminal in it", shell.Terminals.LastOrDefault() == "Work");
        _fake.CompleteSetup("Work");
        await RefreshAsync();
        Check("once its setup is done, the row stops asking for it", !Require("Work").SetupPending);
        await schedules.RemoveAsync("every-distro");

        _log.Step("Distros: install from a file");
        var archive = Path.Combine(sandbox, "tiny-rootfs.tar.gz");
        File.WriteAllBytes(archive, [1, 2, 3]);
        _dialogs.NextFile = archive;
        _dialogs.Expect<InstallDialogViewModel>(d =>
        {
            d.BrowseFileCommand.Execute(null);
            Check("choosing a file switches to it, and names the distro after it", d.FromFile && d.FilePath == archive && d.Name == "tiny-rootfs", d.Name);
            Check("with no schedule at all, it says nothing backs it up yet", !d.IsCovered && !d.CanJoinSchedule && d.ProtectionNote.StartsWith("No schedule", StringComparison.Ordinal), d.ProtectionNote);
        });
        await Distros.InstallCommand.ExecuteAsync(null);
        await RefreshAsync();
        Check("it is installed from the file, and nothing backs it up yet (it says so)", Item("tiny-rootfs") is not null
            && _fake.Calls.Any(c => c.StartsWith($"install --from-file {archive} --name tiny-rootfs", StringComparison.Ordinal))
            && Result.Contains("No schedule backs it up yet", StringComparison.Ordinal), Operation.ResultMessage);

        _log.Step("Distros: install, and join a schedule (v0.15)");
        await schedules.CreateAsync(new BackupSchedule { Name = "mine", Trigger = ScheduleTrigger.Daily(new TimeOnly(2, 0)), Sources = ["Debian"] });
        _dialogs.NextFile = archive;
        _dialogs.Expect<InstallDialogViewModel>(d =>
        {
            d.BrowseFileCommand.Execute(null);
            d.Name = "Joined";
            Check("a schedule that lists its distros is offered", d.CanJoinSchedule && d.JoinableSchedules.SequenceEqual(["mine"]) && d.ScheduleToJoin == "mine" && d.ScheduleToAddTo is null);
            d.JoinSchedule = true;
            Check("ticked, the new distro will be added to it", d.ScheduleToAddTo == "mine" && d.ProtectionNote.Contains("added to that schedule", StringComparison.Ordinal), d.ProtectionNote);
        });
        await Distros.InstallCommand.ExecuteAsync(null);
        await RefreshAsync();
        Check("installed, it is in the schedule's list, and the result says so", Item("Joined") is not null
            && (await schedules.FindAsync("mine"))?.Schedule?.Sources.SequenceEqual(["Debian", "Joined"]) == true
            && Result.Contains("The schedule mine backs it up", StringComparison.Ordinal), Operation.ResultMessage);
        await schedules.RemoveAsync("mine");

        _log.Step("Distros: its files, VS Code, another app's distro");
        Distros.OpenFilesCommand.Execute(Require("Debian"));
        Distros.OpenVsCodeCommand.Execute(Require("Debian"));
        Check("its files open in Explorer, and VS Code in it", shell.Opened.Contains("files Debian") && shell.Opened.Contains("code Debian") && Distros.HasVsCode);
        var docker = Require("docker-desktop");
        Check("Docker Desktop's distro says Docker Desktop manages it", docker.ManagedBy == "Docker Desktop" && docker.IsManagedByAnotherApp);
        var deleteDocker = new DeleteDialogViewModel(docker.Info) { ConfirmationText = "docker-desktop" };
        Check("deleting it needs 'Delete it anyway' as well as the name", deleteDocker.IsManagedByAnotherApp && !deleteDocker.CanAccept);
        deleteDocker.DeleteManagedAnyway = true;
        Check("and then asks for exactly that", deleteDocker.CanAccept && deleteDocker.ToRequest().EvenIfToolOwned);

        _log.Step("Distros: recently deleted");
        // v0.9's part deleted Throwaway after a safety backup.
        Check("the distro deleted earlier is under Recently deleted", Distros.HasDeleted && Distros.Deleted.Any(d => d.Name == "Throwaway"),
            string.Join(", ", Distros.Deleted.Select(d => d.Name)));
        var throwaway = Distros.Deleted.First(d => d.Name == "Throwaway");
        Check("its row says when, and what it was", throwaway.DeletedText.StartsWith("Deleted ", StringComparison.Ordinal) && throwaway.Detail.Contains("safety backup", StringComparison.Ordinal), throwaway.Detail);
        _dialogs.Expect<MessageDialogViewModel>(d => Check("Bring back asks first, saying from what and to where", d.Title == "Bring Throwaway back?" && d.Message.Contains("safety backup", StringComparison.Ordinal), d.Message), accept: false);
        await Distros.BringBackCommand.ExecuteAsync(throwaway);
        Check("saying no brings nothing back", Item("Throwaway") is null);
        _dialogs.Expect<MessageDialogViewModel>();
        await Distros.BringBackCommand.ExecuteAsync(throwaway);
        await RefreshAsync();
        Check("saying yes brings it back, and it leaves the list", Item("Throwaway") is not null && Distros.Deleted.All(d => d.Name != "Throwaway"), Operation.ResultMessage);
        _dialogs.Expect<DeleteDialogViewModel>(d => d.ConfirmationText = "Throwaway");
        await Distros.DeleteCommand.ExecuteAsync(Require("Throwaway"));
        await RefreshAsync();
        Check("deleted again, it is listed again, and the result says where", Distros.Deleted.Any(d => d.Name == "Throwaway") && Result.Contains("Recently deleted", StringComparison.Ordinal), Operation.ResultMessage);
        _dialogs.Expect<MessageDialogViewModel>(d => Check("Remove for good asks first, as the destructive kind", d.Title == "Remove Throwaway for good?" && d.IsDestructive));
        await Distros.ForgetDeletedCommand.ExecuteAsync(Distros.Deleted.First(d => d.Name == "Throwaway"));
        await RefreshAsync();
        Check("removed for good: its safety backups are gone, and so is the row", Distros.Deleted.All(d => d.Name != "Throwaway")
            && !services.Catalog.ScanDistro("Throwaway").Any(DeletedDistros.IsPreDelete), Operation.ResultMessage);

        _log.Step("Settings → This PC: WSL Settings");
        _main.Settings.Wsl.OpenWslSettingsCommand.Execute(null);
        Check("Open WSL Settings opens Microsoft's app", shell.Opened.Contains("wsl settings") && _main.Settings.Wsl.HasWslSettings);

        // As it was for what comes after.
        _fake.SetRunning("Debian", true);
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();
    }
}
