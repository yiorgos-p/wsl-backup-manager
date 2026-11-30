using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed record PruneItem(string Distro, string Created, string Size, string FileName);

/// <summary>Preview of what the retention rules would delete, before anything is deleted.</summary>
public sealed class PruneDialogViewModel : DialogViewModel
{
    public PruneDialogViewModel(PrunePlan plan, RetentionPolicy policy, string? distro)
    {
        Plan = plan;
        Distro = distro;
        Items = plan.ToDelete
            .OrderBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(e => e.CreatedUtc)
            .Select(e => new PruneItem(e.DistroName, Humanize.LocalTime(e.CreatedUtc), Humanize.Bytes(e.SizeBytes), e.FileName))
            .ToList();
        PolicyText = RetentionText.Describe(policy);
        Initialized();
    }

    public PrunePlan Plan { get; }
    public string? Distro { get; }
    public IReadOnlyList<PruneItem> Items { get; }
    public string PolicyText { get; }

    public override string Title => Distro is null ? "Clean up old backups" : $"Clean up old {Distro} backups";
    public override string PrimaryButtonText => Items.Count == 0 ? "Delete" : $"Delete {Humanize.Plural(Items.Count, "backup")}";
    public override string? CloseButtonText => Items.Count == 0 ? "Close" : "Cancel";
    public override bool IsDestructive => Items.Count > 0;
    public override double DialogWidth => 600;

    public bool HasItems => Items.Count > 0;
    public int KeptCount => Plan.Decisions.Count(d => d.Keep);

    public string Headline => Items.Count == 0
        ? $"Nothing to clean up. All {Humanize.Plural(KeptCount, "backup")} are kept by your rules."
        : $"{Humanize.Plural(Items.Count, "backup")} can go, freeing {Humanize.Bytes(Plan.BytesFreed)}. {Humanize.Plural(KeptCount, "backup")} will be kept.";

    protected override string? Validate() => Items.Count == 0 ? "" : null;
}
