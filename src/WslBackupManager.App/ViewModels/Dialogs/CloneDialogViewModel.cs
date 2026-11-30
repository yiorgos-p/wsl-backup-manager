using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed partial class CloneDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyList<string> _existing;
    private readonly IDialogService _dialogs;
    private readonly string _installRoot;

    public CloneDialogViewModel(DistroInfo source, IReadOnlyList<string> existingNames, string installRoot, IDialogService dialogs)
    {
        Source = source;
        _existing = existingNames;
        _dialogs = dialogs;
        _installRoot = installRoot;
        NewName = NewDistroName.Suggest($"{source.Name}-copy", existingNames);
        Initialized();
    }

    public DistroInfo Source { get; }
    public override string Title => $"Clone {Source.Name}";
    public override string PrimaryButtonText => "Clone";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory))]
    public partial string NewName { get; set; }

    /// <summary>Parent folder for the clone; null means the install folder from Settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory), nameof(IsCustomLocation))]
    public partial string? Location { get; set; }

    public bool IsCustomLocation => Location is not null;
    public string InstallDirectory => Path.Combine(Location ?? _installRoot, NewName.Trim());

    public bool IsRunning => Source.IsRunning;

    [ObservableProperty]
    public partial bool StopAndContinue { get; set; }

    [RelayCommand]
    private void BrowseLocation()
    {
        if (_dialogs.PickFolder("Choose where to put the clone", Location ?? _installRoot) is { } folder)
            Location = folder;
    }

    [RelayCommand]
    private void UseDefaultLocation() => Location = null;

    protected override string? Validate() =>
        NewDistroName.Problem(NewName, _existing) ?? (IsRunning && !StopAndContinue ? "" : null);

    public CloneRequest ToRequest() => new()
    {
        SourceDistro = Source.Name,
        NewName = NewName.Trim(),
        InstallDirectory = Location is null ? null : InstallDirectory,
        WhenRunning = IsRunning && StopAndContinue ? RunningDistroPolicy.Stop : RunningDistroPolicy.Fail,
    };
}
