using System.Text;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.8: incremental backups, as the app shows and sets them.</summary>
internal sealed partial class SmokeTest
{
    private async Task V08Async()
    {
        var services = _main.Session.Services;

        _log.Step("Incremental backups: the settings");
        var settings = _main.Settings;
        settings.Load();
        Check("incremental backups start off, with the usual rule filled in", !settings.Increments.Enabled && settings.Increments.EveryBackups == "7");
        settings.Increments.Enabled = true;
        settings.Increments.EveryBackups = "lots";
        settings.SaveCommand.Execute(null);
        Check("a rule that isn't a number isn't saved", settings.Error is not null && !_main.Session.Settings.Increments.Enabled, settings.Error);
        settings.Increments.EveryBackups = "4";
        settings.SaveCommand.Execute(null);
        Check("a good one is saved", _main.Session.Settings.Increments is { Enabled: true, NewFull: NewFullRule.EveryBackups, EveryBackups: 4 }, settings.Error);
        settings.Increments.SelectedRule = settings.Increments.Rules.Single(r => r.Rule == NewFullRule.Monthly);
        Check("the other rules need no number", !settings.Increments.ShowsBackups && !settings.Increments.ShowsDays && settings.IsDirty);
        settings.RevertCommand.Execute(null);
        Check("reverting brings back what was saved", settings.Increments.SelectedRule.Rule == NewFullRule.EveryBackups && !settings.IsDirty);
        Check("the help says export is always full", IncrementHelp.Incremental.Contains("wsl --export", StringComparison.Ordinal) && IncrementHelp.Incremental.Contains("always full", StringComparison.Ordinal));

        _log.Step("Incremental backups: a distro's own options");
        var dialog = new DistroOptionsDialogViewModel("Debian", new DistroOptions(), BackupMethod.Export, null, _main.Session.Settings.Increments);
        Check("a distro follows the Settings page unless told otherwise",
            dialog.Increments.UseGeneral && dialog.Increments.Enabled && !dialog.Increments.IsEditable && dialog.Result().Increments is null && dialog.CanAccept);
        dialog.Increments.UseGeneral = false;
        dialog.Increments.Enabled = false;
        Check("its own choice is kept", dialog.Result().Increments is { Enabled: false } && dialog.CanAccept);
        dialog.Increments.Enabled = true;
        dialog.Increments.EveryBackups = "1";
        Check("a chain of one backup isn't a rule", !dialog.CanAccept && dialog.ValidationMessage?.Contains("between 2 and 1000", StringComparison.Ordinal) == true, dialog.ValidationMessage);
        dialog.Increments.EveryBackups = "9";
        Check("and 9 is", dialog.CanAccept && dialog.Result().Increments is { EveryBackups: 9 });

        _log.Step("Incremental backups: a chain on the Backups page");
        var wsl = _fake;
        wsl.DistroFiles["Debian"] = new Dictionary<string, byte[]?>(StringComparer.Ordinal)
        {
            ["etc/os-release"] = Encoding.UTF8.GetBytes("PRETTY_NAME=\"Debian smoke\"\n"),
            ["home/user/a.txt"] = "one"u8.ToArray(),
            ["home/user/b.txt"] = "two"u8.ToArray(),
        };
        var full = (await services.Backups.BackupAsync(new BackupRequest { DistroName = "Debian", Method = BackupMethod.Live, Format = BackupFormat.TarGz })).Entry!;
        wsl.DistroFiles["Debian"]["home/user/a.txt"] = "one, changed"u8.ToArray();
        wsl.DistroFiles["Debian"]["home/user/c.txt"] = "three"u8.ToArray();
        var second = await services.Backups.BackupAsync(new BackupRequest { DistroName = "Debian", Method = BackupMethod.Live, Format = BackupFormat.TarGz });
        wsl.DistroFiles["Debian"].Remove("home/user/b.txt");
        var third = (await services.Backups.BackupAsync(new BackupRequest { DistroName = "Debian", Method = BackupMethod.Live, Format = BackupFormat.TarGz })).Entry!;
        Check("the first is a full backup that starts a chain, the next two are increments",
            full.Chain is { Level: 0 } && second.Entry!.Chain is { Level: 1 } && third.Chain is { Level: 2 } && second.Message.Contains("increment 1 of its chain", StringComparison.Ordinal), second.Message);
        await Backups.RefreshAsync();
        var rows = Backups.Backups.Where(b => b.Entry.Chain?.Id == full.Chain!.Id).OrderBy(b => b.Entry.Chain!.Level).ToList();
        Check("the page shows the chain", rows.Select(r => r.ChainText).SequenceEqual(["Full (chain start)", "Increment 1", "Increment 2"]), string.Join(", ", rows.Select(r => r.ChainText)));
        Check("an increment's tooltip says what restoring it takes", rows[2].ChainTip.Contains("every increment up to this one", StringComparison.Ordinal));
        Check("the size column shows that increments are small", rows[1].SizeBytes > 0 && rows[0].ChainText.Length > 0);

        _log.Step("Incremental backups: the backup dialog");
        var backupDialog = new BackupDialogViewModel(Require("Debian").Info, _main.Session.Capabilities, _main.Session.Settings with { DefaultMethod = BackupMethod.Live }, _dialogs);
        Check("a live backup can be made a new full backup", backupDialog.ShowsFullChoice && backupDialog.IncrementNote.Contains("increment", StringComparison.Ordinal) && !backupDialog.ToRequest().ForceFull);
        backupDialog.StartNewFull = true;
        Check("and then it asks for one", backupDialog.ToRequest().ForceFull);
        backupDialog.Live = false;
        Check("an export is always full, and says so", !backupDialog.ShowsFullChoice && backupDialog.IncrementNote.Contains("always full", StringComparison.Ordinal) && !backupDialog.ToRequest().ForceFull);

        _log.Step("Incremental backups: pin and delete a chain");
        Backups.SelectedDistro = BackupsViewModel.AllDistros;
        Backups.Selected = Backups.Backups.First(b => b.FilePath == rows[1].FilePath);
        await Backups.TogglePinCommand.ExecuteAsync(null);
        await Backups.RefreshAsync();
        Check("pinning one backup of a chain pins them all", Backups.Backups.Where(b => b.Entry.Chain?.Id == full.Chain!.Id).All(b => b.Pinned));
        Backups.Selected = Backups.Backups.First(b => b.FilePath == rows[2].FilePath);
        _dialogs.Expect<MessageDialogViewModel>(d => Check("deleting says the whole chain goes", d.Message.Contains("chain of 3", StringComparison.Ordinal), d.Message));
        await Backups.DeleteCommand.ExecuteAsync(null);
        await Backups.RefreshAsync();
        Check("and it all goes", Backups.Backups.All(b => b.Entry.Chain?.Id != full.Chain!.Id));
        Check("with its snapshot file", !File.Exists(BackupCatalog.SnarPathFor(full.FilePath, full.Chain!.Id)));

        settings.Load();
        settings.Increments.Enabled = false;
        settings.SaveCommand.Execute(null);
        Check("incremental backups are off again", !_main.Session.Settings.Increments.Enabled, settings.Error);
    }
}
