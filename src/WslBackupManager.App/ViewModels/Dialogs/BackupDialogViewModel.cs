using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed partial class BackupDialogViewModel : DialogViewModel
{
    private readonly IDialogService _dialogs;
    private readonly string _defaultRoot;
    private readonly IncrementOptions _increments;

    public BackupDialogViewModel(DistroInfo distro, WslCapabilities capabilities, AppSettings settings, IDialogService dialogs)
    {
        _dialogs = dialogs;
        _defaultRoot = settings.BackupRoot;
        Distro = distro;
        Formats = FormatChoice.For(capabilities, distro.Version, settings.Advanced, settings.DefaultFormat);
        SelectedFormat = FormatChoice.Preferred(Formats, settings.DefaultFormat);
        Notes = "";
        Live = settings.MethodFor(distro.Name) == BackupMethod.Live;
        _increments = settings.IncrementsFor(distro.Name);
        Initialized();
    }

    public DistroInfo Distro { get; }
    public override string Title => $"Back up {Distro.Name}";
    public override string PrimaryButtonText => "Back up";

    public IReadOnlyList<FormatChoice> Formats { get; }

    [ObservableProperty]
    public partial FormatChoice SelectedFormat { get; set; }

    [ObservableProperty]
    public partial string Notes { get; set; }

    public bool IsRunning => Distro.IsRunning;

    /// <summary>Back up while it runs (tar inside it) rather than with wsl --export. Starts as the distro's options say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Export), nameof(ShowsRunningWarning), nameof(MethodNote), nameof(ShowsFullChoice), nameof(IncrementNote))]
    public partial bool Live { get; set; }

    /// <summary>The other choice of the pair: with wsl --export, which stops the distro.</summary>
    public bool Export
    {
        get => !Live;
        set
        {
            if (value)
                Live = false;
        }
    }

    public string LiveLabel => "Live: it keeps running";

    public string LiveText => "tar runs inside the distro and the backup streams out, so nothing stops. tar or tar.gz; what you leave out in Backup settings is left out. "
                              + "Files that change while it is read are as they were then. Needs tar inside the distro."
                              + (IsRunning ? "" : " The distro is started for the backup and stopped again.");

    public string ExportLabel => "Export: it is stopped first";

    public string ExportText => "wsl --export. Stops the distro if it's running. Any format, a VHDX disk image included (the fastest to restore).";

    /// <summary>Make this one a new full backup that starts a new chain.</summary>
    [ObservableProperty]
    public partial bool StartNewFull { get; set; }

    /// <summary>Only a live backup, with incremental backups on for this distro, can be an increment.</summary>
    public bool ShowsFullChoice => Live && _increments.Enabled;

    public string IncrementNote => !_increments.Enabled
        ? ""
        : Live
            ? $"Incremental backups are on for this distro ({_increments.Describe()}): this one is an increment unless a new full backup is due."
            : IncrementHelp.ExportAlwaysFull;

    public string StartNewFullHelp => IncrementHelp.StartNewFullNow;

    /// <summary>Only an export stops the distro.</summary>
    public bool ShowsRunningWarning => IsRunning && !Live;

    public string MethodNote => Live
        ? (IsRunning ? "It keeps running. tar or tar.gz; its exclusions apply." : "It's started for the backup and stopped again. tar or tar.gz; its exclusions apply.")
        : "With wsl --export: any format, but it stops the distro if it's running.";

    partial void OnLiveChanged(bool value)
    {
        // A live backup is a tar stream: tar.gz unless plain tar was picked.
        if (value && SelectedFormat?.Format is not (BackupFormat.Tar or BackupFormat.TarGz)
            && Formats.FirstOrDefault(f => f.Format == BackupFormat.TarGz && f.IsEnabled) is { } tarGz)
            SelectedFormat = tarGz;
    }

    /// <summary>Exporting shuts a running distro down, so the user has to say that's OK.</summary>
    [ObservableProperty]
    public partial bool StopAndContinue { get; set; }

    /// <summary>A one-off folder (USB drive, share); null means the usual backup folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DestinationText), nameof(IsCustomDestination))]
    public partial string? DestinationRoot { get; set; }

    public bool IsCustomDestination => DestinationRoot is not null;
    public string DestinationText => Path.Combine(DestinationRoot ?? _defaultRoot, Distro.Name);

    [RelayCommand]
    private void BrowseDestination()
    {
        if (_dialogs.PickFolder("Choose where to save this backup", DestinationRoot ?? _defaultRoot) is { } folder)
            DestinationRoot = folder;
    }

    [RelayCommand]
    private void UseDefaultDestination() => DestinationRoot = null;

    protected override string? Validate()
    {
        if (Live && SelectedFormat?.Format is not (BackupFormat.Tar or BackupFormat.TarGz))
            return "A live backup is tar or tar.gz.";
        if (SelectedFormat is not { IsEnabled: true } && !(Live && SelectedFormat?.Format == BackupFormat.TarGz))
            return "Pick a format.";
        if (ShowsRunningWarning && !StopAndContinue)
            return "";
        return null;
    }

    public BackupRequest ToRequest() => new()
    {
        DistroName = Distro.Name,
        Format = SelectedFormat.Format,
        Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim(),
        // Fail (not Stop) when it wasn't running here: if it starts meanwhile, the user gets asked again.
        WhenRunning = IsRunning && StopAndContinue ? RunningDistroPolicy.Stop : RunningDistroPolicy.Fail,
        DestinationRoot = DestinationRoot,
        Method = Live ? BackupMethod.Live : BackupMethod.Export,
        ForceFull = ShowsFullChoice && StartNewFull,
    };
}
