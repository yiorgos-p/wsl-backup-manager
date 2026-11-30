using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.11: encrypted backups, from turning it on (the key shown, saved and typed back) to unlocking them on "another PC".</summary>
internal sealed partial class SmokeTest
{
    private async Task V011Async()
    {
        var services = _main.Session.Services;
        var settings = _main.Settings;
        var sandbox = _main.Session.Environment.SandboxDirectory!;

        _log.Step("Settings: turn on encryption");
        await settings.OnNavigatedToAsync();
        Check("encryption starts off, and says what it is for", !settings.EncryptionOn && settings.EncryptionTitle == "Backups aren't encrypted"
            && settings.TurnOnEncryptionCommand.CanExecute(null) && !settings.TurnOffEncryptionCommand.CanExecute(null), settings.EncryptionTitle);
        var keyFile = Path.Combine(sandbox, "recovery-key.txt");
        string? shownKey = null;
        _dialogs.NextFile = keyFile;
        _dialogs.Expect<EncryptionSetupDialogViewModel>(d =>
        {
            shownKey = d.RecoveryKeyText;
            Check("the key is shown, with what losing it means", d.RecoveryKeyText.StartsWith("WBMK1-", StringComparison.Ordinal) && d.RecoveryKeyText.Length == 71
                && d.Warning.Contains("nobody can open them", StringComparison.Ordinal), d.RecoveryKeyText);
            Check("nothing can go ahead before it is saved and typed back", !d.CanAccept);
            d.SaveKeyCommand.Execute(null);
            Check("it can be saved to a file", File.Exists(keyFile) && File.ReadAllText(keyFile).Contains(d.RecoveryKeyText, StringComparison.Ordinal)
                && d.CopyNote?.Contains("Move the file off this PC", StringComparison.Ordinal) == true, d.CopyNote);
            d.Saved = true;
            d.LastGroup = "AAAAA";
            Check("a wrong last group is refused", !d.CanAccept && d.ValidationMessage?.Contains("isn't the end of the key", StringComparison.Ordinal) == true, d.ValidationMessage);
            d.LastGroup = d.RecoveryKeyText[^5..].ToLowerInvariant();
            Check("the right one, in any case, goes ahead", d.CanAccept, d.ValidationMessage);
            d.UsePassword = true;
            d.Password = "too short";
            Check("a short password is refused", !d.CanAccept && d.ValidationMessage?.Contains("at least 12", StringComparison.Ordinal) == true, d.ValidationMessage);
            d.Password = d.ConfirmPassword = "correct horse battery";
            Check("a long one, typed twice, goes ahead", d.CanAccept);
        });
        settings.TurnOnEncryptionCommand.Execute(null);
        Check("encryption is on, with a password", settings.EncryptionOn && settings.EncryptionTitle == "New backups are encrypted" && settings.EncryptionPasswordText.Length > 0
            && services.Encryption.Status() is { Enabled: true, KeyIsHere: true, HasPassword: true }, settings.EncryptionTitle);

        _log.Step("Backups: encrypted, and restored");
        _main.CurrentPage = _main.Distros;
        await RefreshAsync();
        _dialogs.Expect<BackupDialogViewModel>(d => d.Notes = "encrypted");
        await Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        await RefreshAsync();
        Select(b => b.Distro == "Debian" && b.Notes == "encrypted");
        var sealedRow = Backups.Selected!;
        Check("the backup is encrypted, and the list shows it", sealedRow.IsEncrypted && sealedRow.FileName.EndsWith(".wbme", StringComparison.Ordinal)
            && sealedRow.EncryptionTip?.Contains("AES-256", StringComparison.Ordinal) == true && BackupEncryption.IsEncrypted(sealedRow.FilePath), sealedRow.FileName);
        Check("its result says so", Result.Contains("encrypted", StringComparison.Ordinal), Operation.ResultMessage);
        await Backups.VerifyDeepCommand.ExecuteAsync(null);
        Check("a deep check reads it through", Operation.ResultMessage?.Contains("Archive readable", StringComparison.Ordinal) == true, Operation.ResultMessage);
        _dialogs.Expect<RestoreDialogViewModel>(d => d.NewName = "Debian-sealed");
        await Backups.RestoreCommand.ExecuteAsync(null);
        await RefreshAsync();
        Check("it restores", Item("Debian-sealed") is not null && _fake.Calls.Any(c => c.StartsWith("import Debian-sealed ", StringComparison.Ordinal) && c.Contains(" - ", StringComparison.Ordinal)),
            Operation.ResultMessage);

        // v0.13: container, image and volume backups too.
        _log.Step("Containers: an encrypted image backup");
        _main.CurrentPage = _main.Containers;
        await Containers.RefreshAsync();
        _dialogs.Expect<ContainerBackupDialogViewModel>(d => d.Notes = "sealed image");
        await Containers.BackUpImageCommand.ExecuteAsync(ImageItem("alpine:latest"));
        await Containers.RefreshAsync();
        var sealedImage = Containers.Backups.FirstOrDefault(b => b.Notes == "sealed image");
        Check("the image backup is encrypted, and the list shows it", sealedImage is { IsEncrypted: true } && sealedImage.FileName.EndsWith(".tar.gz.wbme", StringComparison.Ordinal)
            && sealedImage.EncryptionTip?.Contains("AES-256", StringComparison.Ordinal) == true && BackupEncryption.IsEncrypted(sealedImage.FilePath), sealedImage?.FileName);
        Check("its result says so", Operation.ResultMessage?.Contains("encrypted", StringComparison.Ordinal) == true, Operation.ResultMessage);
        SelectContainerBackup(b => b.FilePath == sealedImage?.FilePath);
        await Containers.VerifyCommand.ExecuteAsync(null);
        Check("a deep check decrypts and reads it", Operation.ResultMessage?.Contains("Archive readable", StringComparison.Ordinal) == true, Operation.ResultMessage);
        _dialogs.Expect<ContainerRestoreDialogViewModel>(d => Check("it loads back like any image backup", d is { IsImage: true, CanAccept: true }));
        await Containers.RestoreCommand.ExecuteAsync(null);
        Check("it is loaded back, and its decrypted work file is gone", Operation.LastStatus == OperationStatus.Succeeded
            && Directory.GetFiles(Path.GetDirectoryName(sealedImage!.FilePath)!, "*.plain*").Length == 0, Operation.ResultMessage);
        _main.CurrentPage = _main.Distros;

        _log.Step("Settings: the key again, the password");
        _dialogs.Expect<EncryptionPasswordDialogViewModel>(d => d.Current = "wrong horse battery");
        _dialogs.Expect<EncryptionPasswordDialogViewModel>(d =>
        {
            Check("a wrong password says so, and asks again", d.Problem == "The password is wrong.", d.Problem);
            d.Current = "correct horse battery";
        });
        _dialogs.Expect<RecoveryKeyDialogViewModel>(d => Check("the right one shows the same key", d.RecoveryKeyText == shownKey, d.RecoveryKeyText));
        settings.ShowRecoveryKeyCommand.Execute(null);

        _log.Step("Another PC: locked, then unlocked");
        var keyId = services.Encryption.Status().KeyId!;
        var secrets = services.Encryption;
        // As on a new PC: the key isn't in Credential Manager.
        var store = (MemorySecretStore)_main.Session.Environment.Secrets!;
        var keyBytes = store.Get(OffsiteKeyring.SecretName(keyId))!;
        store.Delete(OffsiteKeyring.SecretName(keyId));
        await RefreshAsync();
        Check("the Backups page says which backups are locked", Backups.LockedText?.Contains("encrypted with a key this PC doesn't have", StringComparison.Ordinal) == true, Backups.LockedText);
        await settings.OnNavigatedToAsync();
        Check("Settings says backups would fail rather than be written unencrypted", settings.EncryptionLocked
            && settings.EncryptionTitle == "Encryption is on, but this PC doesn't have the key", settings.EncryptionTitle);
        _dialogs.NextFile = keyFile;
        _dialogs.Expect<UnlockDialogViewModel>(d =>
        {
            d.Password = "not the password";
            Check("a password alone can be tried", d.CanAccept);
            d.Password = "";
            d.OpenKeyFileCommand.Execute(null);
            Check("the saved key file fills the key in", d.RecoveryKeyText == shownKey && d.CanAccept, d.RecoveryKeyText);
        });
        await Backups.UnlockCommand.ExecuteAsync(null);
        Check("unlocking says it worked", _dialogs.Messages.LastOrDefault()?.Title == "Unlocked", _dialogs.Messages.LastOrDefault()?.Title);
        Check("the key is back, and nothing is locked", secrets.Find(keyId) is not null && Backups.LockedText is null, Backups.LockedText);
        Check("it is the same key", secrets.Find(keyId)!.ToArray().AsSpan().SequenceEqual(keyBytes));

        _log.Step("Settings: stop encrypting");
        await settings.OnNavigatedToAsync();
        _dialogs.Expect<MessageDialogViewModel>(d => Check("stopping asks first, and says the old backups still need the key", d.Title == "Stop encrypting new backups?"
            && d.Message.Contains("still need the recovery key", StringComparison.Ordinal), d.Message));
        settings.TurnOffEncryptionCommand.Execute(null);
        Check("it is off, and the key stays", !settings.EncryptionOn && settings.EncryptionTitle == "New backups aren't encrypted" && secrets.Find(keyId) is not null, settings.EncryptionTitle);
        _main.CurrentPage = _main.Distros;

        _log.Step("Distros: Needs attention");
        await RefreshAsync();
        await Distros.RefreshAttentionAsync();
        Check("it lists what needs doing, most urgent first", Distros.HasAttention && Distros.AttentionHeader.StartsWith("Needs attention (", StringComparison.Ordinal)
            && Distros.Attention.Select(a => a.Item.Rank).SequenceEqual(Distros.Attention.Select(a => a.Item.Rank).Order()), Distros.AttentionHeader);
        var root = _main.Session.Settings.BackupRoot;
        var info = new DirectoryInfo(root);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.ReadAndExecute, System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(acl);
        await Distros.RefreshAttentionAsync();
        var readable = Distros.Attention.FirstOrDefault(a => a.Item.Kind == Core.Attention.AttentionKind.BackupFolderReadable);
        Check("a backup folder others can read is listed, with a fix", readable is { HasAction: true } && readable.Detail.Contains(@"BUILTIN\Users", StringComparison.Ordinal), readable?.Detail);
        _dialogs.Expect<MessageDialogViewModel>(d => Check("the fix says what it does first", d.Title == "Keep the backup folder to you?"));
        await Distros.AttentionActionCommand.ExecuteAsync(readable);
        Check("and then nobody else can read it", Core.Infrastructure.BackupFolderAccess.Inspect(root).IsPrivate
            && Distros.Attention.All(a => a.Item.Kind != Core.Attention.AttentionKind.BackupFolderReadable));
    }
}
