using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Back up one container (its files and settings) or one image (its layers and name).</summary>
public sealed partial class ContainerBackupDialogViewModel : DialogViewModel
{
    private ContainerBackupDialogViewModel(ContainerBackupKind kind, string source, string? detail, bool isRunning, ContainerCatalog catalog)
    {
        Kind = kind;
        Source = source;
        SourceDetail = detail;
        IsRunning = isRunning;
        Compress = true;
        Notes = "";
        // Every backup of one container or image goes in the same folder; the file name adds the time.
        Destination = Path.GetDirectoryName(catalog.CreateTargetPath(kind, source, DateTime.Now, compressed: true)) ?? catalog.Root;
        Initialized();
    }

    public static ContainerBackupDialogViewModel ForContainer(ContainerInfo container, ContainerCatalog catalog) =>
        new(ContainerBackupKind.Container, container.Name, container.Image, container.IsRunning, catalog);

    public static ContainerBackupDialogViewModel ForImage(ImageInfo image, ContainerCatalog catalog) =>
        new(ContainerBackupKind.Image, image.Reference, null, false, catalog);

    /// <param name="runningUsers">The running containers that use the volume; they have to be stopped for a backup that can be trusted.</param>
    public static ContainerBackupDialogViewModel ForVolume(VolumeInfo volume, ContainerCatalog catalog, IReadOnlyList<string> runningUsers) =>
        new(ContainerBackupKind.Volume, volume.Name, null, runningUsers.Count > 0, catalog) { RunningUsers = runningUsers };

    /// <summary>For a volume: the running containers that use it.</summary>
    public IReadOnlyList<string> RunningUsers { get; private init; } = [];

    public bool IsVolume => Kind == ContainerBackupKind.Volume;
    public string RunningTitle => IsVolume ? "Running containers use this volume" : "This container is running";
    public string RunningMessage => IsVolume
        ? $"A backup taken while {string.Join(", ", RunningUsers)} {(RunningUsers.Count == 1 ? "writes" : "write")} to it could catch files half written. " +
          "They're stopped while the files are read and started again straight afterwards. Whatever they serve is unavailable for that time."
        : "To back it up, it's stopped while its files are exported and started again straight afterwards. Whatever it serves is unavailable for that time.";
    public string StopLabel => IsVolume ? "Stop them for the backup and start them again" : "Stop it for the backup and start it again";

    public ContainerBackupKind Kind { get; }
    public bool IsContainer => Kind == ContainerBackupKind.Container;
    public string Glyph => ContainerGlyphs.For(Kind);

    /// <summary>The container's name, or the image reference.</summary>
    public string Source { get; }

    /// <summary>For a container, the image it runs.</summary>
    public string? SourceDetail { get; }

    public override string Title => IsContainer ? $"Back up container {Source}" : IsVolume ? $"Back up volume {Source}" : $"Back up image {Source}";
    public override string PrimaryButtonText => "Back up";

    public string WhatsIncluded => IsContainer
        ? "Saves the container's files and its settings (command, environment, ports, labels, mounts), so it can be recreated later. "
          + "Volume contents aren't included: back the volumes up on their own."
        : IsVolume
            ? "Saves the files in the volume, with their owners and permissions. A throwaway container reads it (the image set by the volumeHelperImage setting, alpine by default; it's pulled the first time)."
            : "Saves the image with all its layers and its name, so it can be loaded back exactly as it is.";

    public bool IsRunning { get; }

    /// <summary>Exporting needs the container stopped; Core stops it and starts it again, but only with consent.</summary>
    [ObservableProperty]
    public partial bool StopAndRestart { get; set; }

    [ObservableProperty]
    public partial bool Compress { get; set; }

    [ObservableProperty]
    public partial string Notes { get; set; }

    public string NotesExample => IsContainer || IsVolume ? "For example, \"before upgrading the database\"." : "For example, \"the last version that worked\".";

    public string Destination { get; }

    protected override string? Validate() => IsRunning && !StopAndRestart ? "" : null;

    public ContainerBackupRequest ToRequest() => new()
    {
        Kind = Kind,
        Source = Source,
        Compress = Compress,
        Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim(),
        // Fail (not Stop) when it wasn't running here: if it starts meanwhile, the user gets asked again.
        WhenRunning = IsRunning && StopAndRestart ? RunningDistroPolicy.Stop : RunningDistroPolicy.Fail,
    };
}
