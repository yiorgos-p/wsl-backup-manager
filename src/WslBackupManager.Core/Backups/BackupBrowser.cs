using System.Text;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

public sealed record ExtractRequest
{
    public required BackupEntry Backup { get; init; }

    /// <summary>What to take out, as paths inside the backup ("/home/me/notes.txt", "/etc"): a folder brings everything under it.</summary>
    public required IReadOnlyList<string> Paths { get; init; }

    /// <summary>A folder on this PC. What is taken out goes in under it, each item under its own name.</summary>
    public required string Destination { get; init; }

    /// <summary>Replace files that are already there. Otherwise they are left alone and listed.</summary>
    public bool Overwrite { get; init; }
}

/// <param name="Existing">Files that were already in the destination and were left alone (none when overwriting).</param>
/// <param name="Skipped">Things that can't be files on Windows: links, devices, pipes, with the reason.</param>
/// <param name="Renamed">Names Windows wouldn't take, as they were and as they are now.</param>
public sealed record ExtractResult(int Files, int Folders, long Bytes, IReadOnlyList<string> Existing, IReadOnlyList<string> Skipped, IReadOnlyList<string> Renamed, string Destination)
{
    public string Summary =>
        $"Took out {Format.Plural(Files, "file")} ({Format.Bytes(Bytes)}) into {Destination}"
        + (Existing.Count > 0 ? $"; {Format.Plural(Existing.Count, "file")} already there and left alone" : "")
        + (Skipped.Count > 0 ? $"; {Format.Plural(Skipped.Count, "link or special file")} can't be files on Windows and were skipped" : "")
        + (Renamed.Count > 0 ? $"; {Format.Plural(Renamed.Count, "name")} had to be changed for Windows" : "")
        + ".";
}

public sealed record PutBackRequest
{
    public required BackupEntry Backup { get; init; }
    public required IReadOnlyList<string> Paths { get; init; }

    /// <summary>The distro to put them back into, at the same paths, with their owners and permissions.</summary>
    public required string Distro { get; init; }

    /// <summary>Replace files that exist now (with the backup's version). Otherwise only what is missing comes back.</summary>
    public bool Overwrite { get; init; }

    /// <summary>
    /// Rescue: the chosen items are known to be missing and the folders above them to be there, so the distro isn't asked first (asking
    /// takes its /bin/sh, which may be what is missing). Only the chosen items are sent.
    /// </summary>
    internal bool KnownMissing { get; init; }
}

public sealed record PutBackResult(int Restored, IReadOnlyList<string> Existing, IReadOnlyList<string> Skipped, string Distro)
{
    public string Summary =>
        $"Put back {Format.Plural(Restored, "item")} into {Distro}"
        + (Existing.Count > 0 ? $"; {Format.Plural(Existing.Count, "item")} already there and left alone" : "")
        + (Skipped.Count > 0 ? $"; {Format.Plural(Skipped.Count, "item")} skipped" : "")
        + ".";
}

/// <summary>
/// Looks inside a backup and takes single files or folders out of it, to a folder on this PC or back into a distro. Works on tar and
/// tar.gz backups (a disk image would have to be mounted, which needs an administrator; an .xz can't be read here). For an increment it
/// shows the distro as it was at that backup: the full backup of its chain with each increment up to it applied.
/// </summary>
public sealed class BackupBrowser(
    IWslClient wsl,
    IDistroRegistry registry,
    ArchiveIndexer indexer,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public BackupBrowser(IWslClient wsl, IDistroRegistry registry, Func<string> indexFolder, ActivityLog? activity = null, TimeProvider? time = null)
        : this(wsl, registry, new ArchiveIndexer(indexFolder, time), activity, time)
    {
    }

    /// <summary>Why this backup can't be browsed, or null when it can.</summary>
    public static string? WhyNot(BackupEntry backup) => backup.Format switch
    {
        _ when !File.Exists(backup.FilePath) => $"The backup file '{backup.FilePath}' no longer exists.",
        BackupFormat.Tar or BackupFormat.TarGz => null,
        BackupFormat.Vhd => "A disk-image backup can't be browsed: looking inside it needs it mounted, which takes an administrator. Restore it as a new distro, or make tar.gz backups of what you want to browse.",
        BackupFormat.TarXz => "A .tar.xz backup can't be browsed here (reading .xz isn't built in). Restore it as a new distro, or make tar.gz backups of what you want to browse.",
        _ => $"'{backup.FileName}' isn't a recognised backup type.",
    };

    /// <summary>What the backup holds. The first look reads the whole archive; it's kept, so the next one is instant.</summary>
    public Task<BackupIndex> OpenAsync(BackupEntry backup, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        indexer.OpenAsync(backup, progress, ct);

    // ---- to a folder on this PC ----

    public async Task<ExtractResult> ExtractAsync(ExtractRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            var result = await ExtractCoreAsync(request, progress, ct);
            Log("extract", request.Backup, true, result.Summary);
            return result;
        }
        catch (Exception ex)
        {
            Log("extract", request.Backup, false, ex is OperationCanceledException ? "Cancelled." : ex.Message);
            throw;
        }
    }

    private async Task<ExtractResult> ExtractCoreAsync(ExtractRequest request, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (request.Paths.Count == 0)
            throw new WbmException("Choose what to take out of the backup.");
        if (string.IsNullOrWhiteSpace(request.Destination))
            throw new WbmException("Choose the folder to put them in.");
        var root = Path.GetFullPath(request.Destination);
        if (File.Exists(root))
            throw new WbmException($"'{root}' is a file, not a folder.");
        var reporter = new ProgressReporter(progress, _time);
        var index = await OpenAsync(request.Backup, progress, ct);
        var wanted = index.Select(request.Paths);

        // Where each wanted thing goes: the chosen item under its own name, everything below it under that.
        var bases = request.Paths.Select(BackupIndex.NormalizeFolder).Distinct(StringComparer.Ordinal).ToList();
        // Two chosen items with the same name (/etc/hosts and /root/hosts) must not land on one file.
        var tops = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedTops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var topRenames = new List<string>();
        foreach (var b in bases.Where(b => b.Length > 0).OrderBy(b => b, StringComparer.Ordinal))
        {
            var top = b[(b.LastIndexOf('/') + 1)..];
            var candidate = top;
            var dot = top.LastIndexOf('.');
            for (var n = 2; !usedTops.Add(candidate); n++)
                candidate = dot > 0 ? $"{top[..dot]} ({n}){top[dot..]}" : $"{top} ({n})";
            tops[b] = candidate;
            if (candidate != top)
                topRenames.Add($"/{b} -> {candidate}");
        }
        var names = new WindowsNames();
        var plan = new List<(BrowseEntry Entry, string Target)>();
        var skipped = new List<string>();
        foreach (var entry in wanted)
        {
            if (entry.Kind is BrowseKind.Link or BrowseKind.HardLink or BrowseKind.Special)
            {
                skipped.Add($"{entry.DisplayPath}: {(entry.Kind == BrowseKind.Link ? $"a link to {entry.LinkTarget}" : entry.Kind == BrowseKind.HardLink ? $"a hard link to /{entry.LinkTarget}" : "a device or pipe")}");
                continue;
            }
            if (entry.Implied)
                continue;
            plan.Add((entry, Combine(root, names.Map(RelativeTo(entry.Path, bases, tops)))));
        }

        var total = plan.Where(p => p.Entry.Kind == BrowseKind.File).Sum(p => p.Entry.Size);
        if (DiskSpace.GetAvailableBytes(root) is { } free && free < total + (16L << 20))
            throw new InsufficientSpaceException(root, total + (16L << 20), free);

        Directory.CreateDirectory(root);
        var files = 0;
        var folders = 0;
        long bytes = 0;
        var existing = new List<string>();
        reporter.Report(new OperationProgress(OperationStage.Extracting, $"Taking files out of {request.Backup.FileName}", 0, total), force: true);

        // Each backup of a chain is read once, for the things that come from it.
        foreach (var group in plan.GroupBy(p => p.Entry.Member).OrderBy(g => g.Key))
        {
            var member = index.Members.Count > group.Key ? index.Members[group.Key] : request.Backup;
            var byOrdinal = group.ToDictionary(p => p.Entry.Ordinal);
            var last = group.Max(p => p.Entry.Ordinal);
            await Task.Run(async () =>
            {
                await using var archive = ArchiveIndexer.OpenArchive(member, null, indexer.Keys);
                using var reader = new TarArchiveReader(archive, leaveOpen: true);
                var position = -1;
                while (position < last && await reader.NextAsync(ct) is { } entry)
                {
                    position++;
                    if (!byOrdinal.TryGetValue(position, out var item))
                        continue;
                    ExpectSame(entry, item.Entry, member);
                    if (item.Entry.IsDirectory)
                    {
                        Directory.CreateDirectory(item.Target);
                        folders++;
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                    var data = entry.Data;
                    if (File.Exists(item.Target) && !request.Overwrite)
                    {
                        existing.Add(item.Entry.DisplayPath);
                        continue;
                    }
                    // Written beside the target and moved into place when whole: a failure or a cancel never costs the file that was there.
                    var part = item.Target + ".wbm-part-" + Guid.NewGuid().ToString("N")[..8];
                    try
                    {
                        await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                        {
                            await CopyCountingAsync(data, output, n =>
                            {
                                bytes += n;
                                reporter.Report(new OperationProgress(OperationStage.Extracting, $"Taking files out of {request.Backup.FileName}", bytes, total));
                            }, ct);
                        }
                        File.SetLastWriteTimeUtc(part, item.Entry.Modified.UtcDateTime);
                        File.Move(part, item.Target, request.Overwrite);
                        files++;
                    }
                    catch (IOException) when (!request.Overwrite && File.Exists(item.Target))
                    {
                        // It appeared while this was being written; it stays.
                        FileOps.TryDelete(part);
                        existing.Add(item.Entry.DisplayPath);
                    }
                    catch
                    {
                        FileOps.TryDelete(part);
                        throw;
                    }
                }
            }, ct);
        }

        reporter.Report(new OperationProgress(OperationStage.Done, "Done", bytes, total), force: true);
        return new ExtractResult(files, folders, bytes, existing, skipped, topRenames.Concat(names.Renamed).ToList(), root);
    }

    // ---- back into a distro ----

    public async Task<PutBackResult> PutBackAsync(PutBackRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            var result = await PutBackCoreAsync(request, progress, ct);
            Log("put-back", request.Backup, true, result.Summary);
            return result;
        }
        catch (Exception ex)
        {
            Log("put-back", request.Backup, false, ex is OperationCanceledException ? "Cancelled." : ex.Message);
            throw;
        }
    }

    private async Task<PutBackResult> PutBackCoreAsync(PutBackRequest request, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (request.Paths.Count == 0)
            throw new WbmException("Choose what to put back.");
        var distro = registry.Get(request.Distro);
        if (!distro.IsReady)
            throw new WbmException($"'{distro.Name}' is busy (installing, converting or uninstalling). Try again later.");
        var reporter = new ProgressReporter(progress, _time);
        var index = await OpenAsync(request.Backup, progress, ct);
        var wanted = index.Select(request.Paths);

        var skipped = new List<string>();
        var candidates = new List<BrowseEntry>();
        var hardLinks = new List<BrowseEntry>();
        foreach (var entry in wanted.Where(e => !e.Implied))
        {
            if (entry.Path.Contains('\n') || entry.Path.Contains('\r'))
                skipped.Add($"{entry.DisplayPath}: the name has a line break in it");
            else if (entry.Path.Contains('�') || entry.LinkTarget?.Contains('�') == true)
                skipped.Add($"{entry.DisplayPath}: the name isn't valid UTF-8, so it can't be told to the distro exactly; restore the whole distro for it");
            else if (entry.Kind == BrowseKind.HardLink)
                hardLinks.Add(entry);
            else
                candidates.Add(entry);
        }
        // A hard link comes back when what it links to comes back with it: the target is in the archive first, as in the backup, and tar
        // links the second name to it (v0.14.1; before, every hard link was skipped, so one name of each pair was lost).
        var going = candidates.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var link in hardLinks)
        {
            if (link.LinkTarget is { } target && BackupIndex.FromTarName(target) is { Path: { } targetPath, Unsafe: false } && going.Contains(targetPath))
                candidates.Add(link);
            else
                skipped.Add($"{link.DisplayPath}: a hard link to /{BackupIndex.NormalizeFolder(link.LinkTarget ?? "")}, which isn't being put back with it");
        }
        // The folders above what is chosen come back too if the distro has lost them, with their own owners and permissions.
        var ancestors = candidates.SelectMany(e => index.Ancestors(e.Path)).DistinctBy(e => e.Path).ToList();
        var all = candidates.Concat(ancestors.Where(a => candidates.All(c => c.Path != a.Path))).OrderBy(e => e.Member).ThenBy(e => e.Ordinal).ToList();

        reporter.Stage(OperationStage.Preparing, $"Looking at what {distro.Name} has now");
        var present = request.KnownMissing
            ? all.Where(e => !candidates.Contains(e)).Select(e => e.Path).ToHashSet(StringComparer.Ordinal)
            : await ExistingPathsAsync(distro.Name, all.Select(e => e.Path), ct);
        // A folder that is there stays as it is. A file that is there is only replaced when asked.
        var send = all.Where(e => !present.Contains(e.Path) || (request.Overwrite && !e.IsDirectory)).ToList();
        var leftAlone = all.Where(e => present.Contains(e.Path) && !send.Contains(e) && candidates.Contains(e)).Select(e => e.DisplayPath).ToList();
        var restoredCount = send.Count(e => candidates.Contains(e));
        if (send.Count == 0)
            return new PutBackResult(0, leftAlone, skipped, distro.Name);

        SweepOldTemporaryFiles();
        var needed = send.Where(e => e.Kind == BrowseKind.File).Sum(e => e.Size) + (16L << 20);
        Directory.CreateDirectory(TempDirectory);
        if (DiskSpace.GetAvailableBytes(TempDirectory) is { } roomForTar && roomForTar < needed)
            throw new InsufficientSpaceException(TempDirectory, needed, roomForTar);
        var tar = Path.Combine(TempDirectory, $"wbm-putback-{Guid.NewGuid():N}.tar");
        // Files out of an encrypted backup aren't written to %TEMP% in the clear on their way back: the archive is sealed with a key that
        // lives only in memory for this put-back, and decrypted as tar reads it.
        var sealKey = index.Members.Append(request.Backup).Any(m => BackupEncryption.IsEncrypted(m.FilePath)) ? Offsite.OffsiteKey.Generate() : null;
        try
        {
            long total = send.Where(e => e.Kind == BrowseKind.File).Sum(e => e.Size);
            long done = 0;
            reporter.Report(new OperationProgress(OperationStage.Extracting, $"Collecting files from {request.Backup.FileName}", 0, total), force: true);
            await Task.Run(async () =>
            {
                await using var file = new FileStream(tar, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                await using var sealing = sealKey is null ? null : new EncryptingStream(file, sealKey, leaveOpen: true);
                var output = (Stream?)sealing ?? file;
                foreach (var group in send.GroupBy(e => e.Member).OrderBy(g => g.Key))
                {
                    var member = index.Members.Count > group.Key ? index.Members[group.Key] : request.Backup;
                    var byOrdinal = group.ToDictionary(e => e.Ordinal);
                    var last = group.Max(e => e.Ordinal);
                    await using var archive = ArchiveIndexer.OpenArchive(member, null, indexer.Keys);
                    using var reader = new TarArchiveReader(archive, leaveOpen: true);
                    var position = -1;
                    while (position < last && await reader.NextAsync(ct) is { } entry)
                    {
                        position++;
                        if (!byOrdinal.TryGetValue(position, out var item))
                            continue;
                        ExpectSame(entry, item, member);
                        // Copied as it is in the backup, so extended attributes (file capabilities), exact times and sparse files survive,
                        // but always under one extended header of ours naming it as it was listed and picked (v0.14.2): its present name
                        // when a folder it is in was renamed after that backup was made. A backup made so tar would read another name
                        // than the one shown can't put a file anywhere else.
                        var moved = item.ArchivePath is not null;
                        if (!entry.CanCopyUnderAnotherName)
                        {
                            if (moved || !entry.NamedByMainHeader || entry.SizedByExtendedHeader)
                            {
                                skipped.Add(moved
                                    ? $"{item.DisplayPath}: it was renamed since the backup it is in, in a form that can't be put back by its new name; restore the whole distro for it"
                                    : $"{item.DisplayPath}: its {(entry.NamedByMainHeader ? "size" : "name")} in the backup is given in a form that can't be checked; restore the whole distro for it");
                                continue;
                            }
                            await entry.CopyRawAsync(output, ct);
                        }
                        else
                        {
                            await entry.CopyRawAsync(output, ct, "./" + item.Path + (item.IsDirectory ? "/" : ""));
                        }
                        done += item.Size;
                        reporter.Report(new OperationProgress(OperationStage.Extracting, $"Collecting files from {request.Backup.FileName}", done, total));
                    }
                }
                // The end-of-archive marker.
                await output.WriteAsync(new byte[1024], ct);
                if (sealing is not null)
                    await sealing.CompleteAsync(ct);
            }, ct);

            reporter.Stage(OperationStage.Importing, $"Putting them back into {distro.Name}");
            var result = sealKey is null
                ? await wsl.ExtractTarAsync(distro.Name, tar, ct)
                : await wsl.ExtractTarAsync(distro.Name, () => DecryptingStream.Open(new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true),
                    id => id == sealKey.Id ? sealKey : null, tar), ct);
            if (result.ExitCode != 0)
                throw new WbmException($"Putting the files back into {distro.Name} failed: {(result.CombinedOutput.Trim() is { Length: > 0 } text ? text : $"tar exited with code {result.ExitCode}")}");
        }
        finally
        {
            FileOps.TryDelete(tar);
        }

        reporter.Report(new OperationProgress(OperationStage.Done, "Done"), force: true);
        return new PutBackResult(restoredCount, leftAlone, skipped, distro.Name);
    }

    /// <summary>Where a put-back's archive is made on its way into the distro (%TEMP%; tests use their own).</summary>
    public string TempDirectory { get; set; } = Path.GetTempPath();

    /// <summary>Temporary archives of an earlier put-back that was killed; they can hold private files, so they don't linger.</summary>
    private void SweepOldTemporaryFiles()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(TempDirectory, "wbm-putback-*.tar"))
            {
                if (_time.GetUtcNow() - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(6))
                    FileOps.TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Which of these paths (from the distro's root) exist in the distro now, links included.</summary>
    private async Task<HashSet<string>> ExistingPathsAsync(string distro, IEnumerable<string> paths, CancellationToken ct)
    {
        var list = paths.ToList();
        // The names go in a quoted here-document; its end marker is random, so no file name can be it and carry on as commands.
        var marker = "WBM_END_" + Guid.NewGuid().ToString("N");
        var script = new StringBuilder($"while IFS= read -r p; do if [ -e \"/$p\" ] || [ -L \"/$p\" ]; then printf '%s\\n' \"$p\"; fi; done <<'{marker}'\n");
        foreach (var path in list)
            script.Append(path).Append('\n');
        script.Append(marker).Append('\n');
        var result = await wsl.RunInDistroAsync(distro, script.ToString(), TimeSpan.FromMinutes(5), ct);
        if (result.ExitCode != 0)
            throw new WbmException($"Couldn't look at {distro}: {result.CombinedOutput.Trim()}");
        return result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    // ---- reading ----

    /// <summary>The index was made from this very archive; if what is at that place isn't what was indexed, the backup was changed since.</summary>
    private static void ExpectSame(TarItem entry, BrowseEntry indexed, BackupEntry backup)
    {
        if (BackupIndex.FromTarName(entry.Name).Path != (indexed.ArchivePath ?? indexed.Path))
            throw new WbmException($"{backup.FileName} has changed since it was read. Close this and open it again.");
    }

    private static async Task CopyCountingAsync(Stream from, Stream to, Action<int> count, CancellationToken ct)
    {
        var buffer = new byte[1 << 16];
        int n;
        while ((n = await from.ReadAsync(buffer, ct)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct);
            count(n);
        }
    }

    private static string RelativeTo(string path, IReadOnlyList<string> bases, IReadOnlyDictionary<string, string> tops)
    {
        // The longest chosen path that contains this one decides what's cut off the front: its parent, so the chosen item keeps its name
        // (or a name of its own, when two chosen items are called the same).
        var best = bases.Where(b => b.Length == 0 || path == b || path.StartsWith(b + "/", StringComparison.Ordinal)).OrderByDescending(b => b.Length).FirstOrDefault();
        if (best is null || best.Length == 0)
            return path;
        return tops[best] + path[best.Length..];
    }

    private static string Combine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            throw new WbmException($"'{relative}' would be written outside {root}; it was not.");
        return full;
    }

    private void Log(string operation, BackupEntry backup, bool success, string message) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, backup.DistroName, success, message, backup.FilePath));
}

/// <summary>
/// Linux names as Windows files: characters Windows won't take are replaced, names it reserves (CON, NUL...) and names ending in a
/// dot or space are changed, and two names that Windows would see as one (File, file) are told apart.
/// </summary>
internal sealed class WindowsNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT0", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly Dictionary<string, string> _mapped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _renamed = [];

    public IReadOnlyList<string> Renamed => _renamed;

    /// <summary>The Windows form of a Linux relative path ("a/b:c" becomes "a/b_c").</summary>
    public string Map(string path)
    {
        var parent = "";
        var original = "";
        foreach (var segment in path.Split('/'))
        {
            original = original.Length == 0 ? segment : original + "/" + segment;
            if (!_mapped.TryGetValue(original, out var mapped))
            {
                mapped = Unique(parent, Clean(segment), original);
                _mapped[original] = mapped;
                if (mapped != segment)
                    _renamed.Add($"/{original} -> {mapped}");
            }
            parent = parent.Length == 0 ? mapped : parent + "/" + mapped;
        }
        return parent;
    }

    private string Unique(string parent, string name, string original)
    {
        var candidate = name;
        for (var n = 2; ; n++)
        {
            var key = parent + "/" + candidate;
            if (!_taken.TryGetValue(key, out var owner) || owner == original)
            {
                _taken[key] = original;
                return candidate;
            }
            var dot = name.LastIndexOf('.');
            candidate = dot > 0 ? $"{name[..dot]} ({n}){name[dot..]}" : $"{name} ({n})";
        }
    }

    private static string Clean(string segment)
    {
        var chars = segment.Select(c => c < ' ' || "<>:\"|?*\\".Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        if (name.EndsWith('.') || name.EndsWith(' '))
            name = name.TrimEnd('.', ' ') + new string('_', name.Length - name.TrimEnd('.', ' ').Length);
        var stem = name.Contains('.') ? name[..name.IndexOf('.')] : name;
        if (Reserved.Contains(stem))
            name = "_" + name;
        if (name.Length > 200)
        {
            // Only a short, real extension is kept; a dot early in a very long name must not carry the rest of it along.
            var dot = name.LastIndexOf('.');
            var extension = dot > 0 && name.Length - dot <= 12 ? name[dot..] : "";
            name = name[..180] + "~" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(segment)))[..8].ToLowerInvariant() + extension;
        }
        return name.Length == 0 ? "_" : name;
    }
}

/// <summary>A read-only stream that reports how far into the file it has read, for a progress bar over a compressed archive.</summary>
internal sealed class ReadCountingStream(Stream inner, Action<long> position) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }

    private int Count(int read)
    {
        if (read > 0)
            position(inner.Position);
        return read;
    }
}
