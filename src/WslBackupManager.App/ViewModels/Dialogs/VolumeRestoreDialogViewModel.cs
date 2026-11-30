using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Restore a volume backup: into a new volume (under its old name or another), or into one that exists.</summary>
public sealed partial class VolumeRestoreDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyList<VolumeInfo> _volumes;

    public VolumeRestoreDialogViewModel(ContainerBackupEntry backup, IReadOnlyList<VolumeInfo> volumes, AppSettings settings)
    {
        Backup = backup;
        _volumes = volumes;
        VolumeName = Exists(backup.Source) ? Suggest(backup.Source) : backup.Source;
        VerifyFirst = settings.VerifyBeforeRestore && CanVerify;
        Initialized();
    }

    public ContainerBackupEntry Backup { get; }
    public override string Title => $"Restore volume {Backup.Source}";
    public override string PrimaryButtonText => "Restore";
    public string Glyph => ContainerGlyphs.Volume;

    public string BackupSummary => $"Volume {Backup.Source} · {Humanize.LocalTime(Backup.CreatedUtc)} · {Humanize.Bytes(Backup.SizeBytes)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameError), nameof(ExistsNote), nameof(ExistingVolume), nameof(Note))]
    public partial string VolumeName { get; set; }

    /// <summary>Fill a volume that is already there instead of making a new one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameError), nameof(Note))]
    public partial bool AllowExisting { get; set; }

    public bool ExistingVolume => Exists(VolumeName.Trim());

    public string? NameError => ContainerBackupService.ValidateVolumeName(VolumeName.Trim())
        ?? (ExistingVolume && !AllowExisting ? $"There's already a volume named '{VolumeName.Trim()}'. Pick another name, or tick the box to fill it." : null);

    public string? ExistsNote => ExistingVolume
        ? "Files in the backup replace files with the same name in the volume; files the backup doesn't have stay as they are. Stop any container that uses it first."
        : null;

    public string Note => ExistingVolume && AllowExisting
        ? $"The files go into {VolumeName.Trim()}, which exists."
        : $"A new volume, {VolumeName.Trim()}, is made and filled. Nothing you have now is changed.";

    public bool CanVerify => Backup.Metadata?.Sha256 is not null;

    [ObservableProperty]
    public partial bool VerifyFirst { get; set; }

    protected override string? Validate() => NameError;

    public ContainerRestoreRequest ToRequest() => new()
    {
        Backup = Backup,
        VolumeName = VolumeName.Trim(),
        AllowExistingVolume = ExistingVolume && AllowExisting,
        VerifyFirst = VerifyFirst,
    };

    private bool Exists(string name) => _volumes.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

    private string Suggest(string source)
    {
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? $"{source}-restored" : $"{source}-restored-{i}";
            if (!Exists(candidate))
                return candidate;
        }
    }
}
