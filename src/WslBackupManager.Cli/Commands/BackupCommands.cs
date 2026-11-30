using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

internal static class BackupCommands
{
    public static Command Backups()
    {
        var distro = new Option<string?>("--distro") { Description = "Only backups of this distro.", HelpName = "name" };
        var json = CliOptions.Json();
        var command = new Command("backups", "List backups in the backup folder, newest first.") { distro, json };
        return command.Handle(ctx =>
        {
            ctx.LoadSettings();
            var catalog = ctx.Services.Catalog;
            var entries = ctx.Get(distro) is { } name ? catalog.ScanDistro(name) : catalog.Scan();

            if (ctx.Get(json))
            {
                ctx.WriteJson(entries.Select(e => new BackupJson(
                    e.FilePath, e.DistroName, e.CreatedUtc, e.Format, e.Kind, e.SizeBytes, e.Metadata?.Sha256, e.Notes, e.Pinned,
                    e.Metadata?.LastVerifiedUtc, e.Metadata?.LastVerifyOk, e.MetadataError, e.Chain?.Id, e.Chain?.Level, e.IsEncrypted, e.Metadata?.EncryptionKeyId)));
                return ExitCodes.Success;
            }

            if (entries.Count == 0)
            {
                ctx.WriteLine($"No backups in {catalog.Root}.");
                return ExitCodes.Success;
            }
            var table = new TextTable("DISTRO", "CREATED", "FORMAT", "KIND", "CHAIN", "SIZE", "VERIFIED", "FILE", "NOTES").AlignRight(5);
            foreach (var e in entries)
            {
                var verified = e.Metadata?.LastVerifyOk switch { true => "ok", false => "FAILED", null => "-" };
                table.Add(e.DistroName, Text.LocalTime(e.CreatedUtc), CliOptions.FormatName(e.Format) + (e.IsEncrypted ? ", encrypted" : ""),
                    e.Kind.ToString().ToLowerInvariant() + (e.Pinned ? ", pinned" : ""),
                    e.Chain is { } chain ? (chain.Level == 0 ? $"{chain.Id} full" : $"{chain.Id} +{chain.Level}") : "-", Format.Bytes(e.SizeBytes), verified,
                    e.FileName, Text.Truncate(Text.OneLine(e.Notes ?? e.MetadataError), 40));
            }
            table.Write(ctx.Out);
            ctx.WriteLine();
            ctx.WriteLine($"{Text.Plural(entries.Count, "backup")}, {Format.Bytes(entries.Sum(e => e.SizeBytes))} in {catalog.Root}");
            return ExitCodes.Success;
        });
    }

    public static Command Backup()
    {
        var distros = new Argument<string[]>("distro") { Arity = ArgumentArity.ZeroOrMore, Description = "Distros to back up." };
        var all = new Option<bool>("--all") { Description = "Back up every distro except those matching the excludePatterns setting." };
        var format = CliOptions.Format("Backup format. Default: the defaultFormat setting.");
        var notes = new Option<string?>("--notes") { Description = "A note to keep with the backup.", HelpName = "text" };
        var running = CliOptions.Running("What to do with a running distro, since exporting shuts it down: fail (default), stop it first, or skip it.");
        var dest = new Option<string?>("--dest") { Description = "Write to this folder instead of the backupRoot setting.", HelpName = "dir" };
        var prune = new Option<bool>("--prune") { Description = "Afterwards, delete old backups of the distros just backed up, as the retention settings allow." };
        var scheduled = new Option<bool>("--scheduled") { Description = "Record the backups as scheduled rather than manual (scheduled tasks pass this)." };
        var schedule = CliOptions.Schedule();
        var live = new Option<bool>("--live")
        {
            Description = "Back up while the distro runs (tar inside it; tar or tar.gz), whatever its options say. A stopped distro is started and stopped again.",
        };
        var export = new Option<bool>("--export") { Description = "Back up with wsl --export, whatever the distro's options say. It stops a running distro." };
        var full = new Option<bool>("--full") { Description = IncrementHelp.StartNewFullNow };
        var noOffsite = CliOptions.NoOffsite();
        var json = CliOptions.Json();
        var command = new Command("backup", "Back up distros with a checksum and metadata: wsl --export, or live (see 'wbm distro-options').")
        {
            distros, all, format, notes, running, dest, prune, scheduled, schedule, live, export, full, noOffsite, json,
        };

        return command.Handle(async ctx =>
        {
            var named = ctx.Get(distros) ?? [];
            if (ctx.Get(all) == named.Length > 0)
                throw new UsageException(named.Length > 0 ? "Give distro names or --all, not both." : "Name the distros to back up, or use --all.");

            if (ctx.Get(live) && ctx.Get(export))
                throw new UsageException("Use --live or --export, not both.");
            return await ctx.ReportedRunAsync(ctx.Get(schedule), () => BackupDistrosAsync(ctx, named));
        });

        async Task<RunOutcome> BackupDistrosAsync(CliContext ctx, string[] named)
        {
            var settings = ctx.LoadSettings();
            var services = ctx.Services;
            var report = new List<string>();
            var names = ctx.Get(all)
                ? await SelectAllAsync(ctx, settings)
                : named.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var destination = ctx.Get(dest) is { } d ? Path.GetFullPath(d) : null;
            var asJson = ctx.Get(json);

            var results = new List<BackupItemJson>();
            for (var i = 0; i < names.Count; i++)
            {
                ctx.Cancellation.ThrowIfCancellationRequested();
                if (names.Count > 1)
                    ctx.Info($"[{i + 1}/{names.Count}] {names[i]}");
                var request = new BackupRequest
                {
                    DistroName = names[i],
                    Format = ctx.Get(format) ?? settings.DefaultFormat,
                    Notes = ctx.Get(notes),
                    WhenRunning = ctx.Get(running) ?? RunningDistroPolicy.Fail,
                    DestinationRoot = destination,
                    Kind = ctx.Get(scheduled) ? BackupKind.Scheduled : BackupKind.Manual,
                    Method = ctx.Get(live) ? BackupMethod.Live : ctx.Get(export) ? BackupMethod.Export : null,
                    ForceFull = ctx.Get(full),
                };
                try
                {
                    BackupResult result;
                    using (var progress = ctx.StartProgress())
                        result = await services.Backups.BackupAsync(request, progress, ctx.Cancellation);
                    var created = result.Outcome == BackupOutcome.Created;
                    results.Add(new BackupItemJson(names[i], created ? "created" : "skipped", result.Message, result.Entry?.FilePath, result.Entry?.SizeBytes));
                    report.Add(result.Message + (result.Warning is { } w ? " " + w : ""));
                    if (!asJson)
                    {
                        ctx.WriteLine(result.Message);
                        if (result.Entry is { } entry)
                            ctx.WriteLine("  " + entry.FilePath);
                    }
                    if (result.Warning is { } warning)
                        ctx.Warn(warning);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Like BackupManyAsync: one distro failing doesn't stop the rest.
                    results.Add(new BackupItemJson(names[i], "failed", ex.Message, null, null));
                    report.Add($"{names[i]} failed: {ex.Message}");
                    ctx.ReportException(ex);
                }
            }

            var createdNames = results.Where(r => r.Outcome == "created").Select(r => r.Distro).ToList();
            var pruned = ctx.Get(prune) ? PruneAfterBackup(ctx, createdNames, destination, asJson) : [];

            var failed = results.Count(r => r.Outcome == "failed");
            var skipped = results.Count(r => r.Outcome == "skipped");
            if (asJson)
            {
                ctx.WriteJson(new { Backups = results, Pruned = pruned });
            }
            else if (names.Count > 1)
            {
                ctx.WriteLine($"{createdNames.Count} backed up, {skipped} skipped, {failed} failed.");
            }

            // The second copy: whatever isn't at the destination yet, including backups an earlier run couldn't send.
            var offsite = await OffsiteCommands.AfterBackupAsync(ctx, ctx.Get(noOffsite), quiet: asJson);
            if (offsite is not null)
                report.AddRange(offsite.Lines);

            if (ctx.Get(scheduled))
                await ctx.RefreshConfigCopyAsync();
            // "All" that comes to nothing isn't a success (v0.16.1): a schedule that backs up nothing, night after night, has to be heard about.
            if (names.Count == 0)
                return new RunOutcome(ExitCodes.Failure, false, [NothingToBackUp, .. report]) { NothingRan = true };
            return RunOutcome.ForBatch(createdNames.Count, failed, skipped, pruned.Any(p => p.Error is not null) || offsite?.Problem == true, report);
        }
    }

    private const string NothingToBackUp = "There was nothing to back up: no distro is installed, or every one is left out (the excludePatterns setting) or busy.";

    private static async Task<List<string>> SelectAllAsync(CliContext ctx, AppSettings settings)
    {
        // "All" means all that WSL has: if the app sees fewer, it stops rather than back up some and call it done.
        if (await ctx.Services.Distros.UnseenByTheAppAsync(ctx.Cancellation) is { } unseen)
            throw new WbmException(unseen + " Nothing was backed up.");
        var distros = await ctx.Services.Distros.ListAsync(ctx.Cancellation);
        var selected = DistroService.SelectForBatch(distros, settings.ExcludePatterns).Select(d => d.Name).ToList();
        var left = distros.Select(d => d.Name).Except(selected, StringComparer.OrdinalIgnoreCase).ToList();
        if (left.Count > 0)
            ctx.Info($"Not included (excludePatterns setting, or busy): {string.Join(", ", left)}");
        if (selected.Count == 0)
            ctx.Error(NothingToBackUp);
        return selected;
    }

    /// <summary>Applies the retention policy to each distro just backed up. Deletion errors are reported, not thrown.</summary>
    private static List<PrunedJson> PruneAfterBackup(CliContext ctx, IReadOnlyList<string> distros, string? backupRoot, bool asJson)
    {
        var pruned = new List<PrunedJson>();
        foreach (var distro in distros)
        {
            var outcomes = ctx.Services.Prune.Apply(ctx.Services.Prune.Plan(distro, backupRoot: backupRoot));
            foreach (var outcome in outcomes)
            {
                pruned.Add(new PrunedJson(distro, outcome.Entry.FilePath, outcome.Entry.SizeBytes, outcome.Error?.Message));
                if (outcome.Error is { } error)
                    ctx.Error($"Couldn't delete {outcome.Entry.FilePath}: {error.Message}");
            }
            var deleted = outcomes.Where(o => o.Error is null).ToList();
            if (!asJson && deleted.Count > 0)
                ctx.WriteLine($"Pruned {distro}: deleted {Text.Plural(deleted.Count, "old backup")}, freed {Format.Bytes(deleted.Sum(o => o.Entry.SizeBytes))}.");
        }
        return pruned;
    }

    private sealed record BackupJson(
        string File, string Distro, DateTimeOffset CreatedUtc, BackupFormat? Format, BackupKind Kind, long SizeBytes, string? Sha256,
        string? Notes, bool Pinned, DateTimeOffset? LastVerifiedUtc, bool? LastVerifyOk, string? MetadataError, string? Chain = null, int? ChainLevel = null,
        bool Encrypted = false, string? EncryptionKeyId = null);

    private sealed record BackupItemJson(string Distro, string Outcome, string Message, string? File, long? SizeBytes);

    private sealed record PrunedJson(string Distro, string File, long SizeBytes, string? Error);
}
