using WslBackupManager.Core.Backups;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace WslBackupManager.Core.Fakes;

/// <summary>
/// A small stand-in for GNU tar's <c>--listed-incremental</c>, working on a fake distro's files (<see cref="FakeWsl.DistroFiles"/>): the
/// snapshot file remembers a hash of every file; an increment holds the files that are new or changed, and every folder with a
/// list of the names in it, as GNU tar's "dumpdir" does. Applying an archive deletes what a folder's list leaves out.
/// </summary>
internal static class FakeIncrementalTar
{
    private const string Magic = "FAKE-SNAR\n";

    /// <summary>The archive for the distro's files now, and the snapshot file to keep. <paramref name="snapshot"/> null or empty makes a full (level 0) archive.</summary>
    public static (byte[] Archive, byte[] NewSnapshot) Build(Dictionary<string, byte[]?> files, byte[]? snapshot, string? extraRootList = null)
    {
        var previous = ReadSnapshot(snapshot);
        var tree = Normalize(files);
        var include = tree.Where(kv => kv.Value is not null && (previous is null || !previous.TryGetValue(kv.Key, out var old) || old != Hash(kv.Value))).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        using var tar = new MemoryStream();
        foreach (var dir in tree.Where(kv => kv.Value is null).Select(kv => kv.Key).Prepend("").Distinct().Order(StringComparer.Ordinal))
        {
            var children = tree.Keys.Where(k => k.Length > 0 && ParentOf(k) == dir).Order(StringComparer.Ordinal).ToList();
            var dump = new StringBuilder();
            foreach (var child in children)
            {
                var name = child[(dir.Length == 0 ? 0 : dir.Length + 1)..];
                dump.Append(tree[child] is null ? 'D' : include.Contains(child) ? 'Y' : 'N').Append(name).Append('\0');
            }
            dump.Append(dir.Length == 0 ? extraRootList : null).Append('\0');
            Write(tar, dir.Length == 0 ? "./" : "./" + dir + "/", 'D', Encoding.UTF8.GetBytes(dump.ToString()));
            foreach (var child in children.Where(include.Contains))
                Write(tar, "./" + child, '0', tree[child]!);
        }
        tar.Write(new byte[1024]);
        return (tar.ToArray(), WriteSnapshot(tree));
    }

    /// <summary>Unpacks an archive made by <see cref="Build"/> (plain or gzipped) onto the files.</summary>
    public static void Apply(Dictionary<string, byte[]?> files, Stream archive)
    {
        var raw = new MemoryStream();
        archive.CopyTo(raw);
        raw.Position = 0;
        Stream input = raw;
        if (raw.Length > 2 && raw.GetBuffer()[0] == 0x1f && raw.GetBuffer()[1] == 0x8b)
            input = new GZipStream(raw, CompressionMode.Decompress);
        using var reader = new TarArchiveReader(input);
        while (reader.NextAsync().AsTask().GetAwaiter().GetResult() is { } entry)
        {
            var path = entry.Name.TrimStart('.', '/').TrimEnd('/');
            if (entry.Kind == TarKind.DumpDir)
            {
                if (path.Length > 0)
                    files[path] = null;
                var kept = new HashSet<string>(StringComparer.Ordinal);
                var text = new StreamReader(entry.Data, Encoding.UTF8).ReadToEnd();
                foreach (var item in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    kept.Add(item[1..]);
                foreach (var gone in files.Keys.Where(k => k.Length > 0 && ParentOf(k) == path && !kept.Contains(k[(path.Length == 0 ? 0 : path.Length + 1)..])).ToList())
                    Remove(files, gone);
            }
            else if (entry.Kind == TarKind.Directory)
            {
                if (path.Length > 0)
                    files[path] = null;
            }
            else if (entry.Kind == TarKind.File)
            {
                using var copy = new MemoryStream();
                entry.Data.CopyTo(copy);
                files[path] = copy.ToArray();
            }
        }
    }

    /// <summary>Does the archive hold a GNU dumpdir (made by <c>--listed-incremental</c>)?</summary>
    public static bool HasDumpdirs(byte[] archive)
    {
        try
        {
            Stream input = new MemoryStream(archive);
            if (archive.Length > 2 && archive[0] == 0x1f && archive[1] == 0x8b)
                input = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new TarArchiveReader(input);
            while (reader.NextAsync().AsTask().GetAwaiter().GetResult() is { } entry)
            {
                if (entry.Kind == TarKind.DumpDir)
                    return true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
        {
        }
        return false;
    }

    /// <summary>One archive entry: a ustar header (GNU magic), the data, and padding to a block.</summary>
    private static void Write(Stream tar, string name, char type, byte[] data)
    {
        var h = new byte[512];
        Encoding.UTF8.GetBytes(name).CopyTo(h, 0);
        Octal(type == '0' ? 0x1A4 : 0x1ED, 8).CopyTo(h, 100);
        Octal(0, 8).CopyTo(h, 108);
        Octal(0, 8).CopyTo(h, 116);
        Octal(data.Length, 12).CopyTo(h, 124);
        Octal(0, 12).CopyTo(h, 136);
        h[156] = (byte)type;
        Encoding.ASCII.GetBytes("ustar  \0").CopyTo(h, 257);
        for (var i = 148; i < 156; i++)
            h[i] = (byte)' ';
        var sum = h.Sum(b => (int)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
        tar.Write(h);
        tar.Write(data);
        tar.Write(new byte[(512 - data.Length % 512) % 512]);
    }

    private static byte[] Octal(long value, int width) => Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(width - 1, '0') + "\0");

    private static void Remove(Dictionary<string, byte[]?> files, string path)
    {
        files.Remove(path);
        foreach (var below in files.Keys.Where(k => k.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
            files.Remove(below);
    }

    // Every parent folder of every path exists in the tree.
    private static SortedDictionary<string, byte[]?> Normalize(Dictionary<string, byte[]?> files)
    {
        var tree = new SortedDictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var (path, content) in files)
        {
            var clean = path.Trim('/');
            if (clean.Length == 0)
                continue;
            tree[clean] = content;
            for (var parent = ParentOf(clean); parent.Length > 0; parent = ParentOf(parent))
                tree.TryAdd(parent, null);
        }
        return tree;
    }

    private static string ParentOf(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private static byte[] WriteSnapshot(SortedDictionary<string, byte[]?> tree)
    {
        var text = new StringBuilder(Magic);
        foreach (var (path, content) in tree)
            text.Append(content is null ? "D\t" : "F\t").Append(path).Append('\t').Append(content is null ? "" : Hash(content)).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static Dictionary<string, string>? ReadSnapshot(byte[]? snapshot)
    {
        if (snapshot is not { Length: > 0 })
            return null;
        var text = Encoding.UTF8.GetString(snapshot);
        if (!text.StartsWith(Magic, StringComparison.Ordinal))
            return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text[Magic.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length == 3 && parts[0] == "F")
                result[parts[1]] = parts[2];
        }
        return result;
    }
}
