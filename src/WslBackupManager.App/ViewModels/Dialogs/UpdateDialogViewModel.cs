using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Update one distro's packages, or every distro's (v0.16): what is run, a safety backup first, and consent to stop the running ones for it
/// (the safety backup is an export, which stops a distro).
/// </summary>
public sealed partial class UpdateDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyList<DistroInfo> _distros;

    /// <param name="distros">The distros to update; all of them can be (the caller left out the others, and says so in <paramref name="leftOut"/>).</param>
    /// <param name="leftOut">Distros that can't be updated here, with why: shown, not updated.</param>
    public UpdateDialogViewModel(IReadOnlyList<DistroInfo> distros, IReadOnlyList<string>? leftOut = null)
    {
        _distros = distros;
        LeftOut = leftOut ?? [];
        SafetyBackup = true;
        Initialized();
    }

    public bool IsBatch => _distros.Count != 1;

    public override string Title => IsBatch ? "Update every distro's packages" : $"Update {_distros[0].Name}'s packages";
    public override string PrimaryButtonText => "Update";
    public override double DialogWidth => 560;

    public string Heading => IsBatch
        ? $"{_distros.Count} distros, one after the other: {string.Join(", ", _distros.Select(d => d.Name))}."
        : $"{_distros[0].Name} is updated with its own package manager.";

    public IReadOnlyList<string> Notes => IsBatch
        ?
        [
            "Each distro's own package manager (apt, dnf, zypper, pacman or apk) runs as root, without questions. Changed configuration files keep your version.",
            "It needs the internet, and can take several minutes for each.",
            "Afterwards each has to start. One that doesn't is offered its safety backup, to put it back as it was.",
        ]
        :
        [
            "Its own package manager (apt, dnf, zypper, pacman or apk) runs as root, without questions. Changed configuration files keep your version.",
            "It needs the internet, and can take several minutes.",
            "Afterwards it has to start. If it doesn't, its safety backup can put it back as it was.",
        ];

    public IReadOnlyList<string> LeftOut { get; }

    public bool HasLeftOut => LeftOut.Count > 0;

    public IReadOnlyList<string> Running => _distros.Where(d => d.IsRunning).Select(d => d.Name).ToList();

    public bool AnyRunning => Running.Count > 0;

    /// <summary>The safety backup stops a running distro; only its owner may say so. Without a safety backup it is updated as it runs.</summary>
    public bool NeedsStop => AnyRunning && SafetyBackup;

    public string RunningText => Running.Count == 1
        ? $"{Running[0]} is running. Its safety backup stops it, so anything running inside it (terminals, servers, editors) ends. Save your work first."
        : $"{string.Join(", ", Running)} are running. Their safety backups stop them, so anything running inside them ends. Save your work first.";

    [ObservableProperty]
    public partial bool StopAndContinue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsStop))]
    public partial bool SafetyBackup { get; set; }

    public string SafetyHelp => "A backup is taken first and kept in your backups, marked Safety: the way back if the update leaves it broken.";

    protected override string? Validate()
    {
        if (_distros.Count == 0)
            return "There's no distro to update.";
        if (_distros.FirstOrDefault(d => !d.Registration.IsReady) is { } busy)
            return $"{busy.Name} is busy ({busy.StateText.ToLowerInvariant()}). Try again later.";
        return NeedsStop && !StopAndContinue ? "" : null;
    }

    public IReadOnlyList<UpdateRequest> ToRequests() =>
        _distros.Select(d => new UpdateRequest { Distro = d.Name, SafetyBackup = SafetyBackup, StopIfRunning = d.IsRunning && StopAndContinue }).ToList();
}
