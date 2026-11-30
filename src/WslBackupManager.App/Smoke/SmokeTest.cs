using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>
/// <c>--demo --smoke</c>: drives the real view models through the main flows against FakeWsl, with dialogs
/// answered by a script, and exits 0 when everything behaved. <c>--snapshots dir</c> also renders every page
/// and dialog to PNG in light and dark mode. Never touches the real system (smoke always implies demo).
/// </summary>
internal sealed partial class SmokeTest
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(300);

    private readonly MainViewModel _main;
    private readonly FakeWsl _fake;
    private readonly FakeWslc _wslc;
    private readonly ScriptedDialogService _dialogs;
    private readonly SmokeLog _log;

    private SmokeTest(MainViewModel main, FakeWsl fake, FakeWslc wslc, ScriptedDialogService dialogs, SmokeLog log)
    {
        _main = main;
        _fake = fake;
        _wslc = wslc;
        _dialogs = dialogs;
        _log = log;
    }

    public static async Task<int> RunAsync(AppOptions options)
    {
        var environment = await DemoData.CreateEnvironmentAsync(Delay);
        ErrorLog.FilePath = environment.ErrorLogPath;
        var log = new SmokeLog(Path.Combine(environment.SandboxDirectory!, "smoke.log"));
        log.Line($"Smoke test in {environment.SandboxDirectory}");

        var dialogs = new ScriptedDialogService(log);
        var main = new MainViewModel(new AppSession(environment, dialogs, new RecordingShell(log)));
        var test = new SmokeTest(main, environment.Fake!, environment.FakeWslc!, dialogs, log);
        try
        {
            await test.RunStepsAsync();
        }
        catch (Exception ex)
        {
            log.Fail("unhandled exception", ex.ToString());
        }

        if (options.SnapshotDirectory is { } directory)
        {
            try
            {
                await Snapshots.CaptureAsync(main, environment, dialogs, Path.GetFullPath(directory), log);
            }
            catch (Exception ex)
            {
                log.Fail("snapshots", ex.ToString());
            }
        }

        log.Line(log.Failures == 0
            ? $"SMOKE PASSED: {log.Checks} checks"
            : $"SMOKE FAILED: {log.Failures} of {log.Checks} checks failed");
        return log.Failures == 0 ? 0 : 1;
    }

    private DistrosViewModel Distros => _main.Distros;
    private BackupsViewModel Backups => _main.Backups;
    private OperationViewModel Operation => _main.Operation;

    /// <summary>The last operation's result line, or "" when there is none.</summary>
    private string Result => Operation.ResultMessage ?? "";

    private DistroItemViewModel? Item(string name) =>
        Distros.Distros.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    private DistroItemViewModel Require(string name) => Item(name) ?? throw new InvalidOperationException($"No distro card for {name}.");

    private bool Check(string what, bool ok, string? detail = null) => _log.Check(what, ok, detail);

    /// <summary>The row under a distro's name (disk size, last backup, location), at three card widths.</summary>
    private void CheckCardRow()
    {
        var tail = new System.Windows.Controls.Border { MinWidth = 110, Height = 30 };
        var row = new Views.Controls.RowWithTailPanel
        {
            Children = { new System.Windows.Controls.Border { Width = 110, Height = 30 }, new System.Windows.Controls.Border { Width = 150, Height = 30 }, tail },
        };
        void LayOut(double width)
        {
            row.Measure(new System.Windows.Size(width, double.PositiveInfinity));
            row.Arrange(new System.Windows.Rect(0, 0, width, row.DesiredSize.Height));
        }
        double TailTop() => System.Windows.Media.VisualTreeHelper.GetOffset(tail).Y;

        LayOut(600);
        Check("a distro's Location takes the rest of the row when there's room", row.Rows == 1 && tail.RenderSize.Width == 340 && TailTop() == 0,
            $"{row.Rows} rows, {tail.RenderSize.Width} wide, at {TailTop()}");
        LayOut(300);
        Check("and a row of its own when there isn't (its heading never breaks in two)", row.Rows == 2 && tail.RenderSize.Width == 300 && TailTop() == 38,
            $"{row.Rows} rows, {tail.RenderSize.Width} wide, at {TailTop()}");
        LayOut(200);
        Check("and in a card narrower still nothing is cut off", row.Rows == 3 && row.DesiredSize.Height == 106 && tail.RenderSize.Width == 200,
            $"{row.Rows} rows, {row.DesiredSize.Height} high, {tail.RenderSize.Width} wide");
    }

    private async Task RefreshAsync()
    {
        await Distros.RefreshAsync();
        await Backups.RefreshAsync();
    }

    private IReadOnlyList<BackupItemViewModel> BackupsOf(string distro) =>
        _main.Session.Services.Catalog.ScanDistro(distro).Select(e => new BackupItemViewModel(e, DateTimeOffset.UtcNow)).ToList();

    private void Select(Func<BackupItemViewModel, bool> predicate)
    {
        Backups.SelectedDistro = BackupsViewModel.AllDistros;
        Backups.Selected = Backups.Backups.FirstOrDefault(predicate) ?? throw new InvalidOperationException("No matching backup to select.");
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 15000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Timed out waiting for the app.");
            await Task.Delay(25);
        }
    }

    private List<MessageDialogViewModel> MessagesSince(int mark) => _dialogs.Shown.Skip(mark).OfType<MessageDialogViewModel>().ToList();

    private async Task RunStepsAsync()
    {
        _log.Step("Startup");
        await _main.InitializeAsync();
        await RefreshAsync();
        Check("lists the five demo distros", Distros.Distros.Count == 5, $"{Distros.Distros.Count}");
        Check("status bar shows the WSL version", _main.WslStatus.Contains("3.0.3", StringComparison.Ordinal), _main.WslStatus);
        Check("no WSL problem reported", Distros.WslProblem is null && Distros.LoadError is null);
        Check("Ubuntu shows as running and default", Require("Ubuntu-24.04") is { IsRunning: true, IsDefault: true });
        Check("AlmaLinux is flagged as Store-installed", Require("AlmaLinux-10").IsStoreInstalled);
        Check("the WSL 1 distro has no disk size", Require("Legacy-WSL1").DiskText.Contains("WSL 1", StringComparison.Ordinal));
        CheckCardRow();
        Check("last-backup age comes from the catalog",
            Require("Debian").LastBackup is not null && Require("Legacy-WSL1").LastBackupText == "Never backed up");
        Check("Backups page lists the seeded backups", Backups.Backups.Count >= 14, $"{Backups.Backups.Count}");
        Check("a damaged sidecar is flagged", Backups.Backups.Any(b => b.HasMetadataError));
        Check("a hand-copied file without a sidecar is listed", Backups.Backups.Any(b => b.HasNoMetadata && b.Distro == "Debian"));
        Check("safety snapshots are labelled", Backups.Backups.Any(b => b.KindText == "Safety"));

        _log.Step("v0.14: the advanced options are hidden until switched on");
        var everyday = new BackupDialogViewModel(Require("Debian").Info, _main.Session.Capabilities, _main.Session.Settings, _dialogs);
        Check("a backup offers tar.gz and VHDX, not plain tar or tar.xz", !_main.Session.Advanced
            && everyday.Formats.Select(f => f.Format).SequenceEqual([BackupFormat.TarGz, BackupFormat.Vhd]), string.Join(", ", everyday.Formats.Select(f => f.Format)));
        var schedule = new ScheduleDialogViewModel(null, [], [], ["Debian"], [], [], _ => Task.FromResult<string?>(null), false, null, showContainers: false, advanced: false);
        Check("a schedule offers distros only, no restore test, and no running while signed out",
            schedule.Targets.Select(t => t.Target).SequenceEqual([Core.Scheduling.ScheduleTarget.Distros]) && !schedule.ShowRunWhenLoggedOff
            && schedule.Formats.All(f => f.Format is null or BackupFormat.TarGz or BackupFormat.Vhd));
        var plainOptions = new DistroOptionsDialogViewModel("Debian", new DistroOptions(), BackupMethod.Export, null, null, advanced: false);
        Check("a distro's Backup settings leave out increments and commands", !plainOptions.ShowIncrements && !plainOptions.ShowCommands);
        var withCommand = new DistroOptionsDialogViewModel("Debian", new DistroOptions { PreCommand = "sync" }, BackupMethod.Export, null, null, advanced: false);
        Check("but a command already set is shown", withCommand.ShowCommands);
        Check("Settings leaves out incremental backups", !_main.Settings.ShowIncrements);
        _main.Session.Services.Settings.Save(_main.Session.Settings with { Advanced = true });
        _main.Settings.Load();
        Check("switched on, they're all there (the rest of this test uses them)", _main.Settings.ShowIncrements
            && new BackupDialogViewModel(Require("Debian").Info, _main.Session.Capabilities, _main.Session.Settings, _dialogs).Formats.Count == 4);

        _log.Step("Back up a stopped distro");
        var debianBefore = BackupsOf("Debian").Count;
        _dialogs.Expect<BackupDialogViewModel>(d =>
        {
            Check("format defaults to the settings default (tar.gz)", d.SelectedFormat.Format == BackupFormat.TarGz);
            Check("VHD is offered for a WSL 2 distro", d.Formats.Any(f => f.Format == BackupFormat.Vhd && f.IsEnabled));
            Check("stopped distro doesn't need confirmation", d.CanAccept && !d.IsRunning);
            d.Notes = "  smoke test  ";
        });
        var backup = Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        await WaitUntil(() => Operation.IsRunning);
        Check("while running, other operations are disabled",
            !Distros.BackupCommand.CanExecute(Item("AlmaLinux-10")) && !Distros.BackupAllCommand.CanExecute(null)
            && !Distros.CloneCommand.CanExecute(Item("Debian")) && !Backups.CleanUpCommand.CanExecute(null) && !_main.Settings.SaveCommand.CanExecute(null)
            // This replaces the settings under the running operation.
            && !_main.Settings.ApplyBundleCommand.CanExecute(null));
        Check("Cancel is available", Operation.CanCancel);
        await backup;
        await RefreshAsync();
        Check("backup succeeded", Operation.LastStatus == OperationStatus.Succeeded, Operation.ResultMessage);
        Check("actions are enabled again", Distros.BackupCommand.CanExecute(Item("AlmaLinux-10")));
        var newest = BackupsOf("Debian").FirstOrDefault();
        Check("a new Debian backup exists with trimmed notes", BackupsOf("Debian").Count == debianBefore + 1 && newest?.Notes == "smoke test", newest?.Notes);
        Check("Distros page shows it as the last backup", Require("Debian").LastBackupText == "just now", Require("Debian").LastBackupText);

        _log.Step("WSL 1: no disk-image backups");
        _dialogs.Expect<BackupDialogViewModel>(d =>
            Check("VHD is disabled for WSL 1", d.Formats.Single(f => f.Format == BackupFormat.Vhd) is { IsEnabled: false, Note: not null }), accept: false);
        await Distros.BackupCommand.ExecuteAsync(Require("Legacy-WSL1"));

        _log.Step("Back up a running distro");
        _dialogs.Expect<BackupDialogViewModel>(d =>
        {
            Check("running distro can't be backed up until confirmed", d.IsRunning && !d.CanAccept);
            d.StopAndContinue = true;
            Check("'stop it and continue' allows it", d.CanAccept);
            d.SelectedFormat = d.Formats.First(f => f.Format == BackupFormat.Vhd);
            Check("the request uses the Stop policy", d.ToRequest().WhenRunning == RunningDistroPolicy.Stop);
        });
        await Distros.BackupCommand.ExecuteAsync(Require("Ubuntu-24.04"));
        await RefreshAsync();
        Check("running distro was stopped and backed up",
            Operation.LastStatus == OperationStatus.Succeeded && !Require("Ubuntu-24.04").IsRunning, Operation.ResultMessage);
        _fake.SetRunning("Ubuntu-24.04", true);

        _log.Step("A distro that started after the dialog: error shown as-is");
        var mark = _dialogs.Shown.Count;
        _dialogs.Expect<BackupDialogViewModel>(_ => _fake.SetRunning("Debian", true));
        await Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        _fake.SetRunning("Debian", false);
        var expected = new DistroRunningException("Debian").Message;
        Check("WbmException text is shown unchanged", MessagesSince(mark).Any(m => m.IsError() && m.Message == expected && m.Details is null));
        Check("and the result bar says it failed", Operation is { LastStatus: OperationStatus.Failed, ResultSeverity: MessageSeverity.Error });

        _log.Step("Cancel a backup");
        _fake.OperationDelay = TimeSpan.FromSeconds(6);
        _dialogs.Expect<BackupDialogViewModel>();
        var cancelled = Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        await WaitUntil(() => Operation.IsRunning && Operation.Stage == "Exporting" && Operation.Transfer is not null);
        Check("progress shows bytes while exporting", Operation.Transfer!.Length > 0, Operation.Transfer);
        Operation.CancelCommand.Execute(null);
        Check("Cancel disables itself once pressed", !Operation.CanCancel);
        await cancelled;
        _fake.OperationDelay = Delay;
        Check("the operation reports Cancelled", Operation.LastStatus == OperationStatus.Cancelled, Operation.ResultMessage);
        var root = _main.Session.Settings.BackupRoot;
        Check("no partial files are left behind", !Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories).Any());

        _log.Step("Verify");
        await RefreshAsync();
        Select(b => b.Distro == "Debian" && b.Notes == "smoke test");
        await Backups.VerifyQuickCommand.ExecuteAsync(null);
        Check("quick verify passes", Operation is { LastStatus: OperationStatus.Succeeded, ResultSeverity: MessageSeverity.Success }, Operation.ResultMessage);
        await Backups.VerifyDeepCommand.ExecuteAsync(null);
        Check("deep verify reads the archive", Operation.ResultMessage?.Contains("Archive readable", StringComparison.Ordinal) == true, Operation.ResultMessage);
        await RefreshAsync();
        Check("the grid shows the verify result", Backups.Selected?.VerifyOk == true, Backups.Selected?.VerifyText);

        var damagedPath = BackupsOf("AlmaLinux-10").First(b => !b.HasMetadataError && b.FormatText == "tar.gz").FilePath;
        await File.AppendAllTextAsync(damagedPath, "tampered");
        await RefreshAsync();
        Select(b => b.FilePath == damagedPath);
        mark = _dialogs.Shown.Count;
        await Backups.VerifyQuickCommand.ExecuteAsync(null);
        Check("a damaged backup fails verification", Operation.ResultSeverity == MessageSeverity.Error
            && MessagesSince(mark).Any(m => m.IsError() && m.Message.Contains("Checksum mismatch", StringComparison.Ordinal)), Operation.ResultMessage);

        _log.Step("Restore as new");
        await RefreshAsync();
        Select(b => b.Distro == "Debian" && b.Notes == "smoke test");
        _dialogs.Expect<RestoreDialogViewModel>(d =>
        {
            Check("default name is <distro>-restored", d.NewName == "Debian-restored", d.NewName);
            d.NewName = "Ubuntu-24.04";
            Check("an existing name is rejected", !d.CanAccept && d.ValidationMessage?.Contains("already", StringComparison.Ordinal) == true);
            d.NewName = "Debian-restored";
        });
        await Backups.RestoreCommand.ExecuteAsync(null);
        await RefreshAsync();
        Check("the restored distro is listed", Item("Debian-restored") is not null, Operation.ResultMessage);

        _log.Step("Clone");
        var location = Path.Combine(_main.Session.Environment.SandboxDirectory!, "Elsewhere");
        Directory.CreateDirectory(location);
        _dialogs.Expect<CloneDialogViewModel>(d =>
        {
            d.NewName = "debian";
            Check("clone rejects an existing name, ignoring case", !d.CanAccept && d.ValidationMessage?.Contains("already", StringComparison.Ordinal) == true);
            d.NewName = "bad name!";
            Check("clone rejects an invalid name", !d.CanAccept && d.ValidationMessage is not null);
            d.NewName = "Alma-clone";
            _dialogs.NextFolder = location;
            d.BrowseLocationCommand.Execute(null);
            Check("an optional location puts the clone in a subfolder", d.InstallDirectory == Path.Combine(location, "Alma-clone"), d.InstallDirectory);
            Check("a valid new name is accepted", d.CanAccept);
        });
        await Distros.CloneCommand.ExecuteAsync(Require("AlmaLinux-10"));
        await RefreshAsync();
        Check("the clone is listed in the chosen folder",
            Item("Alma-clone")?.Location.StartsWith(location, StringComparison.OrdinalIgnoreCase) == true, Item("Alma-clone")?.Location);

        _log.Step("Replace (with safety snapshot)");
        Select(b => b.Distro == "Debian" && b.Notes == "smoke test");
        var safetyBefore = BackupsOf("Debian").Count(b => b.IsSafety);
        _dialogs.Expect<ReplaceDialogViewModel>(d =>
        {
            Check("target defaults to the backup's own distro", d.SelectedTarget?.Name == "Debian");
            Check("safety snapshot is on by default", d.SafetySnapshot);
            Check("it can't go ahead before the name is typed", !d.CanAccept);
            d.ConfirmationText = "debian";
            Check("the typed name must match exactly", !d.CanAccept);
            d.SafetySnapshot = false;
            Check("turning the snapshot off warns clearly", d.SnapshotWarning.Contains("gone for good", StringComparison.Ordinal));
            d.SafetySnapshot = true;
            d.ConfirmationText = "Debian";
            Check("typing the name enables Replace", d.CanAccept);
        });
        await Backups.ReplaceCommand.ExecuteAsync(null);
        await RefreshAsync();
        Check("replace succeeded", Operation.LastStatus == OperationStatus.Succeeded, Operation.ResultMessage);
        Check("cancel was switched off at the point of no return", Operation.PastPointOfNoReturn);
        Check("a safety snapshot was kept", BackupsOf("Debian").Count(b => b.IsSafety) == safetyBefore + 1);
        Check("Debian still exists", Item("Debian") is not null);

        _log.Step("Replace a Store-installed distro shows Core's warning");
        Select(b => b.Distro == "AlmaLinux-10" && b.Entry.Format == BackupFormat.Vhd && !b.IsSafety);
        mark = _dialogs.Shown.Count;
        _dialogs.Expect<ReplaceDialogViewModel>(d =>
        {
            Check("the dialog explains the Store caveat", d.TargetNotes.Any(n => n.Contains("Microsoft Store", StringComparison.Ordinal)));
            d.ConfirmationText = "AlmaLinux-10";
        });
        await Backups.ReplaceCommand.ExecuteAsync(null);
        Check("ReplaceResult.Warning is shown", MessagesSince(mark).Any(m => m.Severity == MessageSeverity.Warning && m.Message.Contains("Store", StringComparison.Ordinal)),
            Operation.ResultMessage);

        _log.Step("Replace that fails rolls back");
        await RefreshAsync();
        Select(b => b.Distro == "Debian" && b.Notes == "smoke test");
        var imports = 0;
        _fake.FailWhen = call => call.StartsWith("import Debian ", StringComparison.Ordinal) && ++imports == 1
            ? new WslCommandException("wsl --import Debian", 1, "Simulated import failure")
            : null;
        mark = _dialogs.Shown.Count;
        _dialogs.Expect<ReplaceDialogViewModel>(d => d.ConfirmationText = "Debian");
        await Backups.ReplaceCommand.ExecuteAsync(null);
        _fake.FailWhen = null;
        await RefreshAsync();
        Check("the rollback message is shown as-is",
            MessagesSince(mark).Any(m => m.IsError() && m.Message.Contains("put back from the safety snapshot", StringComparison.Ordinal)));
        Check("Debian is back after the rollback", Item("Debian") is not null);

        _log.Step("Pin and notes");
        Select(b => b.Distro == "Debian" && !b.Pinned && !b.HasNoMetadata);
        var pinPath = Backups.Selected!.FilePath;
        await Backups.TogglePinCommand.ExecuteAsync(null);
        await Backups.RefreshAsync();
        Check("pinning sticks", Backups.Backups.First(b => b.FilePath == pinPath).Pinned);
        Backups.Selected = Backups.Backups.First(b => b.FilePath == pinPath);
        _dialogs.Expect<NotesDialogViewModel>(d => d.Notes = "edited by the smoke test");
        Backups.EditNotesCommand.Execute(null);
        await Backups.RefreshAsync();
        Check("notes are saved", Backups.Backups.First(b => b.FilePath == pinPath).Notes == "edited by the smoke test");
        Backups.Selected = Backups.Backups.First(b => b.HasNoMetadata);
        var bare = Backups.Selected.FilePath;
        await Backups.TogglePinCommand.ExecuteAsync(null);
        await Backups.RefreshAsync();
        Check("pinning a backup without a sidecar creates one", Backups.Backups.First(b => b.FilePath == bare).Pinned);

        _log.Step("Back up all");
        _fake.SetRunning("Ubuntu-24.04", true);
        _fake.FailWhen = call => call.StartsWith("export Legacy-WSL1 ", StringComparison.Ordinal)
            ? new WslCommandException("wsl --export Legacy-WSL1", 1, "Simulated export failure")
            : null;
        _dialogs.Expect<BackupAllDialogViewModel>(d =>
        {
            Check("docker-desktop is left out by the exclude patterns", d.Excluded.Any(e => e.Name == "docker-desktop"));
            Check("the running distro is called out", d.HasRunning && !d.StopRunning);
        });
        await Distros.BackupAllCommand.ExecuteAsync(null);
        _fake.FailWhen = null;
        var summary = Distros.BatchSummary;
        Check("a per-distro summary is shown", summary is not null);
        if (summary is not null)
        {
            Check("backed-up distros are listed", summary.Items.Any(i => i.Name == "Debian" && i.Status == "Backed up"));
            Check("the running distro is reported as skipped", summary.Items.Any(i => i.Name == "Ubuntu-24.04" && i.Status == "Skipped"));
            Check("the excluded distro is reported as skipped", summary.Items.Any(i => i.Name == "docker-desktop" && i.Status == "Skipped"));
            Check("the failure is reported with its message",
                summary.Items.Any(i => i.Name == "Legacy-WSL1" && i.Status == "Failed" && i.Detail.Contains("Simulated export failure", StringComparison.Ordinal)));
            Check("the summary is marked as an error", summary.Severity == MessageSeverity.Error, summary.Headline);
        }

        _log.Step("Unexpected errors get details");
        mark = _dialogs.Shown.Count;
        _fake.FailWhen = call => call.StartsWith("export Debian ", StringComparison.Ordinal) ? new InvalidOperationException("Simulated bug") : null;
        _dialogs.Expect<BackupDialogViewModel>();
        await Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        _fake.FailWhen = null;
        Check("an unexpected exception shows a dialog with copyable details",
            MessagesSince(mark).Any(m => m.IsError() && m.Details?.Contains("Simulated bug", StringComparison.Ordinal) == true));

        _log.Step("Clean up old backups");
        await RefreshAsync();
        Backups.SelectedDistro = BackupsViewModel.AllDistros;
        var pinned = BackupsOf("Debian").Where(b => b.Pinned).Select(b => b.FilePath).ToList();
        var planned = new List<string>();
        _dialogs.Expect<PruneDialogViewModel>(d =>
        {
            planned = d.Plan.ToDelete.Select(e => e.FilePath).ToList();
            Check("the preview lists backups to delete and the space freed", d.Items.Count > 0 && d.Plan.BytesFreed > 0, d.Headline);
        });
        await Backups.CleanUpCommand.ExecuteAsync(null);
        Check("clean-up deleted exactly what the preview showed", planned.Count > 0 && planned.All(p => !File.Exists(p)), Operation.ResultMessage);
        Check("pinned backups survived", pinned.All(File.Exists));

        _log.Step("Delete");
        await RefreshAsync();
        Select(b => b.Distro == "AlmaLinux-10");
        var doomed = Backups.Selected!.FilePath;
        _dialogs.Expect<MessageDialogViewModel>(d => Check("delete asks first, in red", d.IsConfirmation && d.IsDestructive));
        await Backups.DeleteCommand.ExecuteAsync(null);
        Check("the file and its sidecar are gone", !File.Exists(doomed) && !File.Exists(doomed + ".json"));

        _log.Step("Settings");
        var settings = _main.Settings;
        settings.Load();
        settings.KeepLast = "lots";
        settings.SaveCommand.Execute(null);
        Check("an invalid number isn't saved", settings.Error is not null && _main.Session.Settings.Retention.KeepLast == 3, settings.Error);
        settings.KeepLast = "5";
        settings.ExcludePatterns = "docker-desktop*\r\n\r\nLegacy*\r\n";
        settings.VerifyBeforeRestore = false;
        settings.SaveCommand.Execute(null);
        var saved = _main.Session.Settings;
        Check("valid settings are saved", saved.Retention.KeepLast == 5 && saved.ExcludePatterns.SequenceEqual(["docker-desktop*", "Legacy*"])
            && !saved.VerifyBeforeRestore && settings.SavedMessage is not null && !settings.IsDirty, settings.Error);
        settings.DefaultLive = true;
        settings.SaveCommand.Execute(null);
        var live = _main.Session.Settings.DefaultMethod;
        settings.DefaultLive = false;
        settings.SaveCommand.Execute(null);
        Check("the default backup method is saved", live == BackupMethod.Live && _main.Session.Settings.DefaultMethod == BackupMethod.Export, settings.Error);

        _log.Step("Settings: This PC");
        await settings.CheckSystemCommand.ExecuteAsync(null);
        Check("shows the WSL version, kernel and Windows build", settings.WslVersionText == "WSL 3.0.3.0"
            && settings.WslDetailText == "Kernel 6.18.54.1-1 · Windows 10.0.26300.9711" && settings.SupportWarning is null, settings.WslDetailText);
        Check("lists every detected WSL feature", settings.Features.Count == 12 && settings.Features.All(f => f.Available),
            string.Join(", ", settings.Features.Where(f => !f.Available).Select(f => f.Name)));
        Check("containers: available, with wslc's version, session and storage",
            settings.ContainersText.StartsWith("Available (wslc 3.0.3.0), session wslc-cli-", StringComparison.Ordinal)
            && settings.ContainerStorageText?.StartsWith("1.7 GB in ", StringComparison.Ordinal) == true && settings.ContainerPolicyText is null,
            settings.ContainersText + " / " + settings.ContainerStorageText);
        Check("the probe is kept for the rest of the app", _main.Session.WslEnvironment?.Wslc.Version == "3.0.3.0");
        Check("and it isn't an unsaved edit", !settings.IsDirty && !settings.RevertCommand.CanExecute(null));

        _log.Step("Settings: App (demo stand-in)");
        var next = DemoPortableHost.NextVersion;
        Check("the update settings load", settings.CheckForUpdates && settings.UpdateFeed.Length == 0 && settings.VersionText == $"Version {WbmInfo.Version}");
        AvailableUpdate? announced = null;
        settings.UpdateFound += (_, update) => announced = update;
        Check("before a check, the rail says nothing about updates", _main.UpdateNotice is null && _main.UpdateNoticeName is null);
        await settings.CheckForUpdatesNowCommand.ExecuteAsync(null);
        Check("a check finds the next version and its size", settings.FoundUpdate?.Version == next
            && settings.UpdateStatus == $"Version {next} is available." && settings.UpdateDetail?.StartsWith("67 MB to download", StringComparison.Ordinal) == true,
            settings.UpdateStatus + " / " + settings.UpdateDetail);
        Check("and tells the tray", announced?.Version == next);
        Check("and the rail says so on every page, with a name a screen reader can read", _main.UpdateNotice == $"Version {next} is available"
            && _main.UpdateNoticeName == $"Version {next} is available. Open Settings to install it.", _main.UpdateNotice);
        _main.ShowUpdateCommand.Execute(null);
        Check("opening that line goes to Settings and asks for the update to be shown; nothing is installed", _main.CurrentPage == settings
            && settings.ShowUpdateRequested && settings.FoundUpdate?.Version == next && !settings.IsUpdating);
        await Task.Delay(Delay);
        settings.ShowUpdateRequested = false;
        var demoHost = (DemoPortableHost)_main.Session.Environment.Host;
        demoHost.CheckFailure = new WbmException("wbm-update.json wasn't used: its signature isn't the publisher's. The app only installs updates its publisher signed.");
        await settings.CheckForUpdatesNowCommand.ExecuteAsync(null);
        Check("an update file that is refused shows no line, and nothing to install", _main.UpdateNotice is null && settings.FoundUpdate is null
            && !settings.InstallUpdateCommand.CanExecute(null) && settings.UpdateStatus == "Couldn't check for updates"
            && settings.UpdateDetail?.Contains("publisher", StringComparison.Ordinal) == true, settings.UpdateStatus + " / " + settings.UpdateDetail);
        demoHost.CheckFailure = null;
        await settings.CheckForUpdatesNowCommand.ExecuteAsync(null);
        Check("and a good one after it shows the line again", _main.UpdateNotice == $"Version {next} is available");
        // As it was for what comes after.
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();
        Check("none of it is an unsaved edit", !settings.IsDirty);
        Check("installing is offered", settings.InstallUpdateCommand.CanExecute(null));
        _dialogs.Expect<MessageDialogViewModel>(d =>
            Check("installing asks first, saying what stays", d.Message.Contains("Backups, settings and schedules aren't changed", StringComparison.Ordinal), d.Message));
        var exitRequested = false;
        settings.ExitRequested += (_, _) => exitRequested = true;
        await settings.InstallUpdateCommand.ExecuteAsync(null);
        Check("the demo downloads it but doesn't install or restart", !exitRequested && settings.UpdateStatus == $"Version {next} downloaded"
            && settings.UpdateDetail == "Demo mode: nothing is installed.", settings.UpdateStatus + " / " + settings.UpdateDetail);
        var host = (DemoPortableHost)_main.Session.Environment.Host;
        settings.HasShortcut = true;
        settings.HasCommand = true;
        Check("the shortcut and wbm switches apply at once, and aren't unsaved edits", host.HasShortcut && host.HasCommand && !settings.IsDirty);
        settings.HasCommand = false;
        Check("and turn off again", !host.HasCommand && settings.HasShortcut);
        settings.UpdateFeed = @"\\nas\wbm-updates";
        settings.CheckForUpdates = false;
        Check("the update folder and the startup check are saved settings", settings.IsDirty);
        settings.SaveCommand.Execute(null);
        Check("and they're saved", _main.Session.Settings is { UpdateFeed: @"\\nas\wbm-updates", CheckForUpdates: false });
        await settings.ConfigCopyRefresh;
        Check("saving keeps a copy of the settings in the backup folder", File.Exists(ConfigBackup.CopyPathFor(_main.Session.Settings))
            && ConfigBackup.Read(ConfigBackup.CopyPathFor(_main.Session.Settings)).Settings.UpdateFeed == @"\\nas\wbm-updates");

        _log.Step("Settings: Your data");
        var sandbox = _main.Session.Environment.SandboxDirectory!;
        Check("the data folder is shown", settings.DataFolderText == sandbox, settings.DataFolderText);
        var copy = PcBundleFile.Read(ConfigBackup.CopyPathFor(_main.Session.Settings));
        Check("the settings copy kept with the backups opens as a bundle: settings and schedules, nothing to bring back",
            copy.Items.Count == 0 && !copy.HasSecrets && copy.Config.Settings.UpdateFeed == @"\\nas\wbm-updates");

        _log.Step("Activity");
        await _main.Activity.RefreshAsync();
        var items = _main.Activity.Items;
        Check("history is listed, newest first", items.Count > 10
            && items.Zip(items.Skip(1)).All(p => p.First.Record.TimestampUtc >= p.Second.Record.TimestampUtc));
        Check("failures are marked", items.Any(i => !i.Success) && items.Any(i => i.Success));

        await ContainersAsync();
        await V05Async();
        await V06Async();
        await V07Async();
        await V08Async();
        await V081Async();
        await V09Async();
        await V010Async();
        await V011Async();
        await V012Async();
        await V013Async();
        await V016Async();

        Check("every scripted dialog was used", _dialogs.Pending == 0, $"{_dialogs.Pending} left");

        await NoWslAsync();
        await NoWslcAsync();
    }

    /// <summary>wsl.exe missing: the app still opens and explains how to install WSL. Nothing real is run.</summary>
    private async Task NoWslAsync()
    {
        _log.Step("WSL not installed");
        var folder = Path.Combine(_main.Session.Environment.SandboxDirectory!, "no-wsl");
        var settings = new SettingsStore(Path.Combine(folder, "settings.json"));
        settings.Save(new AppSettings { BackupRoot = Path.Combine(folder, "Backups"), InstallRoot = Path.Combine(folder, "Installed") });
        var missing = new WslClient(new ProcessRunner(), Path.Combine(folder, "no-such-wsl.exe"));
        var environment = new AppEnvironment
        {
            Services = WbmServices.Create(missing, new FakeWsl(), settings, new ActivityLog(Path.Combine(folder, "history.jsonl")), TimeProvider.System, new FakeWslc(), new MemorySecretStore(), openOffsite: _ => new MemoryOffsiteStore()),
            ErrorLogPath = Path.Combine(folder, "gui-errors.log"),
            IsDemo = true,
            Host = new DemoPortableHost(),
            Data = new DataFolder(new MemoryDataFolderChoice(), folder, folder, overrideDirectory: null),
            SandboxDirectory = folder,
        };
        var main = new MainViewModel(new AppSession(environment, _dialogs, new RecordingShell(_log)));
        await main.InitializeAsync();
        Check("the status says WSL wasn't found", main.WslStatus == "WSL not found" && !main.WslAvailable, main.WslStatus);
        Check("the Distros page explains how to install it",
            main.Distros.WslProblem?.Contains("wsl --install", StringComparison.Ordinal) == true, main.Distros.WslProblem);
        Check("only that one explanation is shown", main.Distros.ShownLoadError is null && main.Distros.Distros.Count == 0);
        Check("back up all has nothing to do", !main.Distros.BackupAllCommand.CanExecute(null));
    }
}
