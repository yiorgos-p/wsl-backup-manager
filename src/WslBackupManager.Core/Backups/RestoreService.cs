using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

public sealed record RestoreRequest
{
    public required BackupEntry Backup { get; init; }

    /// <summary>Name for the new distro; must not exist yet.</summary>
    public required string DistroName { get; init; }

    /// <summary>Defaults to <c>InstallRoot\DistroName</c>.</summary>
    public string? InstallDirectory { get; init; }

    public bool? VerifyFirst { get; init; }
    public bool RestoreDefaultUser { get; init; } = true;

    /// <summary>
    /// Keep the new distro away from Windows from its first start: no drives mounted, no Windows programs (a restore test of a backup
    /// that may not be trustworthy, or whose services would act on this PC's files).
    /// </summary>
    public bool IsolateFromWindows { get; init; }
}

public sealed record ReplaceRequest
{
    public required BackupEntry Backup { get; init; }

    /// <summary>The existing distro whose contents will be replaced by the backup.</summary>
    public required string TargetDistro { get; init; }

    /// <summary>Back up the current state first, and put it back automatically if the restore fails.</summary>
    public bool SafetySnapshot { get; init; } = true;

    public bool? VerifyFirst { get; init; }
}

public sealed record ReplaceResult(DistroRegistration Distro, BackupEntry? SafetySnapshot, string? Warning);

/// <summary>
/// Beside a replace's safety snapshot while the distro is out (v0.14.1): a replace cut short (a crash, a restart, the app closed) leaves the
/// distro gone, and this file says so, so Recently deleted and Needs attention can offer the snapshot. A replace that ends, either way,
/// takes it away; one whose putting back failed leaves it, as the distro is gone then too. While the replace runs, it holds the file open
/// (others may read it, not write it): a marker held is a replace still going, in this process or another, not one cut short, though the
/// distro is out (or, to WSL, still being imported) meanwhile too.
/// </summary>
public static class ReplaceMarker
{
    public const string Suffix = ".replacing";

    private const int SharingViolation = unchecked((int)0x80070020);
    private const string FolderLine = "folder=";

    public static string PathFor(BackupEntry snapshot) => snapshot.FilePath + Suffix;

    /// <summary>A marker as found: held by a replace (or a bringing back) still going, or not; and the folder that replace imported into.</summary>
    public sealed record Found(bool Held, string? Folder);

    /// <summary>The marker beside <paramref name="snapshot"/>; null when there is none. One that can't be read counts as there, not held.</summary>
    public static Found? Find(BackupEntry snapshot)
    {
        var path = PathFor(snapshot);
        if (!File.Exists(path))
            return null;
        try
        {
            // Read access that won't share writing: refused while the replace holds the file open to write.
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
            string? folder = null;
            while (reader.ReadLine() is { } line)
                if (line.StartsWith(FolderLine, StringComparison.Ordinal))
                    folder = line[FolderLine.Length..];
            return new Found(false, folder);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException ex) when (ex.HResult == SharingViolation)
        {
            return new Found(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Found(false, null);
        }
    }

    /// <summary>The marker is there, and nothing still going holds it: the replace it was put for was cut short, or failed and couldn't put the distro back.</summary>
    public static bool IsOn(BackupEntry snapshot) => Find(snapshot) is { Held: false };

    /// <summary>
    /// Holds a marker that is there, as the replace did, while the distro is brought back from it: nothing else offers it meanwhile. Null when
    /// it isn't there (or can't be opened to write).
    /// </summary>
    public static IDisposable? Hold(BackupEntry snapshot)
    {
        try
        {
            return new FileStream(PathFor(snapshot), FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);
        }
        catch (IOException ex) when (ex.HResult == SharingViolation)
        {
            throw new WbmException($"{snapshot.DistroName} is being replaced, or brought back, right now.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Puts the marker, naming the folder the replace imports into, and holds it open until what this returns is disposed, which the replace
    /// does when it ends, either way.
    /// </summary>
    public static IDisposable Put(BackupEntry snapshot, string distro, string folder, DateTimeOffset now)
    {
        var path = PathFor(snapshot);
        // A new file, inside the backup folder (v0.14.5): something already at the name (a link a writer of the folder planted) is deleted
        // itself first, so the marker never truncates or creates a file somewhere else.
        var root = BackupCatalog.ContainmentRoot(snapshot.FilePath);
        Contained.DeleteFile(root, path);
        var file = Contained.CreateNew(root, path, FileShare.Read | FileShare.Delete);
        try
        {
            file.Write(System.Text.Encoding.UTF8.GetBytes(
                $"{distro} was being replaced from {now.ToLocalTime():yyyy-MM-dd HH:mm}. If it isn't on this PC, the replace was cut short: bring it back from this safety snapshot " +
                $"({Path.GetFileName(snapshot.FilePath)}) with Distros > Recently deleted, or 'wbm distro undelete {distro}'.\n{FolderLine}{folder}\n"));
            file.Flush(flushToDisk: true);
            return file;
        }
        catch
        {
            file.Dispose();
            Contained.TryDeleteFile(root, path);
            throw;
        }
    }

    public static void Take(BackupEntry snapshot) => Contained.TryDeleteFile(BackupCatalog.ContainmentRoot(snapshot.FilePath), PathFor(snapshot));
}

/// <summary>A restored distro, and what had to be changed on the way in for WSL to take the backup (v0.14.1).</summary>
public sealed record RestoreOutcome(DistroRegistration Distro, ImportFixes? Fixes)
{
    /// <summary>For the user: what in the distro isn't quite as it was in the backup, and why. Null when nothing.</summary>
    public string? Note => Fixes?.Describe();
}

/// <summary>
/// Restores a backup (or a chain) as a new distro, or in place of an existing one with a safety snapshot first and an automatic way back if
/// it fails.
/// </summary>
public sealed class RestoreService(
    IWslClient wsl,
    IDistroRegistry registry,
    BackupService backups,
    VerifyService verifier,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null,
    IBackupKeySource? keys = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Where the keys of encrypted backups come from.</summary>
    public IBackupKeySource? Keys => keys;

    public async Task<DistroRegistration> RestoreAsNewAsync(RestoreRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
        (await RestoreAsNewWithNoteAsync(request, progress, cancellationToken)).Distro;

    /// <summary>As <see cref="RestoreAsNewAsync"/>, with what had to be changed on the way in (dates before 1970, say) for the user to hear.</summary>
    public async Task<RestoreOutcome> RestoreAsNewWithNoteAsync(RestoreRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        try
        {
            var outcome = await RestoreAsNewCoreAsync(request, reporter, cancellationToken);
            Log("restore", request.DistroName, true, $"Restored {request.Backup.FileName} as {outcome.Distro.Name}.{(outcome.Note is { } note ? " " + note : "")}", request.Backup.FilePath);
            return outcome;
        }
        catch (Exception ex)
        {
            Log("restore", request.DistroName, false, ex is OperationCanceledException ? "Cancelled." : ex.Message, request.Backup.FilePath);
            throw;
        }
    }

    /// <summary>
    /// Replaces an existing distro with a backup: snapshot → unregister → import → restore user/default.
    /// If the import fails, the snapshot is imported back so the user never ends up with nothing.
    /// Cancellation is honoured only until the original distro is unregistered.
    /// </summary>
    public async Task<ReplaceResult> ReplaceAsync(ReplaceRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        try
        {
            var result = await ReplaceCoreAsync(request, progress, reporter, cancellationToken);
            Log("replace", request.TargetDistro, true, $"Replaced {request.TargetDistro} with {request.Backup.FileName}.", request.Backup.FilePath);
            return result;
        }
        catch (Exception ex)
        {
            Log("replace", request.TargetDistro, false, ex is OperationCanceledException ? "Cancelled." : ex.Message, request.Backup.FilePath);
            throw;
        }
    }

    private async Task<RestoreOutcome> RestoreAsNewCoreAsync(RestoreRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        if (DistroNames.Validate(request.DistroName) is { } nameError)
            throw new WbmException(nameError);
        if (registry.Find(request.DistroName) is not null)
            throw new WbmException($"A distro named '{request.DistroName}' already exists. Pick another name or use Replace.");
        var backup = RequireUsable(request.Backup);
        var chain = ResolveChain(backup);
        DistroInstaller.RequireKeys(chain, keys);

        // A checksum checked against its note proves the file is the one that was sealed: then it isn't read through a second time.
        var contentChecked = false;
        if (request.VerifyFirst ?? settings().VerifyBeforeRestore)
        {
            await VerifyOrThrowAsync(chain, reporter, ct);
            contentChecked = chain.All(e => e.Metadata?.Sha256 is { Length: > 0 });
        }

        var directory = Path.GetFullPath(request.InstallDirectory ?? Path.Combine(settings().InstallRoot, request.DistroName));
        var created = DistroInstaller.PrepareDirectory(directory, allowNonEmpty: false);
        var imported = false;
        var nameTakenBefore = registry.Find(request.DistroName) is not null;
        ImportFixes? fixes;
        try
        {
            fixes = await DistroInstaller.ImportAsync(wsl, request.DistroName, directory, chain[0], reporter, ct, keys, registry, contentChecked,
                isolate: request.IsolateFromWindows);
            imported = true;
            // Before anything starts it: applying increments is its first start.
            if (request.IsolateFromWindows)
                registry.IsolateFromWindows(registry.Get(request.DistroName).Id);
            await DistroInstaller.ApplyIncrementsAsync(wsl, request.DistroName, chain, reporter, ct, keys,
                isolate: request.IsolateFromWindows && fixes?.WslConfSetAside == true);
        }
        catch
        {
            // A distro whose increments could not be applied is not the backup that was asked for: it is taken out again. So is one an
            // import left registered though it failed (wsl --import reading from a stream that broke off may take what it got for the
            // whole): the name was free when this began, so what has it now is this restore's. Unless it lives somewhere else (v0.16.3):
            // then someone else registered that name while this restore was checking or decrypting, and it is theirs.
            var registered = registry.Find(request.DistroName);
            if (registered is not null && !ImportReview.SamePath(registered.BasePath, directory))
                created = created && !Directory.EnumerateFileSystemEntries(directory).Any();
            else if ((imported || !nameTakenBefore) && registered is not null)
            {
                try
                {
                    await wsl.UnregisterAsync(request.DistroName, CancellationToken.None);
                }
                catch (WbmException)
                {
                    // Its files stay, so that unregistering it by hand still works.
                    created = false;
                }
            }
            if (created)
                FileOps.TryDeleteDirectory(directory);
            throw;
        }

        var distro = registry.Find(request.DistroName)
            ?? throw new WbmException("WSL reported a successful import, but the distro isn't registered.");
        if (request.RestoreDefaultUser)
            DistroInstaller.ApplyDefaultUid(registry, distro, backup.Metadata?.DefaultUid);
        reporter.Report(new OperationProgress(OperationStage.Done, $"Restored {distro.Name}"), force: true);
        return new RestoreOutcome(registry.Find(distro.Name) ?? distro, fixes);
    }

    private async Task<ReplaceResult> ReplaceCoreAsync(ReplaceRequest request, IProgress<OperationProgress>? progress, ProgressReporter reporter, CancellationToken ct)
    {
        var target = registry.Get(request.TargetDistro);
        if (!target.IsReady)
            throw new WbmException($"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.");
        var backup = RequireUsable(request.Backup);
        var chain = ResolveChain(backup);
        if (backup.Format == BackupFormat.Vhd && target.Version < 2)
            throw new WbmException("A disk-image backup can only replace a WSL 2 distro.");
        // Before anything is touched: the distro is taken out further on, and a backup that can't be opened then would leave nothing.
        DistroInstaller.RequireKeys(chain, keys);

        // A checksum checked against its note proves the file is the one that was sealed: then it isn't read through a second time.
        var contentChecked = false;
        if (request.VerifyFirst ?? settings().VerifyBeforeRestore)
        {
            await VerifyOrThrowAsync(chain, reporter, ct);
            contentChecked = chain.All(e => e.Metadata?.Sha256 is { Length: > 0 });
        }

        // Store-installed distros live inside their package folder; re-importing there would orphan
        // the package's launcher, so the restored copy goes to the normal install root instead.
        var directory = target.IsStoreInstalled ? Path.Combine(settings().InstallRoot, target.Name) : target.BasePath;
        string? warning = target.IsStoreInstalled
            ? $"'{target.Name}' was installed from the Store; the restored copy lives in {directory} and the Start-menu launcher may no longer open it."
            : null;
        if (target.IsStoreInstalled)
            DistroInstaller.PrepareDirectory(directory, allowNonEmpty: false);

        // What the import would refuse is refused here, while the distro is still there (v0.16.3): without a safety snapshot there is
        // no way back from finding it out afterwards.
        var can = await wsl.GetCapabilitiesAsync(ct);
        if (backup.Format == BackupFormat.Vhd && (!can.ImportVhd || backup.IsEncrypted && !can.ImportInPlace))
            throw new WbmException("This version of WSL can't import disk-image backups, so nothing was changed. Update WSL.");
        var ownDisk = target.Version >= 2 && string.Equals(target.VhdFileName, "ext4.vhdx", StringComparison.OrdinalIgnoreCase);
        if (!target.IsStoreInstalled && !ownDisk && File.Exists(Path.Combine(directory, "ext4.vhdx")))
            throw new WbmException($"'{directory}' holds another WSL disk (ext4.vhdx) beside {target.Name}'s, and the restored distro's disk would need that name. " +
                                   "Nothing was changed: move one of them to a folder of its own first.");

        var wasDefault = registry.GetDefaultId() == target.Id;
        var defaultUid = backup.Metadata?.DefaultUid ?? target.DefaultUid;

        BackupEntry? snapshot = null;
        if (request.SafetySnapshot)
        {
            var capabilities = await wsl.GetCapabilitiesAsync(ct);
            var snapshotFormat = target.Version >= 2 && capabilities.Supports(BackupFormat.Vhd) ? BackupFormat.Vhd
                : capabilities.Supports(BackupFormat.TarGz) ? BackupFormat.TarGz
                : BackupFormat.Tar;
            BackupRequest SnapshotRequest(BackupFormat format) => new()
            {
                DistroName = target.Name,
                Format = format,
                Kind = BackupKind.Safety,
                WhenRunning = RunningDistroPolicy.Stop,
                FileTag = "pre-restore",
                Notes = $"Automatic safety snapshot before restoring {backup.FileName}",
                // The whole distro as it is: not its usual live backup with its exclusions and before/after commands.
                Method = BackupMethod.Export,
                IgnoreDistroOptions = true,
            };
            BackupResult snapshotResult;
            try
            {
                snapshotResult = await backups.BackupAsync(SnapshotRequest(snapshotFormat), progress, ct);
            }
            catch (DiskInUseException) when (snapshotFormat == BackupFormat.Vhd)
            {
                // Other running distros keep WSL holding the disk; a tar snapshot doesn't need it to itself.
                snapshotResult = await backups.BackupAsync(SnapshotRequest(BackupFormat.TarGz), progress, ct);
            }
            snapshot = snapshotResult.Entry ?? throw new WbmException("Couldn't create the safety snapshot, so nothing was changed.");
        }

        ct.ThrowIfCancellationRequested();
        reporter.Stage(OperationStage.Stopping, $"Stopping {target.Name}");
        await TryTerminateAsync(target.Name);

        // Point of no return: from here on, every failure is rolled back and cancellation is ignored.
        reporter.Cancellable = false;
        using var marker = snapshot is null ? null : ReplaceMarker.Put(snapshot, target.Name, directory, _time.GetUtcNow());
        reporter.Stage(OperationStage.Preparing, $"Removing the current {target.Name} (can't be cancelled now)");
        try
        {
            await wsl.UnregisterAsync(target.Name, CancellationToken.None);
        }
        catch (WbmException unregisterError)
        {
            if (registry.Find(target.Name) is not null)
            {
                if (snapshot is not null)
                    ReplaceMarker.Take(snapshot);
                throw; // Still registered: nothing was changed, and the error says why.
            }
            // Registered no more, though the removal reported a failure (its files were locked, say): the same as a failed import.
            if (snapshot is null)
                throw new WbmException($"'{target.Name}' was removed, with an error ({unregisterError.Message}), and no safety snapshot was taken, so it is gone.", unregisterError);
            await RollBackAsync(target, directory, snapshot, wasDefault, reporter, unregisterError, removeFailedImportDisk: false);
            throw new WbmException($"Removing '{target.Name}' failed half way, so it was put back from the safety snapshot. Cause: {unregisterError.Message}", unregisterError);
        }

        var importStarted = false;
        try
        {
            if (!target.IsStoreInstalled)
                DistroInstaller.PrepareDirectory(directory, allowNonEmpty: true);
            importStarted = true;
            var fixes = await DistroInstaller.ImportAsync(wsl, target.Name, directory, chain[0], reporter, CancellationToken.None, keys, registry, contentChecked);
            if (fixes?.Describe() is { } note)
                warning = warning is null ? note : warning + " " + note;
            await DistroInstaller.ApplyIncrementsAsync(wsl, target.Name, chain, reporter, CancellationToken.None, keys);
        }
        catch (Exception importError)
        {
            if (snapshot is null)
                throw new WbmException(registry.Find(target.Name) is null
                    ? $"The restore failed and no safety snapshot was taken, so '{target.Name}' is gone: {importError.Message}"
                    : $"The restore failed partway and no safety snapshot was taken: '{target.Name}' now holds only part of {backup.FileName}, " +
                      $"not what it held before. Replace it again from a backup that restores. Cause: {importError.Message}", importError);
            await RollBackAsync(target, directory, snapshot, wasDefault, reporter, importError, removeFailedImportDisk: importStarted);
            throw new WbmException($"The restore failed, so '{target.Name}' was put back from the safety snapshot. Cause: {importError.Message}", importError);
        }

        // The import worked. What is left (the user it opens as, being the default) can fail without making the replace one that failed.
        try
        {
            var restored = registry.Get(target.Name);
            DistroInstaller.ApplyDefaultUid(registry, restored, defaultUid);
            if (wasDefault)
                await TrySetDefaultAsync(target.Name);
        }
        catch (Exception afterImport) when (afterImport is WbmException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            warning = $"{warning} {target.Name} was restored, but setting it up afterwards failed ({afterImport.Message}); check which user it opens as.".Trim();
        }
        if (snapshot is not null)
            ReplaceMarker.Take(snapshot);
        reporter.Report(new OperationProgress(OperationStage.Done, $"Replaced {target.Name}"), force: true);
        return new ReplaceResult(registry.Get(target.Name), snapshot, warning);
    }

    /// <param name="removeFailedImportDisk">
    /// True when the directory was checked to hold no ext4.vhdx before the failed import, so any ext4.vhdx
    /// there now is that import's debris. Nothing else is ever deleted: if a disk we didn't create is in
    /// the way, the snapshot goes into a sibling folder instead.
    /// </param>
    private async Task RollBackAsync(DistroRegistration original, string directory, BackupEntry snapshot, bool wasDefault,
        ProgressReporter reporter, Exception cause, bool removeFailedImportDisk)
    {
        reporter.Stage(OperationStage.RollingBack, $"Restore failed; putting the original {original.Name} back");
        try
        {
            if (registry.Find(original.Name) is not null)
                await wsl.UnregisterAsync(original.Name, CancellationToken.None);
            var debris = Path.Combine(directory, "ext4.vhdx");
            if (removeFailedImportDisk)
                FileOps.TryDelete(debris);
            var rollbackDirectory = File.Exists(debris)
                ? $"{directory}.rollback-{_time.GetLocalNow():yyyyMMdd-HHmmss}"
                : directory;
            DistroInstaller.PrepareDirectory(rollbackDirectory, allowNonEmpty: true);
            await DistroInstaller.ImportAsync(wsl, original.Name, rollbackDirectory, snapshot, reporter, CancellationToken.None, keys, registry);
            DistroInstaller.ApplyDefaultUid(registry, registry.Get(original.Name), original.DefaultUid);
            if (wasDefault)
                await TrySetDefaultAsync(original.Name);
            ReplaceMarker.Take(snapshot);
        }
        catch (Exception rollbackError)
        {
            throw new WbmException(
                $"The restore failed ({cause.Message}) and putting the original back also failed ({rollbackError.Message}). " +
                $"Your original distro is safe in the snapshot '{snapshot.FilePath}': bring it back with Distros > Recently deleted, or 'wbm distro undelete {original.Name}'.", cause);
        }
    }

    private async Task VerifyOrThrowAsync(IReadOnlyList<BackupEntry> chain, ProgressReporter reporter, CancellationToken ct)
    {
        foreach (var backup in chain)
        {
            if (backup.Metadata?.Sha256 is null)
                continue; // Nothing to compare against; a deep scan here would double the restore time.
            reporter.Stage(OperationStage.Verifying, chain.Count > 1 ? $"Verifying {backup.FileName}" : "Verifying backup");
            var result = await verifier.VerifyAsync(backup, deep: false, progress: null, ct);
            if (!result.Ok)
                throw new WbmException($"The backup failed verification, so nothing was changed: {(chain.Count > 1 ? backup.FileName + ": " : "")}{result.Summary}");
        }
    }

    /// <summary>
    /// What restoring <paramref name="backup"/> takes: the backup itself, or for an increment the full backup of its chain and every increment
    /// up to it, in order. Every one of them must be there.
    /// </summary>
    private static IReadOnlyList<BackupEntry> ResolveChain(BackupEntry backup)
    {
        if (!backup.IsIncrement)
            return [backup];
        var folder = Path.GetDirectoryName(backup.FilePath)!;
        var resolution = BackupChains.Resolve(backup, new BackupCatalog(folder).Scan());
        if (!resolution.Ok)
            throw new WbmException($"{backup.FileName} is an increment, and it can't be restored: {resolution.Problem}");
        foreach (var member in resolution.Members)
            RequireUsable(member);
        return resolution.Members;
    }

    private static BackupEntry RequireUsable(BackupEntry backup)
    {
        if (!File.Exists(backup.FilePath))
            throw new WbmException($"The backup file '{backup.FilePath}' no longer exists.");
        if (backup.NamedLikeAnIncrementWithoutChain)
            throw new WbmException($"'{backup.FileName}' is an increment (that is what its name says), but its .json note with the chain information is missing or damaged. " +
                                   "By itself it holds only what changed, so restoring it would give an almost empty distro. Put its .json note back beside it.");
        if (backup.Format is null)
            throw new WbmException($"'{backup.FileName}' isn't a recognised backup type (.tar, .tar.gz, .tar.xz, .vhdx).");
        return backup;
    }

    private async Task TryTerminateAsync(string distro)
    {
        try { await wsl.TerminateAsync(distro, CancellationToken.None); } catch (WslCommandException) { }
    }

    private async Task TrySetDefaultAsync(string distro)
    {
        try { await wsl.SetDefaultAsync(distro, CancellationToken.None); } catch (WslCommandException) { }
    }

    private void Log(string operation, string target, bool success, string message, string? path) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, success, message, path));
}

/// <summary>Import steps shared by restore and clone.</summary>
internal static class DistroInstaller
{
    /// <summary>Creates the install folder. Returns true if it was created (so the caller may delete it on failure).</summary>
    public static bool PrepareDirectory(string directory, bool allowNonEmpty)
    {
        // Kept to you, SYSTEM and Administrators (v0.14.5), as WSL keeps its own folders in %LOCALAPPDATA%: a clone's exported disk and
        // tar, and an encrypted backup's decrypted disk, are written here in the clear and took the drive's permissions before.
        if (!Directory.Exists(directory))
        {
            BackupFolderAccess.KeepPrivate(directory);
            Directory.CreateDirectory(directory);
            return true;
        }
        if (File.Exists(Path.Combine(directory, "ext4.vhdx")))
            throw new WbmException($"'{directory}' already contains a WSL disk (ext4.vhdx). Pick another folder.");
        if (!allowNonEmpty && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new WbmException($"The install folder '{directory}' isn't empty. Pick an empty or new folder.");
        // Only a folder that is this distro's alone (v0.16.1): one that holds other things, or a drive's root (a distro imported
        // straight into D:), keeps its permissions, which everything else in it lives by.
        if (IsTheDistrosAlone(directory))
            BackupFolderAccess.KeepPrivate(directory);
        return false;
    }

    /// <summary>True for an empty folder that isn't a drive's root: one whose permissions only the distro put there depends on.</summary>
    internal static bool IsTheDistrosAlone(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            return !string.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                && !Directory.EnumerateFileSystemEntries(full).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Throws <see cref="BackupKeyMissingException"/> when a backup of the chain is encrypted with a key that isn't on this PC, and refuses
    /// one whose note or name says encrypted but whose file doesn't start like it (v0.14.1, as container backups already did): it would
    /// otherwise be restored as it is, unchecked by the encryption's seal, so a file put in its place, or a damaged start, went unnoticed.
    /// </summary>
    public static void RequireKeys(IReadOnlyList<BackupEntry> chain, IBackupKeySource? keys)
    {
        foreach (var member in chain)
        {
            if (member.IsEncrypted && !BackupEncryption.IsEncrypted(member.FilePath))
                throw new WbmException($"'{member.FileName}' should be encrypted (its {(member.Metadata?.EncryptionKeyId is not null ? "note" : "name")} says so) " +
                                       "but doesn't start like an encrypted backup: it is damaged, or another file was put in its place, so nothing was changed.");
            if (BackupEncryption.KeyIdOf(member.FilePath) is { } keyId && keys?.Find(keyId) is null)
                throw new BackupKeyMissingException(keyId, member.FilePath);
        }
    }

    /// <param name="registry">For an encrypted backup: to wait, after a failed import, until WSL has finished with what it may have registered.</param>
    /// <param name="contentChecked">The backup's checksum was just checked against its note, so it is the file that was sealed.</param>
    /// <param name="isolate">
    /// A restore test: a tar backup gets a /etc/wsl.conf on its way in that keeps the distro's own /etc/fstab from mounting anything on
    /// its first start (the registry flags only stop the drives and Windows programs). A disk image and tar.xz can't be changed this way.
    /// </param>
    /// <returns>What was changed on the way in, or null when the backup went to WSL as it is.</returns>
    public static async Task<ImportFixes?> ImportAsync(IWslClient wsl, string name, string directory, BackupEntry backup, ProgressReporter reporter, CancellationToken ct,
        IBackupKeySource? keys = null, IDistroRegistry? registry = null, bool contentChecked = false, bool isolate = false)
    {
        var format = backup.Format!.Value;
        var capabilities = await wsl.GetCapabilitiesAsync(ct);
        if (format == BackupFormat.Vhd && !capabilities.ImportVhd)
            throw new WbmException("This version of WSL can't import disk-image backups. Update WSL.");
        int? version = backup.Metadata?.WslVersion is 1 or 2 && capabilities.ImportVersionOption ? backup.Metadata.WslVersion : null;
        var filterable = format is BackupFormat.Tar or BackupFormat.TarGz;
        var vhd = Path.Combine(directory, "ext4.vhdx");
        var diskThereBefore = File.Exists(vhd);

        if (isolate && filterable)
            return await ImportFilteredAsync(wsl, name, directory, backup, format, version, reporter, ct, keys, registry,
                new ImportFilter { ReplaceWslConf = ImportFilter.IsolatedWslConf }, checkFirst: true);
        try
        {
            if (BackupEncryption.IsEncrypted(backup.FilePath))
            {
                await ImportEncryptedAsync(wsl, name, directory, backup, format, version, reporter, ct, keys, registry, contentChecked);
                return null;
            }
            await FileProgress.RunAsync(
                () => wsl.ImportAsync(name, directory, backup.FilePath, new ImportOptions(version, format == BackupFormat.Vhd), ct),
                vhd, OperationStage.Importing, $"Importing {name}", null, reporter);
            return null;
        }
        catch (WslCommandException refused) when (filterable && RefusedByImport(refused) && !diskThereBefore && registry?.Find(name) is null)
        {
            // WSL's import (bsdtar) refuses an archive with a file dated before 1970, or a live backup's name that isn't UTF-8, though the
            // backup is fine (measured on WSL 3.0.3). If that's what this one holds, it goes in again with those made acceptable.
            var check = new ImportFilter();
            reporter.Stage(OperationStage.Verifying, $"Looking at what WSL's import refused in {backup.FileName}");
            ImportFixes found;
            await using (var tar = OpenTar(backup, format, keys))
                found = await check.CopyAsync(tar, Stream.Null, ct);
            if (!found.Any)
                throw;
            FileOps.TryDelete(vhd);
            return await ImportFilteredAsync(wsl, name, directory, backup, format, version, reporter, ct, keys, registry, check, checkFirst: false);
        }
    }

    /// <summary>"Importing the distribution failed", in WSL's own error code, or bsdtar's words (which aren't translated).</summary>
    private static bool RefusedByImport(WslCommandException error) =>
        error.Message.Contains("IMPORT_FAILED", StringComparison.Ordinal) || error.Message.Contains("bsdtar:", StringComparison.Ordinal);

    /// <summary>The backup as a plain tar stream: decrypted if it is encrypted, unzipped if it is tar.gz.</summary>
    private static Stream OpenTar(BackupEntry backup, BackupFormat format, IBackupKeySource? keys)
    {
        var file = BackupEncryption.OpenRead(backup.FilePath, keys);
        return format == BackupFormat.TarGz ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress) : file;
    }

    /// <summary>
    /// <c>wsl --import -</c> of the backup through <paramref name="filter"/>. A stream that breaks off half way may be taken for the whole
    /// (WSL 3.0.3), so the archive is read all through first, unless that was just done.
    /// </summary>
    private static async Task<ImportFixes> ImportFilteredAsync(IWslClient wsl, string name, string directory, BackupEntry backup, BackupFormat format, int? version,
        ProgressReporter reporter, CancellationToken ct, IBackupKeySource? keys, IDistroRegistry? registry, ImportFilter filter, bool checkFirst)
    {
        if (checkFirst)
        {
            reporter.Stage(OperationStage.Verifying, $"Checking {backup.FileName} before it is imported");
            await using var tar = OpenTar(backup, format, keys);
            await filter.CopyAsync(tar, Stream.Null, ct);
        }
        ImportFixes? fixes = null;
        try
        {
            await FileProgress.RunAsync(
                () => wsl.ImportFromStreamAsync(name, directory, () => new FilteredTar(() => OpenTar(backup, format, keys), filter, f => fixes = f, ct), new ImportOptions(version), ct),
                Path.Combine(directory, "ext4.vhdx"), OperationStage.Importing, $"Importing {name}", null, reporter);
        }
        catch when (registry is not null)
        {
            // WSL's service may still be registering what it got after wsl.exe was stopped: the caller's clean-up has to see it.
            await SettleAsync(registry, name);
            throw;
        }
        return fixes ?? throw new WbmException("The backup went in, but what was changed on the way wasn't reported.");
    }

    /// <summary>
    /// A tar archive through an <see cref="ImportFilter"/>, read while the filter writes it. The filter's failure is the reader's: a
    /// reader that took the end of what it got for the end of the archive would import part of it.
    /// </summary>
    private sealed class FilteredTar : Stream
    {
        private readonly System.IO.Pipelines.Pipe _pipe = new(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 8 << 20, resumeWriterThreshold: 4 << 20));
        private readonly CancellationTokenSource _stop;
        private readonly Stream _reader;

        public FilteredTar(Func<Stream> open, ImportFilter filter, Action<ImportFixes> done, CancellationToken ct)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _reader = _pipe.Reader.AsStream();
            var token = _stop.Token;
            var stop = _stop;
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var source = open();
                    var writer = new BufferedStream(_pipe.Writer.AsStream(leaveOpen: true), 1 << 20);
                    var fixes = await filter.CopyAsync(source, writer, token);
                    await writer.FlushAsync(token);
                    done(fixes);
                    await _pipe.Writer.CompleteAsync();
                }
                catch (Exception ex)
                {
                    await _pipe.Writer.CompleteAsync(ex);
                }
                finally
                {
                    stop.Dispose();
                }
            }, CancellationToken.None);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reader.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _reader.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // The reader is done (or gave up): the filter stops too.
                try
                {
                    _stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The filter had finished already.
                }
                _reader.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// An encrypted backup is never written out in the clear to be imported: a tar backup is decrypted straight into <c>wsl --import -</c>;
    /// a disk image is decrypted into its place in the new distro's folder and imported where it is (<c>--import-in-place</c>), so it is
    /// written once, not twice.
    /// </summary>
    private static async Task ImportEncryptedAsync(IWslClient wsl, string name, string directory, BackupEntry backup, BackupFormat format, int? version,
        ProgressReporter reporter, CancellationToken ct, IBackupKeySource? keys, IDistroRegistry? registry, bool contentChecked)
    {
        var vhd = Path.Combine(directory, "ext4.vhdx");
        if (format == BackupFormat.Vhd)
        {
            var total = backup.Metadata?.SizeBytes ?? new FileInfo(backup.FilePath).Length;
            var message = $"Decrypting {backup.FileName}";
            reporter.Stage(OperationStage.Importing, message);
            try
            {
                await using (var plain = BackupEncryption.OpenRead(backup.FilePath, keys, read => reporter.Report(new OperationProgress(OperationStage.Importing, message, read, total))))
                await using (var output = new FileStream(vhd, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                    await plain.CopyToAsync(output, 1 << 20, ct);
                reporter.Stage(OperationStage.Importing, $"Importing {name}");
                await wsl.ImportInPlaceAsync(name, vhd, ct);
            }
            catch
            {
                FileOps.TryDelete(vhd);
                throw;
            }
            return;
        }

        // wsl --import reading from a pipe can't be told the archive is bad half way: when the pipe closes, tar may take what came for the
        // whole and WSL register it (seen on WSL 3.0.3). So the file is checked all through first, unless its checksum just was.
        if (!contentChecked)
        {
            var total = new FileInfo(backup.FilePath).Length;
            var message = $"Checking {backup.FileName} before it is imported";
            reporter.Stage(OperationStage.Verifying, message);
            await using var check = BackupEncryption.OpenRead(backup.FilePath, keys, read => reporter.Report(new OperationProgress(OperationStage.Verifying, message, read, total)));
            await check.CopyToAsync(Stream.Null, 1 << 20, ct);
        }
        else
        {
            // Opened once first, so a missing key or a damaged start is said before wsl.exe is started.
            await using (BackupEncryption.OpenRead(backup.FilePath, keys))
            {
            }
        }
        try
        {
            await FileProgress.RunAsync(
                () => wsl.ImportFromStreamAsync(name, directory, () => BackupEncryption.OpenRead(backup.FilePath, keys), new ImportOptions(version), ct),
                vhd, OperationStage.Importing, $"Importing {name}", null, reporter);
        }
        catch when (registry is not null)
        {
            // WSL's service may still be registering what it got after wsl.exe was stopped: the caller's clean-up has to see it.
            await SettleAsync(registry, name);
            throw;
        }
    }

    /// <summary>How long a distro that hasn't appeared after a failed import is waited for (tests make it short).</summary>
    internal static TimeSpan SettleQuietPeriod { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Waits until the distro shows up, or hasn't for a while. It may never finish: with wsl.exe stopped half way, WSL 3.0.3 leaves it
    /// 'installing' for good, and only unregistering it ends that (checked). So any state will do: the caller takes it out.
    /// </summary>
    private static async Task SettleAsync(IDistroRegistry registry, string name)
    {
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < SettleQuietPeriod.TotalMilliseconds + 1000)
        {
            var distro = registry.Find(name);
            if (distro is not null)
                return;
            if (distro is null && Environment.TickCount64 - started > SettleQuietPeriod.TotalMilliseconds)
                return;
            await Task.Delay(250);
        }
    }

    /// <summary>
    /// After the full backup of a chain is imported: unpacks each increment inside the new distro, in order, and stops it again.
    /// Nothing happens for a backup that is not an increment.
    /// </summary>
    /// <param name="isolate">
    /// A restore test whose wsl.conf was set aside on the way in: an increment may bring its own, so it is set aside again before the
    /// distro is stopped (the next start reads it).
    /// </param>
    public static async Task ApplyIncrementsAsync(IWslClient wsl, string name, IReadOnlyList<BackupEntry> chain, ProgressReporter reporter, CancellationToken ct,
        IBackupKeySource? keys = null, bool isolate = false)
    {
        if (chain.Count < 2)
            return;
        for (var i = 1; i < chain.Count; i++)
        {
            var increment = chain[i];
            reporter.Stage(OperationStage.Importing, $"Applying increment {i} of {chain.Count - 1}: {increment.FileName}");
            // tar reads it from standard input, decrypted and unzipped here as it goes: the distro needs nothing but tar, and nothing is
            // written out in the clear on the way.
            var format = increment.Format;
            var path = increment.FilePath;
            Stream Open()
            {
                var file = BackupEncryption.OpenRead(path, keys);
                return format == BackupFormat.TarGz ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress) : file;
            }
            var result = await wsl.RunInDistroWithInputAsync(name, LiveTar.ApplyIncrementScript, Open, TimeSpan.FromHours(2), ct);
            if (result.ExitCode != 0)
            {
                var text = result.CombinedOutput.Trim();
                throw new WbmException($"Applying '{increment.FileName}' to the restored {name} failed (exit code {result.ExitCode}).{(text.Length > 0 ? " " + (text.Length > 600 ? "…" + text[^600..] : text) : "")}");
            }
        }
        if (isolate)
            await IsolateWslConfAsync(wsl, name, ct);
        // Applying them started the distro; a restored distro is left stopped, as after an import.
        try
        {
            await wsl.TerminateAsync(name, CancellationToken.None);
        }
        catch (WbmException)
        {
            // It stops on its own once idle.
        }
    }

    /// <summary>Sets the running distro's /etc/wsl.conf aside again (<see cref="ImportFilter.IsolatedWslConf"/>), keeping the rest of it.</summary>
    private static async Task IsolateWslConfAsync(IWslClient wsl, string name, CancellationToken ct)
    {
        var read = await wsl.RunInDistroAsync(name, WslConfService.ReadScript, TimeSpan.FromMinutes(1), ct);
        var lines = read.StandardOutput.Replace("\r\n", "\n").Split('\n');
        if (read.ExitCode != 0 || lines[0] is not ("wbm-present" or "wbm-absent"))
            throw new WbmException($"Couldn't read {name}'s /etc/wsl.conf to keep it from Windows' folders: {read.CombinedOutput.Trim()}");
        var original = lines[0] == "wbm-present" ? string.Join('\n', lines.Skip(1)) : null;
        var isolated = System.Text.Encoding.UTF8.GetBytes(ImportFilter.IsolatedWslConf(original));
        var written = await wsl.RunInDistroWithInputAsync(name, "cat > /etc/wsl.conf", () => new MemoryStream(isolated), TimeSpan.FromMinutes(1), ct);
        if (written.ExitCode != 0)
            throw new WbmException($"Couldn't write {name}'s /etc/wsl.conf to keep it from Windows' folders: {written.CombinedOutput.Trim()}");
    }

    public static void ApplyDefaultUid(IDistroRegistry registry, DistroRegistration distro, int? uid)
    {
        if (uid is > 0 && distro.DefaultUid != uid)
            registry.SetDefaultUid(distro.Id, uid.Value);
    }
}
