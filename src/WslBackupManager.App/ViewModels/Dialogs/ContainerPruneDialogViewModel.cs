using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed record ContainerPruneItem(string What, string Created, string Size, string FileName);

/// <summary>Preview of the container and image backups the clean-up rules would delete, before anything is deleted.</summary>
public sealed class ContainerPruneDialogViewModel : DialogViewModel
{
    public ContainerPruneDialogViewModel(ContainerPrunePlan plan, RetentionPolicy policy)
    {
        Plan = plan;
        Items = plan.ToDelete
            .OrderBy(e => e.Kind).ThenBy(e => e.Source, StringComparer.OrdinalIgnoreCase).ThenByDescending(e => e.CreatedUtc)
            .Select(e => new ContainerPruneItem($"{e.Kind switch { ContainerBackupKind.Image => "Image", ContainerBackupKind.Volume => "Volume", _ => "Container" }} {e.Source}",
                Humanize.LocalTime(e.CreatedUtc), Humanize.Bytes(e.SizeBytes), e.FileName))
            .ToList();
        PolicyText = RetentionText.Describe(policy) + " Each container, image and volume is counted on its own.";
        Initialized();
    }

    public ContainerPrunePlan Plan { get; }
    public IReadOnlyList<ContainerPruneItem> Items { get; }
    public string PolicyText { get; }

    public override string Title => "Clean up old container and image backups";
    public override string PrimaryButtonText => Items.Count == 0 ? "Delete" : $"Delete {Humanize.Plural(Items.Count, "backup")}";
    public override string? CloseButtonText => Items.Count == 0 ? "Close" : "Cancel";
    public override bool IsDestructive => Items.Count > 0;
    public override double DialogWidth => 640;

    public bool HasItems => Items.Count > 0;
    public int KeptCount => Plan.Decisions.Count(d => d.Keep);

    public string Headline => Items.Count == 0
        ? $"Nothing to clean up. All {Humanize.Plural(KeptCount, "backup")} are kept by your rules."
        : $"{Humanize.Plural(Items.Count, "backup")} can go, freeing {Humanize.Bytes(Plan.BytesFreed)}. {Humanize.Plural(KeptCount, "backup")} will be kept.";

    protected override string? Validate() => Items.Count == 0 ? "" : null;
}
