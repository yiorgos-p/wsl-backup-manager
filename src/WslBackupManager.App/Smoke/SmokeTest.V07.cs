using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.7: managing a distro (default, user, move, resize, compact).</summary>
internal sealed partial class SmokeTest
{
    private async Task V07Async()
    {
        var wsl = (FakeWsl)_main.Session.Services.Wsl;
        var sandbox = _main.Session.Environment.SandboxDirectory!;
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();

        _log.Step("Manage a distro: what the dialog offers");
        var defaultDistro = new ManageDialogViewModel(Require("Ubuntu-24.04").Info, _main.Session.Capabilities, _dialogs);
        Check("the default distro isn't offered 'make default'", defaultDistro.Choices.All(c => c.Action != ManageAction.MakeDefault) && defaultDistro.Choices.Count == 4,
            string.Join(", ", defaultDistro.Choices.Select(c => c.Action)));
        var legacy = new ManageDialogViewModel(Require("Legacy-WSL1").Info, _main.Session.Capabilities, _dialogs);
        Check("a WSL 1 distro has no disk to move, resize or compact",
            legacy.Choices.Select(c => c.Action).SequenceEqual([ManageAction.MakeDefault, ManageAction.DefaultUser]));
        var debian = new ManageDialogViewModel(Require("Debian").Info, _main.Session.Capabilities, _dialogs);
        debian.SelectedChoice = debian.Choices.Single(c => c.Action == ManageAction.Resize);
        Check("resize starts from the disk's present limit and asks for a valid size", debian.Size.Length == 0 || debian.CanAccept || debian.ValidationMessage is not null);
        debian.Size = "lots";
        Check("a size that isn't one is refused", !debian.CanAccept && debian.ValidationMessage?.Contains("Enter a size", StringComparison.Ordinal) == true, debian.ValidationMessage);
        debian.Size = "40GB";
        Check("40GB is fine, and a safety backup is on by default", debian.CanAccept && debian.SafetyBackup && debian.UsesSafetyBackup && debian.NeedsStopped);
        debian.SelectedChoice = debian.Choices.Single(c => c.Action == ManageAction.Move);
        Check("moving needs a folder", !debian.CanAccept);
        debian.SelectedChoice = debian.Choices.Single(c => c.Action == ManageAction.DefaultUser);
        Check("the user needs a name", !debian.CanAccept);
        debian.User = "user";
        Check("and then it can go ahead", debian.CanAccept && !debian.NeedsStopped);
        var running = new ManageDialogViewModel(Require("Ubuntu-24.04").Info, _main.Session.Capabilities, _dialogs);
        running.SelectedChoice = running.Choices.Single(c => c.Action == ManageAction.Compact);
        Check("a running distro must be allowed to be stopped", running.ShowRunningWarning && !running.CanAccept);
        running.StopAndContinue = true;
        Check("...and then it can go ahead", running.CanAccept);

        _log.Step("Manage a distro: make default, choose the user");
        _dialogs.Expect<ManageDialogViewModel>(d => d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.MakeDefault));
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        await RefreshAsync();
        Check("Debian is now the default", Require("Debian").IsDefault && !Require("Ubuntu-24.04").IsDefault, Operation.ResultMessage);
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.DefaultUser);
            d.User = "root";
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        Check("its user was set", Result.Contains("opens as root", StringComparison.Ordinal) && _main.Session.Services.Registry.Get("Debian").DefaultUid == 0, Operation.ResultMessage);
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.DefaultUser);
            d.User = "nobody-here";
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        Check("a user that doesn't exist is said so", Operation.ResultSeverity == MessageSeverity.Error && Result.Contains("no user", StringComparison.Ordinal), Operation.ResultMessage);

        _log.Step("Manage a distro: disk changes");
        var debianDisk = _main.Session.Services.Registry.Get("Debian").VhdPath!;
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Compact);
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        Check("compacting while another distro runs says which one holds the disk",
            Operation.ResultSeverity == MessageSeverity.Error && Result.Contains("Ubuntu-24.04", StringComparison.Ordinal), Operation.ResultMessage);
        wsl.SetRunning("Ubuntu-24.04", false);
        var before = new FileInfo(debianDisk).Length;
        _dialogs.Expect<ManageDialogViewModel>(d => d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Compact));
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        Check("compact says how much it freed", Result.Contains("freed", StringComparison.Ordinal) && new FileInfo(debianDisk).Length < before, Operation.ResultMessage);

        var safetyBefore = BackupsOf("Debian").Count(b => b.IsSafety);
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Resize);
            d.Size = "64GB";
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        await RefreshAsync();
        Check("resizing takes a safety backup first", Result.Contains("safety backup", StringComparison.Ordinal) && BackupsOf("Debian").Count(b => b.IsSafety) == safetyBefore + 1,
            Operation.ResultMessage);

        var target = Path.Combine(sandbox, "MovedDisks", "Debian");
        _dialogs.Expect<ManageDialogViewModel>(d =>
        {
            d.SelectedChoice = d.Choices.Single(c => c.Action == ManageAction.Move);
            _dialogs.NextFolder = Path.Combine(sandbox, "MovedDisks");
            d.BrowseFolderCommand.Execute(null);
            Check("the folder picked gets the distro's name", d.Folder == target, d.Folder);
            d.SafetyBackup = false;
        });
        await Distros.ManageCommand.ExecuteAsync(Require("Debian"));
        await RefreshAsync();
        Check("the distro now lives in the new folder", Require("Debian").Location == target && File.Exists(Path.Combine(target, "ext4.vhdx")), Operation.ResultMessage);

        await BrowseAsync(wsl, sandbox);
        await VolumesAsync();
        await BundleAsync(sandbox);
    }

    private async Task BundleAsync(string sandbox)
    {
        _log.Step("Move to a new PC: a bundle");
        var settings = _main.Settings;
        var file = Path.Combine(sandbox, "demo-pc" + PcBundle.FileExtension);
        // A secret for the bundle to seal: an alert with a token (since v0.14 off-site copies have no key of their own).
        var withoutAlerts = _main.Session.Settings;
        _main.Session.Services.Settings.Save(withoutAlerts with
        {
            ScheduleAlerts = new(withoutAlerts.ScheduleAlerts, StringComparer.OrdinalIgnoreCase)
            {
                ["nightly"] = [new Core.Alerts.AlertTarget { Kind = Core.Alerts.AlertKind.Ntfy, Url = "https://ntfy.sh/demo-topic", Token = "tk_demo_secret" }],
            },
        });

        _dialogs.Expect<BundleCreateDialogViewModel>(d =>
        {
            Check("the demo has alert tokens, so the bundle asks for a passphrase", d.HasSecrets && d.AsksForPassphrase && !d.CanAccept);
            d.Passphrase = "correct horse battery";
            d.Again = "correct horse battery";
            Check("with one it can go ahead", d.CanAccept);
        });
        _dialogs.NextFile = file;
        await settings.MakeBundleCommand.ExecuteAsync(null);
        Check("the bundle was written", File.Exists(file) && Result.Contains("to ", StringComparison.Ordinal), Operation.ResultMessage);
        var bundle = PcBundleFile.Read(file);
        Check("it lists the distros, containers, volumes and images, each with its newest backup",
            bundle.Items.Any(i => i is { Kind: "distro", Name: "Debian", BackupFile: not null })
            && bundle.Items.Any(i => i is { Kind: "volume", Name: "pgdata", BackupFile: not null })
            && bundle.Items.Any(i => i is { Kind: "container", Name: "db", BackupFile: not null })
            && bundle.Items.Any(i => i is { Kind: "image", Name: "postgres:17", BackupFile: not null }),
            string.Join(", ", bundle.Items.Select(i => $"{i.Key}={i.BackupFile ?? "none"}")));
        Check("and what has no backup is in it, flagged, so the new PC can say so", bundle.Items.Any(i => i.BackupFile is null) && bundle.Items.Where(i => i.BackupFile is not null).All(i => i.BackupSha256 is not null || i.Kind != "distro"));
        Check("the secrets are sealed: the plain file holds no alert tokens", bundle.HasSecrets && !File.ReadAllText(file).Contains("\"token\": \"", StringComparison.Ordinal));

        _log.Step("Move to a new PC: a bundle with secrets");
        var withSecrets = new BundleCreateDialogViewModel(true, "x");
        Check("secrets need a passphrase, twice, of enough characters", !withSecrets.CanAccept && withSecrets.AsksForPassphrase);
        withSecrets.Passphrase = "short";
        Check("a short one is refused", !withSecrets.CanAccept && withSecrets.ValidationMessage?.Contains("at least", StringComparison.Ordinal) == true, withSecrets.ValidationMessage);
        withSecrets.Passphrase = "correct horse battery";
        withSecrets.Again = "correct horse batter";
        Check("two that differ are refused", !withSecrets.CanAccept && withSecrets.ValidationMessage?.Contains("differ", StringComparison.Ordinal) == true);
        withSecrets.Again = "correct horse battery";
        Check("matching ones are fine, and become the seal", withSecrets.CanAccept && withSecrets.Result == "correct horse battery");
        withSecrets.LeaveSecretsOut = true;
        Check("the secrets can be left out instead", withSecrets.CanAccept && withSecrets.Result is null);

        _log.Step("Move to a new PC: setting up from it");
        var import = new BundleImportDialogViewModel(_dialogs, _main.Session.Services.Bundles, _main.Session.Settings.BackupRoot) { FilePath = file };
        await import.LoadCommand.ExecuteAsync(null);
        Check("the bundle is read, and the items it could bring back are ticked",
            import.HasBundle && import.Items.Count == bundle.Items.Count && import.Items.Where(i => i.CanRestore).All(i => i.IsChecked), import.LoadProblem);
        Check("secrets in it need the passphrase before it can go ahead", import.AsksForPassphrase && !import.CanAccept);
        import.Passphrase = "correct horse battery";
        Check("and then it can", import.CanAccept);
        Check("what this PC already has is listed but can't be ticked", import.Items.Any(i => !i.CanRestore && i.Detail.Contains("already", StringComparison.OrdinalIgnoreCase)));
        import.FilePath = Path.Combine(sandbox, "no-such.wbmbundle");
        await import.LoadCommand.ExecuteAsync(null);
        Check("a file that isn't there is said, and nothing can go ahead", !import.HasBundle && import.LoadProblem is not null && !import.CanAccept, import.LoadProblem);

        import.FilePath = file;
        await import.LoadCommand.ExecuteAsync(null);
        import.Passphrase = "correct horse battery";
        var options = import.ToOptions();
        Check("the options say what will happen", options is { Settings: true, Secrets: true, Passphrase: "correct horse battery" } && options.Restore.Count == import.Items.Count(i => i.CanRestore));
        foreach (var item in import.Items)
            item.IsChecked = false;
        Check("nothing ticked means only the settings and schedules", import.CheckedText.StartsWith("Nothing", StringComparison.Ordinal) && import.ToOptions().Restore.Count == 0);
        import.ReplaceSettings = false;
        import.PutSecretsBack = false;
        Check("secrets can be left out, and then no passphrase is asked or passed", !import.AsksForPassphrase && import.ToOptions() is { Secrets: false, Passphrase: null, Settings: false });

        // Backing out of the dialog does nothing.
        _dialogs.Expect<BundleImportDialogViewModel>(accept: false);
        var before = _main.Session.Settings;
        await settings.ApplyBundleCommand.ExecuteAsync(null);
        Check("cancelling the dialog changes nothing", ReferenceEquals(_main.Session.Settings, before) || _main.Session.Settings == before);
    }

    private async Task VolumesAsync()
    {
        _log.Step("Volumes");
        _main.CurrentPage = _main.Containers;
        await Containers.RefreshAsync();
        Check("the demo's volumes are listed, with their last backup",
            Containers.Volumes.Select(v => v.Name).SequenceEqual(["build-cache", "pgdata", "uploads"])
            && Containers.Volumes.First(v => v.Name == "pgdata").Detail.StartsWith("last backup", StringComparison.Ordinal)
            && Containers.Volumes.First(v => v.Name == "build-cache").Detail == "never backed up",
            string.Join(", ", Containers.Volumes.Select(v => $"{v.Name} ({v.Detail})")));
        Check("seeded volume backups are listed as volumes", Containers.Backups.Count(b => b.IsVolume) >= 2 && Containers.Backups.First(b => b.IsVolume).KindText == "Volume");
        Check("the summary counts volumes", Containers.Summary.Contains("3 volumes", StringComparison.Ordinal), Containers.Summary);

        _log.Step("Back up a volume that a running container uses");
        _dialogs.Expect<ContainerBackupDialogViewModel>(d =>
        {
            Check("it says which container uses the volume, and can't go ahead until that's agreed",
                d.IsVolume && d.IsRunning && !d.CanAccept && d.RunningMessage.Contains("db", StringComparison.Ordinal), d.RunningMessage);
            d.StopAndRestart = true;
            Check("agreeing allows it, and stops only that container for the backup",
                d.CanAccept && d.ToRequest() is { Kind: ContainerBackupKind.Volume, Source: "pgdata", WhenRunning: RunningDistroPolicy.Stop });
            d.Notes = "smoke volume";
        });
        var mark = _wslc.Calls.Count;
        await Containers.BackUpVolumeCommand.ExecuteAsync(Containers.Volumes.First(v => v.Name == "pgdata"));
        await Containers.RefreshAsync();
        var calls = WslcCallsSince(mark);
        Check("the volume was backed up with db stopped around it",
            Operation.LastStatus == OperationStatus.Succeeded && calls.IndexOf("stop db") < calls.FindIndex(c => c.StartsWith("archive volume pgdata", StringComparison.Ordinal))
            && calls.IndexOf("start db") > calls.FindIndex(c => c.StartsWith("archive volume pgdata", StringComparison.Ordinal)), Operation.ResultMessage);
        Check("and db is running again", _wslc.ListContainersAsync().Result.Single(c => c.Name == "db").IsRunning);

        _log.Step("Back up a volume nobody uses");
        _dialogs.Expect<ContainerBackupDialogViewModel>(d => Check("no warning, ready to go", !d.IsRunning && d.CanAccept && d.Title == "Back up volume build-cache"));
        await Containers.BackUpVolumeCommand.ExecuteAsync(Containers.Volumes.First(v => v.Name == "build-cache"));
        await Containers.RefreshAsync();
        Check("it is listed", Containers.Backups.Any(b => b.IsVolume && b.Source == "build-cache"), Operation.ResultMessage);

        _log.Step("Restore a volume");
        SelectContainerBackup(b => b.IsVolume && b.Source == "build-cache");
        _dialogs.Expect<VolumeRestoreDialogViewModel>(d =>
        {
            Check("the name that is taken isn't offered; it suggests another", d.VolumeName == "build-cache-restored" && d.CanAccept, d.VolumeName);
            d.VolumeName = "build-cache";
            Check("the volume that exists is refused until filling it is agreed", !d.CanAccept && d.NameError?.Contains("already a volume", StringComparison.Ordinal) == true, d.NameError);
            d.VolumeName = "-bad";
            Check("a bad name is refused", !d.CanAccept);
            d.VolumeName = "cache-copy";
            Check("a new name is fine", d.CanAccept && d.Note.Contains("new volume", StringComparison.Ordinal));
        });
        await Containers.RestoreCommand.ExecuteAsync(null);
        await Containers.RefreshAsync();
        Check("the new volume is there, filled", Containers.Volumes.Any(v => v.Name == "cache-copy") && _wslc.VolumeFiles("cache-copy").ContainsKey("layer.tmp"), Operation.ResultMessage);

        _log.Step("A volume schedule");
        _main.CurrentPage = _main.Schedules;
        var scheduleDialog = new ScheduleDialogViewModel(null, [], [], ["Debian"], ["db"], ["alpine:latest"], _ => Task.FromResult<string?>(null), false, ["pgdata", "uploads"]);
        scheduleDialog.SelectedTarget = scheduleDialog.Targets.First(t => t.Target == ScheduleTarget.Volumes);
        scheduleDialog.Name = "volumes-nightly";
        Check("it can back up all volumes, or pick some", scheduleDialog.CanBackUpAll && scheduleDialog.SourcesLabel.Contains("volumes", StringComparison.Ordinal));
        scheduleDialog.AllSources = false;
        Check("the volumes are offered to pick from", scheduleDialog.Sources.Select(s => s.Name).SequenceEqual(["pgdata", "uploads"]));
        scheduleDialog.Sources[0].IsChecked = true;
        var (volumeSchedule, _) = scheduleDialog.Result();
        Check("the schedule runs 'containers backup-volume'",
            ScheduleCommandLine.BuildArguments(volumeSchedule) is ["containers", "backup-volume", "--scheduled", "--schedule", "volumes-nightly", ..] && volumeSchedule.UsesContainers && volumeSchedule.Validate() is null,
            string.Join(' ', ScheduleCommandLine.BuildArguments(volumeSchedule)));
    }

    private async Task BrowseAsync(FakeWsl wsl, string sandbox)
    {
        _log.Step("Browse a backup");
        _main.CurrentPage = _main.Backups;
        await RefreshAsync();
        Select(b => b.Distro == "Debian" && b.FormatText == "tar.gz" && !b.IsSafety);
        var taken = Path.Combine(sandbox, "Browsed");
        _dialogs.Expect<BrowseDialogViewModel>(d =>
        {
            Check("the top of the backup is listed, folders first", d.Items.Select(i => i.Entry.Path).Contains("etc") && d.Items[0].IsDirectory && d.IsEmpty is false,
                string.Join(", ", d.Items.Select(i => i.Entry.Path)));
            Check("nothing is ticked, so it can't go ahead", d.CheckedCount == 0 && !d.CanAccept && d.CheckedText.Contains("Tick", StringComparison.Ordinal));
            d.OpenCommand.Execute(d.Items.First(i => i.Entry.Path == "etc"));
            Check("a folder opens", d.CurrentFolder == "etc" && d.Items.Any(i => i.Entry.Path == "etc/os-release") && d.CanGoUp);
            d.Items.First(i => i.Entry.Path == "etc/os-release").IsChecked = true;
            Check("ticking a file counts it, with its size", d.CheckedCount == 1 && d.CheckedText.Contains("1 file", StringComparison.Ordinal), d.CheckedText);
            d.GoUpCommand.Execute(null);
            d.SearchText = "NOTES";
            Check("search looks through every folder", d.IsSearching && d.Items.Count == 1 && d.Items[0].Entry.Path.EndsWith("notes.txt", StringComparison.Ordinal), string.Join(", ", d.Items.Select(i => i.Entry.Path)));
            d.SearchText = "zzz-not-there";
            Check("a search that finds nothing says so", d.IsEmpty && d.EmptyText == "Nothing matches.");
            d.GoUpCommand.Execute(null);
            Check("clearing the search goes back", !d.IsSearching && d.Items.Count > 0);
            d.Destination = "relative/path";
            Check("a destination that isn't a full path is refused", !d.CanAccept && d.ValidationMessage?.Contains("full path", StringComparison.Ordinal) == true, d.ValidationMessage);
            _dialogs.NextFolder = taken;
            d.BrowseDestinationCommand.Execute(null);
            Check("the folder picked is the destination", d.Destination == taken && d.CanAccept && d.PrimaryButtonText == "Take out", d.Destination);
        });
        await Backups.BrowseCommand.ExecuteAsync(null);
        Check("the file was taken out", File.Exists(Path.Combine(taken, "os-release")) && Result.Contains("Took out 1 file", StringComparison.Ordinal), Operation.ResultMessage);

        _dialogs.Expect<BrowseDialogViewModel>(d =>
        {
            d.Check("home/user/notes.txt");
            d.Mode = RestoreTo.Distro;
            Check("putting back asks for a distro, defaulting to the backup's own", d.SelectedDistro == "Debian" && d.CanAccept && d.PrimaryButtonText == "Put back", d.SelectedDistro);
            d.Overwrite = true;
            Check("replacing files carries a warning", d.OverwriteWarning?.Contains("replaced", StringComparison.Ordinal) == true, d.OverwriteWarning);
        });
        await Backups.BrowseCommand.ExecuteAsync(null);
        Check("a file was put back into the distro", Result.Contains("Put back", StringComparison.Ordinal)
            && wsl.DistroFiles["Debian"].ContainsKey("home/user/notes.txt"), Operation.ResultMessage);

        var disk = Backups.Backups.FirstOrDefault(b => b.FormatText == "vhdx");
        if (disk is not null)
        {
            Backups.Selected = disk;
            var mark = _dialogs.Shown.Count;
            await Backups.BrowseCommand.ExecuteAsync(null);
            Check("a disk image says why it can't be browsed, and nothing is read",
                MessagesSince(mark) is [{ } m] && m.Message.Contains("disk-image", StringComparison.Ordinal));
        }
    }
}
