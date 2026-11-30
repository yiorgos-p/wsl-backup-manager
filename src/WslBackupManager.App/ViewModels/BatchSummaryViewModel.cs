using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels;

public sealed record BatchSummaryItem(string Name, string Status, string Detail, MessageSeverity Severity);

/// <summary>The per-distro result of "Back up all", shown on the Distros page until dismissed.</summary>
public sealed class BatchSummaryViewModel(string headline, MessageSeverity severity, IReadOnlyList<BatchSummaryItem> items)
{
    public string Headline { get; } = headline;
    public MessageSeverity Severity { get; } = severity;
    public IReadOnlyList<BatchSummaryItem> Items { get; } = items;

    public int Failed => Items.Count(i => i.Severity == MessageSeverity.Error);

    public static BatchSummaryViewModel Create(IReadOnlyList<BatchItemResult> results, IReadOnlyList<ExcludedDistro> excluded)
    {
        var items = results.Select(r => r switch
            {
                { Error: { } error } => new BatchSummaryItem(r.DistroName, "Failed", error.Message, MessageSeverity.Error),
                { Result.Outcome: BackupOutcome.SkippedRunning } => new BatchSummaryItem(r.DistroName, "Skipped", "It was running, and stopping it wasn't allowed.", MessageSeverity.Warning),
                { Result: { } result } => new BatchSummaryItem(r.DistroName, "Backed up",
                    result.Warning is { } warning ? $"{result.Message} {warning}" : result.Message, MessageSeverity.Success),
                _ => new BatchSummaryItem(r.DistroName, "Unknown", "No result was reported.", MessageSeverity.Warning),
            })
            .Concat(excluded.Select(e => new BatchSummaryItem(e.Name, "Skipped", e.Reason, MessageSeverity.Info)))
            .ToList();

        var done = items.Count(i => i.Severity == MessageSeverity.Success);
        var skipped = items.Count(i => i.Severity is MessageSeverity.Warning or MessageSeverity.Info);
        var failed = items.Count(i => i.Severity == MessageSeverity.Error);
        var parts = new List<string> { $"{Humanize.Plural(done, "distro")} backed up" };
        if (skipped > 0)
            parts.Add($"{skipped} skipped");
        if (failed > 0)
            parts.Add($"{failed} failed");

        var severity = failed > 0 ? MessageSeverity.Error
            : items.Any(i => i.Severity == MessageSeverity.Warning) ? MessageSeverity.Warning
            : MessageSeverity.Success;
        return new BatchSummaryViewModel("Back up all: " + string.Join(", ", parts), severity, items);
    }
}
