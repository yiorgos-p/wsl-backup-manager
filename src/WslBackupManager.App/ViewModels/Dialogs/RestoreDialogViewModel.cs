using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Restore a backup as a brand-new distro; nothing existing is touched.</summary>
public sealed partial class RestoreDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyList<string> _existing;
    private readonly IDialogService _dialogs;
    private readonly string _installRoot;

    public RestoreDialogViewModel(BackupEntry backup, IReadOnlyList<string> existingNames, AppSettings settings, IDialogService dialogs)
    {
        Backup = backup;
        _existing = existingNames;
        _dialogs = dialogs;
        _installRoot = settings.InstallRoot;
        NewName = NewDistroName.Suggest($"{backup.DistroName}-restored", existingNames);
        VerifyFirst = settings.VerifyBeforeRestore && CanVerify;
        Initialized();
    }

    public BackupEntry Backup { get; }
    public override string Title => "Restore as a new distro";
    public override string PrimaryButtonText => "Restore";

    public string BackupSummary =>
        $"{Backup.DistroName} · {Humanize.LocalTime(Backup.CreatedUtc)} · {Backup.Format?.WslFormatName() ?? "unknown"} · {Humanize.Bytes(Backup.SizeBytes)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory))]
    public partial string NewName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory), nameof(IsCustomLocation))]
    public partial string? Location { get; set; }

    public bool IsCustomLocation => Location is not null;
    public string InstallDirectory => Path.Combine(Location ?? _installRoot, NewName.Trim());

    /// <summary>Only backups with a recorded checksum can be checked quickly before restoring.</summary>
    public bool CanVerify => Backup.Metadata?.Sha256 is not null;

    [ObservableProperty]
    public partial bool VerifyFirst { get; set; }

    [RelayCommand]
    private void BrowseLocation()
    {
        if (_dialogs.PickFolder("Choose where to put the restored distro", Location ?? _installRoot) is { } folder)
            Location = folder;
    }

    [RelayCommand]
    private void UseDefaultLocation() => Location = null;

    protected override string? Validate() => NewDistroName.Problem(NewName, _existing);

    public RestoreRequest ToRequest() => new()
    {
        Backup = Backup,
        DistroName = NewName.Trim(),
        InstallDirectory = Location is null ? null : InstallDirectory,
        VerifyFirst = VerifyFirst,
    };
}
