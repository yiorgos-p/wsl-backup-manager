using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm containers ...': back up and restore WSL containers and images through wslc (WSL 3.0 and later).</summary>
internal static class ContainerCommands
{
    public const string NotAvailableMessage =
        "Container commands need WSL 3.0 or later, which includes wslc. Update WSL with 'wsl --update' and try again.";

    private const string BackupFileDescription = "The container, image or volume backup: a path, or a file name as 'wbm containers backups' lists it.";

    public static Command Create()
    {
        var command = new Command("containers", "Back up and restore WSL containers, images and volumes (wslc, WSL 3.0 or later).")
        {
            List(), Backups(), Backup(), BackupImage(), BackupVolume(), Restore(), Verify(), Prune(),
        };
        command.SetAction(WbmCli.ShowHelpForMissingCommand);
        return command;
    }

    private static Command List()
    {
        var json = CliOptions.Json();
        var command = new Command("list", "List containers (image, state, size), images (size, containers using it) and volumes, with each one's last backup.") { json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var wslc = RequireWslc(ctx);
            var containers = await wslc.ListContainersAsync(ctx.Cancellation);
            var images = await wslc.ListImagesAsync(ctx.Cancellation);
            // An older wslc without 'volume list' just shows no volumes; containers and images still list.
            IReadOnlyList<VolumeInfo> volumes;
            try
            {
                volumes = await wslc.ListVolumesAsync(ctx.Cancellation);
            }
            catch (Exception ex) when (ex is NotSupportedException or WslCommandException)
            {
                volumes = [];
            }
            catch (WslcListException ex)
            {
                volumes = [];
                ctx.Warn(ex.Message);
            }
            var backups = ctx.Services.Containers.Catalog.Scan();
            var lastContainerBackup = LatestBySource(backups, ContainerBackupKind.Container);
            var lastImageBackup = LatestBySource(backups, ContainerBackupKind.Image);
            var lastVolumeBackup = LatestBySource(backups, ContainerBackupKind.Volume);

            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    Containers = containers.Select(c => new ContainerJson(
                        c.Name, c.Id, c.Image, c.State, c.Status, c.IsRunning, c.CreatedAt, c.Size, LastBackup(lastContainerBackup, c.Name))),
                    Images = images.Select(i => new ImageJson(
                        i.Reference, i.Id, i.Repository, i.Tag, i.Size, i.CreatedAt, ContainersUsing(i, containers), LastBackup(lastImageBackup, i.Reference))),
                    Volumes = volumes.Select(v => new VolumeJson(v.Name, v.Driver, LastBackup(lastVolumeBackup, v.Name))),
                });
                return ExitCodes.Success;
            }

            if (containers.Count == 0)
            {
                ctx.WriteLine("No containers.");
            }
            else
            {
                ctx.WriteLine("Containers:");
                var table = new TextTable("NAME", "IMAGE", "STATE", "SIZE", "LAST BACKUP");
                foreach (var c in containers)
                    table.Add(c.Name, c.Image, c.State, c.Size, LastBackupText(lastContainerBackup, c.Name));
                table.Write(ctx.Out);
            }
            ctx.WriteLine();
            if (images.Count == 0)
            {
                ctx.WriteLine("No images.");
            }
            else
            {
                ctx.WriteLine("Images:");
                var table = new TextTable("IMAGE", "ID", "SIZE", "CONTAINERS", "LAST BACKUP").AlignRight(2, 3);
                foreach (var i in images)
                    table.Add(i.Reference, ShortId(i.Id), i.Size, ContainersUsing(i, containers).ToString(), LastBackupText(lastImageBackup, i.Reference));
                table.Write(ctx.Out);
            }
            ctx.WriteLine();
            if (volumes.Count == 0)
            {
                ctx.WriteLine("No volumes.");
            }
            else
            {
                ctx.WriteLine("Volumes:");
                var table = new TextTable("VOLUME", "DRIVER", "LAST BACKUP");
                foreach (var v in volumes)
                    table.Add(v.Name, v.Driver, LastBackupText(lastVolumeBackup, v.Name));
                table.Write(ctx.Out);
            }
            return ExitCodes.Success;
        });
    }

    private static Command Backups()
    {
        var json = CliOptions.Json();
        var command = new Command("backups", "List container, image and volume backups in the backup folder, newest first.") { json };
        return command.Handle(ctx =>
        {
            ctx.LoadSettings();
            var catalog = ctx.Services.Containers.Catalog;
            var entries = catalog.Scan();

            if (ctx.Get(json))
            {
                ctx.WriteJson(entries.Select(e => new BackupJson(
                    e.FilePath, e.Kind, e.Source, e.Metadata?.SourceId, e.Metadata?.BaseImage, e.CreatedUtc, e.SizeBytes, e.Metadata?.Sha256,
                    e.Notes, e.Pinned, e.CanRecreateContainer, e.MetadataError, e.IsEncrypted, e.Metadata?.EncryptionKeyId)));
                return ExitCodes.Success;
            }

            if (entries.Count == 0)
            {
                ctx.WriteLine($"No container, image or volume backups in {catalog.Root}.");
                return ExitCodes.Success;
            }
            var table = new TextTable("KIND", "SOURCE", "CREATED", "SIZE", "FILE", "NOTES").AlignRight(3);
            foreach (var e in entries)
            {
                table.Add(KindName(e.Kind) + (e.IsEncrypted ? ", encrypted" : "") + (e.Pinned ? ", pinned" : ""), e.Source, Text.LocalTime(e.CreatedUtc), Format.Bytes(e.SizeBytes),
                    e.FileName, Text.Truncate(Text.OneLine(e.Notes ?? e.MetadataError), 40));
            }
            table.Write(ctx.Out);
            ctx.WriteLine();
            ctx.WriteLine($"{Text.Plural(entries.Count, "backup")}, {Format.Bytes(entries.Sum(e => e.SizeBytes))} in {catalog.Root}");
            return ExitCodes.Success;
        });
    }

    private static Command Backup()
    {
        var names = new Argument<string[]>("container") { Arity = ArgumentArity.ZeroOrMore, Description = "Containers to back up, by name or ID." };
        var all = new Option<bool>("--all") { Description = "Back up every container." };
        var stop = new Option<bool>("--stop-if-running")
        {
            Description = "Stop a running container for the export and start it again afterwards. Without this or --skip-running, a running container fails.",
        };
        var skip = new Option<bool>("--skip-running") { Description = "Leave running containers out; they count as skipped." };
        var options = new BackupOptions();
        var json = CliOptions.Json();
        var command = new Command("backup", "Back up containers: the filesystem (wslc export) plus the settings needed to recreate them.")
        {
            names, all, stop, skip, options.NoCompress, options.Notes, options.Dest, options.Prune, options.Scheduled, options.Schedule, options.NoOffsite, json,
        };

        return command.Handle(async ctx =>
        {
            var named = ctx.Get(names) ?? [];
            if (ctx.Get(all) == named.Length > 0)
                throw new UsageException(named.Length > 0 ? "Give container names or --all, not both." : "Name the containers to back up, or use --all.");
            if (ctx.Get(stop) && ctx.Get(skip))
                throw new UsageException("Use --stop-if-running or --skip-running, not both.");

            ctx.LoadSettings();
            return await ctx.ReportedRunAsync(ctx.Get(options.Schedule), async () =>
            {
                var wslc = RequireWslc(ctx);
                var containers = await wslc.ListContainersAsync(ctx.Cancellation);
                var sources = ctx.Get(all)
                    ? containers.Select(c => c.Name).ToList()
                    : named.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var whenRunning = ctx.Get(stop) ? RunningDistroPolicy.Stop : ctx.Get(skip) ? RunningDistroPolicy.Skip : RunningDistroPolicy.Fail;
                var failedRunning = 0;
                var outcome = await RunBackupsAsync(ctx, ContainerBackupKind.Container, sources, whenRunning, options, ctx.Get(json),
                    onFailed: source =>
                    {
                        if (whenRunning == RunningDistroPolicy.Fail && FindContainer(containers, source) is { IsRunning: true })
                            failedRunning++;
                    });
                if (failedRunning > 0)
                    ctx.Info(failedRunning == 1
                        ? "Add --stop-if-running to stop it for the backup, or --skip-running to leave it out."
                        : "Add --stop-if-running to stop running containers for the backup, or --skip-running to leave them out.");
                return outcome;
            });
        });
    }

    private static Command BackupImage()
    {
        var references = new Argument<string[]>("image")
        {
            Arity = ArgumentArity.OneOrMore,
            Description = "Images to back up: repository:tag ('alpine' means alpine:latest), or an image ID.",
        };
        var options = new BackupOptions();
        var json = CliOptions.Json();
        var command = new Command("backup-image", "Back up images with their layers and tags (wslc save).")
        {
            references, options.NoCompress, options.Notes, options.Dest, options.Prune, options.Scheduled, options.Schedule, options.NoOffsite, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            return await ctx.ReportedRunAsync(ctx.Get(options.Schedule), () =>
            {
                RequireWslc(ctx);
                var sources = (ctx.Get(references) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (sources.FirstOrDefault(s => s.StartsWith('-')) is { } notAName)
                    throw new UsageException($"'{notAName}' isn't an image name. Name the images to back up; 'backup-image' has no --all.");
                return RunBackupsAsync(ctx, ContainerBackupKind.Image, sources, RunningDistroPolicy.Fail, options, ctx.Get(json), onFailed: null);
            });
        });
    }

    private static Command BackupVolume()
    {
        var names = new Argument<string[]>("volume") { Arity = ArgumentArity.ZeroOrMore, Description = "Volumes to back up, by name." };
        var all = new Option<bool>("--all") { Description = "Back up every volume." };
        var stop = new Option<bool>("--stop-if-running")
        {
            Description = "Stop running containers that use the volume for the backup and start them again afterwards. Without this or --skip-running, a volume in use fails.",
        };
        var skip = new Option<bool>("--skip-running") { Description = "Leave volumes that running containers use out; they count as skipped." };
        var options = new BackupOptions();
        var json = CliOptions.Json();
        var command = new Command("backup-volume",
            "Back up the files in volumes: a throwaway container (the volumeHelperImage setting, alpine by default; pulled the first time) reads each one and tar packs it.")
        {
            names, all, stop, skip, options.NoCompress, options.Notes, options.Dest, options.Prune, options.Scheduled, options.Schedule, options.NoOffsite, json,
        };
        return command.Handle(async ctx =>
        {
            var named = ctx.Get(names) ?? [];
            if (ctx.Get(all) == named.Length > 0)
                throw new UsageException(named.Length > 0 ? "Give volume names or --all, not both." : "Name the volumes to back up, or use --all.");
            if (ctx.Get(stop) && ctx.Get(skip))
                throw new UsageException("Use --stop-if-running or --skip-running, not both.");

            ctx.LoadSettings();
            return await ctx.ReportedRunAsync(ctx.Get(options.Schedule), async () =>
            {
                var wslc = RequireWslc(ctx);
                var sources = ctx.Get(all)
                    ? (await wslc.ListVolumesAsync(ctx.Cancellation)).Select(v => v.Name).ToList()
                    : named.Distinct(StringComparer.Ordinal).ToList();
                var whenRunning = ctx.Get(stop) ? RunningDistroPolicy.Stop : ctx.Get(skip) ? RunningDistroPolicy.Skip : RunningDistroPolicy.Fail;

                var outcome = await RunBackupsAsync(ctx, ContainerBackupKind.Volume, sources, whenRunning, options, ctx.Get(json),
                    onFailed: _ => { });
                return outcome;
            });
        });
    }

    /// <summary>Backs up each source in turn; like 'wbm backup', one failing doesn't stop the rest.</summary>
    private static async Task<RunOutcome> RunBackupsAsync(
        CliContext ctx, ContainerBackupKind kind, IReadOnlyList<string> sources, RunningDistroPolicy whenRunning, BackupOptions options, bool asJson,
        Action<string>? onFailed)
    {
        var destination = ctx.Get(options.Dest) is { } d ? Path.GetFullPath(d) : null;
        var results = new List<BackupItemJson>();
        var created = new List<ContainerBackupEntry>();
        for (var i = 0; i < sources.Count; i++)
        {
            ctx.Cancellation.ThrowIfCancellationRequested();
            if (sources.Count > 1)
                ctx.Info($"[{i + 1}/{sources.Count}] {sources[i]}");
            var request = new ContainerBackupRequest
            {
                Kind = kind,
                Source = sources[i],
                Compress = !ctx.Get(options.NoCompress),
                Notes = ctx.Get(options.Notes),
                WhenRunning = whenRunning,
                DestinationRoot = destination,
                Scheduled = ctx.Get(options.Scheduled),
            };
            try
            {
                ContainerBackupResult result;
                using (var progress = ctx.StartProgress())
                    result = await ctx.Services.Containers.BackupAsync(request, progress, ctx.Cancellation);
                var isCreated = result.Outcome == BackupOutcome.Created;
                if (isCreated && result.Entry is { } made)
                    created.Add(made);
                results.Add(new BackupItemJson(kind, sources[i], isCreated ? "created" : "skipped", result.Message, result.Entry?.FilePath, result.Entry?.SizeBytes));
                if (!asJson)
                {
                    ctx.WriteLine(result.Message);
                    if (result.Entry is { } entry)
                        ctx.WriteLine("  " + entry.FilePath);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results.Add(new BackupItemJson(kind, sources[i], "failed", ex.Message, null, null));
                ctx.ReportException(ex);
                onFailed?.Invoke(sources[i]);
            }
        }

        var pruned = ctx.Get(options.Prune) ? PruneAfterBackup(ctx, created, destination, asJson) : [];

        var createdCount = results.Count(r => r.Outcome == "created");
        var failed = results.Count(r => r.Outcome == "failed");
        var skipped = results.Count(r => r.Outcome == "skipped");
        if (asJson)
            ctx.WriteJson(new { Backups = results, Pruned = pruned });
        else if (sources.Count > 1)
            ctx.WriteLine($"{createdCount} backed up, {skipped} skipped, {failed} failed.");
        var offsite = await OffsiteCommands.AfterBackupAsync(ctx, ctx.Get(options.NoOffsite), quiet: asJson);
        if (ctx.Get(options.Scheduled))
            await ctx.RefreshConfigCopyAsync();
        // "All" that comes to nothing isn't a success (v0.16.3, as for distros since v0.16.1): a schedule that backs up nothing, night
        // after night, has to be heard about. A run with administrator rights sees wslc's other session, which may hold none.
        if (sources.Count == 0)
        {
            var nothing = $"There was nothing to back up: wslc lists no {kind.ToString().ToLowerInvariant()}s here. " +
                          "(A run with administrator rights, or one made to run while signed out, sees another set than an ordinary one.)";
            ctx.Error(nothing);
            return new RunOutcome(ExitCodes.Failure, false, [nothing, .. offsite?.Lines ?? []]) { NothingRan = true };
        }
        return RunOutcome.ForBatch(createdCount, failed, skipped, pruned.Any(p => p.Error is not null) || offsite?.Problem == true,
            results.Select(r => r.Outcome == "failed" ? $"{r.Source} failed: {r.Message}" : r.Message).Concat(offsite?.Lines ?? []));
    }

    /// <summary>Applies the retention policy to each container or image just backed up. Deletion errors are reported, not thrown.</summary>
    private static List<PrunedJson> PruneAfterBackup(CliContext ctx, IReadOnlyList<ContainerBackupEntry> created, string? destination, bool asJson)
    {
        var pruned = new List<PrunedJson>();
        foreach (var entry in created.DistinctBy(e => (e.Kind, e.Source.ToUpperInvariant())))
        {
            var service = ctx.Services.Containers;
            var outcomes = service.ApplyPrune(service.PlanPrune(entry.Kind, entry.Source, backupRoot: destination));
            foreach (var outcome in outcomes)
            {
                pruned.Add(new PrunedJson(outcome.Entry.Kind, outcome.Entry.Source, outcome.Entry.FilePath, outcome.Entry.SizeBytes, outcome.Error?.Message));
                if (outcome.Error is { } error)
                    ctx.Error($"Couldn't delete {outcome.Entry.FilePath}: {error.Message}");
            }
            var deleted = outcomes.Where(o => o.Error is null).ToList();
            if (!asJson && deleted.Count > 0)
                ctx.WriteLine($"Pruned {entry.Source}: deleted {Text.Plural(deleted.Count, "old backup")}, freed {Format.Bytes(deleted.Sum(o => o.Entry.SizeBytes))}.");
        }
        return pruned;
    }

    private static Command Prune()
    {
        var container = new Option<string?>("--container") { Description = "Only this container's backups.", HelpName = "name" };
        var image = new Option<string?>("--image") { Description = "Only this image's backups.", HelpName = "ref" };
        var volume = new Option<string?>("--volume") { Description = "Only this volume's backups.", HelpName = "name" };
        var apply = new Option<bool>("--apply") { Description = "Delete the backups. Without it, only show what would be deleted." };
        var json = CliOptions.Json();
        var command = new Command("prune",
            "Delete old container, image and volume backups per the retention settings (as 'wbm prune' does for distros). Only shows the plan unless --apply is given.")
        {
            container, image, volume, apply, json,
        };
        return command.Handle(ctx =>
        {
            if ((ctx.Get(container) is not null ? 1 : 0) + (ctx.Get(image) is not null ? 1 : 0) + (ctx.Get(volume) is not null ? 1 : 0) > 1)
                throw new UsageException("Use --container, --image or --volume, not more than one.");
            var settings = ctx.LoadSettings();
            var service = ctx.Services.Containers;
            var (kind, source) = ctx.Get(container) is { } c ? (ContainerBackupKind.Container, c)
                : ctx.Get(image) is { } i ? (ContainerBackupKind.Image, i)
                : ctx.Get(volume) is { } v ? (ContainerBackupKind.Volume, v)
                : ((ContainerBackupKind?)null, (string?)null);
            var plan = service.PlanPrune(kind, source);
            var doApply = ctx.Get(apply);
            var outcomes = doApply ? service.ApplyPrune(plan) : [];
            var errors = outcomes.Where(o => o.Error is not null).ToDictionary(o => o.Entry.FilePath, o => o.Error!.Message, StringComparer.OrdinalIgnoreCase);
            var deleted = outcomes.Where(o => o.Error is null).Select(o => o.Entry).ToList();

            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    Policy = settings.Retention,
                    Applied = doApply,
                    BytesFreed = doApply ? deleted.Sum(e => e.SizeBytes) : plan.BytesFreed,
                    Backups = plan.Decisions.Select(d => new
                    {
                        File = d.Entry.FilePath,
                        d.Entry.Kind,
                        d.Entry.Source,
                        d.Entry.CreatedUtc,
                        d.Entry.SizeBytes,
                        d.Keep,
                        d.Reasons,
                        Deleted = doApply && !d.Keep && !errors.ContainsKey(d.Entry.FilePath),
                        Error = errors.GetValueOrDefault(d.Entry.FilePath),
                    }),
                });
                return errors.Count == 0 ? ExitCodes.Success : ExitCodes.ForBatch(plan.ToDelete.Count - errors.Count, errors.Count, 0);
            }

            var policy = settings.Retention;
            ctx.WriteLine(policy.KeepsEverything
                ? "Policy: keep everything (the retention settings are all 0)."
                : $"Policy: keep the last {policy.KeepLast}, plus the newest of {policy.KeepDaily} days, {policy.KeepWeekly} weeks " +
                  $"and {policy.KeepMonthly} months, per container or image. Pinned and newest backups are always kept.");
            if (plan.Decisions.Count == 0)
            {
                ctx.WriteLine(source is null
                    ? $"No container or image backups in {service.Catalog.Root}."
                    : $"No backups of {KindName(kind!.Value)} {source} in {service.Catalog.Root}.");
                return ExitCodes.Success;
            }
            foreach (var group in plan.Decisions.GroupBy(d => $"{KindName(d.Entry.Kind)} {d.Entry.Source}", StringComparer.OrdinalIgnoreCase))
            {
                ctx.WriteLine();
                ctx.WriteLine(group.Key);
                var table = new TextTable("  ACTION", "CREATED", "SIZE", "FILE", "WHY KEPT").AlignRight(2);
                foreach (var d in group)
                {
                    var action = d.Keep ? "keep" : !doApply ? "delete" : errors.ContainsKey(d.Entry.FilePath) ? "FAILED" : "deleted";
                    table.Add("  " + action, Text.LocalTime(d.Entry.CreatedUtc), Format.Bytes(d.Entry.SizeBytes), d.Entry.FileName, string.Join(", ", d.Reasons));
                }
                table.Write(ctx.Out);
            }
            ctx.WriteLine();
            if (plan.ToDelete.Count == 0)
                ctx.WriteLine("Nothing to prune.");
            else if (!doApply)
                ctx.WriteLine($"Would delete {Text.Plural(plan.ToDelete.Count, "backup")}, freeing {Format.Bytes(plan.BytesFreed)}. Run again with --apply to delete.");
            else
                ctx.WriteLine($"Deleted {Text.Plural(deleted.Count, "backup")}, freed {Format.Bytes(deleted.Sum(e => e.SizeBytes))}.");
            foreach (var (path, message) in errors)
                ctx.Error($"Couldn't delete {path}: {message}");
            return errors.Count == 0 ? ExitCodes.Success : ExitCodes.ForBatch(plan.ToDelete.Count - errors.Count, errors.Count, 0);
        });
    }

    private static Command Restore()
    {
        var file = new Argument<string>("backup-file") { Description = BackupFileDescription };
        var image = new Option<string?>("--image")
        {
            Description = "Container backups: name for the image made from the filesystem. Default: wbm-restored/<container>:<timestamp>.",
            HelpName = "ref",
        };
        var recreate = new Option<string?>("--recreate")
        {
            Description = "Container backups: also create a container with this name and the original settings (command, env, ports, mounts). It's created, not started.",
            HelpName = "name",
        };
        var volumeName = new Option<string?>("--volume-name")
        {
            Description = "Volume backups: the volume to fill. Default: the name it was backed up under. A new volume is made if there isn't one.",
            HelpName = "name",
        };
        var intoExisting = new Option<bool>("--into-existing")
        {
            Description = "Volume backups: fill a volume that already exists (files in the backup replace files of the same name; others stay). Without this that is refused.",
        };
        var noVerify = new Option<bool>("--no-verify") { Description = "Don't check the backup's checksum first (overrides the verifyBeforeRestore setting)." };
        var allowHostAccess = new Option<bool>("--allow-host-access")
        {
            Description = "Go ahead when the restore would give the container this PC's folders, its network or root, or load images under other names than the backup's. Without it such a restore lists them and stops.",
        };
        var json = CliOptions.Json();
        var command = new Command("restore", "Restore a backup. An image backup is loaded back; a container backup becomes an image, and with --recreate a container too; a volume backup fills a volume.")
        {
            file, image, recreate, volumeName, intoExisting, noVerify, allowHostAccess, json,
        };
        return command.Handle(async ctx =>
        {
            var imageReference = ctx.Get(image);
            var newName = ctx.Get(recreate);
            if (imageReference is not null && ContainerBackupService.ValidateImageReference(imageReference) is { } referenceError)
                throw new UsageException(string.IsNullOrWhiteSpace(imageReference) ? "--image needs an image name." : $"'{imageReference}' isn't a valid image name. {referenceError}");
            if (newName is not null && ContainerBackupService.ValidateContainerName(newName) is { } nameError)
                throw new UsageException(string.IsNullOrWhiteSpace(newName) ? "--recreate needs a container name." : $"'{newName}' isn't a valid container name. {nameError}");

            var settings = ctx.LoadSettings();
            var entry = ResolveBackup(ctx, ctx.Get(file));
            if (entry.Kind != ContainerBackupKind.Container && (imageReference is not null || newName is not null))
                throw new UsageException($"{entry.FileName} is {(entry.Kind == ContainerBackupKind.Image ? "an image" : "a volume")} backup. --image and --recreate only apply to container backups.");
            if (entry.Kind != ContainerBackupKind.Volume && (ctx.Get(volumeName) is not null || ctx.Get(intoExisting)))
                throw new UsageException($"{entry.FileName} isn't a volume backup. --volume-name and --into-existing only apply to volume backups.");
            RequireWslc(ctx);

            ContainerRestoreResult result;
            using (var progress = ctx.StartProgress())
            {
                result = await ctx.Services.Containers.RestoreAsync(new ContainerRestoreRequest
                {
                    Backup = entry,
                    ImageReference = imageReference,
                    RecreateAs = newName,
                    VolumeName = ctx.Get(volumeName),
                    AllowExistingVolume = ctx.Get(intoExisting),
                    VerifyFirst = !ctx.Get(noVerify) && settings.VerifyBeforeRestore,
                    AllowHostAccess = ctx.Get(allowHostAccess),
                }, progress, ctx.Cancellation);
            }

            var startCommand = result.ContainerName is { } created ? $"wslc start {created}" : null;
            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    File = entry.FilePath,
                    entry.Kind,
                    entry.Source,
                    result.Images,
                    Container = result.ContainerName,
                    Started = false,
                    StartCommand = startCommand,
                    result.Message,
                });
                return ExitCodes.Success;
            }
            ctx.WriteLine(result.Message);
            if (startCommand is not null)
                ctx.WriteLine($"  To run it: {startCommand}");
            else if (entry.CanRecreateContainer)
                ctx.WriteLine("  To get the container back too, with its original settings, restore with --recreate <name>.");
            return ExitCodes.Success;
        });
    }

    private static Command Verify()
    {
        var file = new Argument<string?>("backup-file") { Arity = ArgumentArity.ZeroOrOne, Description = BackupFileDescription };
        var all = new Option<bool>("--all") { Description = "Verify every container and image backup in the backup folder." };
        var deep = new Option<bool>("--deep") { Description = "Also read the whole archive. Slower, but catches damage in backups without a checksum." };
        var json = CliOptions.Json();
        var command = new Command("verify", "Check container and image backups against their recorded SHA-256 checksum, and optionally read them through.")
        {
            file, all, deep, json,
        };
        return command.Handle(async ctx =>
        {
            var single = ctx.Get(file);
            if (ctx.Get(all) == single is not null)
                throw new UsageException(single is null ? "Name a backup file, or use --all." : "Give a backup file or --all, not both.");

            ctx.LoadSettings();
            var catalog = ctx.Services.Containers.Catalog;
            IReadOnlyList<ContainerBackupEntry> entries = single is not null ? [ResolveBackup(ctx, single)] : catalog.Scan();
            if (entries.Count == 0)
            {
                if (ctx.Get(json))
                    ctx.WriteJson(Array.Empty<object>());
                else
                    ctx.WriteLine($"No container or image backups to verify in {catalog.Root}.");
                return ExitCodes.Success;
            }

            var results = new List<VerifyJson>();
            for (var i = 0; i < entries.Count; i++)
            {
                ctx.Cancellation.ThrowIfCancellationRequested();
                var entry = entries[i];
                if (entries.Count > 1)
                    ctx.Info($"[{i + 1}/{entries.Count}] {entry.FileName}");
                VerifyResult result;
                try
                {
                    using var progress = ctx.StartProgress();
                    result = await ctx.Services.Containers.VerifyAsync(entry, ctx.Get(deep), progress, ctx.Cancellation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result = new VerifyResult(false, $"The backup couldn't be read: {ex.Message}");
                }
                results.Add(new VerifyJson(entry.FilePath, entry.Kind, entry.Source, result.Ok, result.Summary, result.ChecksumMatches, result.EntryCount));
                if (!ctx.Get(json))
                    ctx.WriteLine(entries.Count == 1
                        ? $"{(result.NotChecked ? "NOT CHECKED" : result.Ok ? "OK" : "FAILED")}: {entry.FileName}: {result.Summary}"
                        : $"{(result.NotChecked ? "NOT CHECKED" : result.Ok ? "OK    " : "FAILED")}  {entry.FileName}  {result.Summary}");
            }

            var failed = results.Count(r => !r.Ok);
            if (ctx.Get(json))
                ctx.WriteJson(results);
            else if (entries.Count > 1)
                ctx.WriteLine($"{results.Count - failed} OK, {failed} failed.");
            return ExitCodes.ForBatch(results.Count - failed, failed, 0);
        });
    }

    /// <summary>wslc, or a clear message (exit code 1) when this WSL doesn't have it or a policy turns it off.</summary>
    private static IWslcClient RequireWslc(CliContext ctx)
    {
        if (!ctx.Services.Containers.IsAvailable)
            throw new WbmException(NotAvailableMessage);
        ctx.Services.Containers.RequireNotBlockedByPolicy();
        return ctx.Services.Wslc;
    }

    /// <summary>A container or image backup given on the command line: a path, or a file name as 'wbm containers backups' shows it.</summary>
    private static ContainerBackupEntry ResolveBackup(CliContext ctx, string fileOrName)
    {
        if (File.Exists(fileOrName))
        {
            var path = Path.GetFullPath(fileOrName);
            if (BackupFormatExtensions.FromPath(path) is not (BackupFormat.Tar or BackupFormat.TarGz))
                throw new WbmException($"'{fileOrName}' isn't a container, image or volume backup; those are .tar or .tar.gz files.");
            var entry = ContainerCatalog.Load(path);
            if (entry.Metadata is null && BackupCatalog.TryReadMetadata(path, out _) is not null)
                throw new WbmException($"{entry.FileName} is a distro backup. Use 'wbm restore' or 'wbm verify' for it.");
            return entry;
        }
        if (fileOrName.IndexOfAny(['\\', '/']) < 0)
        {
            var matches = ctx.Services.Containers.Catalog.Scan()
                .Where(e => string.Equals(e.FileName, fileOrName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 1)
                return matches[0];
            if (matches.Count > 1)
                throw new WbmException($"More than one backup is called '{fileOrName}'. Give its full path.");
        }
        throw new WbmException($"There's no container, image or volume backup '{fileOrName}'. Give a path, or a file name from 'wbm containers backups'.");
    }

    private static Dictionary<string, ContainerBackupEntry> LatestBySource(IReadOnlyList<ContainerBackupEntry> backups, ContainerBackupKind kind) =>
        // Scan is newest first, so the first of each group is the latest.
        backups.Where(e => e.Kind == kind)
            .GroupBy(e => e.Source, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static LastBackupJson? LastBackup(Dictionary<string, ContainerBackupEntry> latest, string source) =>
        latest.TryGetValue(source, out var e) ? new LastBackupJson(e.FilePath, e.CreatedUtc, e.SizeBytes) : null;

    private static string LastBackupText(Dictionary<string, ContainerBackupEntry> latest, string source) =>
        latest.TryGetValue(source, out var e) ? $"{Text.LocalTime(e.CreatedUtc)} ({Format.Bytes(e.SizeBytes)})" : "never";

    private static ContainerInfo? FindContainer(IEnumerable<ContainerInfo> containers, string nameOrId)
    {
        var list = containers.ToList();
        return list.FirstOrDefault(c => string.Equals(c.Name, nameOrId, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(c => nameOrId.Length >= 4 && c.Id.StartsWith(nameOrId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Containers created from <paramref name="image"/>, by reference ('alpine' is alpine:latest) or by image ID.</summary>
    private static int ContainersUsing(ImageInfo image, IReadOnlyList<ContainerInfo> containers)
    {
        var id = StripDigest(image.Id);
        var counted = containers.Count(c =>
            string.Equals(WithTag(c.Image), image.Reference, StringComparison.OrdinalIgnoreCase)
            || StripDigest(c.Image) is { Length: >= 4 } imageId && id.StartsWith(imageId, StringComparison.OrdinalIgnoreCase));
        // wslc may report the count itself; trust whichever saw more.
        return Math.Max(image.Containers, counted);

        static string WithTag(string reference) =>
            reference.Contains(':') || reference.Contains('@') || reference.Length == 0 ? reference : reference + ":latest";
    }

    private static string StripDigest(string id) => id.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? id["sha256:".Length..] : id;

    private static string ShortId(string id)
    {
        var bare = StripDigest(id);
        return bare.Length > 12 ? bare[..12] : bare;
    }

    private static string KindName(ContainerBackupKind kind) => kind switch { ContainerBackupKind.Image => "image", ContainerBackupKind.Volume => "volume", _ => "container" };

    /// <summary>Options shared by 'backup' and 'backup-image'.</summary>
    private sealed class BackupOptions
    {
        public Option<bool> NoCompress { get; } = new("--no-compress") { Description = "Write a plain .tar instead of .tar.gz. Faster, but bigger." };
        public Option<string?> Notes { get; } = new("--notes") { Description = "A note to keep with the backup.", HelpName = "text" };

        public Option<string?> Dest { get; } = new("--dest")
        {
            Description = @"Write under this folder (in its wslc subfolder) instead of the backupRoot setting.",
            HelpName = "dir",
        };

        public Option<bool> Prune { get; } = new("--prune")
        {
            Description = "Afterwards, delete old backups of what was just backed up, as the retention settings allow.",
        };

        public Option<bool> Scheduled { get; } = new("--scheduled") { Description = "Record the backups as scheduled rather than manual (scheduled tasks pass this)." };

        public Option<string?> Schedule { get; } = CliOptions.Schedule();

        public Option<bool> NoOffsite { get; } = CliOptions.NoOffsite();
    }

    private sealed record ContainerJson(
        string Name, string Id, string Image, string State, string Status, bool Running, string CreatedAt, string Size, LastBackupJson? LastBackup);

    private sealed record ImageJson(
        string Reference, string Id, string Repository, string Tag, string Size, string CreatedAt, int Containers, LastBackupJson? LastBackup);

    private sealed record VolumeJson(string Name, string Driver, LastBackupJson? LastBackup);

    private sealed record LastBackupJson(string File, DateTimeOffset CreatedUtc, long SizeBytes);

    private sealed record BackupJson(
        string File, ContainerBackupKind Kind, string Source, string? SourceId, string? BaseImage, DateTimeOffset CreatedUtc, long SizeBytes,
        string? Sha256, string? Notes, bool Pinned, bool CanRecreate, string? MetadataError, bool Encrypted, string? EncryptionKeyId);

    private sealed record BackupItemJson(ContainerBackupKind Kind, string Source, string Outcome, string Message, string? File, long? SizeBytes);

    private sealed record PrunedJson(ContainerBackupKind Kind, string Source, string File, long SizeBytes, string? Error);

    private sealed record VerifyJson(
        string File, ContainerBackupKind Kind, string Source, bool Ok, string Summary, bool? ChecksumMatches, long? EntryCount);
}
