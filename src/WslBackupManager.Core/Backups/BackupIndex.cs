using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WslBackupManager.Core.Backups;

public enum BrowseKind
{
    File,
    Directory,
    Link,
    HardLink,
    /// <summary>A device, a pipe...: nothing that can be restored as a file.</summary>
    Special,
}

/// <summary>One thing inside a backup. <see cref="Path"/> has no leading slash ("home/me/notes.txt"); the root is "".</summary>
public sealed record BrowseEntry
{
    [JsonPropertyName("p")] public required string Path { get; init; }
    [JsonPropertyName("k")] public BrowseKind Kind { get; init; }
    [JsonPropertyName("s")] public long Size { get; init; }
    [JsonPropertyName("t")] public DateTimeOffset Modified { get; init; }
    [JsonPropertyName("m")] public int Mode { get; init; }
    [JsonPropertyName("u")] public int Uid { get; init; }
    [JsonPropertyName("g")] public int Gid { get; init; }
    [JsonPropertyName("l")] public string? LinkTarget { get; init; }

    /// <summary>Its place in the archive, counting every entry; how it's found again without reading the paths twice.</summary>
    [JsonPropertyName("o")] public int Ordinal { get; init; }

    /// <summary>Which backup of a chain it is in (0 for the full backup, and for anything that is not a chain).</summary>
    [JsonPropertyName("b"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Member { get; init; }

    /// <summary>Its name in the archive when that is no longer its path: a folder renamed after the backup it is in was made.</summary>
    [JsonPropertyName("q")] public string? ArchivePath { get; init; }

    /// <summary>GNU tar's list of the names in this folder, in an incremental backup.</summary>
    [JsonPropertyName("d")] public string? DumpDir { get; init; }

    /// <summary>Not in the archive itself: a folder some entry sits in that the archive has no entry for.</summary>
    [JsonPropertyName("y")] public bool Implied { get; init; }

    [JsonIgnore] public string Name => Path.Length == 0 ? "" : Path[(Path.LastIndexOf('/') + 1)..];
    [JsonIgnore] public string Parent => Path.LastIndexOf('/') is var i and >= 0 ? Path[..i] : "";
    [JsonIgnore] public string DisplayPath => "/" + Path;
    [JsonIgnore] public bool IsDirectory => Kind == BrowseKind.Directory;
    [JsonIgnore] public string ModeText => Convert.ToString(Mode & 0xFFF, 8).PadLeft(4, '0');
}

internal sealed record IndexHeader(int Version, string Backup, long Size, long Ticks, int ArchiveEntries, int UnsafeEntries, string? RootDumpDir = null);

/// <summary>What a backup holds, by folder. Built by reading the archive once, then kept for next time.</summary>
public sealed class BackupIndex
{
    private readonly Dictionary<string, BrowseEntry> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BrowseEntry>> _children = new(StringComparer.Ordinal);

    internal BackupIndex(IEnumerable<BrowseEntry> entries, int archiveEntries, int unsafeEntries, string? rootDumpDir = null, IReadOnlyList<BackupEntry>? members = null)
    {
        ArchiveEntries = archiveEntries;
        UnsafeEntries = unsafeEntries;
        RootDumpDir = rootDumpDir;
        Members = members ?? [];
        // A path that appears twice in an archive means its last one (that is what extracting it would leave).
        foreach (var entry in entries)
            _byPath[entry.Path] = entry;
        foreach (var entry in _byPath.Values.ToList())
            EnsureParents(entry.Path);
        _byPath.Remove("");
        foreach (var entry in _byPath.Values)
        {
            if (!_children.TryGetValue(entry.Parent, out var list))
                _children[entry.Parent] = list = [];
            list.Add(entry);
        }
        foreach (var list in _children.Values)
            list.Sort(Compare);
    }

    /// <summary>The entries as they are stored in the archive: the ones it has, not the folders only implied by their contents.</summary>
    internal IEnumerable<BrowseEntry> Stored => _byPath.Values.Where(e => !e.Implied);

    internal BackupIndex WithMembers(IReadOnlyList<BackupEntry> members) => new(Stored, ArchiveEntries, UnsafeEntries, RootDumpDir, members);

    /// <summary>The list of names in the archive's top folder, in an incremental backup.</summary>
    internal string? RootDumpDir { get; }

    /// <summary>The backups the entries come from, by <see cref="BrowseEntry.Member"/>: a full backup and the increments after it, or just the one.</summary>
    public IReadOnlyList<BackupEntry> Members { get; }

    /// <summary>Every entry in the archive, counting the ones that can't be shown.</summary>
    public int ArchiveEntries { get; }

    /// <summary>Entries whose names try to leave the folder they are extracted to ("../x"), or are records of a sparse file's pieces: never listed, never extracted.</summary>
    public int UnsafeEntries { get; }

    public int Count => _byPath.Count;
    public long TotalBytes => _byPath.Values.Where(e => e.Kind == BrowseKind.File).Sum(e => e.Size);

    public BrowseEntry? Find(string path) => _byPath.GetValueOrDefault(NormalizeFolder(path));

    /// <summary>What a folder holds, folders first.</summary>
    public IReadOnlyList<BrowseEntry> Children(string folder) =>
        _children.TryGetValue(NormalizeFolder(folder), out var list) ? list : [];

    /// <summary>Everything whose path contains <paramref name="text"/> (not case-sensitive), up to <paramref name="max"/>.</summary>
    public IReadOnlyList<BrowseEntry> Search(string text, int max = 500)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        return _byPath.Values.Where(e => e.Path.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Path, StringComparer.Ordinal).Take(max).ToList();
    }

    /// <summary>The paths and everything under them. A path that isn't in the backup is an error, not an empty selection.</summary>
    public IReadOnlyList<BrowseEntry> Select(IEnumerable<string> paths)
    {
        var chosen = new Dictionary<string, BrowseEntry>(StringComparer.Ordinal);
        foreach (var requested in paths)
        {
            if (string.IsNullOrWhiteSpace(requested))
                throw new WbmException("A path is empty. Name what to take (for example /etc/hosts), or / for everything.");
            var path = NormalizeFolder(requested);
            if (path.Length > 0 && !_byPath.ContainsKey(path))
                throw new WbmException($"'/{path}' isn't in this backup.");
            if (path.Length > 0)
                chosen[path] = _byPath[path];
            AddBelow(path, chosen);
        }
        return chosen.Values.OrderBy(e => e.Ordinal).ToList();
    }

    /// <summary>The folders above a path that the backup has an entry for (top first).</summary>
    public IReadOnlyList<BrowseEntry> Ancestors(string path)
    {
        var result = new List<BrowseEntry>();
        var parent = NormalizeFolder(path);
        while (parent.LastIndexOf('/') is var i and >= 0)
        {
            parent = parent[..i];
            if (_byPath.TryGetValue(parent, out var entry) && !entry.Implied)
                result.Insert(0, entry);
        }
        return result;
    }

    private void AddBelow(string folder, Dictionary<string, BrowseEntry> into)
    {
        if (!_children.TryGetValue(folder, out var list))
            return;
        foreach (var child in list)
        {
            into[child.Path] = child;
            if (child.IsDirectory)
                AddBelow(child.Path, into);
        }
    }

    private void EnsureParents(string path)
    {
        var parent = path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";
        while (parent.Length > 0 && !_byPath.ContainsKey(parent))
        {
            _byPath[parent] = new BrowseEntry { Path = parent, Kind = BrowseKind.Directory, Implied = true, Ordinal = -1, Mode = 0x1ED };
            parent = parent.LastIndexOf('/') is var j and >= 0 ? parent[..j] : "";
        }
    }

    private static int Compare(BrowseEntry a, BrowseEntry b) =>
        a.IsDirectory != b.IsDirectory ? (a.IsDirectory ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>"/home/me/", "./home/me" and "home/me" are one path.</summary>
    public static string NormalizeFolder(string path)
    {
        var p = path.Trim();
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.Trim('/');
    }

    /// <summary>A tar entry's name as a path with no slash in front, or null for the root, and "" + unsafe for names that climb out.</summary>
    internal static (string? Path, bool Unsafe) FromTarName(string name)
    {
        var p = name;
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        p = p.Trim('/');
        if (p.Length == 0 || p == ".")
            return (null, false);
        var segments = p.Split('/');
        // "GNUSparseFile.N" folders are how some tars write a sparse file's pieces: not files that can be taken out whole.
        if (segments.Any(s => s is ".." or "" || s.Contains('\0') || s.StartsWith("GNUSparseFile.", StringComparison.Ordinal)))
            return (null, true);
        return (string.Join('/', segments.Where(s => s != ".")), false);
    }

    // ---- what is kept for next time ----

    internal static string CacheFile(string folder, string backupPath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(backupPath).ToLowerInvariant())))[..16].ToLowerInvariant();
        return System.IO.Path.Combine(folder, $"{hash}.index.gz");
    }

    internal static BackupIndex? TryLoad(string cacheFile, string backupPath)
    {
        try
        {
            var info = new FileInfo(backupPath);
            using var file = new FileStream(cacheFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            if (reader.ReadLine() is not { } line || JsonSerializer.Deserialize<IndexHeader>(line, WbmJson.Compact) is not { Version: 1 } header)
                return null;
            if (header.Size != info.Length || header.Ticks != info.LastWriteTimeUtc.Ticks
                || !string.Equals(header.Backup, System.IO.Path.GetFullPath(backupPath), StringComparison.OrdinalIgnoreCase))
                return null;
            var entries = new List<BrowseEntry>();
            while (reader.ReadLine() is { } entryLine)
                entries.Add(JsonSerializer.Deserialize<BrowseEntry>(entryLine, WbmJson.Compact) ?? throw new InvalidDataException());
            // Implied folders are rebuilt, not kept.
            return new BackupIndex(entries.Where(e => !e.Implied), header.ArchiveEntries, header.UnsafeEntries, header.RootDumpDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    internal void Save(string cacheFile, string backupPath)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(cacheFile)!);
            var info = new FileInfo(backupPath);
            var temp = cacheFile + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                writer.WriteLine(JsonSerializer.Serialize(new IndexHeader(1, System.IO.Path.GetFullPath(backupPath), info.Length, info.LastWriteTimeUtc.Ticks, ArchiveEntries, UnsafeEntries, RootDumpDir), WbmJson.Compact));
                foreach (var entry in _byPath.Values.Where(e => !e.Implied))
                    writer.WriteLine(JsonSerializer.Serialize(entry, WbmJson.Compact));
            }
            File.Move(temp, cacheFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cache that can't be kept only means the next look reads the archive again.
        }
    }
}
