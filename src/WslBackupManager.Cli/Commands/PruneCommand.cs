using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

internal static class PruneCommand
{
    public static Command Create()
    {
        var distro = new Option<string?>("--distro") { Description = "Only this distro's backups.", HelpName = "name" };
        // The --keep-* options override the retention settings for this run; pinned backups and each
        // distro's newest backup are always kept regardless.
        var keepLast = CliOptions.NonNegative("--keep-last", "Keep the newest n backups of each distro (default: retention.keepLast).");
        var keepDaily = CliOptions.NonNegative("--keep-daily", "Keep the newest backup of each of the last n days that have one.");
        var keepWeekly = CliOptions.NonNegative("--keep-weekly", "Keep the newest backup of each of the last n weeks that have one.");
        var keepMonthly = CliOptions.NonNegative("--keep-monthly", "Keep the newest backup of each of the last n months that have one.");
        var apply = new Option<bool>("--apply") { Description = "Delete the backups. Without it, only show what would be deleted." };
        var json = CliOptions.Json();
        var command = new Command("prune", "Delete old backups per the retention policy. Only shows the plan unless --apply is given.")
        {
            distro, keepLast, keepDaily, keepWeekly, keepMonthly, apply, json,
        };
        return command.Handle(ctx =>
        {
            var settings = ctx.LoadSettings();
            var policy = settings.Retention with
            {
                KeepLast = ctx.Get(keepLast) ?? settings.Retention.KeepLast,
                KeepDaily = ctx.Get(keepDaily) ?? settings.Retention.KeepDaily,
                KeepWeekly = ctx.Get(keepWeekly) ?? settings.Retention.KeepWeekly,
                KeepMonthly = ctx.Get(keepMonthly) ?? settings.Retention.KeepMonthly,
            };
            var plan = ctx.Services.Prune.Plan(ctx.Get(distro), policy);
            var doApply = ctx.Get(apply);
            var outcomes = doApply ? ctx.Services.Prune.Apply(plan) : [];
            var errors = outcomes.Where(o => o.Error is not null).ToDictionary(o => o.Entry.FilePath, o => o.Error!.Message, StringComparer.OrdinalIgnoreCase);
            var deleted = outcomes.Where(o => o.Error is null).Select(o => o.Entry).ToList();

            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    Policy = policy,
                    Applied = doApply,
                    BytesFreed = doApply ? deleted.Sum(e => e.SizeBytes) : plan.BytesFreed,
                    Backups = plan.Decisions.Select(d => new
                    {
                        File = d.Entry.FilePath,
                        Distro = d.Entry.DistroName,
                        d.Entry.CreatedUtc,
                        d.Entry.SizeBytes,
                        d.Keep,
                        d.Reasons,
                        Deleted = doApply && !d.Keep && !errors.ContainsKey(d.Entry.FilePath),
                        Error = errors.GetValueOrDefault(d.Entry.FilePath),
                    }),
                });
                return ExitCodeFor(plan, errors.Count);
            }

            ctx.WriteLine(policy.KeepsEverything
                ? "Policy: keep everything (all --keep values are 0)."
                : $"Policy: keep the last {policy.KeepLast}, plus the newest of {policy.KeepDaily} days, {policy.KeepWeekly} weeks " +
                  $"and {policy.KeepMonthly} months. Pinned and newest backups are always kept.");
            if (plan.Decisions.Count == 0)
            {
                ctx.WriteLine($"No backups in {ctx.Services.Catalog.Root}.");
                return ExitCodes.Success;
            }

            foreach (var group in plan.Decisions.GroupBy(d => d.Entry.DistroName, StringComparer.OrdinalIgnoreCase))
            {
                ctx.WriteLine();
                ctx.WriteLine(group.Key);
                var table = new TextTable("  ACTION", "CREATED", "FORMAT", "SIZE", "FILE", "WHY KEPT").AlignRight(3);
                foreach (var d in group)
                {
                    var action = d.Keep ? "keep" : !doApply ? "delete" : errors.ContainsKey(d.Entry.FilePath) ? "FAILED" : "deleted";
                    table.Add("  " + action, Text.LocalTime(d.Entry.CreatedUtc), CliOptions.FormatName(d.Entry.Format),
                        Format.Bytes(d.Entry.SizeBytes), d.Entry.FileName, string.Join(", ", d.Reasons));
                }
                table.Write(ctx.Out);
            }
            ctx.WriteLine();

            var toDelete = plan.ToDelete;
            if (toDelete.Count == 0)
                ctx.WriteLine("Nothing to prune.");
            else if (!doApply)
                ctx.WriteLine($"Would delete {Text.Plural(toDelete.Count, "backup")}, freeing {Format.Bytes(plan.BytesFreed)}. Run again with --apply to delete.");
            else
                ctx.WriteLine($"Deleted {Text.Plural(deleted.Count, "backup")}, freed {Format.Bytes(deleted.Sum(e => e.SizeBytes))}.");
            foreach (var (path, message) in errors)
                ctx.Error($"Couldn't delete {path}: {message}");
            return ExitCodeFor(plan, errors.Count);
        });
    }

    private static int ExitCodeFor(PrunePlan plan, int errors) =>
        errors == 0 ? ExitCodes.Success : ExitCodes.ForBatch(plan.ToDelete.Count - errors, errors, 0);
}
