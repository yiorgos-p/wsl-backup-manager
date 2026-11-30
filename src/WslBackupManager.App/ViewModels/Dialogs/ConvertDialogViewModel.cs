using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Convert a distro between WSL 1 and WSL 2: what changes, a safety backup, and consent to stop it if it runs.</summary>
public sealed partial class ConvertDialogViewModel : DialogViewModel
{
    private readonly DistroInfo _distro;

    public ConvertDialogViewModel(DistroInfo distro)
    {
        _distro = distro;
        TargetVersion = distro.Version == 2 ? 1 : 2;
        SafetyBackup = true;
        Initialized();
    }

    /// <summary>The version it is converted to: always the other one.</summary>
    public int TargetVersion { get; }

    public override string Title => $"Convert {_distro.Name} to WSL {TargetVersion}";
    public override string PrimaryButtonText => "Convert";
    public override double DialogWidth => 560;

    public string Heading => $"{_distro.Name} is WSL {_distro.Version} now.";

    public IReadOnlyList<string> Notes => TargetVersion == 2
        ?
        [
            "WSL 2 runs a real Linux kernel in a lightweight virtual machine. Linux files are much faster, systemd and Docker work, and the distro gets a disk image (ext4.vhdx).",
            "Reading Windows files from Linux (under /mnt/c) is slower than in WSL 1.",
            "It can take several minutes for a large distro, and the distro can't be used meanwhile.",
        ]
        :
        [
            "WSL 1 translates Linux calls into Windows calls. Reading Windows files from Linux is faster, and no virtual machine is used.",
            "Not everything works: no systemd, no Docker, and some programs need a real kernel. Move, Resize and Compact don't apply to it (it has no disk image).",
            "It can take several minutes for a large distro, and the distro can't be used meanwhile.",
        ];

    public bool IsRunning => _distro.IsRunning;

    /// <summary>A running distro is stopped for the conversion; only its owner may say so.</summary>
    [ObservableProperty]
    public partial bool StopAndContinue { get; set; }

    [ObservableProperty]
    public partial bool SafetyBackup { get; set; }

    public string SafetyHelp => "A backup is taken first and kept in your backups, marked Safety, in case the conversion goes wrong or you don't like the result.";

    protected override string? Validate()
    {
        if (!_distro.Registration.IsReady)
            return $"{_distro.Name} is busy ({_distro.StateText.ToLowerInvariant()}). Try again later.";
        return IsRunning && !StopAndContinue ? "" : null;
    }

    public ConvertRequest ToRequest() => new() { Distro = _distro.Name, Version = TargetVersion, SafetyBackup = SafetyBackup, StopIfRunning = IsRunning && StopAndContinue };
}
