using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Backups;

/// <summary>
/// Backups live at <c>root\Distro\Distro_yyyyMMdd-HHmmss.ext</c> with a <c>.json</c> sidecar.
/// Files sitting directly in the root (e.g. hand-copied or from older tools) are listed too.
/// </summary>
public sealed partial class BackupCatalog(string root)
{
    public const string PartialSuffix = ".partial";

    /// <summary>
    /// An unfinished work file: its name ends in <c>.partial</c> (or <c>.partial.vhdx</c>, which a disk export needs). Not any name with
    /// ".partial" in it (v0.16.3): a distro may be called that, and its finished backups were swept away as leftovers after a day.
    /// </summary>
    public static bool IsWorkFile(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"\.partial(\.vhdx)?(\.wbme)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public const string MetadataSuffix = ".json";

    /// <summary>A folder beside a distro's backups that holds the snapshot file of each chain (what tar needs to make the next increment).</summary>
    public const string ChainFolderName = ".chains";

    /// <summary>The folder beside the backups for work files in the clear (<see cref="PrivateWorkFolder"/>).</summary>
    public const string WorkFolderName = ".work";

    /// <summary>
    /// Where a backup folder's plain work files go (a disk image exported for encryption, an encrypted container backup decrypted for
    /// wslc): <c>.work</c> in it, kept to you, SYSTEM and the Administrators group (v0.14.2). Beside the backups they took the folder's own
    /// permissions, which on a USB drive or an existing folder can let others read the distro in the clear. Null where the drive keeps
    /// no permissions (FAT, exFAT) or who can read it is set elsewhere (a share): the plain bytes must go somewhere else then.
    /// </summary>
    public static string? PrivateWorkFolder(string folder)
    {
        if (!BackupFolderAccess.Inspect(folder).Known)
            return null;
        // One that is already there is only used when it is a real folder that you own (v0.14.5). Anyone who can write the backup folder
        // could have made it (they'd own it, and could open it up again after the lock-down) or put a junction there. Then one named for
        // you is used (also when .work is an older Windows install's, or another PC's on a moved drive).
        var work = WorkFolders(folder).FirstOrDefault(w => !Directory.Exists(w) || BackupFolderAccess.IsOwnFolder(w));
        if (work is null)
            return null;
        try
        {
            BackupFolderAccess.LockDown(work);
            return BackupFolderAccess.Inspect(work).IsPrivate ? work : null;
        }
        catch (WbmException)
        {
            return null;
        }
    }

    public string Root { get; } = Path.GetFullPath(root);

    // .work, then .work-<your account's SID> for when .work isn't yours.
    private static IEnumerable<string> WorkFolders(string folder)
    {
        yield return Path.Combine(folder, WorkFolderName);
        yield return Path.Combine(folder, $"{WorkFolderName}-{System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value}");
    }

    public IReadOnlyList<BackupEntry> Scan()
    {
        if (!Directory.Exists(Root))
            return [];
        var files = BackupFilesIn(Root).ToList();
        // Not through a junction or a symbolic link (v0.14.2): one planted in the backup folder would list, prune and delete files elsewhere.
        foreach (var dir in SafeEnumerate(() => new DirectoryInfo(Root).EnumerateDirectories().Where(d => d.LinkTarget is null).Select(d => d.FullName)))
            files.AddRange(BackupFilesIn(dir));
        return files.Select(Load).OrderByDescending(e => e.CreatedUtc).ToList();
    }

    /// <summary>
    /// One distro's backups, wherever they are in the folder: its note says whose a backup is, and a backup moved into another folder (or
    /// made before a rename) is still that distro's. So every note is read; a faster look by folder alone would miss those.
    /// </summary>
    public IReadOnlyList<BackupEntry> ScanDistro(string distroName) =>
        Scan().Where(e => string.Equals(e.DistroName, distroName, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>A new, unused path for a backup. Never returns an existing file, so nothing is ever overwritten.</summary>
    public string CreateTargetPath(string distroName, BackupFormat format, DateTime localTime, string? tag = null, bool encrypted = false)
    {
        var safeName = FileOps.SanitizeFileName(distroName);
        var dir = Path.Combine(Root, safeName);
        var stem = $"{safeName}_{localTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(tag))
            stem += "_" + FileOps.SanitizeFileName(tag);
        var ext = format.FileExtension() + (encrypted ? BackupEncryption.Suffix : "");
        var candidate = Path.Combine(dir, stem + ext);
        for (var i = 2; File.Exists(candidate) || File.Exists(candidate + PartialSuffix); i++)
            candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
        return candidate;
    }

    /// <summary>
    /// Deletes unfinished work files (<c>*.partial*</c>) in a backup folder that nothing has written to for <paramref name="olderThan"/>:
    /// what a run leaves when it is killed (the task's time limit, a reboot, a power cut). They are hidden from the list, so they'd
    /// otherwise fill the disk unseen.
    /// </summary>
    public static int SweepStalePartials(string folder, TimeSpan olderThan, TimeProvider? time = null)
    {
        var removed = 0;
        try
        {
            var now = (time ?? TimeProvider.System).GetUtcNow();
            foreach (var file in Directory.EnumerateFiles(folder, "*" + PartialSuffix + "*").Where(IsWorkFile))
            {
                if (now - File.GetLastWriteTimeUtc(file) > olderThan)
                {
                    FileOps.TryDelete(file);
                    removed++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return removed;
    }

    /// <summary>
    /// Deletes plain disk images left by an encrypted backup that never finished sealing them (<c>*.plain.partial*</c>): the distro in the
    /// clear. Unlike other work files they don't wait a day; only one some backup is still writing or reading (open) is left, and one
    /// touched in the last minute (between the export and the sealing).
    /// </summary>
    public static int SweepPlainLeftovers(string folder, TimeProvider? time = null)
    {
        var removed = 0;
        try
        {
            var now = (time ?? TimeProvider.System).GetUtcNow();
            var files = Directory.EnumerateFiles(folder, "*.plain" + PartialSuffix + "*");
            foreach (var work in WorkFolders(folder).Where(w => Directory.Exists(w) && new DirectoryInfo(w).LinkTarget is null))
                files = files.Concat(Directory.EnumerateFiles(work, "*.plain" + PartialSuffix + "*"));
            foreach (var file in files.Where(IsWorkFile).ToList())
            {
                if (now - File.GetLastWriteTimeUtc(file) < TimeSpan.FromMinutes(1))
                    continue;
                try
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                    }
                }
                catch (IOException)
                {
                    continue; // in use
                }
                FileOps.TryDelete(file);
                removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return removed;
    }

    /// <summary>The same, in every distro folder of a backup folder (at startup).</summary>
    public static int SweepPlainLeftoversUnder(string root, TimeProvider? time = null)
    {
        if (!Directory.Exists(root))
            return 0;
        var removed = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
                removed += SweepPlainLeftovers(dir, time);
            // An encrypted image or container backup decrypted for wslc (v0.13) sits beside it: root\wslc\<kind>\<name>.
            var containers = Path.Combine(root, Containers.ContainerCatalog.FolderName);
            if (Directory.Exists(containers))
            {
                foreach (var dir in Directory.EnumerateDirectories(containers).SelectMany(Directory.EnumerateDirectories))
                    removed += SweepPlainLeftovers(dir, time);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return removed;
    }

    public static BackupEntry Load(string file)
    {
        var info = new FileInfo(file);
        var metadata = TryReadMetadata(info.FullName, out var error);
        return new BackupEntry
        {
            FilePath = info.FullName,
            Metadata = metadata,
            MetadataError = error,
            SizeBytes = info.Exists ? info.Length : 0,
            LastWriteUtc = info.Exists ? info.LastWriteTimeUtc : default(DateTimeOffset),
        };
    }

    public static string MetadataPathFor(string backupFile) => backupFile + MetadataSuffix;

    /// <summary>Where a chain's snapshot file is kept: beside the backups of the chain, never inside the distro.</summary>
    public static string SnarPathFor(string backupFile, string chainId) => ChainInfo.IsSafeId(chainId)
        ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(backupFile))!, ChainFolderName, chainId + ".snar")
        : throw new WbmException($"The chain id '{chainId}' isn't one the app makes.");

    public static BackupMetadata? TryReadMetadata(string backupFile, out string? error)
    {
        error = null;
        var path = MetadataPathFor(backupFile);
        if (!File.Exists(path))
            return null;
        try
        {
            var metadata = JsonSerializer.Deserialize<BackupMetadata>(File.ReadAllText(path), WbmJson.Options);
            if (metadata is null || string.IsNullOrWhiteSpace(metadata.DistroName))
            {
                error = "The metadata file is empty or invalid.";
                return null;
            }
            // Its values steer file names and choices: one the app never writes is a note that was changed (v0.14.2).
            if (metadata.Chain is { } chain && !ChainInfo.IsSafeId(chain.Id) || !Enum.IsDefined(metadata.Format) || !Enum.IsDefined(metadata.Kind))
            {
                error = "The metadata file holds a value the app never writes (a chain id, format or kind): it was changed by hand or by something else.";
                return null;
            }
            return metadata;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = $"The metadata file couldn't be read: {ex.Message}";
            return null;
        }
    }

    public static void WriteMetadata(string backupFile, BackupMetadata metadata) =>
        AtomicFile.WriteAllText(MetadataPathFor(backupFile), JsonSerializer.Serialize(metadata, WbmJson.Options));

    /// <summary>Applies <paramref name="change"/> to the sidecar, creating one from what's known if it's missing.</summary>
    public static BackupEntry UpdateMetadata(BackupEntry entry, Func<BackupMetadata, BackupMetadata> change)
    {
        // Start from the sidecar on disk: the entry may be a stale snapshot (e.g. pinned since it was listed).
        var onDisk = TryReadMetadata(entry.FilePath, out var error);
        // A sidecar that exists but can't be read (hand-edited, another tool's, or a container backup's) is
        // never replaced: fresh distro metadata would silently throw away whatever it held.
        if (onDisk is null && error is not null)
            throw new WbmException($"The metadata file of {entry.FileName} couldn't be read, so it was left as it is. {error}");
        var current = onDisk ?? entry.Metadata ?? new BackupMetadata
        {
            DistroName = entry.DistroName,
            CreatedUtc = entry.CreatedUtc,
            Format = entry.Format ?? BackupFormat.Tar,
            SizeBytes = entry.SizeBytes,
        };
        WriteMetadata(entry.FilePath, change(current));
        return Load(entry.FilePath);
    }

    public static void Delete(BackupEntry entry)
    {
        // By handle and only inside the backup folder (v0.14.5): the scan refused linked folders, but one could be swapped in since.
        var root = ContainmentRoot(entry.FilePath);
        Contained.DeleteFile(root, entry.FilePath);
        Contained.DeleteFile(root, entry.MetadataPath);
        if (entry.Chain is { } chain)
            DeleteSnapshotIfChainIsGone(entry.FilePath, chain.Id);
    }

    /// <summary>
    /// The folder a backup's files must stay in when they are deleted: the backup folder itself (backups sit in a folder per distro in
    /// it, and that folder is what someone could swap for a junction). For a backup straight in the backup folder it is one level higher,
    /// which still stops a swapped distro folder.
    /// </summary>
    internal static string ContainmentRoot(string backupFile)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(backupFile))!;
        return Path.GetDirectoryName(folder) ?? folder;
    }

    /// <summary>The backups that go together with this one: the whole chain it is in (itself alone when it is not in one).</summary>
    public static IReadOnlyList<BackupEntry> ChainMembers(BackupEntry entry)
    {
        if (entry.Chain is null || entry.Kind == BackupKind.Safety)
            return [entry];
        var folder = Path.GetDirectoryName(entry.FilePath)!;
        var members = BackupChains.ChainOf(entry, new BackupCatalog(folder).Scan()).Members;
        return members.Any(m => string.Equals(m.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase)) ? members : [entry];
    }

    /// <summary>
    /// Deletes a backup and, with it, the rest of its chain (they can't be restored without it, or it without them). Returns what was
    /// deleted. The newest go first, as clean-up does it: one that can't be deleted (open in another program) stops it there, and
    /// what is left is still a chain that restores, not increments without their full backup (v0.14.1).
    /// </summary>
    public static IReadOnlyList<BackupEntry> DeleteWithChain(BackupEntry entry)
    {
        var members = ChainMembers(entry);
        foreach (var member in members.Reverse())
            Delete(member);
        return members;
    }

    /// <summary>Pins or unpins a backup and the rest of its chain, so that none of it is pruned. Returns the updated entries.</summary>
    public static IReadOnlyList<BackupEntry> SetPinned(BackupEntry entry, bool pinned) =>
        ChainMembers(entry).Select(m => UpdateMetadata(m, meta => meta with { Pinned = pinned })).ToList();

    // The snapshot file of a chain is of no use once the last backup of the chain has gone.
    private static void DeleteSnapshotIfChainIsGone(string backupFile, string chainId)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(backupFile))!;
            var others = new BackupCatalog(folder).Scan().Any(e => e.Chain?.Id == chainId && !string.Equals(e.FilePath, backupFile, StringComparison.OrdinalIgnoreCase));
            if (!others)
                Contained.TryDeleteFile(ContainmentRoot(backupFile), SnarPathFor(backupFile, chainId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Best guess at the distro name for backups without metadata.</summary>
    public static string InferDistroName(string file)
    {
        var name = BackupEncryption.WithoutSuffix(Path.GetFileName(file));
        var format = BackupFormatExtensions.FromPath(file);
        if (format is not null)
        {
            foreach (var ext in new[] { ".tar.gz", ".tgz", ".tar.xz", ".txz", ".tar", ".vhdx", ".vhd" })
            {
                if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[..^ext.Length];
                    break;
                }
            }
        }
        var match = OurNaming().Match(name);
        if (match.Success)
            return match.Groups["name"].Value;
        match = DatedNaming().Match(name);
        return match.Success ? match.Groups["name"].Value : name;
    }

    // ext4.vhdx is the name WSL gives a live distro's disk, never one of our backups; skipping it keeps a
    // backup root that overlaps the install root from listing (and pruning) installed distros.
    private static IEnumerable<string> BackupFilesIn(string dir) =>
        SafeEnumerate(() => Directory.EnumerateFiles(dir)).Where(f => BackupFormatExtensions.FromPath(f) is not null
            && !string.Equals(Path.GetFileName(f), "ext4.vhdx", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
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

    [GeneratedRegex(@"^(?<name>.+?)_\d{8}-\d{6}(_.*)?$")]
    private static partial Regex OurNaming();

    // "Ubuntu-2026-03-15": the naming used by simple export scripts.
    [GeneratedRegex(@"^(?<name>.+?)-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DatedNaming();
}
