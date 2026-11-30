using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Restore a container or image backup. An image backup is simply loaded back. A container backup becomes an
/// image, and optionally a new container with the original settings, which is created but not started.
/// </summary>
public sealed partial class ContainerRestoreDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyList<ContainerInfo> _containers;
    private readonly IReadOnlyList<ImageInfo> _images;

    public ContainerRestoreDialogViewModel(ContainerBackupEntry backup, string defaultImageReference,
        IReadOnlyList<ContainerInfo> containers, IReadOnlyList<ImageInfo> images, AppSettings settings)
    {
        Backup = backup;
        _containers = containers;
        _images = images;
        ImageReference = defaultImageReference;
        RecreateName = SuggestName(backup.Source, containers);
        RecreateContainer = CanRecreate;
        VerifyFirst = settings.VerifyBeforeRestore && CanVerify;
        Initialized();
    }

    public ContainerBackupEntry Backup { get; }
    public bool IsImage => Backup.Kind == ContainerBackupKind.Image;
    public bool IsContainer => !IsImage;

    public override string Title => IsImage ? $"Restore image {Backup.Source}" : $"Restore container {Backup.Source}";
    public override string PrimaryButtonText => IsImage ? "Load image" : "Restore";
    public override double DialogWidth => 560;

    public string Glyph => ContainerGlyphs.For(Backup.Kind);

    public string BackupSummary =>
        $"{(IsImage ? "Image" : "Container")} {Backup.Source} · {Humanize.LocalTime(Backup.CreatedUtc)} · {Humanize.Bytes(Backup.SizeBytes)}";

    // ---- image backups ----

    public string LoadText => $"Loads {Backup.Source} back into wslc with its original name and layers.";

    public string? LoadReplacesNote => IsImage && ImageExists(Backup.Source)
        ? $"There's already an image called {Backup.Source}. After loading, that name points at the image from the backup."
        : null;

    // ---- container backups ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ImageReferenceError), nameof(ImageReplacesNote))]
    public partial string ImageReference { get; set; }

    public string? ImageReferenceError => IsContainer ? ContainerBackupService.ValidateImageReference(ImageReference.Trim()) : null;

    public string? ImageReplacesNote => IsContainer && ImageReferenceError is null && ImageExists(ImageReference.Trim())
        ? $"There's already an image called {ImageReference.Trim()}. After the restore, that name points at the restored image."
        : null;

    /// <summary>Only backups that saved the container's settings (wslc inspect) can bring the container back.</summary>
    public bool CanRecreate => Backup.CanRecreateContainer;

    public string? CannotRecreateReason => IsContainer && !CanRecreate
        ? "This backup has no saved container settings (it may have been copied in by hand), so it can only be restored as an image. You can create a container from that image yourself."
        : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecreateNameError), nameof(WillRecreate))]
    public partial bool RecreateContainer { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecreateNameError))]
    public partial string RecreateName { get; set; }

    public bool WillRecreate => IsContainer && CanRecreate && RecreateContainer;

    public string? RecreateNameError => WillRecreate ? NameProblem(RecreateName.Trim(), _containers) : null;

    public string RecreateNote =>
        "The container gets its original command, environment, ports, labels and mounts. It's created but not started. "
        + "Volumes are attached again by name; their files are in the volume backups, which you restore separately.";

    // ---- both ----

    /// <summary>Only backups with a recorded checksum can be checked quickly before restoring.</summary>
    public bool CanVerify => Backup.Metadata?.Sha256 is not null;

    [ObservableProperty]
    public partial bool VerifyFirst { get; set; }

    protected override string? Validate() => IsImage ? null : ImageReferenceError ?? RecreateNameError;

    public ContainerRestoreRequest ToRequest() => new()
    {
        Backup = Backup,
        ImageReference = IsImage ? null : ImageReference.Trim(),
        RecreateAs = WillRecreate ? RecreateName.Trim() : null,
        VerifyFirst = VerifyFirst,
    };

    /// <summary>
    /// A user-facing problem with <paramref name="name"/> as a new container's name, or null. Mirrors Core: a name is
    /// taken if a container has it (ignoring case) or it's the start of a container's id, which wslc would resolve first.
    /// </summary>
    public static string? NameProblem(string? name, IEnumerable<ContainerInfo> containers)
    {
        if (ContainerBackupService.ValidateContainerName(name) is { } error)
            return error;
        var list = containers.ToList();
        if (list.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return $"There's already a container named '{name}'.";
        if (name!.Length >= 4 && list.Any(c => c.Id.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
            return $"'{name}' is the start of an existing container's ID, so wslc would mix them up. Pick another name.";
        return null;
    }

    /// <summary>The original name when it's free (the container is gone), otherwise name-restored, name-restored-2...</summary>
    public static string SuggestName(string source, IReadOnlyList<ContainerInfo> containers)
    {
        if (NameProblem(source, containers) is null)
            return source;
        var stem = ContainerBackupService.ValidateContainerName(source) is null ? source : "container";
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? $"{stem}-restored" : $"{stem}-restored-{i}";
            if (NameProblem(candidate, containers) is null)
                return candidate;
        }
    }

    private bool ImageExists(string reference)
    {
        var withTag = reference.Contains(':') || reference.Contains('@') ? reference : reference + ":latest";
        return _images.Any(i => string.Equals(i.Reference, reference, StringComparison.OrdinalIgnoreCase)
            || string.Equals(i.Reference, withTag, StringComparison.OrdinalIgnoreCase));
    }
}
