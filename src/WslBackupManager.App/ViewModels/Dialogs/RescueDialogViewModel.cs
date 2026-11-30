using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>One thing Diagnose found.</summary>
public sealed class RescueFindingRow(RescueFinding finding)
{
    public RescueFinding Finding { get; } = finding;
    public string Title => Finding.Title;
    public string? Detail => Finding.Detail;
    public FindingLevel Level => Finding.Level;

    /// <summary>Segoe Fluent Icons: a tick, an info sign, a warning, an error.</summary>
    public string Glyph => Level switch
    {
        FindingLevel.Good => "",
        FindingLevel.Note => "",
        FindingLevel.Warning => "",
        _ => "",
    };
}

/// <summary>One thing that can be done, as a choice.</summary>
public sealed partial class RescueFixOption(RescueFix fix, Action changed) : ObservableObject
{
    public RescueFix Fix { get; } = fix;
    public string Title => Fix.Title;
    public string Detail => Fix.Detail;
    public bool Recommended => Fix.Recommended;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>
/// v0.13: what Diagnose found about a distro that won't start (or starts badly), and the ways back, one chosen. A fix that writes into
/// the distro copies its disk first (on by default).
/// </summary>
public sealed partial class RescueDialogViewModel : DialogViewModel
{
    private readonly IDialogService _dialogs;

    public RescueDialogViewModel(Diagnosis diagnosis, IDialogService dialogs)
    {
        Diagnosis = diagnosis;
        _dialogs = dialogs;
        Findings = diagnosis.Findings.Select(f => new RescueFindingRow(f)).ToList();
        Fixes = diagnosis.Fixes.Select(f => new RescueFixOption(f, Revalidate)).ToList();
        if (Fixes.FirstOrDefault(f => f.Recommended) is { } first && !diagnosis.IsHealthy)
            first.IsSelected = true;
        DiskPath = diagnosis.Fixes.FirstOrDefault(f => f.Kind == RescueFixKind.PointAtDisk)?.Path;
        SafetyCopy = true;
        Initialized();
    }

    public Diagnosis Diagnosis { get; }
    public IReadOnlyList<RescueFindingRow> Findings { get; }
    public IReadOnlyList<RescueFixOption> Fixes { get; }
    public bool HasFixes => Fixes.Count > 0;

    public override string Title => $"Diagnose {Diagnosis.Distro}";
    public override double DialogWidth => 680;
    public override string? CloseButtonText => "Close";

    public override string PrimaryButtonText => Selected?.Fix.Kind switch
    {
        null => "Close",
        RescueFixKind.RestoreBackup => "Restore…",
        RescueFixKind.RootTerminal => "Open terminal",
        _ => "Fix it",
    };

    public string Headline => Diagnosis.Summary;

    public MessageSeverity Severity => Diagnosis.IsHealthy ? MessageSeverity.Success
        : Diagnosis.Starts ? MessageSeverity.Warning : MessageSeverity.Error;

    /// <summary>WSL's own words, when it said something.</summary>
    public string? WslMessage => Diagnosis.WslMessage is { Length: > 0 } m ? $"WSL said: {m}" : null;

    public RescueFixOption? Selected => Fixes.FirstOrDefault(f => f.IsSelected);

    /// <summary>The selected fix writes into the distro or its disk: offer the copy.</summary>
    public bool OffersCopy => Selected?.Fix.ChangesTheDistro == true;

    [ObservableProperty]
    public partial bool SafetyCopy { get; set; }

    public string SafetyCopyHelp => "The disk is copied into your backups (marked Safety, encrypted if your backups are) before anything changes: the way back if the fix goes wrong.";

    /// <summary>Point at the disk: where it is now.</summary>
    public bool NeedsDisk => Selected?.Fix.Kind == RescueFixKind.PointAtDisk;

    [ObservableProperty]
    public partial string? DiskPath { get; set; }

    [RelayCommand]
    private void ChooseDisk()
    {
        if (_dialogs.PickOpenFile($"Where is {Diagnosis.Distro}'s disk file now?", "WSL disk (*.vhdx)|*.vhdx") is { } file)
            DiskPath = file;
    }

    partial void OnDiskPathChanged(string? value) => Revalidate();

    protected override string? Validate()
    {
        OnPropertyChanged(nameof(PrimaryButtonText));
        OnPropertyChanged(nameof(OffersCopy));
        OnPropertyChanged(nameof(NeedsDisk));
        if (NeedsDisk && string.IsNullOrWhiteSpace(DiskPath))
            return "Choose the disk file (a .vhdx) where it is now.";
        return null;
    }

    /// <summary>The fix to run (null when only closed).</summary>
    public RescueRequest? ToRequest() => Selected?.Fix is { IsAutomatic: true } fix
        ? new RescueRequest
        {
            Distro = Diagnosis.Distro,
            Fix = fix.Kind,
            Path = fix.Kind == RescueFixKind.PointAtDisk ? DiskPath : fix.Path,
            SafetyCopy = !fix.ChangesTheDistro || SafetyCopy,
        }
        : null;
}
