using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>What the key dialogs can do outside themselves: copy text, save the key file. Given by the page that opens them.</summary>
public sealed record KeyActions(Func<string, bool> Copy, Func<bool> SaveKeyFile);

/// <summary>
/// Turning encryption on: the recovery key, shown once with what losing it means, to copy or save; an optional password; and its last
/// 5 characters typed back with "I have saved it" ticked, before anything is turned on.
/// </summary>
public sealed partial class EncryptionSetupDialogViewModel : DialogViewModel
{
    private readonly KeyActions _actions;

    public EncryptionSetupDialogViewModel(OffsiteKey key, bool sameAsOffsite, KeyActions actions)
    {
        _actions = actions;
        Key = key;
        RecoveryKeyText = RecoveryKey.Format(key);
        SameAsOffsite = sameAsOffsite;
        LastGroup = Password = ConfirmPassword = "";
        Initialized();
    }

    public OffsiteKey Key { get; }
    public string RecoveryKeyText { get; }
    public bool SameAsOffsite { get; }
    public override string Title => "Turn on encryption";
    public override string PrimaryButtonText => "Turn on encryption";
    public override double DialogWidth => 640;

    public string Warning =>
        "This key is the only way to open your encrypted backups. If you lose it, nobody can open them: not you, not the app, not its author. " +
        "Keep it somewhere other than this PC and the backup drive: a password manager, a USB stick in a drawer, or printed on paper.";

    public string SameKeyNote => "It is the same key as your off-site copies': one key to keep, not two.";

    [ObservableProperty]
    public partial string? CopyNote { get; private set; }

    [ObservableProperty]
    public partial bool Saved { get; set; }

    [ObservableProperty]
    public partial string LastGroup { get; set; }

    [ObservableProperty]
    public partial bool UsePassword { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    public partial string ConfirmPassword { get; set; }

    public string PasswordNote =>
        $"On another PC, the password unlocks the backups as the recovery key does. It is kept, sealed, in the backup folder, where anyone holding " +
        $"the drive can try passwords against it: use {BackupKeys.MinimumPasswordLength} characters or more, a few unrelated words for example. The recovery key still works too.";

    [RelayCommand]
    private void CopyKey() => CopyNote = _actions.Copy(RecoveryKeyText) ? "Copied. Paste it somewhere safe, away from this PC." : "Couldn't reach the clipboard; select the key and copy it.";

    [RelayCommand]
    private void SaveKey()
    {
        if (_actions.SaveKeyFile())
            CopyNote = "Saved. Move the file off this PC (or print it) and keep it apart from the backups.";
    }

    /// <summary>The password to set, or null for none.</summary>
    public string? ChosenPassword => UsePassword ? Password : null;

    protected override string? Validate()
    {
        if (UsePassword)
        {
            if (Password.Length == 0)
                return "";
            if (Password.Length < BackupKeys.MinimumPasswordLength)
                return $"Use a password of at least {BackupKeys.MinimumPasswordLength} characters.";
            if (Password != ConfirmPassword)
                return ConfirmPassword.Length == 0 ? "" : "The two passwords differ.";
        }
        if (!Saved)
            return "";
        var typed = LastGroup.Trim();
        if (typed.Length == 0)
            return "";
        return RecoveryKey.TryParse(RecoveryKeyText[..^5] + typed, out var back, out _) && back!.Id == Key.Id
            ? null
            : typed.Length < 5 ? "" : "That isn't the end of the key above. Look at the copy you saved.";
    }
}

/// <summary>The recovery key shown again (Settings → Encryption), with the same warning.</summary>
public sealed partial class RecoveryKeyDialogViewModel : DialogViewModel
{
    private readonly KeyActions _actions;

    public RecoveryKeyDialogViewModel(string recoveryKey, KeyActions actions)
    {
        _actions = actions;
        RecoveryKeyText = recoveryKey;
        Initialized();
    }

    public string RecoveryKeyText { get; }
    public override string Title => "Your recovery key";
    public override string PrimaryButtonText => "Done";
    public override string? CloseButtonText => null;
    public override double DialogWidth => 640;

    public string Warning =>
        "This key is the only way to open your encrypted backups. If you lose it, nobody can open them. Keep it somewhere other than this PC and the backup drive.";

    [ObservableProperty]
    public partial string? CopyNote { get; private set; }

    [RelayCommand]
    private void CopyKey() => CopyNote = _actions.Copy(RecoveryKeyText) ? "Copied." : "Couldn't reach the clipboard; select the key and copy it.";

    [RelayCommand]
    private void SaveKey()
    {
        if (_actions.SaveKeyFile())
            CopyNote = "Saved. Move the file off this PC and keep it apart from the backups.";
    }
}

public enum PasswordDialogMode
{
    /// <summary>The password, to see the recovery key.</summary>
    Ask,

    /// <summary>Set, change or remove it.</summary>
    Change,
}

public sealed partial class EncryptionPasswordDialogViewModel : DialogViewModel
{
    public EncryptionPasswordDialogViewModel(PasswordDialogMode mode, bool hasPassword, string? problem = null)
    {
        Mode = mode;
        HasPassword = hasPassword;
        Problem = problem;
        Current = Password = ConfirmPassword = "";
        Initialized();
    }

    public PasswordDialogMode Mode { get; }
    public bool HasPassword { get; }
    public bool IsChange => Mode == PasswordDialogMode.Change;
    public bool AsksCurrent => HasPassword;
    public string? Problem { get; }

    public override string Title => Mode == PasswordDialogMode.Ask ? "Enter the password" : HasPassword ? "Change the password" : "Set a password";
    public override string PrimaryButtonText => Mode == PasswordDialogMode.Ask ? "Show the key" : Remove ? "Remove the password" : "Save";

    public string Explanation => Mode == PasswordDialogMode.Ask
        ? "The recovery key is shown once the password is given."
        : $"On another PC, the password unlocks the backups as the recovery key does. It is kept, sealed, in the backup folder, where anyone with the drive " +
          $"can try passwords against it: use {BackupKeys.MinimumPasswordLength} characters or more. The recovery key keeps working either way.";

    public string CurrentLabel => Mode == PasswordDialogMode.Ask ? "Password" : "Current password";

    [ObservableProperty]
    public partial string Current { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText))]
    public partial bool Remove { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    public partial string ConfirmPassword { get; set; }

    protected override string? Validate()
    {
        if (AsksCurrent && Current.Length == 0)
            return "";
        if (Mode == PasswordDialogMode.Ask || Remove)
            return null;
        if (Password.Length == 0)
            return "";
        if (Password.Length < BackupKeys.MinimumPasswordLength)
            return $"Use at least {BackupKeys.MinimumPasswordLength} characters.";
        return Password == ConfirmPassword ? null : ConfirmPassword.Length == 0 ? "" : "The two passwords differ.";
    }
}

/// <summary>On a new PC: the recovery key (typed, pasted, or read from the saved file) or the password, to bring the key back.</summary>
public sealed partial class UnlockDialogViewModel : DialogViewModel
{
    private readonly Func<string?> _openKeyFile;

    public UnlockDialogViewModel(Func<string?> openKeyFile, string? problem = null, string? recoveryKey = null)
    {
        _openKeyFile = openKeyFile;
        Problem = problem;
        RecoveryKeyText = recoveryKey ?? "";
        Password = "";
        Initialized();
    }

    public override string Title => "Unlock encrypted backups";
    public override string PrimaryButtonText => "Unlock";
    public override double DialogWidth => 600;

    public string Explanation =>
        "Encrypted backups open with the recovery key you saved when encryption was turned on, or with the password, if one was set. " +
        "The key is then kept in Windows' Credential Manager on this PC.";

    /// <summary>Why the last try didn't work.</summary>
    public string? Problem { get; }

    [ObservableProperty]
    public partial string RecoveryKeyText { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    /// <summary>What to unlock with: the key when one is given, else the password.</summary>
    public string Secret => RecoveryKeyText.Trim().Length > 0 ? RecoveryKeyText : Password;

    [RelayCommand]
    private void OpenKeyFile()
    {
        if (_openKeyFile() is { } text)
            RecoveryKeyText = BackupKeys.FindRecoveryKey(text) ?? text.Trim();
    }

    protected override string? Validate()
    {
        if (RecoveryKeyText.Trim().Length == 0)
            return Password.Length == 0 ? "" : null;
        return BackupKeys.FindRecoveryKey(RecoveryKeyText) is { } found && !RecoveryKey.TryParse(found, out _, out var problem)
            ? (found.Replace("-", "").Replace(" ", "").Length < 55 ? "" : problem)
            : null;
    }
}
