using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.9: a distro's everyday life (terminal, start, stop, convert, delete) and the WSL page.</summary>
internal sealed partial class SmokeTest
{
    private async Task V09Async()
    {
        var services = _main.Session.Services;
        var shell = (RecordingShell)_main.Session.Shell;
        var sandbox = _main.Session.Environment.SandboxDirectory!;
        _fake.AddDistro("Throwaway", 2, 1000, false, false, Path.Combine(sandbox, "throwaway"), null, 4096);
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();

        _log.Step("Distros: terminal, start, stop");
        var item = Item("Throwaway");
        Distros.OpenTerminalCommand.Execute(item);
        Check("Open a terminal opens one in that distro", shell.Terminals.SequenceEqual(["Throwaway"]));
        await Distros.StartCommand.ExecuteAsync(item);
        Check("Start starts it", (await _fake.GetRunningAsync()).Contains("Throwaway") && Result.Contains("Throwaway is running", StringComparison.Ordinal), Operation.ResultMessage);
        await RefreshAsync();
        _dialogs.Expect<MessageDialogViewModel>(d => Check("Stop asks first, and says only that distro ends", d.Title == "Stop Throwaway?" && d.Message.Contains("Other distros and WSL itself keep running", StringComparison.Ordinal), d.Message), accept: false);
        await Distros.StopCommand.ExecuteAsync(Item("Throwaway"));
        Check("saying no leaves it running", (await _fake.GetRunningAsync()).Contains("Throwaway"));
        _dialogs.Expect<MessageDialogViewModel>();
        await Distros.StopCommand.ExecuteAsync(Item("Throwaway"));
        Check("saying yes stops it, and nothing else", !(await _fake.GetRunningAsync()).Contains("Throwaway") && (await _fake.GetRunningAsync()).Contains("Debian") && !_fake.Calls.Contains("shutdown"), Operation.ResultMessage);

        _log.Step("Distros: convert");
        var convert = new ConvertDialogViewModel(Require("Throwaway").Info);
        Check("the Convert dialog offers the other version, with a safety backup on", convert.TargetVersion == 1 && convert.SafetyBackup && convert.Title == "Convert Throwaway to WSL 1" && convert.Notes.Any(n => n.Contains("systemd", StringComparison.Ordinal)) && convert.CanAccept);
        var running = new ConvertDialogViewModel(Require("Debian").Info);
        Check("for a running distro it asks to stop it first", running.IsRunning && !running.CanAccept);
        running.StopAndContinue = true;
        Check("and then it can go ahead", running.CanAccept && running.ToRequest().StopIfRunning);
        // WSL lets go of a distro's disk only when no distro runs (the same as for Move and Resize).
        _fake.SetRunning("Debian", false);
        _dialogs.Expect<ConvertDialogViewModel>(d => Check("the dialog is shown for the distro", d.Heading == "Throwaway is WSL 2 now."));
        await Distros.ConvertCommand.ExecuteAsync(Item("Throwaway"));
        _fake.SetRunning("Debian", true);
        await RefreshAsync();
        Check("converting changes the version and keeps a safety backup", _main.Session.Services.Registry.Get("Throwaway").Version == 1
            && services.Catalog.ScanDistro("Throwaway").Any(b => b.Kind == BackupKind.Safety && b.FileName.Contains("pre-convert", StringComparison.Ordinal)), Operation.ResultMessage);
        Check("and says what WSL 1 can't do", Result.Contains("now WSL 1", StringComparison.Ordinal) && Result.Contains("no disk image", StringComparison.Ordinal), Operation.ResultMessage);

        _log.Step("Distros: delete");
        var debian = new DeleteDialogViewModel(Require("Debian").Info);
        Check("the Delete dialog for the default, running distro says so", debian.Notes.Any(n => n.Contains("default distro", StringComparison.Ordinal)) && debian.Notes.Any(n => n.Contains("is running", StringComparison.Ordinal))
            && debian.Notes.Any(n => n.Contains("earlier backups of it stay", StringComparison.Ordinal)));
        Check("it needs the name typed, and has the safety backup on", !debian.CanAccept && debian.SafetyBackup && debian.ConfirmPrompt == "Type Debian to confirm.");
        debian.ConfirmationText = "debian";
        Check("a different case isn't the name", !debian.CanAccept);
        debian.ConfirmationText = "Debian";
        Check("the name is", debian.CanAccept && debian.ToRequest().SafetyBackup && debian.ToRequest().StopIfRunning);
        debian.SafetyBackup = false;
        Check("without a safety backup the dialog says there's no way back", debian.NoSafetyWarning.Contains("no way back", StringComparison.Ordinal) && !debian.ToRequest().SafetyBackup);
        var before = services.Catalog.ScanDistro("Throwaway").Count;
        _dialogs.Expect<DeleteDialogViewModel>(d =>
        {
            Check("deleting asks for the name", !d.CanAccept);
            d.ConfirmationText = "Throwaway";
        });
        await Distros.DeleteCommand.ExecuteAsync(Item("Throwaway"));
        await RefreshAsync();
        Check("it is gone, with a safety backup that stays", _main.Session.Services.Registry.Find("Throwaway") is null
            && services.Catalog.ScanDistro("Throwaway").Count == before + 1 && Result.Contains("safety backup was taken first", StringComparison.Ordinal), Operation.ResultMessage);
        Check("and the history has it", services.Activity.ReadRecent(20).Any(r => r.Operation == "delete" && r.Target == "Throwaway" && r.Success));

        _log.Step("Settings → This PC: WSL itself");
        var wsl = _main.Settings.Wsl;
        _main.CurrentPage = _main.Settings;
        await wsl.RefreshAsync();
        Check("the version for new distros starts as WSL 2, with nothing to apply", wsl.NewDistrosWsl2 && wsl.CurrentDefaultVersion == 2 && !wsl.ApplyDefaultVersionCommand.CanExecute(null));
        wsl.NewDistrosWsl1 = true;
        Check("choosing the other one can be applied, and the two choices exclude each other", !wsl.NewDistrosWsl2 && wsl.ApplyDefaultVersionCommand.CanExecute(null));
        await wsl.ApplyDefaultVersionCommand.ExecuteAsync(null);
        Check("applying tells WSL", _fake.DefaultVersion == 1 && wsl.CurrentDefaultVersion == 1 && Result.Contains("WSL 1", StringComparison.Ordinal), Operation.ResultMessage);
        wsl.NewDistrosWsl2 = true;
        await wsl.ApplyDefaultVersionCommand.ExecuteAsync(null);
        Check("and back", _fake.DefaultVersion == 2);
        Check("there is no WSL page any more, nor updating or shutting WSL down", _main.Pages.All(p => p.Title != "WSL"));

        // As it was for what comes after.
        _fake.SetRunning("Debian", true);
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();
    }
}
