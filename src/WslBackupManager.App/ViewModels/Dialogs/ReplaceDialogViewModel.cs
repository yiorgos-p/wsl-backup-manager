using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Overwrite an existing distro with a backup: the one dangerous action. The user picks the target,
/// keeps (or knowingly drops) the safety snapshot, and types the target's name to confirm.
/// </summary>
public sealed partial class ReplaceDialogViewModel : DialogViewModel
{
    public ReplaceDialogViewModel(BackupEntry backup, IReadOnlyList<DistroInfo> distros, AppSettings settings)
    {
        Backup = backup;
        Targets = distros;
        // Only pre-select when the backup's own distro still exists; otherwise make the user choose.
        SelectedTarget = distros.FirstOrDefault(d => string.Equals(d.Name, backup.DistroName, StringComparison.OrdinalIgnoreCase));
        SafetySnapshot = true;
        VerifyFirst = settings.VerifyBeforeRestore && CanVerify;
        ConfirmationText = "";
        Initialized();
    }

    public BackupEntry Backup { get; }
    public override string Title => "Replace a distro with this backup";
    public override string PrimaryButtonText => "Replace";
    public override bool IsDestructive => true;
    public override double DialogWidth => 560;

    public string BackupSummary =>
        $"{Backup.DistroName} · {Humanize.LocalTime(Backup.CreatedUtc)} · {Backup.Format?.WslFormatName() ?? "unknown"} · {Humanize.Bytes(Backup.SizeBytes)}";

    public IReadOnlyList<DistroInfo> Targets { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetName), nameof(HasTarget), nameof(ConfirmPrompt), nameof(TargetNotes), nameof(HasTargetNotes), nameof(SnapshotWarning))]
    public partial DistroInfo? SelectedTarget { get; set; }

    public string TargetName => SelectedTarget?.Name ?? "";
    public bool HasTarget => SelectedTarget is not null;

    [ObservableProperty]
    public partial bool SafetySnapshot { get; set; }

    public bool CanVerify => Backup.Metadata?.Sha256 is not null;

    [ObservableProperty]
    public partial bool VerifyFirst { get; set; }

    [ObservableProperty]
    public partial string ConfirmationText { get; set; }

    public string ConfirmPrompt => SelectedTarget is null ? "Pick a distro first." : $"Type {SelectedTarget.Name} to confirm.";

    public string SnapshotWarning => $"Without a safety snapshot there's no way back: if the restore fails, {(SelectedTarget is null ? "the distro" : SelectedTarget.Name)} and everything in it is gone for good.";

    /// <summary>Things worth knowing about the chosen target before going ahead.</summary>
    public IReadOnlyList<string> TargetNotes
    {
        get
        {
            if (SelectedTarget is not { } target)
                return [];
            var notes = new List<string>
            {
                $"Everything currently in {target.Name} is replaced by the backup's contents.",
            };
            if (target.IsRunning)
                notes.Add($"{target.Name} is running and will be shut down.");
            if (target.Registration.IsStoreInstalled)
                notes.Add($"{target.Name} was installed from the Microsoft Store. The restored copy goes in your install folder, and its Start-menu shortcut may stop opening it.");
            if (!string.Equals(target.Name, Backup.DistroName, StringComparison.OrdinalIgnoreCase))
                notes.Add($"This backup was taken from {Backup.DistroName}, not {target.Name}.");
            return notes;
        }
    }

    public bool HasTargetNotes => TargetNotes.Count > 0;

    partial void OnSelectedTargetChanged(DistroInfo? value) => ConfirmationText = "";

    protected override string? Validate()
    {
        if (SelectedTarget is not { } target)
            return "";
        if (!target.Registration.IsReady)
            return $"{target.Name} is busy ({target.StateText.ToLowerInvariant()}). Try again later.";
        if (Backup.Format == BackupFormat.Vhd && target.Version < 2)
            return "A disk-image backup can only replace a WSL 2 distro.";
        return string.Equals(ConfirmationText.Trim(), target.Name, StringComparison.Ordinal) ? null : "";
    }

    public ReplaceRequest ToRequest() => new()
    {
        Backup = Backup,
        TargetDistro = SelectedTarget!.Name,
        SafetySnapshot = SafetySnapshot,
        VerifyFirst = VerifyFirst,
    };
}
