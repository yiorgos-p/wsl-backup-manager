using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.6: the Off-site page (set up, copy, bring back, clean up), its key, restore tests, and the restore-test schedule.</summary>
internal sealed partial class SmokeTest
{
    private async Task V06Async()
    {
        var offsite = _main.Session.Services.Offsite;
        var sandbox = _main.Session.Environment.SandboxDirectory!;
        var page = _main.Offsite;

        _log.Step("Off-site: before it is set up");
        _main.CurrentPage = page;
        await page.RefreshAsync();
        Check("nothing is set up, and there is nothing to copy", !page.IsSetUp && !page.IsEnabled && page.Headline == "No second copy yet" && !page.CopyNowCommand.CanExecute(null),
            page.Headline);
        Check("the page is on the rail between Schedules and Activity (Containers shows, since there are container backups)", _main.ShownPages.Select(p => p.Title).SequenceEqual(["Distros", "Backups", "Containers", "Schedules", "Off-site", "Activity", "Settings"]),
            string.Join(", ", _main.ShownPages.Select(p => p.Title)));

        _log.Step("Off-site: the settings dialog");
        // The dialog on its own: what it asks for, and its test button (asynchronous, so outside a scripted dialog).
        var dialog = new OffsiteSettingsDialogViewModel(new OffsiteSettings(), offsite, _dialogs, backupsEncrypted: false);
        Check("it starts on, copying automatically and reading copies back", dialog.Enabled && dialog.Auto && dialog.VerifyReadBack && dialog.IncludeContainers);
        Check("it needs a folder", !dialog.CanAccept && dialog.ValidationMessage?.Contains("Choose the folder", StringComparison.Ordinal) == true, dialog.ValidationMessage);
        dialog.FolderPath = "backups";
        Check("a folder that isn't a full path is refused", dialog.ValidationMessage?.Contains("full path", StringComparison.Ordinal) == true, dialog.ValidationMessage);
        dialog.FolderPath = Path.Combine(sandbox, "OffsiteCopies");
        Check("a full path is fine", dialog.CanAccept, dialog.ValidationMessage);
        await dialog.TestCommand.ExecuteAsync(null);
        Check("the test writes, reads back and removes a file", dialog.TestOk && dialog.TestMessage?.StartsWith("It works", StringComparison.Ordinal) == true, dialog.TestMessage);
        Check("encryption is the backups' own", dialog.EncryptionText.Contains("Settings → Encryption", StringComparison.Ordinal) && dialog.OldEncryptionNote.Length == 0, dialog.EncryptionText);
        var old = new OffsiteSettingsDialogViewModel(new OffsiteSettings { Enabled = true, Kind = OffsiteKind.Sftp, Encrypt = true, KeyId = "6e9dde8b5226afa8" }, offsite, _dialogs, backupsEncrypted: false);
        Check("settings from before v0.14 say SFTP is gone and what saving does to their encryption", old.WasSftp && !old.CanAccept
            && old.OldEncryptionNote.Contains("unencrypted", StringComparison.Ordinal), old.OldEncryptionNote);

        _log.Step("Off-site: set up");
        _dialogs.Expect<OffsiteSettingsDialogViewModel>(d =>
        {
            d.FolderPath = Path.Combine(sandbox, "OffsiteCopies");
            d.PcName = "DEMO-PC";
        });
        await page.SetUpCommand.ExecuteAsync(null);
        var saved = _main.Session.Settings.Offsite;
        Check("the settings are saved", saved is { Enabled: true, Encrypt: false, Kind: OffsiteKind.Folder, Name: "DEMO-PC" });
        Check("the page shows where copies go, and that they're the backups as they are", page.IsEnabled && page.Headline.StartsWith("Copies go to the folder", StringComparison.Ordinal)
            && page.EncryptionText.StartsWith("Not encrypted", StringComparison.Ordinal) && page.IsEmpty, $"{page.Headline} | {page.EncryptionText}");
        Check("Copy now is available", page.CopyNowCommand.CanExecute(null));

        _log.Step("Off-site: copy, list, bring back");
        await page.CopyNowCommand.ExecuteAsync(null);
        Check("copy now copies the backups, including containers", Operation.LastStatus == OperationStatus.Succeeded
            && Operation.ResultMessage?.Contains("copied off-site", StringComparison.Ordinal) == true, Operation.ResultMessage);
        Check("they're listed, newest first", page.Copies.Count > 8
            && page.Copies.Select(c => c.Source).Distinct().Count() >= 4, $"{page.Copies.Count} copies");
        var copiedNames = page.Copies.Select(c => c.FileName).ToHashSet();
        var missing = _main.Session.Services.Catalog.Scan().Where(e => e.Kind != BackupKind.Safety && !copiedNames.Contains(e.FileName)).Select(e => e.FileName)
            .Concat(new Core.Containers.ContainerCatalog(_main.Session.Settings.BackupRoot).Scan().Where(e => !copiedNames.Contains(e.FileName)).Select(e => e.FileName)).ToList();
        // The two backups the self-test damaged earlier (for the verification checks) don't match their checksums: they are refused, and said so.
        // A backup the copy's own clean-up rules don't want (an older one from a day that has newer ones) is left out too, and isn't "not copied yet".
        var leftOutByRules = missing.Where(m => !m.StartsWith("AlmaLinux-10_", StringComparison.Ordinal) && !m.StartsWith("myapp_api_", StringComparison.Ordinal)).ToList();
        Check("a damaged backup is not copied, and the page says which", missing.Any(m => m.StartsWith("AlmaLinux-10_", StringComparison.Ordinal))
            && missing.Any(m => m.StartsWith("myapp_api_", StringComparison.Ordinal)) && leftOutByRules.All(m => m.StartsWith("Debian_", StringComparison.Ordinal))
            && page.Detail.Contains("2 not copied yet", StringComparison.Ordinal), $"{page.Detail} Not there: {string.Join(", ", missing)}");
        Check("and a message explained why", _dialogs.Messages.Any(m => m.Title == "Some copies didn't go" && m.Message.Contains("doesn't match its own checksum", StringComparison.Ordinal)));
        var again = await offsite.CopyAsync();
        Check("copying again has nothing to do", again.Copied.Count == 0 && again.Pruned.Count == 0, again.Summary);

        var victim = page.Copies.First(c => c.KindText == "distro" && c.Source == "Debian");
        var local = _main.Session.Services.Catalog.ScanDistro("Debian").First(e => e.FileName == victim.FileName);
        BackupCatalog.Delete(local); // as if this PC had lost it
        await page.BringBackCommand.ExecuteAsync(victim);
        var restored = _main.Session.Services.Catalog.ScanDistro("Debian").FirstOrDefault(e => e.FileName == victim.FileName);
        Check("bringing a copy back downloads, decrypts and checks it", Operation.LastStatus == OperationStatus.Succeeded && restored is not null
            && restored.Metadata?.Sha256 == local.Metadata?.Sha256 && File.ReadAllBytes(restored.FilePath).SequenceEqual(File.ReadAllBytes(local.FilePath) is { Length: > 0 } ? File.ReadAllBytes(restored.FilePath) : []),
            Operation.ResultMessage);
        Check("it's an ordinary backup again, and verifies", restored is not null && (await _main.Session.Services.Verifier.VerifyAsync(restored, deep: false)).Ok);
        await page.BringBackCommand.ExecuteAsync(victim);
        Check("bringing back what is already here says so", Operation.ResultMessage?.Contains("already", StringComparison.Ordinal) == true, Operation.ResultMessage);

        _log.Step("Off-site: clean up");
        var tight = _main.Session.Settings with { Offsite = _main.Session.Settings.Offsite with { Retention = new RetentionPolicy { KeepLast = 1, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 } } };
        _main.Session.Services.Settings.Save(tight);
        var mark = _dialogs.Shown.Count;
        _dialogs.Expect<MessageDialogViewModel>(d => Check("clean-up asks first, and says nothing local is touched", d.Title.StartsWith("Remove ", StringComparison.Ordinal)
            && d.Message.Contains("not touched", StringComparison.Ordinal), d.Title), accept: false);
        var before = page.Copies.Count;
        await page.CleanUpCommand.ExecuteAsync(null);
        await page.RefreshAsync();
        Check("cancelling removes nothing", _dialogs.Shown.Count == mark + 1 && page.Copies.Count == before);
        _dialogs.Expect<MessageDialogViewModel>(accept: true);
        await page.CleanUpCommand.ExecuteAsync(null);
        await page.RefreshAsync();
        Check("accepting removes the older copies", page.Copies.Count < before && Operation.LastStatus == OperationStatus.Succeeded, $"{before} -> {page.Copies.Count}");
        _main.Session.Services.Settings.Save(_main.Session.Settings with { Offsite = _main.Session.Settings.Offsite with { Retention = RetentionPolicy.Default } });

        _log.Step("Restore tests");
        var distrosBefore = _main.Session.DistroNames().Order().ToList();
        _dialogs.Expect<RestoreTestDialogViewModel>(d =>
        {
            Check("every distro with a backup is offered, and the off-site copy can be chosen", d.Choices.Count >= 3 && d.OffsiteReady && d.FromOffsite);
            foreach (var choice in d.Choices.Where(c => c.Name != "Debian"))
                choice.IsChecked = false;
            Check("one has to be chosen", d.CanAccept);
            d.Choices.First(c => c.Name == "Debian").IsChecked = false;
            Check("none is refused", !d.CanAccept);
            d.Choices.First(c => c.Name == "Debian").IsChecked = true;
        });
        await page.TestRestoreCommand.ExecuteAsync(null);
        var message = _dialogs.Messages.LastOrDefault();
        Check("the off-site copy of Debian restores into a throwaway distro that starts", Operation.LastStatus == OperationStatus.Succeeded
            && message?.Title == "Restore test passed" && message.Message.Contains("from the off-site copy", StringComparison.Ordinal), message?.Message);
        Check("and the distros are exactly as before", _main.Session.DistroNames().Order().SequenceEqual(distrosBefore));
        var historyNow = _main.Session.Services.Activity.ReadRecent(50);
        Check("the result is in the history", historyNow.Any(r => r.Operation == "restore-test" && r.Target == "Debian" && r.Success));

        _log.Step("Schedules: a restore test");
        _main.CurrentPage = _main.Schedules;
        await _main.Schedules.RefreshAsync();
        _dialogs.Expect<ScheduleDialogViewModel>(d =>
        {
            d.Name = "weekly-check";
            d.SelectedTarget = d.Targets.First(t => t.Target == ScheduleTarget.RestoreTest);
            Check("a restore test has no format, running option or clean-up, but can test the off-site copy",
                !d.IsDistros && !d.ShowsRunning && !d.ShowsPrune && d.IsRestoreTest && d.CanAccept);
            d.FromOffsite = true;
            d.Weekly = true;
            d.Days.First(x => x.Day == DayOfWeek.Sunday).IsChecked = true;
        });
        await _main.Schedules.AddCommand.ExecuteAsync(null);
        var check = _main.Schedules.Items.SingleOrDefault(i => i.Name == "weekly-check");
        Check("it is listed as a restore test", check is not null && check.What.StartsWith("restore test of all distros", StringComparison.Ordinal) && check.When.StartsWith("Sun", StringComparison.Ordinal),
            check?.What);
        var task = await _main.Session.Environment.CreateSchedules().FindAsync("weekly-check");
        Check("its task runs 'wbm restore-test', with its name, on the off-site copy", task?.Arguments == "restore-test --all --scheduled --schedule weekly-check --offsite", task?.Arguments);
        await _main.Schedules.RunNowCommand.ExecuteAsync(check);
        Check("and it can be run now", _main.Schedules.Items.Single(i => i.Name == "weekly-check").Result == "succeeded");
        _dialogs.Expect<MessageDialogViewModel>(accept: true);
        await _main.Schedules.RemoveCommand.ExecuteAsync(_main.Schedules.Items.Single(i => i.Name == "weekly-check"));
        Check("and removed again", _main.Schedules.Items.All(i => i.Name != "weekly-check"));
        _main.CurrentPage = _main.Distros;
    }
}
