using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace WslBackupManager.Core.Backups;

/// <summary>What <see cref="ImportFilter"/> changed in an archive on its way to WSL (v0.14.1).</summary>
public sealed record ImportFixes(int OldTimes, int RawNames, bool WslConfSetAside)
{
    public bool Any => OldTimes > 0 || RawNames > 0;

    /// <summary>For the result of a restore: what in it isn't quite as it was in the backup, and why.</summary>
    public string? Describe()
    {
        var parts = new List<string>();
        if (OldTimes > 0)
            parts.Add($"{OldTimes} {(OldTimes == 1 ? "item" : "items")} dated before 1970 now {(OldTimes == 1 ? "has" : "have")} the date 1 January 1970 (WSL's import can't take earlier dates)");
        if (RawNames > 0)
            parts.Add($"{RawNames} {(RawNames == 1 ? "name that isn't" : "names that aren't")} valid UTF-8 came back as {(RawNames == 1 ? "it was" : "they were")}, with the help of the app (WSL's import refuses them)");
        return parts.Count == 0 ? null : string.Join("; ", parts) + ".";
    }
}

/// <summary>
/// A tar backup made ready for <c>wsl --import</c> as it streams through, every entry otherwise copied byte for byte (v0.14.1). WSL
/// 3.0.3's import (bsdtar) refuses an archive with a file dated before 1970, and a live backup (GNU tar) with a file name that isn't
/// valid UTF-8, though the backup itself is fine (measured): the dates become 1970-01-01, and such names are marked as raw bytes
/// (<c>hdrcharset=BINARY</c>, which bsdtar takes as they are). For a restore test, a /etc/wsl.conf that keeps the distro's own
/// /etc/fstab from mounting anything (WSL has no registry flag for that) is added at the end, where it takes the place of the one
/// in the backup.
/// </summary>
public sealed class ImportFilter
{
    private const int Block = 512;
    private static readonly string[] TimeKeys = ["mtime", "atime", "ctime", "LIBARCHIVE.creationtime"];
    private static readonly string[] NameKeys = ["path", "linkpath", "uname", "gname"];

    /// <summary>Dates before 1970 (in extended headers or in the header itself) become 0, 1 January 1970.</summary>
    public bool FixOldTimes { get; init; } = true;

    /// <summary>Names in extended headers that aren't valid UTF-8 are marked as raw bytes.</summary>
    public bool FixRawNames { get; init; } = true;

    /// <summary>
    /// Given the backup's /etc/wsl.conf (null when it has none), the one the restored distro gets; null leaves it alone. Added at the end
    /// of the archive: a later entry with the same name takes the place of the earlier one when tar unpacks it.
    /// </summary>
    public Func<string?, string>? ReplaceWslConf { get; init; }

    /// <summary>
    /// Copies the tar archive <paramref name="input"/> (uncompressed) to <paramref name="output"/> with the changes made. Throws
    /// <see cref="InvalidDataException"/> for an archive that is damaged or ends half way, so a caller that checks it this way first
    /// (with <see cref="Stream.Null"/> as the output) knows before anything is imported.
    /// </summary>
    public async Task<ImportFixes> CopyAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        var block = new byte[Block];
        var buffer = new byte[1 << 20];
        int oldTimes = 0, rawNames = 0;
        string? wslConf = null;
        string? pendingPath = null;
        long? pendingSize = null;
        var pendingOld = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var got = await ReadAsync(input, block, ct);
            if (got == 0)
                break; // no end-of-archive marker: tolerated, as tar does
            if (got < Block)
                throw new InvalidDataException("The archive ends in the middle of a header.");
            if (IsZero(block))
                break;
            Verify(block);
            var type = (char)block[156];
            var size = Number(block, 124, 12);
            switch (type)
            {
                case 'x':
                {
                    var data = await ReadDataAsync(input, size, ct);
                    var records = ParseRecords(data);
                    var changed = false;
                    var raw = false;
                    for (var i = 0; i < records.Count; i++)
                    {
                        var (key, value) = records[i];
                        if (FixOldTimes && TimeKeys.Contains(key) && value.Length > 0 && value[0] == (byte)'-')
                        {
                            records[i] = (key, "0"u8.ToArray());
                            changed = true;
                            pendingOld |= key == "mtime";
                        }
                        if (FixRawNames && NameKeys.Contains(key) && !Utf8.IsValid(value))
                            raw = true;
                        if (key == "path")
                            pendingPath = Encoding.UTF8.GetString(value);
                        if (key == "size" && long.TryParse(Encoding.ASCII.GetString(value), NumberStyles.None, CultureInfo.InvariantCulture, out var paxSize))
                            pendingSize = paxSize;
                    }
                    if (raw && !records.Any(r => r.Key == "hdrcharset"))
                    {
                        records.Insert(0, ("hdrcharset", "BINARY"u8.ToArray()));
                        rawNames++;
                        changed = true;
                    }
                    if (changed)
                    {
                        var rebuilt = BuildRecords(records);
                        var header = (byte[])block.Clone();
                        WriteOctal(header, 124, 12, rebuilt.Length);
                        WriteChecksum(header);
                        await output.WriteAsync(header, ct);
                        await WritePaddedAsync(output, rebuilt, ct);
                    }
                    else
                    {
                        await output.WriteAsync(block, ct);
                        await WritePaddedAsync(output, data, ct);
                    }
                    continue;
                }
                case 'g':
                    await output.WriteAsync(block, ct);
                    await WritePaddedAsync(output, await ReadDataAsync(input, size, ct), ct);
                    continue;
                case 'L' or 'K':
                {
                    // GNU's long name and long link name, for the entry that follows.
                    var data = await ReadDataAsync(input, size, ct);
                    if (type == 'L')
                        pendingPath = DecodeNul(data);
                    await output.WriteAsync(block, ct);
                    await WritePaddedAsync(output, data, ct);
                    continue;
                }
            }

            // An entry: its dates may be in the header itself, in GNU's form for numbers that don't fit (negative ones among them).
            var gnu = IsGnu(block);
            var touched = false;
            foreach (var at in gnu ? new[] { 136, 345, 357 } : [136])
            {
                if (FixOldTimes && (block[at] & 0xC0) == 0xC0)
                {
                    WriteOctal(block, at, 12, 0);
                    touched = true;
                    pendingOld |= at == 136;
                }
            }
            if (touched)
                WriteChecksum(block);
            if (pendingOld)
                oldTimes++;
            var name = Normalize(pendingPath ?? HeaderName(block));
            await output.WriteAsync(block, ct);
            if (type == 'S' && gnu && block[482] != 0)
            {
                // Old GNU sparse files: more of the map follows the header, a block at a time.
                while (true)
                {
                    if (await ReadAsync(input, block, ct) < Block)
                        throw new InvalidDataException("The archive ends in the middle of a sparse-file header.");
                    await output.WriteAsync(block, ct);
                    if (block[504] == 0)
                        break;
                }
            }
            // A hard link and a folder carry no data, whatever their size says (how GNU tar, and the app's reader, see it).
            var stored = type is '1' or '5' ? 0 : pendingSize ?? size;
            if (ReplaceWslConf is not null && name == "etc/wsl.conf" && type is '0' or '\0' or '7' && stored <= 1 << 20)
            {
                var data = await ReadDataAsync(input, stored, ct);
                wslConf = Encoding.UTF8.GetString(data);
                await WritePaddedAsync(output, data, ct);
            }
            else
            {
                await CopyDataAsync(input, output, stored, buffer, ct);
            }
            pendingPath = null;
            pendingSize = null;
            pendingOld = false;
        }
        if (pendingPath is not null || pendingSize is not null)
            throw new InvalidDataException("The archive ends right after an extended header, with no entry for it.");

        var replaced = false;
        if (ReplaceWslConf is not null)
        {
            var content = Encoding.UTF8.GetBytes(ReplaceWslConf(wslConf));
            await output.WriteAsync(FileHeader("./etc/wsl.conf", content.Length), ct);
            await WritePaddedAsync(output, content, ct);
            replaced = true;
        }
        // The end-of-archive marker, whether the input had one or not.
        await output.WriteAsync(new byte[2 * Block], ct);
        return new ImportFixes(oldTimes, rawNames, replaced);
    }

    /// <summary>
    /// What a restore test's distro gets: its own wsl.conf, with WSL's mounting of Windows' drives and of /etc/fstab, running Windows programs,
    /// and systemd off (its fstab generator mounts what /etc/fstab lists, whatever WSL is told). The backup's boot command is left out too
    /// (v0.14.5): WSL runs it as root at the first start, and one that runs <c>mount -a</c> would still mount the Windows folders in fstab.
    /// </summary>
    public static string IsolatedWslConf(string? original)
    {
        var conf = Wsl.WslConf.Parse(original);
        conf.Set("boot", "command", null);
        conf.Set("boot", "systemd", "false");
        conf.Set("automount", "enabled", "false");
        conf.Set("automount", "mountFsTab", "false");
        conf.Set("interop", "enabled", "false");
        conf.Set("interop", "appendWindowsPath", "false");
        return conf.Text;
    }

    // ---- tar's pieces ----

    private static async Task<int> ReadAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await input.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    private static async Task<byte[]> ReadDataAsync(Stream input, long size, CancellationToken ct)
    {
        if (size is < 0 or > 64L << 20)
            throw new InvalidDataException("An extended header in the archive is damaged (its size is out of range).");
        var padded = (size + Block - 1) / Block * Block;
        var buffer = new byte[padded];
        if (await ReadAsync(input, buffer, ct) < padded)
            throw new InvalidDataException("The archive ends in the middle of an entry.");
        return buffer[..(int)size];
    }

    private static async Task CopyDataAsync(Stream input, Stream output, long size, byte[] buffer, CancellationToken ct)
    {
        if (size < 0)
            throw new InvalidDataException("A header in the archive is damaged (a size is negative).");
        var remaining = (size + Block - 1) / Block * Block;
        while (remaining > 0)
        {
            var n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (n == 0)
                throw new InvalidDataException("The archive ends in the middle of an entry.");
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            remaining -= n;
        }
    }

    private static async Task WritePaddedAsync(Stream output, byte[] data, CancellationToken ct)
    {
        await output.WriteAsync(data, ct);
        var padding = (Block - data.Length % Block) % Block;
        if (padding > 0)
            await output.WriteAsync(new byte[padding], ct);
    }

    private static bool IsZero(byte[] b)
    {
        foreach (var v in b)
        {
            if (v != 0)
                return false;
        }
        return true;
    }

    private static bool IsGnu(byte[] b) => b[257] == 'u' && b[258] == 's' && b[259] == 't' && b[260] == 'a' && b[261] == 'r' && b[262] == ' ';

    private static bool IsPosix(byte[] b) => b[257] == 'u' && b[258] == 's' && b[259] == 't' && b[260] == 'a' && b[261] == 'r' && b[262] == 0;

    private static string HeaderName(byte[] b)
    {
        var name = DecodeNul(b.AsSpan(0, 100));
        return IsPosix(b) && DecodeNul(b.AsSpan(345, 155)) is { Length: > 0 } prefix ? prefix + "/" + name : name;
    }

    private static string DecodeNul(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private static string Normalize(string name)
    {
        while (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        return name.TrimStart('/');
    }

    private static void Verify(byte[] b)
    {
        var stored = Number(b, 148, 8);
        long unsigned = 0, signed = 0;
        for (var i = 0; i < Block; i++)
        {
            var v = i is >= 148 and < 156 ? (byte)' ' : b[i];
            unsigned += v;
            signed += (sbyte)v;
        }
        if (stored != unsigned && stored != signed)
            throw new InvalidDataException("A header in the archive is damaged (its checksum doesn't match).");
    }

    private static void WriteChecksum(byte[] b)
    {
        for (var i = 148; i < 156; i++)
            b[i] = (byte)' ';
        long sum = 0;
        foreach (var v in b)
            sum += v;
        var digits = Convert.ToString(sum, 8).PadLeft(6, '0');
        Encoding.ASCII.GetBytes(digits, b.AsSpan(148, 6));
        b[154] = 0;
        b[155] = (byte)' ';
    }

    /// <summary>Octal digits, or GNU's base-256 form (high bit set, the next bit the sign).</summary>
    internal static long Number(byte[] b, int at, int length)
    {
        if ((b[at] & 0x80) != 0)
        {
            long value = (b[at] & 0x40) != 0 ? -1 : b[at] & 0x3F;
            for (var i = 1; i < length; i++)
                value = value << 8 | b[at + i];
            return value;
        }
        long result = 0;
        var seen = false;
        for (var i = 0; i < length; i++)
        {
            var c = b[at + i];
            if (c is 0 or (byte)' ')
            {
                if (seen)
                    break;
                continue;
            }
            if (c is < (byte)'0' or > (byte)'7')
                throw new InvalidDataException("A header in the archive is damaged (a number in it isn't one).");
            seen = true;
            result = result * 8 + (c - '0');
        }
        return result;
    }

    private static void WriteOctal(byte[] b, int at, int length, long value)
    {
        var digits = Convert.ToString(value, 8).PadLeft(length - 1, '0');
        if (digits.Length > length - 1)
            throw new InvalidDataException("A number is too big for its place in a tar header.");
        Encoding.ASCII.GetBytes(digits, b.AsSpan(at, length - 1));
        b[at + length - 1] = 0;
    }

    /// <summary>"&lt;length&gt; &lt;key&gt;=&lt;value&gt;\n" records, the values kept as bytes (xattrs and raw names aren't text).</summary>
    internal static List<(string Key, byte[] Value)> ParseRecords(byte[] data)
    {
        var records = new List<(string, byte[])>();
        var at = 0;
        while (at < data.Length)
        {
            var space = Array.IndexOf(data, (byte)' ', at);
            if (space <= at || !int.TryParse(Encoding.ASCII.GetString(data, at, space - at), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length <= space - at + 1 || at + length > data.Length || data[at + length - 1] != (byte)'\n')
                throw new InvalidDataException("An extended header in the archive is damaged.");
            var eq = Array.IndexOf(data, (byte)'=', space + 1, at + length - 1 - (space + 1));
            if (eq <= space + 1)
                throw new InvalidDataException("An extended header in the archive is damaged.");
            records.Add((Encoding.UTF8.GetString(data, space + 1, eq - space - 1), data[(eq + 1)..(at + length - 1)]));
            at += length;
        }
        return records;
    }

    internal static byte[] BuildRecords(List<(string Key, byte[] Value)> records)
    {
        using var output = new MemoryStream();
        foreach (var (key, value) in records)
        {
            var body = Encoding.UTF8.GetByteCount(key) + 1 + value.Length + 1;
            // The length counts itself: find the number of digits that makes it add up.
            var length = body + 1 + 1;
            while (length != body + 1 + length.ToString(CultureInfo.InvariantCulture).Length)
                length = body + 1 + length.ToString(CultureInfo.InvariantCulture).Length;
            output.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture) + " "));
            output.Write(Encoding.UTF8.GetBytes(key + "="));
            output.Write(value);
            output.WriteByte((byte)'\n');
        }
        return output.ToArray();
    }

    /// <summary>A plain POSIX header for a regular file owned by root, readable by all.</summary>
    private static byte[] FileHeader(string name, long size)
    {
        var b = new byte[Block];
        Encoding.ASCII.GetBytes(name, b.AsSpan(0, Math.Min(name.Length, 99)));
        WriteOctal(b, 100, 8, Convert.ToInt32("644", 8));
        WriteOctal(b, 108, 8, 0);
        WriteOctal(b, 116, 8, 0);
        WriteOctal(b, 124, 12, size);
        WriteOctal(b, 136, 12, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        b[156] = (byte)'0';
        "ustar\000"u8.CopyTo(b.AsSpan(257));
        "root"u8.CopyTo(b.AsSpan(265));
        "root"u8.CopyTo(b.AsSpan(297));
        WriteChecksum(b);
        return b;
    }
}
