using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Containers;

public enum ContainerBackupKind
{
    /// <summary>A container's filesystem (<c>wslc export</c>) plus its settings, so it can be recreated.</summary>
    Container,
    /// <summary>An image with its layers and tag (<c>wslc save</c>).</summary>
    Image,
    /// <summary>The files in a named volume, read through a throwaway container (<c>tar</c>), so the data a container keeps outside itself is backed up too.</summary>
    Volume,
}

/// <summary>Sidecar JSON next to every container, image or volume backup.</summary>
public sealed record ContainerBackupMetadata
{
    public int SchemaVersion { get; set; } = 1;
    public string Tool { get; set; } = "WslBackupManager";
    public string? ToolVersion { get; set; }
    public ContainerBackupKind Kind { get; set; }

    /// <summary>The container's name, the image reference, or the volume's name.</summary>
    public required string Source { get; set; }

    public string? SourceId { get; set; }

    /// <summary>The image the container was created from (for a volume, the helper image that read it).</summary>
    public string? BaseImage { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? Notes { get; set; }
    public bool Pinned { get; set; }

    /// <summary>Made by a scheduled task rather than by hand.</summary>
    public bool Scheduled { get; set; }

    /// <summary><c>wslc inspect</c> output, used to recreate the container on restore. Never for an encrypted backup (v0.14.1): see <see cref="SealedSettings"/>.</summary>
    public string? Settings { get; set; }

    /// <summary>
    /// For an encrypted backup, <see cref="Settings"/> sealed with its key (they hold the container's environment: passwords, API keys).
    /// Before v0.14.1 they were written in the clear next to it.
    /// </summary>
    public string? SealedSettings { get; set; }

    public DateTimeOffset? LastVerifiedUtc { get; set; }
    public bool? LastVerifyOk { get; set; }

    /// <summary>The key it is encrypted with (v0.13); null when it isn't. <see cref="Sha256"/> and <see cref="SizeBytes"/> are of the file as stored.</summary>
    public string? EncryptionKeyId { get; set; }
}

public sealed record ContainerBackupEntry
{
    public required string FilePath { get; init; }
    public ContainerBackupMetadata? Metadata { get; init; }
    public string? MetadataError { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset LastWriteUtc { get; init; }

    public string FileName => Path.GetFileName(FilePath);
    public string MetadataPath => FilePath + BackupCatalog.MetadataSuffix;
    public ContainerBackupKind Kind => Metadata?.Kind ?? ContainerCatalog.KindFromPath(FilePath);
    public string Source => Metadata?.Source ?? Path.GetFileName(Path.GetDirectoryName(FilePath)) ?? FileName;
    public DateTimeOffset CreatedUtc => Metadata is { CreatedUtc: var created } && created != default ? created : LastWriteUtc;
    public bool Pinned => Metadata?.Pinned ?? false;
    public string? Notes => Metadata?.Notes;
    public bool CanRecreateContainer => Kind == ContainerBackupKind.Container && (!string.IsNullOrEmpty(Metadata?.Settings) || !string.IsNullOrEmpty(Metadata?.SealedSettings));

    /// <summary>Encrypted: said by its note, or by its name when the note is missing.</summary>
    public bool IsEncrypted => Metadata?.EncryptionKeyId is not null || BackupEncryption.HasSuffix(FilePath);
}

/// <summary>Container backups live at <c>root\wslc\containers\name\…</c>, image backups at <c>root\wslc\images\name\…</c>, volume backups at <c>root\wslc\volumes\name\…</c>.</summary>
public sealed class ContainerCatalog(string backupRoot)
{
    public const string FolderName = "wslc";

    public string Root { get; } = Path.Combine(Path.GetFullPath(backupRoot), FolderName);

    public string FolderFor(ContainerBackupKind kind) => Path.Combine(Root, SubfolderFor(kind));

    /// <summary>The subfolder of <c>wslc</c> a kind's backups live in.</summary>
    public static string SubfolderFor(ContainerBackupKind kind) => kind switch
    {
        ContainerBackupKind.Image => "images",
        ContainerBackupKind.Volume => "volumes",
        _ => "containers",
    };

    public IReadOnlyList<ContainerBackupEntry> Scan() =>
        Enum.GetValues<ContainerBackupKind>()
            .Select(FolderFor)
            .Where(Directory.Exists)
            .Where(folder => new DirectoryInfo(Root).LinkTarget is null && new DirectoryInfo(folder).LinkTarget is null)
            // Not through a junction or a link at any level (v0.14.5), as BackupCatalog.Scan: prune would delete files elsewhere.
            .SelectMany(folder => Safe(() => new DirectoryInfo(folder).EnumerateDirectories().Where(d => d.LinkTarget is null).Select(d => d.FullName)))
            .SelectMany(dir => Safe(() => new DirectoryInfo(dir).EnumerateFiles().Where(f => f.LinkTarget is null).Select(f => f.FullName)))
            .Where(f => BackupFormatExtensions.FromPath(f) is BackupFormat.Tar or BackupFormat.TarGz)
            .Select(Load)
            .OrderByDescending(e => e.CreatedUtc)
            .ToList();

    public string CreateTargetPath(ContainerBackupKind kind, string source, DateTime localTime, bool compressed, bool encrypted = false)
    {
        var safe = FileOps.SanitizeFileName(source.Replace('/', '_').Replace(':', '_'));
        var dir = Path.Combine(FolderFor(kind), safe);
        var stem = $"{safe}_{localTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        var ext = (compressed ? ".tar.gz" : ".tar") + (encrypted ? BackupEncryption.Suffix : "");
        var candidate = Path.Combine(dir, stem + ext);
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
        return candidate;
    }

    public static ContainerBackupKind KindFromPath(string file) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file))) is { } kindFolder
            ? Enum.GetValues<ContainerBackupKind>().FirstOrDefault(k => SubfolderFor(k).Equals(kindFolder, StringComparison.OrdinalIgnoreCase), ContainerBackupKind.Container)
            : ContainerBackupKind.Container;

    public static ContainerBackupEntry Load(string file)
    {
        var info = new FileInfo(file);
        ContainerBackupMetadata? metadata = null;
        string? error = null;
        var sidecar = info.FullName + BackupCatalog.MetadataSuffix;
        if (File.Exists(sidecar))
        {
            try
            {
                metadata = JsonSerializer.Deserialize<ContainerBackupMetadata>(File.ReadAllText(sidecar), WbmJson.Options);
                if (metadata is null || string.IsNullOrWhiteSpace(metadata.Source))
                {
                    metadata = null;
                    error = "The metadata file is empty or invalid.";
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error = $"The metadata file couldn't be read: {ex.Message}";
            }
        }
        return new ContainerBackupEntry
        {
            FilePath = info.FullName,
            Metadata = metadata,
            MetadataError = error,
            SizeBytes = info.Exists ? info.Length : 0,
            LastWriteUtc = info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) : DateTimeOffset.MinValue,
        };
    }

    public static void WriteMetadata(string file, ContainerBackupMetadata metadata) =>
        AtomicFile.WriteAllText(file + BackupCatalog.MetadataSuffix, JsonSerializer.Serialize(metadata, WbmJson.Options));

    public static ContainerBackupEntry UpdateMetadata(ContainerBackupEntry entry, Func<ContainerBackupMetadata, ContainerBackupMetadata> change)
    {
        // Prefer the sidecar on disk (the entry may be stale), but don't lose what the entry knows if that's gone.
        var onDisk = Load(entry.FilePath);
        if (onDisk.Metadata is null && onDisk.MetadataError is not null)
            throw new WbmException($"The metadata file of {entry.FileName} couldn't be read, so it was left as it is. {onDisk.MetadataError}");
        var current = onDisk.Metadata ?? entry.Metadata ?? new ContainerBackupMetadata
        {
            Kind = entry.Kind,
            Source = entry.Source,
            CreatedUtc = entry.CreatedUtc,
            SizeBytes = entry.SizeBytes,
        };
        WriteMetadata(entry.FilePath, change(current));
        return Load(entry.FilePath);
    }

    public static void Delete(ContainerBackupEntry entry)
    {
        // By handle, and only inside the backup folder (root\wslc\<kind>\<name>\file): wslc, the kind and the name folder could all
        // have been swapped for a junction since the scan (v0.14.5).
        var full = Path.GetFullPath(entry.FilePath);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(full)!)!)!) ?? Path.GetDirectoryName(full)!;
        Contained.DeleteFile(root, full);
        Contained.DeleteFile(root, entry.MetadataPath);
    }

    private static IEnumerable<string> Safe(Func<IEnumerable<string>> enumerate)
    {
        try
        {
            return enumerate().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

public sealed record ContainerBackupRequest
{
    public required ContainerBackupKind Kind { get; init; }

    /// <summary>Container name or id, an image reference ("alpine" means "alpine:latest"), or a volume's name.</summary>
    public required string Source { get; init; }

    public bool Compress { get; init; } = true;
    public string? Notes { get; init; }

    /// <summary>For a running container, or a volume running containers use: Stop stops them for the backup and starts them again afterwards.</summary>
    public RunningDistroPolicy WhenRunning { get; init; } = RunningDistroPolicy.Fail;

    public string? DestinationRoot { get; init; }

    /// <summary>Made by a scheduled task (<c>--scheduled</c>).</summary>
    public bool Scheduled { get; init; }
}

public sealed record ContainerRetentionDecision(ContainerBackupEntry Entry, bool Keep, IReadOnlyList<string> Reasons);

public sealed record ContainerPrunePlan(IReadOnlyList<ContainerRetentionDecision> Decisions)
{
    public IReadOnlyList<ContainerBackupEntry> ToDelete => Decisions.Where(d => !d.Keep).Select(d => d.Entry).ToList();
    public long BytesFreed => ToDelete.Sum(e => e.SizeBytes);
}

public sealed record ContainerPruneOutcome(ContainerBackupEntry Entry, Exception? Error);

/// <param name="Warning">Set when the backup worked but something around it didn't, e.g. a stopped container failed to start again.</param>
public sealed record ContainerBackupResult(BackupOutcome Outcome, ContainerBackupEntry? Entry, string Message, string? Warning = null);

public sealed record ContainerRestoreRequest
{
    public required ContainerBackupEntry Backup { get; init; }

    /// <summary>Container backups only: the image to create from the filesystem. Defaults to <c>wbm-restored/name:timestamp</c>.</summary>
    public string? ImageReference { get; init; }

    /// <summary>Container backups only: also create a container with this name and the original settings.</summary>
    public string? RecreateAs { get; init; }

    public bool VerifyFirst { get; init; } = true;

    /// <summary>Volume backups only: the volume to fill. Defaults to the name it was backed up under.</summary>
    public string? VolumeName { get; init; }

    /// <summary>Volume backups only: fill a volume that already exists (files in the backup replace files of the same name; others stay). Otherwise that's refused.</summary>
    public bool AllowExistingVolume { get; init; }

    /// <summary>
    /// Yes in advance to what the restore would give beyond the backup's own files (<see cref="ContainerRestoreNeedsYesException"/>):
    /// this PC's folders, its network, root, other images' names (v0.14.5). wbm's <c>--allow-host-access</c>.
    /// </summary>
    public bool AllowHostAccess { get; init; }

    /// <summary>
    /// Asked, with the list in words, when the restore would give that and <see cref="AllowHostAccess"/> isn't set; true goes on. Called
    /// on the restore's own thread, before anything is changed. Null: refused with <see cref="ContainerRestoreNeedsYesException"/>.
    /// </summary>
    public Func<IReadOnlyList<string>, bool>? ConfirmHostAccess { get; init; }

    internal void RequireYes(IReadOnlyList<string> items)
    {
        if (items.Count == 0 || AllowHostAccess || ConfirmHostAccess?.Invoke(items) == true)
            return;
        throw new ContainerRestoreNeedsYesException(items);
    }
}

/// <param name="Warnings">Settings of the original container that couldn't be recreated, in words.</param>
public sealed record ContainerRestoreResult(IReadOnlyList<string> Images, string? ContainerName, string Message, IReadOnlyList<string>? Warnings = null);

/// <param name="readPolicy">The machine's WSL policy (<see cref="WslPolicyState.Read"/>); checked before wslc is used. null = don't check.</param>
/// <param name="keys">
/// Backup encryption (v0.13 for containers, images and volumes): with it on, a backup is sealed as it streams out of wslc, or not made at
/// all; an encrypted one is opened straight into wslc when restored. null = no encryption (and encrypted backups can't be opened).
/// </param>
public sealed partial class ContainerBackupService(
    IWslcClient wslc,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null,
    Func<WslPolicyState>? readPolicy = null,
    BackupKeys? keys = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public bool IsAvailable => wslc.IsInstalled;

    public ContainerCatalog Catalog => new(settings().BackupRoot);

    /// <summary>
    /// Where an encrypted image or container backup is decrypted for wslc when its own folder can't take it (read-only, or too full):
    /// the app's local data folder, kept to this user. Swept of leftovers like the backup folders.
    /// </summary>
    public string WorkFolder { get; set; } = Path.Combine(AppPaths.LocalDirectory, "work");

    /// <summary>Free bytes where a path is (tests swap it).</summary>
    public Func<string, long?> FreeSpace { get; set; } = DiskSpace.GetAvailableBytes;

    /// <summary>Deletes decrypted work files a crash left in <see cref="WorkFolder"/> (the backup folders are swept by <see cref="BackupCatalog.SweepPlainLeftoversUnder"/>).</summary>
    public int SweepWorkFolder() => Directory.Exists(WorkFolder) ? BackupCatalog.SweepPlainLeftovers(WorkFolder, _time) : 0;

    public async Task<ContainerBackupResult> BackupAsync(ContainerBackupRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var operation = BackupOperation(request.Kind);
        try
        {
            var result = await BackupCoreAsync(request, new ProgressReporter(progress, _time), cancellationToken);
            Log(operation, result.Entry?.Source ?? request.Source, true, result.Message, result.Entry?.FilePath);
            return result;
        }
        catch (Exception ex)
        {
            Log(operation, request.Source, false, ex is OperationCanceledException ? "Cancelled." : ex.Message);
            throw;
        }
    }

    public async Task<ContainerRestoreResult> RestoreAsync(ContainerRestoreRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await RestoreCoreAsync(request, new ProgressReporter(progress, _time), cancellationToken);
            Log(RestoreOperation(request.Backup), request.Backup.Source, true, result.Message, request.Backup.FilePath);
            return result;
        }
        catch (Exception ex)
        {
            Log(RestoreOperation(request.Backup), request.Backup.Source, false, ex is OperationCanceledException ? "Cancelled." : ex.Message, request.Backup.FilePath);
            throw;
        }
    }

    /// <summary>Checks the recorded checksum and, with <paramref name="deep"/>, reads the archive through.</summary>
    public async Task<VerifyResult> VerifyAsync(ContainerBackupEntry entry, bool deep = false, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = await VerifyCoreAsync(entry, deep, progress, cancellationToken);
        if (File.Exists(entry.FilePath) && !result.NotChecked)
        {
            try
            {
                ContainerCatalog.UpdateMetadata(entry, m => m with { LastVerifiedUtc = _time.GetUtcNow(), LastVerifyOk = result.Ok });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
            {
                // Read-only media, or a sidecar this can't safely rewrite: the verdict still stands, it just isn't recorded.
            }
        }
        Log(VerifyOperation, entry.Source, result.Ok, result.Summary, entry.FilePath);
        return result;
    }

    private async Task<VerifyResult> VerifyCoreAsync(ContainerBackupEntry entry, bool deep, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var reporter = new ProgressReporter(progress, _time);
        if (!File.Exists(entry.FilePath))
            return new VerifyResult(false, "The backup file is missing.");
        var size = new FileInfo(entry.FilePath).Length;
        if (size == 0)
            return new VerifyResult(false, "The backup file is empty.");
        bool? checksumOk = null;
        if (entry.Metadata?.Sha256 is { Length: > 0 } expected)
        {
            var actual = await Hashing.Sha256Async(entry.FilePath,
                n => reporter.Report(new OperationProgress(OperationStage.Verifying, "Checking checksum", n, size)), cancellationToken);
            checksumOk = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            if (checksumOk == false)
                return new VerifyResult(false, "Checksum mismatch: the file is damaged or was changed after the backup.") { ChecksumMatches = false };
        }
        if (!deep)
            return new VerifyResult(true, checksumOk == true ? "Checksum OK." : VerifyResult.NotCheckedSummary + " A deep check reads it all through.")
                { ChecksumMatches = checksumOk, NotChecked = checksumOk is null };
        try
        {
            var format = BackupFormatExtensions.FromPath(entry.FilePath) ?? BackupFormat.Tar;
            var (count, _) = await VerifyService.ScanTarAsync(entry.FilePath, format, size, reporter, cancellationToken, keys);
            return count > 0
                ? new VerifyResult(true, $"{(checksumOk == true ? "Checksum OK. " : "")}Archive readable: {count:N0} {(count == 1 ? "entry" : "entries")}.") { ChecksumMatches = checksumOk, EntryCount = count }
                : new VerifyResult(false, "The archive has no entries.") { ChecksumMatches = checksumOk, EntryCount = 0 };
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            return new VerifyResult(false, $"The archive is damaged: {ex.Message}") { ChecksumMatches = checksumOk };
        }
        catch (WbmException ex) when (ex is not BackupKeyMissingException && BackupEncryption.IsEncrypted(entry.FilePath))
        {
            // A part whose seal doesn't check out: changed or damaged since it was written.
            return new VerifyResult(false, ex.Message) { ChecksumMatches = checksumOk };
        }
    }

    private async Task<ContainerBackupResult> BackupCoreAsync(ContainerBackupRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        RequireWslc();
        // With encryption on, a backup is sealed or not made at all: never quietly written in the clear because the key is missing.
        var key = keys?.KeyForNewBackups();
        reporter.Stage(OperationStage.Preparing, $"Preparing to back up {request.Source}");

        string source, sourceId;
        string? baseImage = null, inspect = null;
        var toStop = new List<string>();
        var stopped = new List<string>();
        var helper = "";
        if (request.Kind == ContainerBackupKind.Volume)
        {
            var volume = FindVolume(await wslc.ListVolumesAsync(ct), request.Source)
                ?? throw new WbmException($"There's no volume named '{request.Source}'.");
            (source, sourceId) = (volume.Name, "");
            helper = HelperImage();
            baseImage = helper;
            inspect = await wslc.InspectVolumeAsync(source, ct);
            reporter.Stage(OperationStage.Preparing, $"Checking for {helper}, the image used to read volumes");
            if (await wslc.EnsureImageAsync(helper, ct))
                reporter.Stage(OperationStage.Preparing, $"Pulled {helper}");
            var (users, unreadable) = await InspectUsersAsync(source, ct);
            if (unreadable.Count > 0)
            {
                if (request.WhenRunning == RunningDistroPolicy.Skip)
                    return new ContainerBackupResult(BackupOutcome.SkippedRunning, null, $"Skipped volume {source}: it can't be told whether the running {(unreadable.Count == 1 ? "container" : "containers")} {string.Join(", ", unreadable)} use it (their settings couldn't be read).");
                throw new WbmException($"It can't be told whether the running {(unreadable.Count == 1 ? "container" : "containers")} {string.Join(", ", unreadable)} use volume '{source}' (their settings couldn't be read), so it wasn't backed up. Stop {(unreadable.Count == 1 ? "it" : "them")} and try again.");
            }
            if (users.Count > 0)
            {
                switch (request.WhenRunning)
                {
                    case RunningDistroPolicy.Skip:
                        return new ContainerBackupResult(BackupOutcome.SkippedRunning, null, $"Skipped volume {source} because {string.Join(", ", users)} {(users.Count == 1 ? "is" : "are")} running and using it.");
                    case RunningDistroPolicy.Stop:
                        toStop.AddRange(users);
                        break;
                    default:
                        throw new WbmException($"Volume '{source}' is in use by the running container{(users.Count == 1 ? "" : "s")} {string.Join(", ", users)}; a backup now could catch files half written. " +
                                               "Stop " + (users.Count == 1 ? "it" : "them") + " first, or allow " + (users.Count == 1 ? "it" : "them") + " to be stopped for the backup (started again afterwards).");
                }
            }
        }
        else if (request.Kind == ContainerBackupKind.Container)
        {
            var container = FindContainer(await wslc.ListContainersAsync(ct), request.Source)
                ?? throw new WbmException($"There's no container named '{request.Source}'.");
            (source, sourceId, baseImage) = (container.Name, container.Id, container.Image);
            if (container.IsRunning)
            {
                switch (request.WhenRunning)
                {
                    case RunningDistroPolicy.Skip:
                        return new ContainerBackupResult(BackupOutcome.SkippedRunning, null, $"Skipped {source} because it's running.");
                    case RunningDistroPolicy.Stop:
                        // Stopped below, inside the try whose finally starts it again.
                        toStop.Add(source);
                        break;
                    default:
                        throw new WbmException($"Container '{source}' is running. Stop it first, or allow it to be stopped for the backup (it's started again afterwards).");
                }
            }
        }
        else
        {
            var image = FindImage(await wslc.ListImagesAsync(ct), request.Source)
                ?? throw new WbmException($"There's no image '{request.Source}'.");
            (source, sourceId) = (image.Reference, image.Id);
        }

        var catalog = new ContainerCatalog(request.DestinationRoot ?? settings().BackupRoot);
        string NextTarget() => catalog.CreateTargetPath(request.Kind, source, _time.GetLocalNow().DateTime, request.Compress, key is not null);
        var target = NextTarget();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // A decrypted work file a crashed restore left here is a backup in the clear: gone at once, not after a day.
        BackupCatalog.SweepPlainLeftovers(Path.GetDirectoryName(target)!, _time);
        BackupCatalog.SweepStalePartials(Path.GetDirectoryName(target)!, TimeSpan.FromDays(1), _time);
        var workName = $"{target}.{Guid.NewGuid().ToString("N")[..8]}";
        var raw = workName + ".raw" + BackupCatalog.PartialSuffix;
        var partial = workName + BackupCatalog.PartialSuffix;
        string? restartWarning = null;
        (long PlainBytes, string FileSha) sealedRun = (0, "");
        try
        {
            Exception? exportError = null;
            try
            {
                foreach (var name in toStop)
                {
                    reporter.Stage(OperationStage.Stopping, $"Stopping {name}");
                    // Counted before the call: a stop that is cancelled half way may still have stopped it, and it is started again.
                    stopped.Add(name);
                    await wslc.StopContainerAsync(name, ct);
                }
                if (request.Kind == ContainerBackupKind.Container)
                    inspect = await wslc.InspectContainerAsync(source, ct);
                var what = request.Kind switch
                {
                    ContainerBackupKind.Image => $"Saving image {source}",
                    ContainerBackupKind.Volume => $"Reading volume {source}",
                    _ => $"Exporting container {source}",
                };
                if (key is null)
                    await FileProgress.RunAsync(
                        () => request.Kind switch
                        {
                            ContainerBackupKind.Image => wslc.SaveImageAsync(source, raw, ct),
                            ContainerBackupKind.Volume => wslc.ArchiveVolumeAsync(source, helper, raw, ct),
                            _ => wslc.ExportContainerAsync(source, raw, ct),
                        },
                        raw, OperationStage.Exporting, what, null, reporter);
                else
                    await FileProgress.RunAsync(
                        async () => sealedRun = await SealAsync(output => request.Kind switch
                        {
                            ContainerBackupKind.Image => wslc.SaveImageAsync(source, output, ct),
                            ContainerBackupKind.Volume => wslc.ArchiveVolumeAsync(source, helper, output, ct),
                            _ => wslc.ExportContainerAsync(source, output, ct),
                        }, partial, request.Compress, key, ct),
                        partial, OperationStage.Exporting, $"{what} (encrypted)", null, reporter);
            }
            catch (Exception ex)
            {
                exportError = ex;
            }

            // Whatever happened above, a container we stopped is started again. If that fails, the backup
            // (when there is one) is still kept and the problem reported, rather than one hiding the other.
            var notRestarted = new List<string>();
            foreach (var name in stopped)
            {
                reporter.Stage(OperationStage.Configuring, $"Starting {name} again");
                try
                {
                    await wslc.StartContainerAsync(name, CancellationToken.None);
                }
                catch (WbmException ex)
                {
                    // Cancelled before it was stopped: it is running, which is all that was wanted.
                    if (!await IsRunningAsync(name))
                        notRestarted.Add($"{name} couldn't be started again ({ex.Message}); start it with 'wslc start {name}'");
                }
            }
            if (notRestarted.Count > 0)
                restartWarning = string.Join("; ", notRestarted) + ".";
            if (exportError is OperationCanceledException || (exportError is not null && restartWarning is null))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exportError);
            if (exportError is not null)
                throw new WbmException($"{exportError.Message} Also, {restartWarning}", exportError);
            var producer = request.Kind switch { ContainerBackupKind.Image => "wslc save", ContainerBackupKind.Volume => "wslc run (tar)", _ => "wslc export" };
            long size;
            string sha256;
            if (key is null)
            {
                FileOps.EnsureNonEmptyFile(raw, producer);
                if (request.Compress)
                {
                    await FileOps.GzipAsync(raw, partial, reporter, ct);
                    FileOps.TryDelete(raw);
                }
                else
                {
                    File.Move(raw, partial);
                }

                size = new FileInfo(partial).Length;
                reporter.Stage(OperationStage.Hashing, "Computing checksum");
                sha256 = await Hashing.Sha256Async(partial,
                    n => reporter.Report(new OperationProgress(OperationStage.Hashing, "Computing checksum", n, size)), ct);
            }
            else
            {
                // Sealed as it streamed: the checksum of the file as stored came with it.
                if (sealedRun.PlainBytes == 0)
                    throw new WbmException($"{producer} reported success but wrote nothing.");
                size = new FileInfo(partial).Length;
                sha256 = sealedRun.FileSha;
            }
            target = FileOps.MoveToFreeName(partial, target, NextTarget);
            ContainerCatalog.WriteMetadata(target, new ContainerBackupMetadata
            {
                ToolVersion = WbmInfo.Version,
                Kind = request.Kind,
                Source = source,
                SourceId = sourceId.Length == 0 ? null : sourceId,
                BaseImage = baseImage,
                CreatedUtc = _time.GetUtcNow(),
                SizeBytes = size,
                Sha256 = sha256,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
                Scheduled = request.Scheduled,
                Settings = key is null ? inspect : null,
                SealedSettings = key is not null && inspect is not null ? BackupEncryption.SealText(inspect, key, "container " + source) : null,
                EncryptionKeyId = key?.Id,
            });
            reporter.Report(new OperationProgress(OperationStage.Done, $"Backed up {source}", size, size), force: true);
            var message = $"Backed up {source}{(key is null ? "" : " encrypted")} ({Format.Bytes(size)}).";
            return new ContainerBackupResult(BackupOutcome.Created, ContainerCatalog.Load(target),
                restartWarning is null ? message : $"{message} But {restartWarning}", restartWarning);
        }
        catch
        {
            FileOps.TryDelete(raw);
            FileOps.TryDelete(partial);
            throw;
        }
    }

    /// <summary>
    /// What <paramref name="produce"/> writes, gzipped here when <paramref name="compress"/>, sealed with <paramref name="key"/> as it arrives into
    /// <paramref name="partial"/>: never on the disk in the clear. Returns how many plain bytes it held and the stored file's checksum.
    /// </summary>
    private static async Task<(long PlainBytes, string FileSha)> SealAsync(Func<Stream, Task> produce, string partial, bool compress, Offsite.OffsiteKey key, CancellationToken ct)
    {
        await using var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        await using var hashing = new HashingStream(file);
        await using var sealing = new EncryptingStream(hashing, key, leaveOpen: true);
        if (compress)
        {
            await using (var gzip = new System.IO.Compression.GZipStream(sealing, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                await produce(gzip);
        }
        else
        {
            await produce(sealing);
        }
        await sealing.CompleteAsync(ct);
        return (sealing.PlainLength, hashing.Sha256);
    }

    private async Task<ContainerRestoreResult> RestoreCoreAsync(ContainerRestoreRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        RequireWslc();
        var backup = request.Backup;
        if (!File.Exists(backup.FilePath))
            throw new WbmException($"The backup file '{backup.FilePath}' no longer exists.");
        // Known by its first bytes, not its name or note: an encrypted file is never handed to wslc as it is. One whose name or note says
        // encrypted but doesn't start like it is damaged (wslc would only be handed noise).
        var encrypted = BackupEncryption.IsEncrypted(backup.FilePath);
        if (!encrypted && backup.IsEncrypted)
            throw new WbmException($"'{backup.FileName}' should be encrypted (its {(backup.Metadata?.EncryptionKeyId is not null ? "note" : "name")} says so) but doesn't start like an encrypted backup: it is damaged, so nothing was changed.");
        if (encrypted)
        {
            var keyId = BackupEncryption.KeyIdOf(backup.FilePath)
                ?? throw new WbmException($"The start of '{backup.FileName}' (where it says how it is encrypted) is damaged, so it can't be opened and nothing was changed.");
            if (keys?.Find(keyId) is null)
                throw new BackupKeyMissingException(keyId, backup.FilePath);
        }
        var checkedAgainstNote = false;
        if (request.VerifyFirst && backup.Metadata?.Sha256 is not null)
        {
            reporter.Stage(OperationStage.Verifying, "Verifying backup");
            var verify = await VerifyAsync(backup, deep: false, progress: null, ct);
            if (!verify.Ok)
                throw new WbmException($"The backup failed verification, so nothing was changed: {verify.Summary}");
            checkedAgainstNote = true;
        }
        // A pipe can't say "that was bad" once wslc has read it, so an encrypted volume backup is read all through (every part's seal
        // checked) before it is streamed in, unless its checksum was just checked against its note. Images and containers are decrypted
        // into a work file first (see PlainCopyAsync), which checks every part before wslc sees any.
        if (encrypted && !checkedAgainstNote && backup.Kind == ContainerBackupKind.Volume)
        {
            var size = new FileInfo(backup.FilePath).Length;
            reporter.Stage(OperationStage.Verifying, "Decrypting and checking");
            try
            {
                await using var plain = BackupEncryption.OpenRead(backup.FilePath, keys,
                    n => reporter.Report(new OperationProgress(OperationStage.Verifying, "Decrypting and checking", n, size)));
                await plain.CopyToAsync(Stream.Null, 1 << 20, ct);
            }
            catch (WbmException ex) when (ex is not BackupKeyMissingException)
            {
                throw new WbmException($"The backup failed verification, so nothing was changed: {ex.Message}", ex);
            }
        }

        if (backup.Kind == ContainerBackupKind.Volume)
            return await RestoreVolumeAsync(request, encrypted, reporter, ct);

        if (backup.Kind == ContainerBackupKind.Image)
        {
            reporter.Stage(OperationStage.Importing, $"Loading {backup.Source}");
            // wslc load names the images whatever the archive says, not what the backup is listed as (v0.14.5): other names need a yes,
            // as they could take over the name of an image you have.
            Task<IReadOnlyList<string>> LoadAsync(string archive)
            {
                var tags = RestoreReview.TagsOf(archive);
                request.RequireYes(tags is null
                    ? [$"names that couldn't be read from the archive (it is listed as {backup.Source})"]
                    : RestoreReview.OtherNames(tags, backup.Source).Select(t => $"the image name {t} (the backup is listed as {backup.Source})").ToList());
                return wslc.LoadImagesAsync(archive, ct);
            }
            var loaded = encrypted
                ? await WithPlainCopyAsync(backup, $"Loading {backup.Source}", reporter, LoadAsync, ct)
                : await LoadAsync(backup.FilePath);
            reporter.Report(new OperationProgress(OperationStage.Done, $"Loaded {backup.Source}"), force: true);
            return new ContainerRestoreResult(loaded, null, $"Loaded image {string.Join(", ", loaded.DefaultIfEmpty(backup.Source))}.");
        }

        if (request.RecreateAs is { } newName)
        {
            if (ValidateContainerName(newName) is { } nameError)
                throw new WbmException(nameError);
            if (ContainerNameTaken(await wslc.ListContainersAsync(ct), newName))
                throw new WbmException($"A container named '{newName}' already exists. Pick another name.");
            if (!backup.CanRecreateContainer)
                throw new WbmException("This backup has no saved container settings, so it can only be restored as an image.");
        }

        var imageReference = request.ImageReference ?? DefaultImageReference(backup.Source);
        if (ValidateImageReference(imageReference) is { } referenceError)
            throw new WbmException(referenceError);
        // Read the saved settings before creating anything, so unreadable ones leave no stray image behind.
        ContainerSpec? spec = null;
        if (request.RecreateAs is { } name)
        {
            var (settingsJson, sealedSettings) = SavedSettings(backup);
            spec = ContainerSpec.FromInspect(settingsJson, imageReference, name);
            var items = RestoreReview.HostAccessOf(spec).ToList();
            // An encrypted backup's settings are sealed with it since v0.14.1; clear ones on one are from before, or someone else's (v0.14.5).
            if (encrypted && !sealedSettings)
                items.Insert(0, "settings that aren't sealed with the encrypted backup (made before v0.14.1, or added to its note since)");
            request.RequireYes(items);
        }
        reporter.Stage(OperationStage.Importing, $"Creating image {imageReference}");
        if (encrypted)
            await WithPlainCopyAsync(backup, $"Creating image {imageReference}", reporter, plain => wslc.ImportImageAsync(plain, imageReference, ct), ct);
        else
            await wslc.ImportImageAsync(backup.FilePath, imageReference, ct);

        string? containerName = null;
        var warnings = new List<string>();
        if (spec is not null)
        {
            reporter.Stage(OperationStage.Configuring, $"Creating container {spec.Name}");
            var capabilities = await wslc.GetCapabilitiesAsync(ct);
            await wslc.CreateContainerAsync(spec, ct);
            containerName = spec.Name;
            if (spec.BuildCreate(capabilities.CreateOptions).Skipped is { Count: > 0 } skipped)
                warnings.Add($"This version of wslc can't set: {string.Join(", ", skipped)}.");
            if (spec.CustomNetwork is { } network)
                warnings.Add($"It was on network '{network}', which may not exist here; to reconnect it run 'wslc network connect {network} {spec.Name}'.");
        }
        reporter.Report(new OperationProgress(OperationStage.Done, $"Restored {backup.Source}"), force: true);
        var message = containerName is null
            ? $"Restored {backup.Source} as image {imageReference}."
            : $"Restored {backup.Source} as container {containerName} (image {imageReference}). It's created but not started.";
        return new ContainerRestoreResult([imageReference], containerName, warnings.Count == 0 ? message : $"{message} {string.Join(" ", warnings)}", warnings);
    }

    /// <summary>
    /// wslc load and import can't read a pipe (3.0.3: "unexpected EOF"), so an encrypted image or container backup is decrypted into a work file
    /// (<c>*.plain.partial</c>) beside it, or in <see cref="WorkFolder"/> when that folder can't be written or hasn't the room (with the reserve a
    /// drive keeps), handed to wslc, and deleted at once. The only time a container backup is on the disk in the clear; one left by a crash is
    /// swept by the next backup or restore there, and when the app starts. Decrypting it all first also checks every part before wslc reads any.
    /// </summary>
    private async Task<T> WithPlainCopyAsync<T>(ContainerBackupEntry backup, string message, ProgressReporter reporter, Func<string, Task<T>> use, CancellationToken ct)
    {
        var name = $"{Path.GetFileName(BackupEncryption.WithoutSuffix(backup.FilePath))}.{Guid.NewGuid().ToString("N")[..8]}.plain{BackupCatalog.PartialSuffix}";
        var size = new FileInfo(backup.FilePath).Length;
        string? plain = null;
        FileStream? output = null;
        var noRoom = new List<string>();
        // Never beside the backup as the folder is (v0.14.2): its own permissions may let others read the decrypted archive.
        foreach (var folder in new[] { BackupCatalog.PrivateWorkFolder(Path.GetDirectoryName(backup.FilePath)!), WorkFolder }.OfType<string>())
        {
            try
            {
                if (folder == WorkFolder)
                    BackupFolderAccess.KeepPrivate(folder); // kept to you wherever the data folder is (v0.16.1)
                Directory.CreateDirectory(folder);
                BackupCatalog.SweepPlainLeftovers(folder, _time);
                if (FreeSpace(folder) is { } free && free < size + SpaceGuard.ReserveFor(folder))
                {
                    noRoom.Add($"{folder} ({Format.Bytes(free)} free)");
                    continue;
                }
                plain = Path.Combine(folder, name);
                output = new FileStream(plain, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                break;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                plain = null;
            }
        }
        if (output is null || plain is null)
            throw new WbmException($"'{backup.FileName}' is decrypted into a work file for wslc ({Format.Bytes(size)}), and there was no room for it" +
                                   (noRoom.Count > 0 ? $": {string.Join("; ", noRoom)}, and a drive keeps a reserve free." : $" beside it or in {WorkFolder}.") +
                                   " Nothing was changed.");
        try
        {
            reporter.Stage(OperationStage.Verifying, "Decrypting and checking");
            try
            {
                await using (output)
                await using (var source = BackupEncryption.OpenRead(backup.FilePath, keys,
                                 n => reporter.Report(new OperationProgress(OperationStage.Verifying, "Decrypting and checking", n, size))))
                    await source.CopyToAsync(output, 1 << 20, ct);
            }
            catch (WbmException ex) when (ex is not BackupKeyMissingException)
            {
                throw new WbmException($"The backup failed verification, so nothing was changed: {ex.Message}", ex);
            }
            reporter.Stage(OperationStage.Importing, message);
            return await use(plain);
        }
        finally
        {
            FileOps.TryDelete(plain);
        }
    }

    /// <summary>Opens the backup's plain bytes, decrypted as wslc reads them, with the file's progress.</summary>
    private Func<Stream> OpenPlain(ContainerBackupEntry backup, OperationStage stage, string message, ProgressReporter reporter)
    {
        var size = new FileInfo(backup.FilePath).Length;
        return () => BackupEncryption.OpenRead(backup.FilePath, keys, n => reporter.Report(new OperationProgress(stage, message, n, size)));
    }

    private async Task<ContainerRestoreResult> RestoreVolumeAsync(ContainerRestoreRequest request, bool encrypted, ProgressReporter reporter, CancellationToken ct)
    {
        var backup = request.Backup;
        var name = (request.VolumeName ?? backup.Source).Trim();
        if (ValidateVolumeName(name) is { } nameError)
            throw new WbmException(nameError);
        var existing = FindVolume(await wslc.ListVolumesAsync(ct), name, exactOnly: true);
        if (existing is not null)
        {
            if (!request.AllowExistingVolume)
                throw new WbmException($"A volume named '{existing.Name}' already exists. Restore under another name, or allow filling it (files in the backup replace files of the same name; others stay).");
            // The volume's own spelling: a different case would be a different (new) volume to wslc.
            name = existing.Name;
            var (users, unreadable) = await InspectUsersAsync(existing.Name, ct);
            if (users.Count > 0)
                throw new WbmException($"Volume '{name}' is in use by the running container{(users.Count == 1 ? "" : "s")} {string.Join(", ", users)}. Stop {(users.Count == 1 ? "it" : "them")} first.");
            if (unreadable.Count > 0)
                throw new WbmException($"It can't be told whether the running {(unreadable.Count == 1 ? "container" : "containers")} {string.Join(", ", unreadable)} use volume '{name}' (their settings couldn't be read), so nothing was written to it. Stop {(unreadable.Count == 1 ? "it" : "them")} first.");
        }

        var helper = HelperImage();
        reporter.Stage(OperationStage.Preparing, $"Checking for {helper}, the image used to fill volumes");
        await wslc.EnsureImageAsync(helper, ct);
        var created = false;
        try
        {
            if (existing is null)
            {
                reporter.Stage(OperationStage.Configuring, $"Creating volume {name}");
                await wslc.CreateVolumeAsync(name, ct);
                created = true;
            }
            if (encrypted)
            {
                reporter.Stage(OperationStage.Importing, $"Filling volume {name}");
                await wslc.FillVolumeAsync(name, helper, OpenPlain(backup, OperationStage.Importing, $"Filling volume {name}", reporter),
                    BackupFormatExtensions.FromPath(backup.FilePath) == BackupFormat.TarGz, ct);
            }
            else
            {
                await FileProgress.RunAsync(() => wslc.FillVolumeAsync(name, helper, backup.FilePath, ct),
                    backup.FilePath, OperationStage.Importing, $"Filling volume {name}", null, reporter);
            }
        }
        catch when (created)
        {
            // A volume made for this restore and left half full would look like a good one.
            try { await wslc.RemoveVolumeAsync(name, CancellationToken.None); } catch (WbmException) { }
            throw;
        }
        reporter.Report(new OperationProgress(OperationStage.Done, $"Restored {backup.Source}"), force: true);
        return new ContainerRestoreResult([], null, existing is null
            ? $"Restored {backup.Source} into a new volume, {name}."
            : $"Restored {backup.Source} into the existing volume {name}.");
    }

    /// <summary>The running containers that mount this volume (those whose settings can't be read are not among them: see <see cref="InspectUsersAsync"/>).</summary>
    public async Task<IReadOnlyList<string>> RunningUsersOfAsync(string volume, CancellationToken ct = default) =>
        (await InspectUsersAsync(volume, ct)).Users;

    /// <summary>The running containers that mount the volume, and the running ones that couldn't be looked at, so whether they do isn't known.</summary>
    public async Task<(IReadOnlyList<string> Users, IReadOnlyList<string> Unreadable)> InspectUsersAsync(string volume, CancellationToken ct = default)
    {
        var users = new List<string>();
        var unreadable = new List<string>();
        foreach (var container in (await wslc.ListContainersAsync(ct)).Where(c => c.IsRunning))
        {
            try
            {
                var spec = ContainerSpec.FromInspect(await wslc.InspectContainerAsync(container.Name, ct), "unused/unused:latest", container.Name);
                if (spec.Volumes.Any(v => string.Equals(v.Split(':')[0], volume, StringComparison.Ordinal)))
                    users.Add(container.Name);
            }
            catch (Exception ex) when (ex is WbmException or JsonException)
            {
                unreadable.Add(container.Name);
            }
        }
        return (users, unreadable);
    }

    private async Task<bool> IsRunningAsync(string container)
    {
        try
        {
            return (await wslc.ListContainersAsync(CancellationToken.None)).Any(c => c.IsRunning && string.Equals(c.Name, container, StringComparison.Ordinal));
        }
        catch (WbmException)
        {
            return false;
        }
    }

    private string HelperImage()
    {
        var image = string.IsNullOrWhiteSpace(settings().VolumeHelperImage) ? AppSettings.DefaultVolumeHelperImage : settings().VolumeHelperImage.Trim();
        // Handed to wslc as a bare argument: a name starting with '-' would be read as an option.
        return ValidateImageReference(image) is { } problem
            ? throw new WbmException($"The volumeHelperImage setting ('{image}') isn't a usable image name. {problem}")
            : image;
    }

    /// <summary>An exact name; failing that (unless <paramref name="exactOnly"/>) a case-insensitive one if it is the only match.</summary>
    internal static VolumeInfo? FindVolume(IEnumerable<VolumeInfo> volumes, string name, bool exactOnly = false)
    {
        var list = volumes.ToList();
        if (list.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)) is { } exact)
            return exact;
        var loose = list.Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return exactOnly ? (loose.Count > 0 ? loose[0] : null) : Single(loose, name, v => v.Name);
    }

    public static string? ValidateVolumeName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Enter a name for the volume."
        : VolumeName().IsMatch(name) ? null
        : "Use letters, digits, '.', '_' or '-', starting with a letter or digit.";

    /// <summary>Image names must be lowercase; container names often aren't.</summary>
    public string DefaultImageReference(string containerName)
    {
        var repo = ImageNameJunk().Replace(containerName.ToLowerInvariant(), "-").Trim('-', '.', '_');
        return $"wbm-restored/{(repo.Length == 0 ? "container" : repo)}:{_time.GetLocalNow():yyyyMMdd-HHmmss}";
    }

    public static string? ValidateContainerName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Enter a name."
        : ContainerName().IsMatch(name) ? null
        : "Use letters, digits, '.', '_' or '-', starting with a letter or digit.";

    public static string? ValidateImageReference(string? reference) =>
        string.IsNullOrWhiteSpace(reference) ? "Enter an image name."
        : ImageReference().IsMatch(reference) ? null
        : "Image names are lowercase: letters, digits, '.', '_', '-' and '/', with an optional ':tag' and '@sha256:' digest.";

    /// <summary>
    /// An exact name first (wslc, like Docker, can have both "Web" and "web"), then a unique case-insensitive
    /// name, then a unique id prefix. Anything that matches more than one container is refused, never guessed.
    /// </summary>
    internal static ContainerInfo? FindContainer(IEnumerable<ContainerInfo> containers, string nameOrId)
    {
        var list = containers.ToList();
        if (list.FirstOrDefault(c => string.Equals(c.Name, nameOrId, StringComparison.Ordinal)) is { } exact)
            return exact;
        return Single(list.Where(c => string.Equals(c.Name, nameOrId, StringComparison.OrdinalIgnoreCase)).ToList(), nameOrId, c => c.Name)
            ?? Single(list.Where(c => IsIdOf(c.Id, nameOrId)).ToList(), nameOrId, c => c.Name);
    }

    /// <summary>Whether a new container could clash with an existing one's name (wslc names compare case-insensitively here, to be safe).</summary>
    internal static bool ContainerNameTaken(IEnumerable<ContainerInfo> containers, string name) =>
        containers.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    private static T? Single<T>(IReadOnlyList<T> matches, string query, Func<T, string> describe) where T : class =>
        matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new WbmException($"'{query}' matches more than one: {string.Join(", ", matches.Select(describe))}. Use the full name or a longer id."),
        };

    /// <summary>Like docker: "alpine" means "alpine:latest". A ':' before the last '/' is a registry port, not a tag.</summary>
    public static string WithDefaultTag(string reference) =>
        reference.LastIndexOf(':') > reference.LastIndexOf('/') || reference.Contains('@') ? reference : reference + ":latest";

    internal static ImageInfo? FindImage(IEnumerable<ImageInfo> images, string reference)
    {
        var list = images.ToList();
        var withTag = WithDefaultTag(reference);
        return list.FirstOrDefault(i => string.Equals(i.Reference, reference, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(i => string.Equals(i.Reference, withTag, StringComparison.OrdinalIgnoreCase))
            ?? Single(list.Where(i => IsIdOf(i.Id, reference.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? reference[7..] : reference)).ToList(),
                reference, i => i.Reference);
    }

    /// <summary>A prefix of at least 4 digits, or the full id: lists show 12-digit ids, inspect shows all 64.</summary>
    private static bool IsIdOf(string id, string query) =>
        query.Length >= 4 && id.Length > 0 && query.All(char.IsAsciiHexDigit)
        && (id.StartsWith(query, StringComparison.OrdinalIgnoreCase) || query.StartsWith(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>History's operation name for verifying a container or image backup.</summary>
    public const string VerifyOperation = "container-verify";

    private static string RestoreOperation(ContainerBackupEntry backup) =>
        backup.Kind switch { ContainerBackupKind.Image => "image-restore", ContainerBackupKind.Volume => "volume-restore", _ => "container-restore" };

    public static string BackupOperation(ContainerBackupKind kind) =>
        kind switch { ContainerBackupKind.Image => "image-backup", ContainerBackupKind.Volume => "volume-backup", _ => "container-backup" };

    private void RequireWslc()
    {
        if (!wslc.IsInstalled)
            throw new WbmException("Container backups need WSL 3.0 or later, which includes wslc. Update WSL with 'wsl --update'.");
        RequireNotBlockedByPolicy();
    }

    /// <summary>Throws <see cref="WslcPolicyException"/> when the machine policy turns WSL or its containers off.</summary>
    public void RequireNotBlockedByPolicy()
    {
        if (readPolicy?.Invoke() is { } policy && WslcPolicyException.For(policy) is { } block)
            throw new WslcPolicyException(block);
    }

    /// <summary>
    /// The retention policy applied to container and image backups, the way 'wbm prune' applies it to distros:
    /// per container or image, with pinned backups and each one's newest backup always kept.
    /// </summary>
    public ContainerPrunePlan PlanPrune(ContainerBackupKind? kind = null, string? source = null, RetentionPolicy? policy = null, string? backupRoot = null)
    {
        var catalog = new ContainerCatalog(backupRoot ?? settings().BackupRoot);
        var scanned = catalog.Scan().Where(e => kind is null || e.Kind == kind).ToList();
        // Container and volume names are case-sensitive in wslc ("Web" and "web" are two): a name given exactly picks that one; one that
        // only matches in another case ("WEB") still finds it when it is the only one.
        var exact = source is not null && scanned.Any(e => string.Equals(e.Source, source, StringComparison.Ordinal));
        var decisions = scanned
            .Where(e => source is null || string.Equals(e.Source, source, exact && e.Kind != ContainerBackupKind.Image ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                        || (e.Kind == ContainerBackupKind.Image && string.Equals(e.Source, WithDefaultTag(source), StringComparison.OrdinalIgnoreCase)))
            .GroupBy(e => (e.Kind, Source: e.Kind == ContainerBackupKind.Image ? e.Source.ToUpperInvariant() : e.Source))
            .OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Source, StringComparer.Ordinal)
            .SelectMany(group =>
            {
                // A backup that failed its last check neither counts for "keep the last N" nor gets removed by the rules; nor does one whose
                // note couldn't be read, which may say it is pinned (v0.14.1).
                var counted = group.Where(e => e.Metadata?.LastVerifyOk != false && e.MetadataError is null).ToList();
                var damaged = group.Except(counted).Select(e => new ContainerRetentionDecision(e, true,
                    [e.MetadataError is not null ? "its note couldn't be read (kept so you can look at it)" : "failed its last check (kept so you can look at it)"]));
                return RetentionPlanner.Plan(counted, e => e.CreatedUtc, e => e.Pinned, policy ?? settings().Retention)
                    .Select(d => new ContainerRetentionDecision(d.Entry, d.Keep, d.Reasons)).Concat(damaged);
            })
            .ToList();
        return new ContainerPrunePlan(decisions);
    }

    /// <summary>
    /// The container's saved settings: opened with the key when the backup has them sealed, else as they are. Sealed ones always win:
    /// settings in the clear added to the note of an encrypted backup are someone else's, not the container's (v0.14.2). (An encrypted
    /// backup made before v0.14.1 has only the clear ones, as its note was written then.)
    /// </summary>
    private (string Json, bool Sealed) SavedSettings(ContainerBackupEntry backup)
    {
        if (backup.Metadata is { SealedSettings: { Length: > 0 } sealedSettings } sealedNote)
        {
            var keyId = sealedNote.EncryptionKeyId ?? throw new WbmException("This backup's note has sealed container settings but no key id: it was changed.");
            var key = keys?.Find(keyId) ?? throw new BackupKeyMissingException(keyId, backup.FilePath);
            return (BackupEncryption.OpenText(sealedSettings, key, "container " + backup.Source), true);
        }
        if (backup.Metadata?.Settings is { Length: > 0 } plain)
            return (plain, false);
        throw new WbmException("This backup has no saved container settings, so it can only be restored as an image.");
    }

    public IReadOnlyList<ContainerPruneOutcome> ApplyPrune(ContainerPrunePlan plan)
    {
        var outcomes = new List<ContainerPruneOutcome>();
        foreach (var entry in plan.ToDelete)
        {
            try
            {
                if (ContainerCatalog.Load(entry.FilePath) is { Pinned: true })
                {
                    outcomes.Add(new ContainerPruneOutcome(entry, new WbmException("It was pinned after the plan was made, so it was kept.")));
                    continue;
                }
                ContainerCatalog.Delete(entry);
                outcomes.Add(new ContainerPruneOutcome(entry, null));
                Log("prune", entry.Source, true, $"Deleted {entry.FileName}.", entry.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outcomes.Add(new ContainerPruneOutcome(entry, ex));
                Log("prune", entry.Source, false, ex.Message, entry.FilePath);
            }
        }
        return outcomes;
    }

    private void Log(string operation, string target, bool success, string message, string? path = null) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, success, message, path));

    // Anything that isn't a letter, digit or single separator; "a._b" or "x-.y" would make an invalid reference.
    [GeneratedRegex("[^a-z0-9]{2,}|[^a-z0-9._-]")]
    private static partial Regex ImageNameJunk();

    // A volume's name: like a container's, but one character will do.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z")]
    private static partial Regex VolumeName();

    // Docker's rule, which wslc follows: at least two characters.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{1,127}\z")]
    private static partial Regex ContainerName();

    // Docker's grammar: components separated by '.', '_', "__" or a run of '-'; the first may be a registry
    // host with a port ("localhost:5000/app"); then an optional tag.
    // ... and an optional digest ("@sha256:" and 64 hex digits), which pins the exact image whatever the tag says.
    [GeneratedRegex(@"^[a-z0-9]+((\.|_|__|-+)[a-z0-9]+)*(:[0-9]+(?=/))?(/[a-z0-9]+((\.|_|__|-+)[a-z0-9]+)*)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(@sha256:[a-f0-9]{64})?\z")]
    private static partial Regex ImageReference();
}
