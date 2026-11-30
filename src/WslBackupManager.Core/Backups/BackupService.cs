using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

public sealed record BackupRequest
{
    public required string DistroName { get; init; }
    public BackupFormat Format { get; init; } = BackupFormat.TarGz;
    public string? Notes { get; init; }
    public RunningDistroPolicy WhenRunning { get; init; } = RunningDistroPolicy.Fail;

    /// <summary>Write somewhere other than the configured backup folder (USB drive, share).</summary>
    public string? DestinationRoot { get; init; }

    public BackupKind Kind { get; init; } = BackupKind.Manual;

    /// <summary>Extra text for the file name, e.g. "pre-restore".</summary>
    public string? FileTag { get; init; }

    public bool SkipFreeSpaceCheck { get; init; }

    /// <summary>Overrides the distro's method (its options, else the defaultMethod setting).</summary>
    public BackupMethod? Method { get; init; }

    /// <summary>
    /// Ignore the distro's own backup options (exclusions, commands before and after): for a safety snapshot, which has to be the
    /// whole distro as it is, whatever its usual backups leave out or do first.
    /// </summary>
    public bool IgnoreDistroOptions { get; init; }

    /// <summary>Start a new chain with a full backup even if the options would make an increment.</summary>
    public bool ForceFull { get; init; }
}

public enum BackupOutcome
{
    Created,
    SkippedRunning,
}

/// <param name="Warning">Set when the backup worked but something around it didn't: files that changed while a live backup read them, a command afterwards that failed.</param>
public sealed record BackupResult(BackupOutcome Outcome, BackupEntry? Entry, string Message, string? Warning = null);

public sealed record BatchItemResult(string DistroName, BackupResult? Result, Exception? Error)
{
    public bool Succeeded => Error is null && Result?.Outcome == BackupOutcome.Created;
}

/// <summary>A batch was cancelled; <see cref="Completed"/> has the distros that finished before that, so they can still be reported.</summary>
public sealed class BatchCancelledException(IReadOnlyList<BatchItemResult> completed, CancellationToken token)
    : OperationCanceledException("The batch was cancelled.", null, token)
{
    public IReadOnlyList<BatchItemResult> Completed { get; } = completed;
}

/// <summary>
/// Makes distro backups: wsl --export (tar or disk image) or live (tar inside the running distro, incremental when set), sealed when
/// encryption is on, with the note beside each, and the free-space watch while it writes.
/// </summary>
public sealed class BackupService(
    IWslClient wsl,
    IDistroRegistry registry,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null,
    ArchiveIndexer? indexer = null,
    BackupKeys? keys = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Free space where a path is (tests play a nearly full drive with it).</summary>
    public Func<string, long?> FreeSpace { get; set; } = DiskSpace.GetAvailableBytes;

    /// <summary>The app's own work folder (in the user's profile), for plain work files when the backup drive keeps no permissions.</summary>
    public string WorkFolder { get; set; } = Path.Combine(AppPaths.LocalDirectory, "work");

    /// <summary>
    /// Where an encrypted disk-image backup's plain export goes: the backup folder's private work folder, or where the drive keeps no
    /// permissions (FAT, exFAT, a share) the app's own work folder, given the room. Never beside the backups, readable as they are.
    /// </summary>
    private string PlainExportFolder(string folder, long? estimate)
    {
        if (BackupCatalog.PrivateWorkFolder(folder) is { } work)
            return work;
        BackupFolderAccess.KeepPrivate(WorkFolder); // it holds a disk in the clear: kept to you wherever the data folder is (v0.16.1)
        BackupCatalog.SweepPlainLeftovers(WorkFolder, _time);
        if (estimate is { } bytes && FreeSpace(WorkFolder) is { } free && free < bytes + SpaceGuard.ReserveFor(WorkFolder))
            throw new InsufficientSpaceException(WorkFolder, bytes + SpaceGuard.ReserveFor(WorkFolder), free);
        return WorkFolder;
    }

    /// <summary>What a backup leaves free on its drive; null works it out per drive (2% of it, 1 to 10 GiB, <see cref="SpaceGuard.ReserveFor"/>).</summary>
    public long? ReserveBytes { get; set; }

    /// <summary>How often the free space is looked at while a backup is written.</summary>
    internal TimeSpan SpaceCheckInterval { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<BackupResult> BackupAsync(BackupRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await BackupCoreAsync(request, new ProgressReporter(progress, _time), cancellationToken);
            // A distro skipped because it was running wasn't backed up: the history doesn't show it as a backup that worked (v0.16.3).
            Log(request.DistroName, result.Outcome == BackupOutcome.Created, result.Message, result.Entry?.FilePath);
            return result;
        }
        catch (OperationCanceledException)
        {
            Log(request.DistroName, false, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Log(request.DistroName, false, ex.Message);
            throw;
        }
    }

    /// <summary>Backs up each distro in turn; one failure doesn't stop the rest.</summary>
    public async Task<IReadOnlyList<BatchItemResult>> BackupManyAsync(
        IEnumerable<string> distroNames,
        Func<string, BackupRequest> requestFor,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<BatchItemResult>();
        foreach (var name in distroNames)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(new BatchItemResult(name, await BackupAsync(requestFor(name), progress, cancellationToken), null));
            }
            catch (OperationCanceledException ex)
            {
                throw new BatchCancelledException(results, ex.CancellationToken);
            }
            catch (Exception ex)
            {
                results.Add(new BatchItemResult(name, null, ex));
            }
        }
        return results;
    }

    private async Task<BackupResult> BackupCoreAsync(BackupRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        var distro = registry.Get(request.DistroName);
        if (!distro.IsReady)
            throw new WbmException($"'{distro.Name}' is busy (installing, converting or uninstalling). Try again later.");

        var options = request.IgnoreDistroOptions ? new DistroOptions() : settings().OptionsFor(distro.Name);
        var method = request.Method ?? options.Method ?? settings().DefaultMethod;
        var format = request.Format;
        string? formatNote = null;
        // WSL versions without --format can still produce tar.gz: export plain tar and compress it here.
        var compressHere = false;
        if (method == BackupMethod.Live)
        {
            // A live backup is a tar stream, gzipped as it arrives for tar.gz: what wsl --export can do doesn't matter.
            if (format is not (BackupFormat.Tar or BackupFormat.TarGz))
            {
                formatNote = $"{format.DisplayName()} isn't possible while the distro runs, so this live backup is tar.gz.";
                format = BackupFormat.TarGz;
            }
        }
        else
        {
            if (format == BackupFormat.Vhd && distro.Version < 2)
                throw new WbmException($"'{distro.Name}' is a WSL 1 distro, which has no disk image. Use a tar format.");
            var capabilities = await wsl.GetCapabilitiesAsync(ct);
            if (!capabilities.Supports(format))
            {
                if (format != BackupFormat.TarGz)
                    throw new WbmException($"This version of WSL can't create {format.DisplayName()} backups. Update WSL or pick another format.");
                compressHere = true;
            }
        }

        // With encryption on, a backup is sealed or not made at all: never quietly written in the clear because the key is missing.
        var key = keys?.KeyForNewBackups();
        var encrypted = key is not null;

        reporter.Stage(OperationStage.Preparing, $"Preparing to back up {distro.Name}");
        var running = await wsl.GetRunningAsync(ct);
        var wasRunning = running.Contains(distro.Name);
        // A live backup leaves a running distro running, so the running policy doesn't apply.
        if (wasRunning && method == BackupMethod.Export)
        {
            switch (request.WhenRunning)
            {
                case RunningDistroPolicy.Skip:
                    return new BackupResult(BackupOutcome.SkippedRunning, null, $"Skipped {distro.Name} because it's running.");
                case RunningDistroPolicy.Stop:
                    reporter.Stage(OperationStage.Stopping, $"Stopping {distro.Name}");
                    await wsl.TerminateAsync(distro.Name, ct);
                    break;
                default:
                    throw new DistroRunningException(distro.Name);
            }
        }

        var catalog = new BackupCatalog(request.DestinationRoot ?? settings().BackupRoot);
        // An increment says so in its name (decided only once tar has been probed, so this is read when the name is needed).
        var nameTag = request.FileTag;
        string NextTarget() => catalog.CreateTargetPath(distro.Name, format, _time.GetLocalNow().DateTime, nameTag, encrypted);
        var startedAt = _time.GetLocalNow().DateTime;
        var target = NextTarget();
        // The backup folder, when the app makes it, is made kept to you (others on this PC can't read the distros' files out of it). Not a
        // folder given for this backup only (a USB drive, say): locked to this PC's account, another PC couldn't open it.
        if (request.DestinationRoot is null)
            BackupFolderAccess.CreatePrivate(catalog.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // A disk image exported for encryption and never sealed (the app was killed, the PC lost power) is the distro in the clear: gone at once.
        BackupCatalog.SweepPlainLeftovers(Path.GetDirectoryName(target)!, _time);
        BackupCatalog.SweepStalePartials(Path.GetDirectoryName(target)!, TimeSpan.FromDays(1), _time);
        BackupCatalog.SweepStalePartials(Path.Combine(Path.GetDirectoryName(target)!, BackupCatalog.ChainFolderName), TimeSpan.FromDays(1), _time);

        var incrementOptions = settings().IncrementsFor(distro.Name);
        var incrementsOn = method == BackupMethod.Live && request.Kind != BackupKind.Safety && !request.IgnoreDistroOptions && incrementOptions.Enabled;
        var folderBackups = incrementsOn ? catalog.ScanDistro(distro.Name).Where(e => string.Equals(Path.GetDirectoryName(e.FilePath), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase)).ToList() : [];
        // With a chain around, the next backup is probably a small increment: the size of the last full backup would be a wrong guess.
        var estimate = incrementsOn && folderBackups.Any(e => e.Chain is not null) ? null : EstimateSize(distro, format, catalog);
        // An encrypted disk image is exported in the clear first and sealed into a second file: both are on the disk for a while.
        var needed = encrypted && format == BackupFormat.Vhd && estimate is { } single ? single * 2 : estimate;
        // Every backup leaves a reserve free on its drive (Windows and running distros need room too). Without an estimate (a distro's first
        // tar backup) that reserve is all that can be checked now; the watch while it is written covers the rest.
        var folder = Path.GetDirectoryName(target)!;
        var reserve = ReserveBytes ?? SpaceGuard.ReserveFor(folder);
        if (!request.SkipFreeSpaceCheck && FreeSpace(target) is { } available)
        {
            if (needed is { } bytes && available < bytes + reserve)
                throw new InsufficientSpaceException(folder, bytes + reserve, available);
            if (available < reserve)
                throw new LowSpaceException(folder, reserve, available,
                    $"Only {Format.Bytes(available)} is free where backups go ({folder}), and a backup never takes the last {Format.Bytes(reserve)} of a drive. " +
                    "Free some space, or choose another backup folder.");
        }
        // The disk is watched while the backup is written: once less than the reserve would be left, it stops, whatever the estimate said.
        using var guard = SpaceGuard.Start(folder, reserve, ct, FreeSpace, SpaceCheckInterval);
        var wct = guard.Token;

        // Work files get a unique name so two backups started in the same second (the app plus a
        // scheduled run) never share one; the final name is only claimed by the rename at the end.
        // A short id: WSL can't handle paths over 259 characters, so every character of the name counts.
        var workName = $"{target}.{Guid.NewGuid().ToString("N")[..8]}";
        // wsl --export --format vhd rejects any file name that doesn't end in .vhdx.
        var partial = workName + BackupCatalog.PartialSuffix + (format == BackupFormat.Vhd && !encrypted ? ".vhdx" : "");
        // Tar formats are sealed as they arrive (compressed here first if WSL can't); a disk image can only be exported to a file, in the
        // clear, so never where the backup folder's own permissions apply (v0.14.2): see PlainExportFolder.
        var exported = encrypted
            ? format == BackupFormat.Vhd ? Path.Combine(PlainExportFolder(Path.GetDirectoryName(target)!, estimate), Path.GetFileName(workName) + ".plain" + BackupCatalog.PartialSuffix + ".vhdx") : partial
            : compressHere ? workName + ".raw" + BackupCatalog.PartialSuffix : partial;
        long? plainBytes = null;
        // The checksum, taken as the file was written when it went through here (live, sealed); otherwise read back afterwards.
        string? fileSha = null;
        var warnings = new List<string>();
        if (formatNote is not null)
            warnings.Add(formatNote);
        LiveRun? live = null;
        string? fullBecause = null;
        var commandsRan = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(options.PreCommand))
            {
                commandsRan = true;
                reporter.Stage(OperationStage.Configuring, $"Running the command before backing up {distro.Name}");
                var pre = await RunCommandAsync(distro.Name, "pre-command", options.PreCommand, options, ct);
                if (pre.ExitCode != 0)
                    throw new WbmException($"The command before the backup {Failed(pre.ExitCode, options)}, so {distro.Name} wasn't backed up.{Tail(pre.CombinedOutput)}");
                if (method == BackupMethod.Export)
                {
                    // Running the command started the distro; an export needs it stopped (a disk image can't even be
                    // copied while it runs), as it was or as the running policy left it.
                    reporter.Stage(OperationStage.Stopping, $"Stopping {distro.Name}");
                    await wsl.TerminateAsync(distro.Name, ct);
                }
            }

            if (method == BackupMethod.Live)
            {
                var context = incrementsOn
                    ? new IncrementContext(incrementOptions, request.ForceFull, folderBackups, IncrementPlanner.ExclusionsHash(options.Exclude), Path.GetDirectoryName(target)!) { SkipFreeSpaceCheck = request.SkipFreeSpaceCheck }
                    : null;
                try
                {
                    live = await LiveExportAsync(distro, exported, format, options.Exclude, estimate, context, key, reporter, wct);
                }
                catch (IncrementRejectedException rejected)
                {
                    // GNU tar's increments can't always be unpacked (a folder renamed onto a name a file had): a full backup instead.
                    FileOps.TryDelete(exported);
                    live = await LiveExportAsync(distro, exported, format, options.Exclude, estimate,
                        context! with { ForceFull = true, ForcedReason = $"the increment would not restore reliably ({rejected.Reason})" }, key, reporter, wct);
                }
                plainBytes = live.PlainBytes;
                fileSha = live.FileSha;
                if (live.Warning is { } liveWarning)
                    warnings.Add(liveWarning);
                if (live.Plan is { Mode: IncrementMode.Increment })
                    nameTag = string.IsNullOrWhiteSpace(nameTag) ? "inc" : nameTag + "_inc";
                if (live.Plan is { Mode: IncrementMode.Plain, Reason: { } plainReason })
                    warnings.Add(plainReason + ", so this backup is a full one like before.");
                fullBecause = live.Plan is { Mode: IncrementMode.StartChain, Reason: { } startReason } ? startReason : null;
            }
            else
            {
                if (options.Exclude.Count > 0)
                    warnings.Add("Its exclusions apply to live backups only: wsl --export can't leave anything out.");
                if (format == BackupFormat.Vhd)
                {
                    await VhdExport.ExportAsync(wsl, distro.Name, exported, $"Exporting {distro.Name}", estimate, reporter, wct);
                    if (encrypted)
                    {
                        FileOps.EnsureNonEmptyFile(exported, "wsl --export");
                        (plainBytes, fileSha) = await EncryptFileAsync(exported, partial, key!, $"Encrypting the backup of {distro.Name}", reporter, wct);
                        FileOps.TryDelete(exported);
                    }
                }
                else if (encrypted)
                    await FileProgress.RunAsync(
                        async () => (plainBytes, fileSha) = await ExportEncryptedAsync(distro.Name, partial, compressHere ? BackupFormat.Tar : format, compressHere, key!, wct),
                        partial, OperationStage.Exporting, $"Exporting {distro.Name}", compressHere ? null : estimate, reporter);
                else
                    await FileProgress.RunAsync(
                        () => wsl.ExportAsync(distro.Name, exported, compressHere ? BackupFormat.Tar : format, wct),
                        exported, OperationStage.Exporting, $"Exporting {distro.Name}", compressHere ? null : estimate, reporter);
            }
            // A sealed file always has its header; whether anything came is in the plain byte count.
            if (encrypted && plainBytes is 0)
                throw new WbmException($"{(method == BackupMethod.Live ? "tar" : "wsl --export")} reported success but wrote nothing.");
            FileOps.EnsureNonEmptyFile(encrypted ? partial : exported, method == BackupMethod.Live ? "tar" : "wsl --export");

            if (compressHere && !encrypted)
            {
                await FileOps.GzipAsync(exported, partial, reporter, wct);
                FileOps.TryDelete(exported);
            }

            var size = new FileInfo(partial).Length;
            reporter.Stage(OperationStage.Hashing, "Computing checksum");
            var sha256 = fileSha ?? await Hashing.Sha256Async(partial,
                n => reporter.Report(new OperationProgress(OperationStage.Hashing, "Computing checksum", n, size)), ct);

            // An increment says so in its name; the time in it is still when the backup began.
            if (!string.Equals(nameTag, request.FileTag, StringComparison.Ordinal))
                target = catalog.CreateTargetPath(distro.Name, format, startedAt, nameTag, encrypted);
            target = FileOps.MoveToFreeName(partial, target, NextTarget);
            // Its note is part of it (the checksum, the chain): a backup whose note can't be written is taken back out, not left half there.
            try
            {
            BackupCatalog.WriteMetadata(target, new BackupMetadata
            {
                ToolVersion = WbmInfo.Version,
                DistroName = distro.Name,
                CreatedUtc = _time.GetUtcNow(),
                Format = format,
                Kind = request.Kind,
                WslVersion = distro.Version,
                DefaultUid = distro.DefaultUid,
                Flavor = distro.Flavor,
                OsVersion = distro.OsVersion,
                SourceBasePath = distro.BasePath,
                SizeBytes = size,
                Sha256 = sha256,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
                Method = method,
                Excluded = method == BackupMethod.Live && options.Exclude.Count > 0 ? options.Exclude : null,
                Chain = live?.Plan is { Mode: not IncrementMode.Plain } plan ? ChainFor(plan, distro, live, options.Exclude) : null,
                EncryptionKeyId = key?.Id,
                DistroId = distro.Id,
            });
            }
            catch
            {
                FileOps.TryDelete(target);
                throw;
            }
            // Wherever it went (a new backup folder, a USB drive), the password opens it there too.
            if (encrypted)
                keys!.WritePasswordFile(catalog.Root);
            if (live?.Snapshot is { } snapshot && live.Plan?.ChainId is { } chainId)
            {
                // The backup is whole either way; without the snapshot the next one simply starts a new chain.
                try
                {
                    KeepSnapshot(snapshot, BackupCatalog.SnarPathFor(target, chainId));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileOps.TryDelete(snapshot);
                    warnings.Add($"tar's snapshot file couldn't be kept ({ex.Message}), so the next backup starts a new chain.");
                }
            }
            reporter.Report(new OperationProgress(OperationStage.Done, $"Backed up {distro.Name}", size, size), force: true);
            var entry = BackupCatalog.Load(target);
            var how = (method == BackupMethod.Live ? " live" : "") + (encrypted ? " encrypted" : "");
            if (live?.Plan is { Mode: IncrementMode.Increment } incrementPlan)
                how += $" (increment {entry.Chain!.Level} of its chain)";
            var because = fullBecause is null ? "" : $" Made a new full backup because {fullBecause}.";
            var started = method == BackupMethod.Live && !wasRunning ? " It wasn't running, so it was started for the backup and stopped again." : "";
            // The backup is made: what comes after it (the command after, stopping the distro again) can only add a warning now.
            try
            {
                await AfterAsync();
            }
            catch (Exception afterError) when (afterError is not OperationCanceledException)
            {
                warnings.Add($"Afterwards, putting {distro.Name} back as it was failed: {afterError.Message}");
            }
            return new BackupResult(BackupOutcome.Created, entry, $"Backed up {distro.Name}{how} ({Format.Bytes(size)}).{because}{started}",
                warnings.Count == 0 ? null : string.Join(" ", warnings));
        }
        catch
        {
            FileOps.TryDelete(partial);
            FileOps.TryDelete(exported);
            if (live?.Snapshot is { } leftover)
                FileOps.TryDelete(leftover);
            try
            {
                await AfterAsync();
            }
            catch (Exception afterError) when (afterError is not OperationCanceledException)
            {
                // The backup's own failure is the one to report; this one is a footnote.
                warnings.Add($"Afterwards, putting {distro.Name} back as it was failed too: {afterError.Message}");
            }
            // Stopped by the watch on the free space (not by the person): say that, not "cancelled".
            if (guard.Tripped && !ct.IsCancellationRequested)
                throw guard.Failure($"backing up {distro.Name}");
            throw;
        }

        // Whatever happened: the command after the backup, then the distro back the way it was.
        async Task AfterAsync()
        {
            if (!string.IsNullOrWhiteSpace(options.PostCommand))
            {
                commandsRan = true;
                try
                {
                    reporter.Stage(OperationStage.Configuring, $"Running the command after backing up {distro.Name}");
                    var post = await RunCommandAsync(distro.Name, "post-command", options.PostCommand!, options, CancellationToken.None);
                    if (post.ExitCode != 0)
                        warnings.Add($"The command after the backup {Failed(post.ExitCode, options)}.{Tail(post.CombinedOutput)}");
                }
                catch (WbmException ex)
                {
                    warnings.Add($"The command after the backup didn't run: {ex.Message}");
                }
            }
            options = options with { PostCommand = null }; // once, even if the success path's call threw
            if (!wasRunning && (method == BackupMethod.Live || commandsRan))
            {
                try
                {
                    await wsl.TerminateAsync(distro.Name, CancellationToken.None);
                }
                catch (WbmException)
                {
                    // It stops on its own once idle.
                }
            }
        }
    }

    private sealed record IncrementContext(IncrementOptions Options, bool ForceFull, IReadOnlyList<BackupEntry> InFolder, string ExclusionsHash, string Folder)
    {
        public string? ForcedReason { get; init; }
        public bool SkipFreeSpaceCheck { get; init; }
    }

    private sealed class IncrementRejectedException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    /// <param name="Snapshot">The snapshot file tar wrote, on this PC, waiting to replace the chain's old one once the backup is complete.</param>
    private sealed record LiveRun(string? Warning, IncrementPlan? Plan, string? Snapshot, string? SnapshotSha, long PlainBytes, string FileSha);

    /// <summary>
    /// <c>wsl --export &lt;distro&gt; -</c> into <paramref name="partial"/>, sealed with <paramref name="key"/> as it arrives (and gzipped here
    /// first when <paramref name="compressHere"/>): the backup is never on the disk in the clear. Returns how many plain bytes it held.
    /// </summary>
    private async Task<(long PlainBytes, string FileSha)> ExportEncryptedAsync(string distro, string partial, BackupFormat wslFormat, bool compressHere, Offsite.OffsiteKey key, CancellationToken ct)
    {
        await using var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        await using var hashing = new HashingStream(file);
        await using var sealing = new EncryptingStream(hashing, key, leaveOpen: true);
        if (compressHere)
        {
            await using (var gzip = new System.IO.Compression.GZipStream(sealing, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                await wsl.ExportToStreamAsync(distro, wslFormat, gzip, ct);
        }
        else
            await wsl.ExportToStreamAsync(distro, wslFormat, sealing, ct);
        await sealing.CompleteAsync(ct);
        return (sealing.PlainLength, hashing.Sha256);
    }

    /// <summary>Seals a finished plain file into <paramref name="target"/>. Returns its plain length.</summary>
    private static async Task<(long PlainBytes, string FileSha)> EncryptFileAsync(string source, string target, Offsite.OffsiteKey key, string message, ProgressReporter reporter, CancellationToken ct)
    {
        var total = new FileInfo(source).Length;
        reporter.Stage(OperationStage.Exporting, message);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        await using var hashing = new HashingStream(output);
        await using var sealing = new EncryptingStream(hashing, key, leaveOpen: true);
        var buffer = new byte[1 << 20];
        int read;
        long done = 0;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await sealing.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            reporter.Report(new OperationProgress(OperationStage.Exporting, message, done, total));
        }
        await sealing.CompleteAsync(ct);
        return (sealing.PlainLength, hashing.Sha256);
    }

    /// <summary>
    /// Streams tar from inside the distro into <paramref name="partial"/>, compressing it here for tar.gz. Warns when files changed while
    /// they were read (normal while the distro runs). With <paramref name="increments"/> it makes an increment, or the full backup that
    /// starts a chain, and brings back tar's snapshot file.
    /// </summary>
    private async Task<LiveRun> LiveExportAsync(DistroRegistration distro, string partial, BackupFormat format, IReadOnlyList<string> exclude,
        long? estimate, IncrementContext? increments, Offsite.OffsiteKey? key, ProgressReporter reporter, CancellationToken ct)
    {
        reporter.Stage(OperationStage.Exporting, $"Backing up {distro.Name} while it runs");
        var probe = await wsl.RunInDistroAsync(distro.Name, LiveTar.ProbeScript, TimeSpan.FromMinutes(2), ct);
        var flavor = LiveTar.Detect(probe.StandardOutput);
        if (flavor == TarFlavor.Other)
            throw new WbmException($"{distro.Name} has no GNU tar or bsdtar, which a live backup needs (BusyBox's tar can't keep permissions and extended attributes). " +
                                   "Install tar inside it ('apk add tar' on Alpine, 'dnf install tar' on Fedora or AlmaLinux), or back it up with wsl --export.");

        IncrementPlan? plan = null;
        string? distroSnapshot = null;
        string? distroSnapshotFolder = null;
        string? localSnapshot = null;
        if (increments is not null)
        {
            plan = IncrementPlanner.Decide(increments.Options, increments.ForceFull, flavor, increments.InFolder, distro.Id, increments.ExclusionsHash,
                _time.GetUtcNow(), _time.LocalTimeZone, SnapshotChecksum);
            if (increments.ForcedReason is not null && plan.Mode == IncrementMode.StartChain)
                plan = plan with { Reason = increments.ForcedReason };
            if (plan.Mode != IncrementMode.Plain)
            {
                // Names of this run's own, so two backups of the distro at once (the app and a schedule) never share or delete each other's.
                var run = Guid.NewGuid().ToString("N")[..8];
                // In a folder of its own that only root can open (v0.14.5): straight in /tmp, the distro's other users could see the
                // name, plant a link or a file of their own there first, or read the list of every path in the distro.
                distroSnapshotFolder = $"/tmp/wbm-{plan.ChainId}-{run}{LiveTar.SnapshotFolderSuffix}";
                distroSnapshot = distroSnapshotFolder + "/snapshot";
                localSnapshot = Path.Combine(increments.Folder, BackupCatalog.ChainFolderName, $"{plan.ChainId}.{run}.snar{BackupCatalog.PartialSuffix}");
            }
            // The estimate is left out when a chain is around (an increment is small), so a full backup that is about to be made is checked here.
            if (plan.Mode == IncrementMode.StartChain && estimate is null && !increments.SkipFreeSpaceCheck
                && increments.InFolder.Where(e => e.Chain is { Level: 0 }).OrderByDescending(e => e.CreatedUtc).FirstOrDefault() is { SizeBytes: > 0 } lastFull
                && DiskSpace.GetAvailableBytes(increments.Folder) is { } available && available < (long)(lastFull.SizeBytes * 1.1))
                throw new InsufficientSpaceException(increments.Folder, (long)(lastFull.SizeBytes * 1.1), available);
        }

        try
        {
            if (distroSnapshot is not null)
            {
                // A new chain starts from no snapshot file at all; an increment from a copy of the chain's last one. mkdir fails when the
                // name is taken, so a folder someone else made first is never used.
                var made = await wsl.RunInDistroAsync(distro.Name, $"mkdir -m 700 {LiveTar.Quote(distroSnapshotFolder!)}", TimeSpan.FromMinutes(2), ct);
                if (made.ExitCode != 0)
                {
                    distroSnapshotFolder = distroSnapshot = null; // not ours: never removed
                    throw new WbmException($"A private folder for tar's snapshot file couldn't be made in {distro.Name}'s /tmp.{Tail(made.CombinedOutput)}");
                }
                if (plan!.Mode == IncrementMode.Increment)
                {
                    // Sealed when encryption is on (it lists every path in the distro): decrypted on its way in.
                    var snarPath = plan.SnarPath!;
                    var push = BackupEncryption.IsEncrypted(snarPath)
                        ? await wsl.RunInDistroWithInputAsync(distro.Name, "cat > " + LiveTar.Quote(distroSnapshot), () => BackupEncryption.OpenRead(snarPath, keys), TimeSpan.FromMinutes(5), ct)
                        : await wsl.CopyToDistroAsync(distro.Name, snarPath, distroSnapshot, ct);
                    if (push.ExitCode != 0)
                        throw new WbmException($"The snapshot file for the increment couldn't be copied into {distro.Name}.{Tail(push.CombinedOutput)}");
                }
            }

            ProcessResult result;
            long plainBytes;
            string fileSha;
            // Created here and only renamed into place at the end, so a failed backup leaves nothing behind (the caller
            // deletes this file).
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true))
            {
                var hashing = new HashingStream(file);
                var counting = new CountingStream(hashing, written =>
                    reporter.Report(new OperationProgress(OperationStage.Exporting, $"Backing up {distro.Name} while it runs", written, estimate)));
                // tar → gzip (tar.gz) → sealed (encrypted) → the file.
                await using var sealing = key is null ? null : new EncryptingStream(counting, key, leaveOpen: true);
                var below = (Stream?)sealing ?? counting;
                var sink = format == BackupFormat.TarGz ? new System.IO.Compression.GZipStream(below, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true) : below;
                try
                {
                    result = await wsl.StreamFromDistroAsync(distro.Name, LiveTar.Script(flavor, exclude, distroSnapshot), sink, ct);
                }
                finally
                {
                    if (sink != below)
                        await sink.DisposeAsync();
                }
                if (sealing is not null)
                    await sealing.CompleteAsync(ct);
                await counting.FlushAsync(ct);
                plainBytes = sealing?.PlainLength ?? file.Length;
                fileSha = hashing.Sha256;
            }
            // tar's own exit code, which the script reports: wsl.exe exits 1 for reasons of its own too (the VM stopping
            // mid-stream, say), and that mustn't pass for tar's "a file changed".
            var stderr = LiveTar.WithoutExitLine(result.StandardError);
            if (LiveTar.TarExitCode(result.StandardError) is not { } exitCode)
                throw new WbmException($"The backup of {distro.Name} stopped before tar finished (wsl.exe exit code {result.ExitCode}).{Tail(stderr)}");
            if (!LiveTar.Succeeded(flavor, exitCode))
                throw new WbmException($"tar inside {distro.Name} failed (exit code {exitCode}).{Tail(stderr)}");
            // The script ends with 0 whatever tar said. Anything else from wsl.exe means the stream may have broken off after tar was
            // done writing to it (v0.16.3; v0.16.4 for tar's 1): what arrived isn't kept as a backup.
            if (result.ExitCode != 0)
                throw new WbmException($"The backup of {distro.Name} may be cut short: tar finished (exit code {exitCode}), but wsl.exe ended with exit code {result.ExitCode}.{Tail(stderr)}");
            // An increment whose chain was removed while tar ran (a clean-up, a delete in the app) would be an increment of nothing.
            if (plan is { Mode: IncrementMode.Increment, Parent: { } parent }
                && (!File.Exists(parent.FilePath) || !File.Exists(parent.MetadataPath)
                    || !BackupChains.Resolve(parent, new BackupCatalog(Path.GetDirectoryName(parent.FilePath)!).Scan().Where(e => File.Exists(e.FilePath))).Ok))
                throw new IncrementRejectedException("the backups it follows were removed while it was made");

            if (plan is { Mode: IncrementMode.Increment } && indexer is not null && await UnsafeIncrementAsync(plan, partial, format, ct) is { } unsafeReason)
                throw new IncrementRejectedException(unsafeReason);

            string? snapshotSha = null;
            if (localSnapshot is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(localSnapshot)!);
                long snapshotBytes;
                await using (var snapshotFile = new FileStream(localSnapshot, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    // It lists every path of the distro: with encryption on, it is sealed like the backups, never kept in the clear.
                    await using var sealedSnapshot = key is null ? null : new EncryptingStream(snapshotFile, key, leaveOpen: true);
                    var pull = await wsl.StreamFromDistroAsync(distro.Name, $"cat {LiveTar.Quote(distroSnapshot!)}", (Stream?)sealedSnapshot ?? snapshotFile, ct);
                    if (pull.ExitCode != 0)
                        throw new WbmException($"tar's snapshot file couldn't be read back from {distro.Name}.{Tail(pull.CombinedOutput)}");
                    if (sealedSnapshot is not null)
                        await sealedSnapshot.CompleteAsync(ct);
                    snapshotBytes = sealedSnapshot?.PlainLength ?? snapshotFile.Length;
                }
                if (snapshotBytes == 0)
                    throw new WbmException($"tar inside {distro.Name} didn't write its snapshot file, so the next increment couldn't be made.");
                snapshotSha = await Hashing.Sha256Async(localSnapshot, null, ct);
            }

            string? warning = null;
            if (exitCode != 0 && LiveTar.ChangedFiles(stderr) is { Count: > 0 } changed)
                warning = $"{(changed.Count == 1 ? "A file" : $"{changed.Count} files")} changed while being read, so {(changed.Count == 1 ? "it's" : "they're")} as at that moment " +
                          $"(normal while the distro runs): {string.Join(", ", changed.Take(5).Select(c => c.TrimStart('.')))}{(changed.Count > 5 ? ", …" : "")}.";
            // tar's exit code 1 also covers a file that shrank while read (padded with zeros in the backup) or went before it was read:
            // those are said too, not passed over.
            if (exitCode != 0 && LiveTar.OtherWarnings(stderr) is { Count: > 0 } others)
                warning = (warning is null ? "" : warning + " ") + $"tar said: {string.Join("; ", others.Take(3))}{(others.Count > 3 ? "; …" : "")}.";
            return new LiveRun(warning, plan, localSnapshot, snapshotSha, plainBytes, fileSha);
        }
        catch
        {
            if (localSnapshot is not null)
                FileOps.TryDelete(localSnapshot);
            throw;
        }
        finally
        {
            if (distroSnapshotFolder is not null)
            {
                try
                {
                    await wsl.RunInDistroAsync(distro.Name, $"rm -rf {LiveTar.Quote(distroSnapshotFolder)}", TimeSpan.FromMinutes(1), CancellationToken.None);
                }
                catch (WbmException)
                {
                    // It's in /tmp; it goes with the next restart.
                }
            }
        }
    }

    /// <summary>
    /// Why the increment just made can't be trusted to unpack (see <see cref="ChainView.UnsafeRename"/>), or null. Only an increment that
    /// holds renames is looked into; for one that doesn't, nothing is read.
    /// </summary>
    private async Task<string?> UnsafeIncrementAsync(IncrementPlan plan, string partial, BackupFormat format, CancellationToken ct)
    {
        try
        {
            var increment = await indexer!.ReadFileAsync(partial, format, ct);
            if (!ChainView.HasRenames(increment))
                return null;
            var previous = await indexer.OpenAsync(plan.Parent!, null, ct);
            return ChainView.UnsafeRename(previous, increment);
        }
        catch (Exception ex) when (ex is WbmException or InvalidDataException or EndOfStreamException or IOException)
        {
            // Not being able to tell is not a reason to fail the backup: a full backup needs no such check.
            return $"its renames couldn't be checked ({ex.Message})";
        }
    }

    private static string? SnapshotChecksum(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ChainInfo ChainFor(IncrementPlan plan, DistroRegistration distro, LiveRun live, IReadOnlyList<string> exclude) =>
        plan.Mode == IncrementMode.Increment
            ? new ChainInfo
            {
                Id = plan.ChainId!,
                Level = plan.Parent!.Chain!.Level + 1,
                Parent = plan.Parent.FileName,
                ParentSha256 = plan.Parent.Metadata?.Sha256,
                DistroId = distro.Id,
                ExclusionsHash = IncrementPlanner.ExclusionsHash(exclude),
                SnarSha256 = live.SnapshotSha,
            }
            : new ChainInfo
            {
                Id = plan.ChainId!,
                Level = 0,
                DistroId = distro.Id,
                ExclusionsHash = IncrementPlanner.ExclusionsHash(exclude),
                SnarSha256 = live.SnapshotSha,
            };

    /// <summary>Puts the new snapshot file in place of the chain's old one, and drops the snapshot files of chains that are over.</summary>
    private static void KeepSnapshot(string fresh, string destination)
    {
        File.Move(fresh, destination, overwrite: true);
        try
        {
            foreach (var other in Directory.EnumerateFiles(Path.GetDirectoryName(destination)!, "*.snar"))
            {
                if (!string.Equals(other, destination, StringComparison.OrdinalIgnoreCase))
                    FileOps.TryDelete(other);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Runs one of the distro's commands as root, with its time limit, and puts its result in the history.</summary>
    private async Task<ProcessResult> RunCommandAsync(string distro, string which, string command, DistroOptions options, CancellationToken ct)
    {
        try
        {
            // The time limit is kept inside the distro, so the command itself is stopped; the one here is a backstop.
            var result = await wsl.RunInDistroAsync(distro, DistroOptions.CommandScript(command, options.CommandTimeoutSeconds),
                TimeSpan.FromSeconds(options.CommandTimeoutSeconds + 30), ct);
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), which, distro, result.ExitCode == 0,
                $"Exit code {result.ExitCode}.{Tail(result.CombinedOutput)}"));
            return result;
        }
        catch (WbmException ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), which, distro, false, ex.Message));
            throw;
        }
    }

    /// <summary>"failed (exit code 2)", or that it ran out of time.</summary>
    private static string Failed(int exitCode, DistroOptions options) =>
        DistroOptions.TimedOut(exitCode)
            ? $"didn't finish within {Format.Duration(TimeSpan.FromSeconds(options.CommandTimeoutSeconds))} and was stopped"
            : $"failed (exit code {exitCode})";

    /// <summary>" Output: ..." with the last few hundred characters, or nothing.</summary>
    private static string Tail(string output)
    {
        var text = output.Trim();
        if (text.Length == 0)
            return "";
        return " Output: " + (text.Length > 600 ? "…" + text[^600..] : text);
    }

    /// <summary>
    /// Expected output size, used for the progress bar and the free-space check. A previous backup in the
    /// same format is the best predictor; for disk images the current .vhdx size is exact enough.
    /// </summary>
    private static long? EstimateSize(DistroRegistration distro, BackupFormat format, BackupCatalog catalog)
    {
        var previous = catalog.ScanDistro(distro.Name).FirstOrDefault(e => e.Format == format && e.SizeBytes > 0);
        if (previous is not null)
            return (long)(previous.SizeBytes * 1.1);
        if (format == BackupFormat.Vhd && distro.VhdPath is { } vhd)
            return FileOps.TryGetLength(vhd);
        return null;
    }

    private void Log(string distro, bool success, string message, string? path = null) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), "backup", distro, success, message, path));
}
