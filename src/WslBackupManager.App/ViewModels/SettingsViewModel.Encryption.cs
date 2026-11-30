using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.App.ViewModels;

/// <summary>The "Encryption" section: encrypted backups, the recovery key, the optional password, unlocking on another PC. Each acts at once (no Save).</summary>
public sealed partial class SettingsViewModel
{
    [ObservableProperty]
    public partial string EncryptionTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string EncryptionDetail { get; private set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TurnOffEncryptionCommand))]
    public partial bool EncryptionOn { get; private set; }

    [ObservableProperty]
    public partial bool EncryptionLocked { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowRecoveryKeyCommand), nameof(ChangeEncryptionPasswordCommand))]
    public partial bool HasEncryptionKey { get; private set; }

    [ObservableProperty]
    public partial string EncryptionPasswordText { get; private set; } = "";

    /// <summary>A closed lock when new backups are encrypted, an open one when not.</summary>
    [ObservableProperty]
    public partial string EncryptionGlyph { get; private set; } = "";

    private void ShowEncryption()
    {
        var status = _session.Services.Encryption.Status();
        EncryptionOn = status.Enabled;
        EncryptionLocked = status.Locked;
        HasEncryptionKey = status.KeyId is not null && status.KeyIsHere;
        EncryptionTitle = status switch
        {
            { Locked: true } => "Encryption is on, but this PC doesn't have the key",
            { Enabled: true } => "New backups are encrypted",
            { KeyId: not null } => "New backups aren't encrypted",
            _ => "Backups aren't encrypted",
        };
        EncryptionDetail = status switch
        {
            { Locked: true } => "Backups fail until it is unlocked: they are never written unencrypted while encryption is on. Unlock with the recovery key or the password.",
            { Enabled: true } => $"AES-256, with key {status.KeyId}. Without the recovery key (or the password), nobody can open them.",
            { KeyId: not null } => "Backups encrypted before still need the recovery key: keep it.",
            _ => "Anyone who can read the backup folder can read the backups. Encryption keeps them private on a shared drive, a USB disk that could be lost, or a NAS.",
        };
        EncryptionPasswordText = status.HasPassword ? "A password unlocks them too." : "";
        EncryptionGlyph = status.Enabled ? "" : "";
    }

    private static bool IsEncryptionProperty(string? name) => name is nameof(EncryptionTitle) or nameof(EncryptionDetail) or nameof(EncryptionOn)
        or nameof(EncryptionLocked) or nameof(HasEncryptionKey) or nameof(EncryptionPasswordText) or nameof(EncryptionGlyph);

    private KeyActions ActionsFor(OffsiteKey key) => new(
        _session.Shell.CopyText,
        () =>
        {
            if (_session.Dialogs.PickSaveFile("Save the recovery key", $"WSL Backup Manager recovery key {key.Id}.txt", "Text file (*.txt)|*.txt") is not { } file)
                return false;
            try
            {
                File.WriteAllText(file, BackupKeys.KeyFileText(key, Environment.MachineName, _session.Time.GetLocalNow()));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _session.Dialogs.ShowError("Couldn't save the key", ex);
                return false;
            }
        });

    [RelayCommand]
    private void TurnOnEncryption()
    {
        var keys = _session.Services.Encryption;
        if (keys.Status() is { Enabled: false, KeyId: { } id, KeyIsHere: true } && keys.Find(id) is { } existing)
        {
            // It was on before: the same key again, so the backups made then and now open with the one recovery key.
            if (!_session.Dialogs.Confirm("Encrypt new backups again?",
                    $"New backups will be encrypted with the key you already have (key {id}). Your recovery key and password stay as they are.", "Turn on encryption"))
                return;
            keys.TurnOn(existing, RecoveryKey.LastGroup(existing));
            ShowEncryption();
            return;
        }
        if (keys.Status() is { Locked: true, KeyId: { } lockedId })
        {
            _session.Dialogs.ShowMessage("Unlock the key first",
                $"Encryption is on with key {lockedId}, which isn't on this PC. The backups made with it need it: unlock it with its recovery key or password (Unlock backups from another PC…).",
                MessageSeverity.Warning);
            return;
        }
        var key = keys.ProposeKey();
        var dialog = new EncryptionSetupDialogViewModel(key, keys.IsOffsiteKey(key), ActionsFor(key));
        if (!_session.Dialogs.Show(dialog))
            return;
        try
        {
            keys.TurnOn(key, dialog.LastGroup, dialog.ChosenPassword);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("Encryption wasn't turned on", ex);
        }
        ShowEncryption();
    }

    [RelayCommand(CanExecute = nameof(EncryptionOn))]
    private void TurnOffEncryption()
    {
        if (!_session.Dialogs.Confirm("Stop encrypting new backups?",
                "New backups will be written unencrypted. The backups encrypted until now stay encrypted and still need the recovery key, so keep it.",
                "Stop encrypting", destructive: true))
            return;
        _session.Services.Encryption.TurnOff();
        ShowEncryption();
    }

    [RelayCommand(CanExecute = nameof(HasEncryptionKey))]
    private void ShowRecoveryKey()
    {
        var keys = _session.Services.Encryption;
        string? password = null;
        string? problem = null;
        while (true)
        {
            if (keys.Status().HasPassword)
            {
                var ask = new EncryptionPasswordDialogViewModel(PasswordDialogMode.Ask, true, problem);
                if (!_session.Dialogs.Show(ask))
                    return;
                password = ask.Current;
            }
            try
            {
                var text = keys.ShowRecoveryKey(password);
                RecoveryKey.TryParse(text, out var key, out _);
                _session.Dialogs.Show(new RecoveryKeyDialogViewModel(text, ActionsFor(key!)));
                return;
            }
            catch (WbmException ex) when (keys.Status().HasPassword)
            {
                problem = ex.Message;
            }
            catch (WbmException ex)
            {
                _session.Dialogs.ShowError("Couldn't show the key", ex);
                return;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasEncryptionKey))]
    private void ChangeEncryptionPassword()
    {
        var keys = _session.Services.Encryption;
        string? problem = null;
        while (true)
        {
            var dialog = new EncryptionPasswordDialogViewModel(PasswordDialogMode.Change, keys.Status().HasPassword, problem);
            if (!_session.Dialogs.Show(dialog))
                return;
            try
            {
                keys.SetPassword(dialog.Remove ? null : dialog.Password, dialog.HasPassword ? dialog.Current : null);
                ShowEncryption();
                return;
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                problem = ex.Message;
            }
        }
    }

    [RelayCommand]
    private void UnlockBackups() => Unlock(_session);

    /// <summary>The unlock dialog, tried again with what went wrong until it works or is cancelled. True when a key was brought in.</summary>
    internal static bool Unlock(AppSession session)
    {
        string? problem = null;
        string? typed = null;
        while (true)
        {
            var dialog = new UnlockDialogViewModel(() => ReadKeyFile(session), problem, typed);
            if (!session.Dialogs.Show(dialog))
                return false;
            try
            {
                var key = session.Services.Encryption.Unlock(dialog.Secret);
                session.Dialogs.ShowMessage("Unlocked", $"Key {key.Id} is on this PC now: its encrypted backups can be restored, checked and browsed.", MessageSeverity.Success);
                session.NotifyDataChanged();
                return true;
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                problem = ex.Message;
                typed = dialog.RecoveryKeyText;
            }
        }
    }

    private static string? ReadKeyFile(AppSession session)
    {
        if (session.Dialogs.PickOpenFile("Open the saved recovery key", "Text file (*.txt)|*.txt|All files (*.*)|*.*") is not { } file)
            return null;
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.Dialogs.ShowError("Couldn't read that file", ex);
            return null;
        }
    }
}
