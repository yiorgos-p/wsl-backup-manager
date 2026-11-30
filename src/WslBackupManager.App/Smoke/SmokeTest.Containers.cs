using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.Smoke;

/// <summary>The Containers page against FakeWslc: backups, restores, checks, and what happens without wslc.</summary>
internal sealed partial class SmokeTest
{
    private ContainersViewModel Containers => _main.Containers;

    private ContainerItemViewModel ContainerItem(string name) =>
        Containers.Containers.FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"No container row for {name}.");

    private ImageItemViewModel ImageItem(string reference) =>
        Containers.Images.FirstOrDefault(i => i.Reference == reference) ?? throw new InvalidOperationException($"No image row for {reference}.");

    private ContainerBackupItemViewModel SelectContainerBackup(Func<ContainerBackupItemViewModel, bool> predicate) =>
        Containers.Selected = Containers.Backups.FirstOrDefault(predicate) ?? throw new InvalidOperationException("No matching container backup to select.");

    private List<string> WslcCallsSince(int mark) => _wslc.Calls.Skip(mark).ToList();

    private async Task ContainersAsync()
    {
        _log.Step("Containers page");
        await Containers.RefreshAsync();
        Check("wslc is available in the demo", Containers is { IsAvailable: true, ShowUnavailablePage: false, ShowUnavailableBar: false, UnavailableDetail: null, PolicyBlock: null });
        Check("the summary includes wslc's own disk, with where it is on hover",
            Containers.Summary.EndsWith("· 1.7 GB on disk", StringComparison.Ordinal)
            && Containers.StorageToolTip?.Contains(@"wslc\sessions\wslc-cli-demo\storage.vhdx", StringComparison.Ordinal) == true, Containers.Summary);
        Check("lists the demo containers", Containers.Containers.Select(c => c.Name).SequenceEqual(["api", "db", "scratchpad"]),
            string.Join(", ", Containers.Containers.Select(c => c.Name)));
        Check("running and stopped containers are badged",
            ContainerItem("db") is { IsRunning: true, StateText: "Running" } && ContainerItem("scratchpad") is { IsRunning: false, StateText: "Stopped" });
        Check("container sizes read like the rest of the app", ContainerItem("db") is { SizeText: "18 B", Detail: "postgres:17 · 18 B" }
            && ContainerItem("db").DetailToolTip.Contains("18 B (8.43 MB with its image)", StringComparison.Ordinal), ContainerItem("db").Detail);
        Check("lists the demo images, with the containers using each",
            Containers.Images.Count(i => !i.IsUntagged) == 3 && ImageItem("postgres:17").Containers == 1 && ImageItem("alpine:latest").UsageText == "used by 1 container",
            string.Join(", ", Containers.Images.Select(i => $"{i.Reference}={i.Containers}")));
        Check("seeded container and image backups are listed",
            Containers.Backups.Count(b => !b.IsImage) >= 3 && Containers.Backups.Count(b => b.IsImage) >= 2, $"{Containers.Backups.Count}");
        Check("a seeded backup shows when it was last verified", Containers.Backups.Any(b => b.VerifyOk == true && b.VerifyText.StartsWith("Passed", StringComparison.Ordinal)));
        Check("the pinned seed is pinned", Containers.Backups.Any(b => b.Pinned && b.Source == "api"));
        Check("a hand-copied export is flagged and can't recreate a container",
            Containers.Backups.Any(b => b is { HasNoMetadata: true, CanRecreateContainer: false, Source: "scratchpad", IsImage: false }));
        Check("the distro Backups page doesn't pick up container backups",
            Backups.Backups.All(b => !b.FilePath.Contains(Path.DirectorySeparatorChar + ContainerCatalog.FolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));

        _log.Step("Back up a running container");
        var mark = _wslc.Calls.Count;
        _dialogs.Expect<ContainerBackupDialogViewModel>(d =>
        {
            Check("a running container can't be backed up until that's agreed", d.IsRunning && !d.CanAccept);
            Check("compression is on by default", d.Compress);
            d.StopAndRestart = true;
            Check("agreeing allows the backup", d.CanAccept);
            Check("the request stops it and starts it again",
                d.ToRequest() is { WhenRunning: RunningDistroPolicy.Stop, Compress: true, Kind: ContainerBackupKind.Container, Source: "db" });
            d.Notes = "  smoke container  ";
        });
        var backup = Containers.BackUpContainerCommand.ExecuteAsync(ContainerItem("db"));
        await WaitUntil(() => Operation.IsRunning);
        Check("while it runs, other operations are disabled",
            !Containers.BackUpImageCommand.CanExecute(ImageItem("alpine:latest")) && !Containers.BackUpContainerCommand.CanExecute(ContainerItem("api"))
            && !Distros.BackupCommand.CanExecute(Item("Debian")) && Operation.CanCancel);
        await backup;
        await Containers.RefreshAsync();
        Check("the container backup succeeded", Operation.LastStatus == OperationStatus.Succeeded, Operation.ResultMessage);
        var calls = WslcCallsSince(mark);
        int IndexOf(string prefix) => calls.FindIndex(c => c.StartsWith(prefix, StringComparison.Ordinal));
        Check("it was stopped, exported, then started again",
            IndexOf("stop db") >= 0 && IndexOf("stop db") < IndexOf("export db ") && IndexOf("export db ") < IndexOf("start db"), string.Join(" | ", calls));
        Check("and it's running afterwards", ContainerItem("db").IsRunning);
        Check("the result says it was started again", Operation.ResultMessage?.Contains("started again", StringComparison.Ordinal) == true, Operation.ResultMessage);
        var dbBackup = Containers.Backups.FirstOrDefault(b => b.Source == "db" && b.Notes == "smoke container");
        Check("the new backup is listed with trimmed notes, compressed, with its settings",
            dbBackup is { IsImage: false, CanRecreateContainer: true } && dbBackup.FilePath.EndsWith(".tar.gz", StringComparison.Ordinal), dbBackup?.FilePath);

        _log.Step("Back up an image");
        _dialogs.Expect<ContainerBackupDialogViewModel>(d =>
        {
            Check("an image needs no consent", d is { IsContainer: false, IsRunning: false, CanAccept: true });
            d.Compress = false;
            d.Notes = "smoke image";
        });
        await Containers.BackUpImageCommand.ExecuteAsync(ImageItem("alpine:latest"));
        await Containers.RefreshAsync();
        var imageBackup = Containers.Backups.FirstOrDefault(b => b.IsImage && b.Notes == "smoke image");
        Check("the image backup is listed, uncompressed as asked",
            imageBackup is { Source: "alpine:latest" } && imageBackup.FilePath.EndsWith(".tar", StringComparison.Ordinal), Operation.ResultMessage);

        _log.Step("Verify a container backup");
        SelectContainerBackup(b => b.FilePath == dbBackup?.FilePath);
        await Containers.VerifyCommand.ExecuteAsync(null);
        Check("a deep check reads the archive", Operation.LastStatus == OperationStatus.Succeeded
            && Operation.ResultMessage?.Contains("Archive readable", StringComparison.Ordinal) == true, Operation.ResultMessage);
        await Containers.RefreshAsync();
        Check("the grid shows the result", Containers.Selected is { VerifyOk: true, VerifyText: "Passed just now" }, Containers.Selected?.VerifyText);
        Check("the check is in the history", _main.Session.Services.Activity.ReadRecent()
            .Any(r => r.Operation == ContainersViewModel.VerifyOperation && r.Success && r.Path == dbBackup?.FilePath));

        var damaged = Containers.Backups.First(b => b.IsImage && b.Source == "myapp/api:1.4.2").FilePath;
        await File.AppendAllTextAsync(damaged, "tampered");
        await Containers.RefreshAsync();
        SelectContainerBackup(b => b.FilePath == damaged);
        var dialogMark = _dialogs.Shown.Count;
        await Containers.VerifyCommand.ExecuteAsync(null);
        await Containers.RefreshAsync();
        Check("a damaged backup fails verification, and says so", Operation.ResultSeverity == MessageSeverity.Error
            && MessagesSince(dialogMark).Any(m => m.IsError() && m.Message.Contains("Checksum mismatch", StringComparison.Ordinal))
            && Containers.Backups.First(b => b.FilePath == damaged).VerifyOk == false, Operation.ResultMessage);

        _log.Step("Restore an image");
        SelectContainerBackup(b => b.FilePath == imageBackup?.FilePath);
        _dialogs.Expect<ContainerRestoreDialogViewModel>(d =>
        {
            Check("an image backup is simply loaded back", d is { IsImage: true, PrimaryButtonText: "Load image", CanAccept: true });
            Check("it warns that the existing name is taken over", d.LoadReplacesNote?.Contains("alpine:latest", StringComparison.Ordinal) == true);
        });
        mark = _wslc.Calls.Count;
        await Containers.RestoreCommand.ExecuteAsync(null);
        Check("the image was loaded", Operation.LastStatus == OperationStatus.Succeeded
            && WslcCallsSince(mark).Any(c => c.StartsWith("load ", StringComparison.Ordinal))
            && Operation.ResultMessage?.Contains("Loaded image alpine:latest", StringComparison.Ordinal) == true, Operation.ResultMessage);

        _log.Step("Restore a container and recreate it");
        await Containers.RefreshAsync();
        SelectContainerBackup(b => b.FilePath == dbBackup?.FilePath);
        _dialogs.Expect<ContainerRestoreDialogViewModel>(d =>
        {
            Check("the image name defaults to wbm-restored/db:<time>",
                d.ImageReference.StartsWith("wbm-restored/db:", StringComparison.Ordinal) && d.ImageReferenceError is null, d.ImageReference);
            d.ImageReference = "Not A/Valid Name";
            Check("an invalid image name is caught as it's typed", !d.CanAccept && d.ImageReferenceError is not null);
            d.ImageReference = "smoke/db:restored";
            Check("recreating the container is offered, and on", d is { CanRecreate: true, RecreateContainer: true, CannotRecreateReason: null });
            Check("the suggested name avoids the existing container", d.RecreateName == "db-restored", d.RecreateName);
            d.RecreateName = "DB";
            Check("an existing name is rejected, ignoring case", !d.CanAccept && d.RecreateNameError?.Contains("already", StringComparison.Ordinal) == true);
            d.RecreateName = "-bad name";
            Check("an invalid name is rejected", !d.CanAccept && d.RecreateNameError is not null);
            d.RecreateContainer = false;
            Check("without recreating, the name doesn't matter", d.CanAccept && d.RecreateNameError is null && d.ToRequest().RecreateAs is null);
            d.RecreateContainer = true;
            d.RecreateName = "db-restored";
            Check("a free, valid name is accepted", d.CanAccept);
            Check("the request carries both names", d.ToRequest() is { ImageReference: "smoke/db:restored", RecreateAs: "db-restored" });
        });
        var createdBefore = _wslc.Created.Count;
        await Containers.RestoreCommand.ExecuteAsync(null);
        await Containers.RefreshAsync();
        Check("the restore succeeded, and says the container isn't started", Operation.LastStatus == OperationStatus.Succeeded
            && Operation.ResultMessage?.Contains("created but not started", StringComparison.Ordinal) == true
            && Operation.ResultMessage.Contains("wslc start db-restored", StringComparison.Ordinal), Operation.ResultMessage);
        var spec = _wslc.Created.Skip(createdBefore).SingleOrDefault();
        Check("the container was created from the restored image", spec is { Name: "db-restored", Image: "smoke/db:restored" }, $"{spec?.Name} {spec?.Image}");
        Check("with the original settings", spec is not null && spec.Env.Contains("APP_MODE=demo") && spec.Ports.Contains("18080:80/tcp")
            && spec.WorkingDir == "/srv" && spec.Labels.Contains("app=db") && spec.Command.SequenceEqual(["sh", "-c", "sleep infinity"]),
            spec is null ? null : string.Join(" ", spec.ToCreateArguments()));
        Check("the new container is listed, not running", Containers.Containers.FirstOrDefault(c => c.Name == "db-restored") is { IsRunning: false });
        Check("the restored image is listed", Containers.Images.Any(i => i.Reference == "smoke/db:restored"));

        _log.Step("A container backup without saved settings");
        SelectContainerBackup(b => b.HasNoMetadata && !b.IsImage);
        _dialogs.Expect<ContainerRestoreDialogViewModel>(d =>
        {
            Check("recreating is switched off, with the reason", d is { CanRecreate: false, WillRecreate: false } && d.CannotRecreateReason is not null);
            Check("it can still come back as an image", d.CanAccept && d.ToRequest().RecreateAs is null);
        }, accept: false);
        await Containers.RestoreCommand.ExecuteAsync(null);

        _log.Step("Container name rules");
        var current = Containers.Containers.Select(c => c.Info).ToList();
        Check("names follow wslc's rules", ContainerRestoreDialogViewModel.NameProblem("web-1.b_2", []) is null
            && ContainerRestoreDialogViewModel.NameProblem("-web", []) is not null && ContainerRestoreDialogViewModel.NameProblem("web app", []) is not null
            && ContainerRestoreDialogViewModel.NameProblem("", []) is not null);
        Check("names must be unique, ignoring case", ContainerRestoreDialogViewModel.NameProblem("API", current)?.Contains("already", StringComparison.Ordinal) == true);
        Check("the start of a container's ID counts as taken",
            ContainerRestoreDialogViewModel.NameProblem(current[0].Id[..6], current)?.Contains("ID", StringComparison.Ordinal) == true);
        Check("suggestions count up", ContainerRestoreDialogViewModel.SuggestName("db", current) == "db-restored-2"
            && ContainerRestoreDialogViewModel.SuggestName("gone", current) == "gone");

        _log.Step("Cancel a container backup");
        _wslc.OperationDelay = TimeSpan.FromSeconds(6);
        _dialogs.Expect<ContainerBackupDialogViewModel>(d => d.StopAndRestart = true);
        var cancelled = Containers.BackUpContainerCommand.ExecuteAsync(ContainerItem("api"));
        await WaitUntil(() => Operation.IsRunning && Operation.Transfer is not null);
        Check("progress shows the export without a stage prefix", Operation.Detail == "Exporting container api", Operation.Detail);
        Operation.CancelCommand.Execute(null);
        await cancelled;
        _wslc.OperationDelay = TimeSpan.FromMilliseconds(300);
        await Containers.RefreshAsync();
        Check("the operation reports Cancelled", Operation.LastStatus == OperationStatus.Cancelled, Operation.ResultMessage);
        Check("the container was started again anyway", ContainerItem("api").IsRunning);
        var wslcRoot = _main.Session.Services.Containers.Catalog.Root;
        Check("no partial files are left behind", !Directory.EnumerateFiles(wslcRoot, "*.partial", SearchOption.AllDirectories).Any());

        _log.Step("Pin, notes and delete");
        SelectContainerBackup(b => b.FilePath == imageBackup?.FilePath);
        Containers.TogglePinCommand.Execute(null);
        await Containers.RefreshAsync();
        Check("pinning sticks", Containers.Backups.First(b => b.FilePath == imageBackup?.FilePath).Pinned && Containers.PinText == "Unpin");
        _dialogs.Expect<NotesDialogViewModel>(d => d.Notes = "edited by the smoke test");
        Containers.EditNotesCommand.Execute(null);
        await Containers.RefreshAsync();
        Check("notes are saved", Containers.Backups.First(b => b.FilePath == imageBackup?.FilePath).Notes == "edited by the smoke test");
        _dialogs.Expect<MessageDialogViewModel>(d => Check("delete asks first, in red", d.IsConfirmation && d.IsDestructive));
        Containers.DeleteCommand.Execute(null);
        await Containers.RefreshAsync();
        Check("the file and its sidecar are gone", imageBackup is not null && !File.Exists(imageBackup.FilePath) && !File.Exists(imageBackup.FilePath + ".json")
            && Containers.Backups.All(b => b.FilePath != imageBackup.FilePath));

        _log.Step("Activity shows container operations");
        await _main.Activity.RefreshAsync();
        var items = _main.Activity.Items;
        Check("container backups have their own label and icon", items.Any(i => i is { Operation: "Container backup", Success: true } && i.OperationGlyph == ContainerGlyphs.Container));
        Check("image backups too", items.Any(i => i.Operation == "Image backup" && i.OperationGlyph == ContainerGlyphs.Image));
        Check("container restores and checks are labelled", items.Any(i => i.Operation == "Container restore") && items.Any(i => i.Operation == "Container verify"));
        Check("the refused backup of a running container is listed as failed",
            items.Any(i => i is { Operation: "Container backup", Success: false, Target: "api" }));
        Check("distro operations keep their labels", items.Any(i => i.Operation == "Backup") && items.Any(i => i.Operation == "Clean-up"));
    }

    /// <summary>A second app instance over its own sandbox folder and the given wslc stand-in. Never real WSL.</summary>
    private MainViewModel MainWith(string folderName, FakeWslc wslc, string? backupRoot = null)
    {
        var folder = Path.Combine(_main.Session.Environment.SandboxDirectory!, folderName);
        var settings = new SettingsStore(Path.Combine(folder, "settings.json"));
        settings.Save(new AppSettings { BackupRoot = backupRoot ?? Path.Combine(folder, "Backups"), InstallRoot = Path.Combine(folder, "Installed") });
        var wsl = new FakeWsl();
        var environment = new AppEnvironment
        {
            Services = WbmServices.Create(wsl, wsl, settings, new ActivityLog(Path.Combine(folder, "history.jsonl")), TimeProvider.System, wslc, new MemorySecretStore(), openOffsite: _ => new MemoryOffsiteStore()),
            ErrorLogPath = Path.Combine(folder, "gui-errors.log"),
            IsDemo = true,
            Host = new DemoPortableHost(),
            Data = new DataFolder(new MemoryDataFolderChoice(), folder, folder, overrideDirectory: null),
            SandboxDirectory = folder,
        };
        return new MainViewModel(new AppSession(environment, _dialogs, new RecordingShell(_log)));
    }

    /// <summary>WSL older than 3.0, or wslc not answering: a friendly explanation, never an error.</summary>
    private async Task NoWslcAsync()
    {
        _log.Step("wslc not installed (WSL older than 3.0)");
        var missing = new FakeWslc { IsInstalled = false };
        var page = MainWith("no-wslc", missing).Containers;
        var mark = _dialogs.Shown.Count;
        await page.RefreshAsync();
        Check("the page explains how to get containers", page is { IsAvailable: false, ShowUnavailablePage: true, UnavailableTitle: "Containers need WSL 3" }
            && ContainersViewModel.UpdateHint.Contains("wsl --update", StringComparison.Ordinal) && ContainersViewModel.UpdateHint.Contains("3.0", StringComparison.Ordinal));
        Check("instead of errors", page is { LoadError: null, UnavailableDetail: null } && _dialogs.Shown.Count == mark);
        Check("no lists or actions that can't work", page.Containers.Count == 0 && page.Images.Count == 0 && !page.ShowBackupsSection
            && !page.RestoreCommand.CanExecute(null));
        Check("wslc wasn't called at all", missing.Calls.Count == 0, string.Join(" | ", missing.Calls));

        _log.Step("wslc installed but not answering");
        var failing = new FakeWslc
        {
            FailWhen = call => call == "list" ? new WslCommandException("wslc list --all", 1, "The WSL container service isn't running.") : null,
        };
        page = MainWith("wslc-failing", failing).Containers;
        mark = _dialogs.Shown.Count;
        await page.RefreshAsync();
        Check("the same friendly page, with the details", page is { IsAvailable: false, ShowUnavailablePage: true, LoadError: null }
            && page.UnavailableDetail?.Contains("isn't running", StringComparison.Ordinal) == true && page.UnavailableTitle != "Containers need WSL 3",
            page.UnavailableDetail);
        Check("and no error dialog", _dialogs.Shown.Count == mark);

        _log.Step("Containers turned off by policy (AllowWSLContainer = 0)");
        var blocked = new FakeWslc();
        var blockedMain = MainWith("wslc-policy", blocked);
        blockedMain.Session.Environment.DemoPolicy = new WslPolicyState { ContainersDisabled = true };
        page = blockedMain.Containers;
        mark = _dialogs.Shown.Count;
        await page.RefreshAsync();
        Check("the page says the organization's policy turned containers off",
            page is { IsAvailable: false, ShowUnavailablePage: true, UnavailableTitle: ContainersViewModel.PolicyTitle, Summary: "Turned off by policy" }
            && page.UnavailableMessage.Contains("AllowWSLContainer", StringComparison.Ordinal) && !page.UnavailableMessage.Contains("wsl --update", StringComparison.Ordinal),
            page.UnavailableMessage);
        Check("without calling wslc or showing an error", blocked.Calls.Count == 0 && _dialogs.Shown.Count == mark && page.LoadError is null,
            string.Join(" | ", blocked.Calls));

        _log.Step("wslc refusing by policy (WSLC_E_CONTAINER_DISABLED) while the registry says nothing");
        var refusingMain = MainWith("wslc-policy-error", new FakeWslc { DisabledByPolicy = true });
        page = refusingMain.Containers;
        await page.RefreshAsync();
        await refusingMain.Settings.CheckSystemCommand.ExecuteAsync(null);
        Check("This PC agrees: turned off by policy, not 'Available'",
            refusingMain.Settings.ContainersText.Contains("AllowWSLContainer", StringComparison.Ordinal), refusingMain.Settings.ContainersText);
        Check("wslc's policy error becomes the same explanation, not 'not answering'",
            page is { IsAvailable: false, ShowUnavailablePage: true, UnavailableTitle: ContainersViewModel.PolicyTitle, UnavailableDetail: null }
            && _dialogs.Shown.Count == mark, page.UnavailableTitle);

        _log.Step("WSL turned off by policy (AllowWSL = 0)");
        var wslOff = MainWith("wsl-policy", new FakeWslc());
        wslOff.Session.Environment.DemoPolicy = new WslPolicyState { WslDisabled = true };
        await wslOff.InitializeAsync();
        Check("the Distros page and status line say the organization turned WSL off",
            wslOff.Distros.WslProblem?.Contains("AllowWSL", StringComparison.Ordinal) == true && wslOff.WslStatus.EndsWith("(turned off by policy)", StringComparison.Ordinal),
            wslOff.WslStatus);
        await wslOff.Containers.RefreshAsync();
        Check("containers aren't affected (measured on WSL 3.0.3)", wslOff.Containers is { IsAvailable: true, PolicyBlock: null });

        _log.Step("No wslc, but container backups on disk");
        page = MainWith("no-wslc-with-backups", new FakeWslc { IsInstalled = false }, _main.Session.Settings.BackupRoot).Containers;
        await page.RefreshAsync();
        Check("existing backups are still listed, under a short note",
            page is { IsAvailable: false, ShowUnavailablePage: false, ShowUnavailableBar: true, ShowBackupsSection: true } && page.Backups.Count > 0);
        page.Selected = page.Backups.First(b => b.Entry.Metadata?.Sha256 is not null);
        Check("they can be checked and tidied, but not restored",
            !page.RestoreCommand.CanExecute(null) && page.VerifyCommand.CanExecute(null) && page.TogglePinCommand.CanExecute(null));
    }
}
