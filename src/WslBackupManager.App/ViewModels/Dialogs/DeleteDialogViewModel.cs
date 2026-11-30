using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Delete a distro and its disk. The safety backup is on by default, the distro's name has to be typed, and what it takes with it is said.
/// </summary>
public sealed partial class DeleteDialogViewModel : DialogViewModel
{
    private readonly DistroInfo _distro;

    public DeleteDialogViewModel(DistroInfo distro)
    {
        _distro = distro;
        SafetyBackup = true;
        ConfirmationText = "";
        Initialized();
    }

    public override string Title => $"Delete {_distro.Name}";
    public override string PrimaryButtonText => "Delete";
    public override bool IsDestructive => true;
    public override double DialogWidth => 560;

    public string DistroName => _distro.Name;

    /// <summary>What goes, and what doesn't, in plain sentences.</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            var notes = new List<string>
            {
                $"{_distro.Name} and everything in it is removed, and so is its disk file. Your earlier backups of it stay where they are.",
            };
            if (_distro.IsRunning)
                notes.Add($"{_distro.Name} is running. It is stopped first (only it; other distros keep running).");
            if (_distro.IsDefault)
                notes.Add($"{_distro.Name} is the default distro. After this no distro is the default until you choose one.");
            if (_distro.Registration.IsStoreInstalled)
                notes.Add($"{_distro.Name} was installed from the Microsoft Store. Its data goes; the Store app stays, and can make a fresh one.");
            return notes;
        }
    }

    [ObservableProperty]
    public partial bool SafetyBackup { get; set; }

    public string SafetyHelp => "A backup is taken first and kept, marked Safety. If anything stops it, nothing is deleted. The distro then shows under Recently deleted, where Bring back restores it.";

    /// <summary>The app that manages this distro (Docker Desktop, say); deleting it breaks that app until it makes a new one.</summary>
    public string? ManagedBy => ToolOwnedDistros.OwnerOf(_distro.Name);

    public bool IsManagedByAnotherApp => ManagedBy is not null;

    public string ManagedWarning => ManagedBy is { } tool
        ? $"{_distro.Name} belongs to {tool}, which made it and expects to find it. Deleting it here breaks {tool} until it makes a new one; {tool}'s own settings can reset it properly."
        : "";

    [ObservableProperty]
    public partial bool DeleteManagedAnyway { get; set; }

    public string NoSafetyWarning => $"Without a safety backup there is no way back: {_distro.Name} and everything in it is gone for good.";

    [ObservableProperty]
    public partial string ConfirmationText { get; set; }

    public string ConfirmPrompt => $"Type {_distro.Name} to confirm.";

    protected override string? Validate()
    {
        if (!_distro.Registration.IsReady)
            return $"{_distro.Name} is busy ({_distro.StateText.ToLowerInvariant()}). Try again later.";
        if (IsManagedByAnotherApp && !DeleteManagedAnyway)
            return "";
        return string.Equals(ConfirmationText.Trim(), _distro.Name, StringComparison.Ordinal) ? null : "";
    }

    public DeleteRequest ToRequest() => new()
    {
        Distro = _distro.Name, SafetyBackup = SafetyBackup, StopIfRunning = _distro.IsRunning, EvenIfToolOwned = IsManagedByAnotherApp && DeleteManagedAnyway,
    };
}
