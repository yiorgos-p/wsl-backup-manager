using System.IO.Compression;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Backups;

/// <summary>
/// Reads what the tar and tar.gz backups hold (once: the list of each is kept for next time) and, for a chain, what the distro held as of
/// one of its backups.
/// </summary>
public sealed class ArchiveIndexer(Func<string> indexFolder, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private static readonly TimeSpan KeepIndexes = TimeSpan.FromDays(90);

    /// <summary>Where the keys of encrypted backups come from.</summary>
    public IBackupKeySource? Keys { get; set; }

    /// <summary>
    /// What the backup holds. For an increment, the distro as of that backup: its chain's full backup with each increment up to it applied
    /// (<see cref="BackupIndex.Members"/> says which backup each entry is read from).
    /// </summary>
    public async Task<BackupIndex> OpenAsync(BackupEntry backup, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (BackupBrowser.WhyNot(backup) is { } why)
            throw new WbmException(why);
        if (!backup.IsIncrement)
            return (await OpenMemberAsync(backup, progress, ct)).WithMembers([backup]);

        var resolution = BackupChains.Resolve(backup, new BackupCatalog(Path.GetDirectoryName(backup.FilePath)!).Scan());
        if (!resolution.Ok)
            throw new WbmException($"{backup.FileName} is an increment, and it can't be shown: {resolution.Problem}");
        var indexes = new List<BackupIndex>();
        foreach (var member in resolution.Members)
        {
            if (BackupBrowser.WhyNot(member) is { } memberWhy)
                throw new WbmException($"{backup.FileName} needs {member.FileName}, which can't be read: {memberWhy}");
            indexes.Add(await OpenMemberAsync(member, progress, ct));
        }
        return ChainView.Merge(indexes, resolution.Members);
    }

    /// <summary>What one archive holds, as it is in the archive (no chain applied). The first look reads the whole archive.</summary>
    public async Task<BackupIndex> OpenMemberAsync(BackupEntry backup, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (BackupBrowser.WhyNot(backup) is { } why)
            throw new WbmException(why);
        var folder = indexFolder();
        var cache = BackupIndex.CacheFile(folder, backup.FilePath);
        if (BackupIndex.TryLoad(cache, backup.FilePath) is { } known)
            return known;

        var reporter = new ProgressReporter(progress, _time);
        var size = FileOps.TryGetLength(backup.FilePath);
        reporter.Report(new OperationProgress(OperationStage.Reading, $"Reading {backup.FileName}", 0, size), force: true);
        var index = await ReadAsync(backup.FilePath, backup.Format!.Value, bytes => reporter.Report(new OperationProgress(OperationStage.Reading, $"Reading {backup.FileName}", bytes, size)), ct);
        index.Save(cache, backup.FilePath);
        ForgetOldIndexes(folder);
        return index;
    }

    /// <summary>Reads an archive that is not in the list of backups yet (an increment just made), without keeping the result.</summary>
    internal Task<BackupIndex> ReadFileAsync(string path, BackupFormat format, CancellationToken ct) => ReadAsync(path, format, null, ct);

    private async Task<BackupIndex> ReadAsync(string path, BackupFormat format, Action<long>? compressedBytesRead, CancellationToken ct)
    {
        return await Task.Run(async () =>
        {
            var entries = new List<BrowseEntry>();
            var seen = 0;
            var unsafeNames = 0;
            string? rootDumpDir = null;
            await using var archive = OpenArchive(path, format, compressedBytesRead, Keys);
            using var reader = new TarArchiveReader(archive, leaveOpen: true);
            while (await reader.NextAsync(ct) is { } entry)
            {
                var ordinal = seen++;
                var (entryPath, isUnsafe) = BackupIndex.FromTarName(entry.Name);
                var dump = entry.DumpDir;
                if (entry.Kind == TarKind.DumpDir && dump is null)
                    dump = await new StreamReader(entry.Data, System.Text.Encoding.UTF8).ReadToEndAsync(ct);
                if (isUnsafe)
                {
                    unsafeNames++;
                    continue;
                }
                if (entryPath is null)
                {
                    // The top folder has no entry of its own in the list, but its list of names matters for a chain.
                    rootDumpDir = dump ?? rootDumpDir;
                    continue;
                }
                entries.Add(new BrowseEntry
                {
                    Path = entryPath,
                    Kind = KindOf(entry.Kind),
                    Size = entry.Kind == TarKind.File ? entry.Size : 0,
                    Modified = entry.Modified,
                    Mode = entry.Mode,
                    Uid = entry.Uid,
                    Gid = entry.Gid,
                    LinkTarget = entry.Kind is TarKind.SymbolicLink or TarKind.HardLink ? entry.LinkName : null,
                    Ordinal = ordinal,
                    DumpDir = dump,
                });
            }
            return new BackupIndex(entries, seen, unsafeNames, rootDumpDir);
        }, ct);
    }

    internal static Stream OpenArchive(BackupEntry backup, Action<long>? compressedBytesRead, IBackupKeySource? keys) =>
        OpenArchive(backup.FilePath, backup.Format!.Value, compressedBytesRead, keys);

    /// <summary>The tar stream of a tar or tar.gz backup: decrypted (when it is encrypted) and unzipped as it is read.</summary>
    internal static Stream OpenArchive(string path, BackupFormat format, Action<long>? fileBytesRead, IBackupKeySource? keys)
    {
        var file = BackupEncryption.OpenRead(path, keys, fileBytesRead);
        return format == BackupFormat.TarGz ? new GZipStream(file, CompressionMode.Decompress) : file;
    }

    private static BrowseKind KindOf(TarKind type) => type switch
    {
        TarKind.File => BrowseKind.File,
        TarKind.Directory or TarKind.DumpDir => BrowseKind.Directory,
        TarKind.SymbolicLink => BrowseKind.Link,
        TarKind.HardLink => BrowseKind.HardLink,
        _ => BrowseKind.Special,
    };

    private void ForgetOldIndexes(string folder)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.index.gz"))
            {
                if (_time.GetUtcNow() - File.GetLastWriteTimeUtc(file) > KeepIndexes)
                    FileOps.TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
