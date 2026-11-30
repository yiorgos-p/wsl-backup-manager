using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed record ExcludedDistro(DistroInfo Distro, string Reason)
{
    public string Name => Distro.Name;
}

/// <summary>Which distros "Back up all" covers, and why the rest are left out.</summary>
public sealed record BatchPlan(IReadOnlyList<DistroInfo> Included, IReadOnlyList<ExcludedDistro> Excluded)
{
    public static BatchPlan Create(IReadOnlyList<DistroInfo> distros, IReadOnlyList<string> excludePatterns)
    {
        var included = DistroService.SelectForBatch(distros, excludePatterns).ToList();
        var excluded = distros.Where(d => !included.Contains(d)).Select(d => new ExcludedDistro(d, Reason(d, excludePatterns))).ToList();
        return new BatchPlan(included, excluded);
    }

    /// <summary>VHD needs a WSL 2 disk; WSL 1 distros fall back to tar.gz rather than failing.</summary>
    public static BackupFormat FormatFor(DistroInfo distro, BackupFormat preferred) =>
        preferred == BackupFormat.Vhd && distro.Version < 2 ? BackupFormat.TarGz : preferred;

    private static string Reason(DistroInfo distro, IReadOnlyList<string> patterns)
    {
        if (!distro.Registration.IsReady)
            return $"{distro.StateText}, so it can't be backed up right now";
        return patterns.FirstOrDefault(p => Wildcard.IsMatch(distro.Name, p)) is { } pattern
            ? $"Matches the exclude pattern \"{pattern}\" (see Settings)"
            : "Excluded";
    }
}

public sealed partial class BackupAllDialogViewModel : DialogViewModel
{
    public BackupAllDialogViewModel(BatchPlan plan, WslCapabilities capabilities, AppSettings settings)
    {
        Plan = plan;
        Formats = FormatChoice.For(capabilities, advanced: settings.Advanced, keep: settings.DefaultFormat);
        SelectedFormat = FormatChoice.Preferred(Formats, settings.DefaultFormat);
        Initialized();
    }

    public BatchPlan Plan { get; }
    public override string Title => "Back up all distros";
    // Running distros are skipped unless they may be stopped, so only the others are counted until the box is ticked.
    public int WillBeBackedUp => Plan.Included.Count(d => StopRunning || !d.IsRunning);
    public override string PrimaryButtonText => WillBeBackedUp == 0 ? "Back up" : $"Back up {Humanize.Plural(WillBeBackedUp, "distro")}";

    public IReadOnlyList<DistroInfo> Included => Plan.Included;
    public IReadOnlyList<ExcludedDistro> Excluded => Plan.Excluded;
    public IReadOnlyList<FormatChoice> Formats { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsWsl1Note))]
    public partial FormatChoice SelectedFormat { get; set; }

    public IReadOnlyList<string> RunningNames => Plan.Included.Where(d => d.IsRunning).Select(d => d.Name).ToList();
    public bool HasRunning => RunningNames.Count > 0;

    public string RunningText => RunningNames.Count == 1
        ? $"{RunningNames[0]} is running. Backing up with wsl --export shuts a distro down, so it's skipped unless you allow it to be stopped."
        : $"{string.Join(", ", RunningNames)} are running. Backing up with wsl --export shuts a distro down, so they're skipped unless you allow them to be stopped.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText), nameof(WillBeBackedUp))]
    public partial bool StopRunning { get; set; }

    public bool ShowsWsl1Note => SelectedFormat.Format == BackupFormat.Vhd && Plan.Included.Any(d => d.Version < 2);

    protected override string? Validate() =>
        Plan.Included.Count == 0 ? "There's nothing to back up: every distro is excluded or busy." : null;
}
