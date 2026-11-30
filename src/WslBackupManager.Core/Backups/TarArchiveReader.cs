using System.Globalization;
using System.Text;

namespace WslBackupManager.Core.Backups;

internal enum TarKind
{
    File,
    HardLink,
    SymbolicLink,
    CharDevice,
    BlockDevice,
    Directory,
    Fifo,

    /// <summary>GNU incremental "dumpdir": a folder whose data lists the names it held (v0.8 chains).</summary>
    DumpDir,
    Other,
}

/// <summary>One thing in a tar archive, with its extended headers already applied.</summary>
internal sealed class TarItem
{
    /// <summary>The full path as written; a sparse file has its real name here, not tar's "GNUSparseFile.N/name" stand-in.</summary>
    public required string Name { get; init; }
    public string? LinkName { get; init; }
    public required TarKind Kind { get; init; }
    public required char TypeFlag { get; init; }
    public int Mode { get; init; }
    public int Uid { get; init; }
    public int Gid { get; init; }
    public DateTimeOffset Modified { get; init; }

    /// <summary>What the file holds once unpacked (a sparse file's full length, holes included).</summary>
    public long Size { get; init; }
    public bool IsSparse { get; init; }

    /// <summary>The file's contents as they are on disk, holes read as zeros. Forward only; empty when there are none.</summary>
    public required Stream Data { get; init; }

    /// <summary>
    /// GNU tar's list of the names in a folder (an incremental backup): from the pax record GNU.dumpdir, or for a 'D' entry its data.
    /// Null for anything else, and for a 'D' entry until its <see cref="Data"/> has been read.
    /// </summary>
    public string? DumpDir { get; init; }

    /// <summary>The pax records that applied to this entry (extended attributes such as SCHILY.xattr.*, times, ...), in the order written.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Records { get; init; } = [];

    /// <summary>The records of this entry's own extended header (not the global ones).</summary>
    internal IReadOnlyList<KeyValuePair<string, string>> LocalRecords { get; init; } = [];

    internal required Stream Stored { get; init; }
    internal required byte[] RawHeaders { get; init; }
    internal required long StoredSize { get; init; }

    /// <summary>False for a sparse entry in the old GNU form, whose headers go on after the main one: it can't be copied under another name.</summary>
    public bool CanCopyUnderAnotherName => TypeFlag != 'S';

    /// <summary>
    /// No extended header (its own or a global one) names this entry or its link: its name is the one in its main header, which this
    /// reader and tar read alike.
    /// </summary>
    internal bool NamedByMainHeader => !Records.Any(r => r.Key is "path" or "linkpath" or "GNU.sparse.name");

    /// <summary>An extended header (its own or a global one) gives its size: a copy as it is could be framed differently by tar (v0.14.5).</summary>
    internal bool SizedByExtendedHeader => Records.Any(r => r.Key == "size");

    /// <summary>
    /// The entry exactly as it is in the archive (headers, data, padding). Use it before reading <see cref="Data"/>. With
    /// <paramref name="newName"/> the copy goes by that name and by <see cref="LinkName"/> as its link: one extended header of ours
    /// replaces the entry's own and says both, so tar can't take another name from the backup than the one this reader gave it
    /// (v0.14.2: tar reads only the last of several extended headers, and global ones and GNU.sparse.name its own way).
    /// </summary>
    public async Task CopyRawAsync(Stream output, CancellationToken ct, string? newName = null)
    {
        if (newName is not null)
        {
            if (!CanCopyUnderAnotherName)
                throw new NotSupportedException("A sparse entry in the old GNU form can't be copied under another name.");
            // One extended header with everything the entry had (extended attributes, sparse records, times, size) and the new name: tar
            // reads only the last of several extended headers in a row, so the entry's own can't just be followed by another.
            // A sparse entry in the pax 1.0 form is named by GNU.sparse.name (its main header holds a stand-in); anything else by path. The
            // GNU.sparse.* records of an entry this reader didn't take for sparse go: tar would take them as a name, or a sparse map.
            var nameKey = IsSparse && LocalRecords.Any(r => r.Key == "GNU.sparse.name") ? "GNU.sparse.name" : "path";
            // The records byte for byte as they were: an extended attribute such as security.capability is binary, and turned into text
            // and back it came out changed (v0.14.1).
            var records = LocalRecordBytes()
                .Where(r => r.Key is not ("path" or "linkpath" or "GNU.sparse.name" or "size") && (IsSparse || !r.Key.StartsWith("GNU.sparse.", StringComparison.Ordinal)))
                .ToList();
            // The size this reader framed the data by, said outright (v0.14.5): it may have come from a global header, which isn't copied,
            // or from an earlier extended header of the entry's, and tar must read exactly the bytes that follow, not fewer (the rest would
            // be taken for entries of their own) or more.
            records.Add(("size", System.Text.Encoding.ASCII.GetBytes(StoredSize.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            records.Add((nameKey, System.Text.Encoding.UTF8.GetBytes(newName)));
            if (LinkName is not null)
                records.Add(("linkpath", System.Text.Encoding.UTF8.GetBytes(LinkName)));
            var body = ImportFilter.BuildRecords(records);
            var header = new byte[512];
            System.Text.Encoding.ASCII.GetBytes("PaxHeaders/wbm").CopyTo(header, 0);
            System.Text.Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
            System.Text.Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
            System.Text.Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
            System.Text.Encoding.ASCII.GetBytes(Convert.ToString(body.Length, 8).PadLeft(11, '0') + "\0").CopyTo(header, 124);
            System.Text.Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
            header[156] = (byte)'x';
            System.Text.Encoding.ASCII.GetBytes("ustar\0" + "00").CopyTo(header, 257);
            for (var i = 148; i < 156; i++)
                header[i] = (byte)' ';
            var sum = 0;
            foreach (var b in header)
                sum += b;
            System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            await output.WriteAsync(header, ct);
            await output.WriteAsync(body, ct);
            await output.WriteAsync(new byte[(512 - body.Length % 512) % 512], ct);
            await output.WriteAsync(RawHeaders.AsMemory(RawHeaders.Length - 512, 512), ct);
        }
        else
        {
            // Copied as it is, tar frames the data by these headers alone; a size from a global header (dropped) or from several extended
            // headers (tar reads one) could make it read a different length than was copied (v0.14.5).
            if (SizedByExtendedHeader)
                throw new NotSupportedException("An entry whose size is given by an extended header can only be copied under its own name with a header of ours.");
            await output.WriteAsync(RawHeaders, ct);
        }
        var buffer = new byte[1 << 16];
        int n;
        while ((n = await Stored.ReadAsync(buffer, ct)) > 0)
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
        var padding = (int)((512 - StoredSize % 512) % 512);
        if (padding > 0)
            await output.WriteAsync(new byte[padding], ct);
    }

    /// <summary>The records of the entry's own extended headers, read again from its raw headers: the values as bytes, not text.</summary>
    private List<(string Key, byte[] Value)> LocalRecordBytes()
    {
        var records = new List<(string Key, byte[] Value)>();
        var at = 0;
        // Everything before the entry's own header, which is the last block.
        while (at + 512 <= RawHeaders.Length - 512)
        {
            var block = RawHeaders.AsSpan(at, 512).ToArray();
            var size = ImportFilter.Number(block, 124, 12);
            var padded = (int)((size + 511) / 512 * 512);
            if (block[156] == (byte)'x')
                records.AddRange(ImportFilter.ParseRecords(RawHeaders[(at + 512)..(at + 512 + (int)size)]));
            at += 512 + padded;
        }
        return records;
    }
}

/// <summary>
/// Reads tar archives front to back: ustar, pax (extended headers, including GNU's sparse-file records), GNU long names, GNU sparse
/// ('S') and GNU dumpdirs. .NET's own reader rejects the extended header GNU tar writes for a sparse file, and that is a backup
/// made with --sparse, which every live backup is.
/// </summary>
internal sealed class TarArchiveReader(Stream stream, bool leaveOpen = false) : IDisposable, IAsyncDisposable
{
    private const int Block = 512;
    private const int MaxHeaderData = 16 << 20;

    private readonly byte[] _block = new byte[Block];
    private readonly List<(string Key, string Value)> _global = [];
    private EntryStream? _stored;
    private bool _done;

    /// <summary>The next item, or null at the end of the archive. A truncated archive throws <see cref="EndOfStreamException"/>, a bad header <see cref="InvalidDataException"/>.</summary>
    /// <summary>The archive ended with tar's end-of-archive marker (zero blocks), not just where the file stopped: it wasn't cut short.</summary>
    public bool SawEndMarker { get; private set; }

    public async ValueTask<TarItem?> NextAsync(CancellationToken ct = default)
    {
        if (_stored is not null)
        {
            await SkipAsync(_stored.Remaining + _stored.Padding, ct);
            _stored = null;
        }
        if (_done)
            return null;

        var raw = new MemoryStream();
        var local = new List<(string Key, string Value)>();
        string? longName = null, longLink = null;
        while (true)
        {
            var got = await ReadUpToAsync(_block, ct);
            if (got == 0 && raw.Length == 0)
            {
                // The end of the file with no end-of-archive marker: tolerated, like other readers do.
                _done = true;
                return null;
            }
            if (got < Block)
                throw new EndOfStreamException("The archive ends in the middle of a header.");
            if (IsZero(_block))
            {
                if (raw.Length > 0)
                    throw new InvalidDataException("The archive ends right after an extended header, with no entry for it.");
                _done = true;
                SawEndMarker = true;
                return null;
            }
            var header = ParseHeader(_block);
            var keep = header.TypeFlag != 'g';
            if (keep)
                raw.Write(_block);
            switch (header.TypeFlag)
            {
                case 'x' or 'g':
                {
                    var data = await ReadAllAsync(header.Size, keep ? raw : null, ct);
                    var records = ParsePax(data);
                    if (header.TypeFlag == 'g')
                        _global.AddRange(records);
                    else
                        local.AddRange(records);
                    continue;
                }
                case 'L' or 'K' or 'N':
                {
                    var data = await ReadAllAsync(header.Size, keep ? raw : null, ct);
                    var text = DecodeString(data, 0, data.Length);
                    if (header.TypeFlag == 'K')
                        longLink = text;
                    else
                        longName = text;
                    continue;
                }
            }
            return await BuildAsync(header, raw, local, longName, longLink, ct);
        }
    }

    private async ValueTask<TarItem> BuildAsync(Header header, MemoryStream raw, List<(string Key, string Value)> local, string? longName, string? longLink, CancellationToken ct)
    {
        var records = new List<(string Key, string Value)>(_global.Count + local.Count);
        records.AddRange(_global);
        records.AddRange(local);
        string? Last(string key) => records.LastOrDefault(r => r.Key == key) is { Key: not null } r ? r.Value : null;

        var name = longName ?? header.Name;
        var link = longLink ?? header.LinkName;
        if (Last("path") is { } pathRecord)
            name = pathRecord;
        if (Last("linkpath") is { } linkRecord)
            link = linkRecord;

        var storedSize = header.Size;
        if (Last("size") is { } sizeRecord)
            storedSize = ParseDecimal(sizeRecord, "size");
        var uid = Last("uid") is { } uidRecord ? ParseDecimal(uidRecord, "uid") : header.Uid;
        var gid = Last("gid") is { } gidRecord ? ParseDecimal(gidRecord, "gid") : header.Gid;
        var modified = Last("mtime") is { } mtimeRecord ? ParseTime(mtimeRecord) : header.Modified;

        var kind = header.TypeFlag switch
        {
            '0' or '\0' or '7' or 'S' => TarKind.File,
            '1' => TarKind.HardLink,
            '2' => TarKind.SymbolicLink,
            '3' => TarKind.CharDevice,
            '4' => TarKind.BlockDevice,
            '5' => TarKind.Directory,
            '6' => TarKind.Fifo,
            'D' => TarKind.DumpDir,
            _ => TarKind.Other,
        };
        // A hard link carries no data, whatever its size field says (that is how GNU tar reads it); neither does a folder.
        if (header.TypeFlag is '1' or '5')
            storedSize = 0;

        // GNU sparse files, in the three ways tar has written them.
        List<(long Offset, long Length)>? map = null;
        var mapInData = false;
        long realSize = storedSize;
        var sparse = false;
        if (header.TypeFlag == 'S')
        {
            sparse = true;
            realSize = header.RealSize;
            map = new List<(long, long)>(header.SparseMap);
            var more = header.HasExtension;
            while (more)
            {
                var got = await ReadUpToAsync(_block, ct);
                if (got < Block)
                    throw new EndOfStreamException("The archive ends in the middle of a sparse-file header.");
                raw.Write(_block);
                for (var i = 0; i < 21; i++)
                {
                    var (offset, length) = ReadSparseDescriptor(_block, i * 24);
                    if (length > 0 || offset > 0)
                        map.Add((offset, length));
                }
                more = _block[504] != 0;
            }
        }
        else if (kind == TarKind.File && Last("GNU.sparse.major") is { } major)
        {
            sparse = true;
            if (major != "1" || Last("GNU.sparse.minor") is not ("0" or null))
                throw new InvalidDataException($"Sparse file format {major}.{Last("GNU.sparse.minor")} is not one this can read.");
            mapInData = true;
            realSize = ParseDecimal(Last("GNU.sparse.realsize") ?? throw new InvalidDataException("A sparse file has no real size."), "GNU.sparse.realsize");
            name = Last("GNU.sparse.name") ?? name;
        }
        else if (kind == TarKind.File && (Last("GNU.sparse.map") is not null || Last("GNU.sparse.numblocks") is not null))
        {
            sparse = true;
            realSize = ParseDecimal(Last("GNU.sparse.realsize") ?? Last("GNU.sparse.size") ?? throw new InvalidDataException("A sparse file has no real size."), "GNU.sparse.size");
            name = Last("GNU.sparse.name") ?? name;
            map = [];
            if (Last("GNU.sparse.map") is { } text)
            {
                var numbers = text.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (numbers.Length % 2 != 0)
                    throw new InvalidDataException("A sparse file's map is cut short.");
                for (var i = 0; i < numbers.Length; i += 2)
                    map.Add((ParseDecimal(numbers[i], "GNU.sparse.map"), ParseDecimal(numbers[i + 1], "GNU.sparse.map")));
            }
            else
            {
                // The older form: the same two records over and over, in order.
                long? offset = null;
                foreach (var (key, value) in records)
                {
                    if (key == "GNU.sparse.offset")
                        offset = ParseDecimal(value, key);
                    else if (key == "GNU.sparse.numbytes" && offset is { } o)
                    {
                        map.Add((o, ParseDecimal(value, key)));
                        offset = null;
                    }
                }
            }
        }

        if (storedSize < 0)
            throw new InvalidDataException("An entry has a negative size.");
        var entryStream = new EntryStream(stream, storedSize, name);
        _stored = entryStream;
        Stream data = sparse ? new SparseStream(entryStream, realSize, map, mapInData, name) : entryStream;
        return new TarItem
        {
            Name = name,
            LinkName = string.IsNullOrEmpty(link) ? null : link,
            Kind = kind,
            TypeFlag = header.TypeFlag,
            Mode = header.Mode,
            Uid = (int)uid,
            Gid = (int)gid,
            Modified = modified,
            Size = kind is TarKind.File or TarKind.DumpDir ? realSize : 0,
            IsSparse = sparse,
            DumpDir = Last("GNU.dumpdir"),
            Records = records.Select(r => KeyValuePair.Create(r.Key, r.Value)).ToList(),
            LocalRecords = local.Select(r => KeyValuePair.Create(r.Key, r.Value)).ToList(),
            Data = data,
            Stored = entryStream,
            RawHeaders = raw.ToArray(),
            StoredSize = storedSize,
        };
    }

    // ---- headers ----

    private readonly record struct Header(string Name, string? LinkName, char TypeFlag, int Mode, long Uid, long Gid, long Size, DateTimeOffset Modified,
        long RealSize, bool HasExtension, (long Offset, long Length)[] SparseMap);

    private static Header ParseHeader(byte[] b)
    {
        var stored = ParseOctal(b, 148, 8, "checksum");
        long unsigned = 0, signed = 0;
        for (var i = 0; i < Block; i++)
        {
            var v = i is >= 148 and < 156 ? (byte)' ' : b[i];
            unsigned += v;
            signed += (sbyte)v;
        }
        if (stored != unsigned && stored != signed)
            throw new InvalidDataException("A header in the archive is damaged (its checksum doesn't match).");

        var type = (char)b[156];
        var name = DecodeString(b, 0, 100);
        // "ustar\0" + "00" (POSIX) has a prefix field; GNU's "ustar  \0" uses those bytes for other things.
        var posix = b[257] == 'u' && b[258] == 's' && b[259] == 't' && b[260] == 'a' && b[261] == 'r' && b[262] == 0;
        if (posix && DecodeString(b, 345, 155) is { Length: > 0 } prefix)
            name = prefix + "/" + name;
        var gnu = b[257] == 'u' && b[258] == 's' && b[259] == 't' && b[260] == 'a' && b[261] == 'r' && b[262] == ' ';

        var sparse = new List<(long, long)>();
        long realSize = 0;
        var extension = false;
        if (type == 'S' && gnu)
        {
            for (var i = 0; i < 4; i++)
            {
                var (offset, length) = ReadSparseDescriptor(b, 386 + i * 24);
                if (length > 0 || offset > 0)
                    sparse.Add((offset, length));
            }
            extension = b[482] != 0;
            realSize = ParseOctal(b, 483, 12, "real size");
        }
        return new Header(
            name, DecodeString(b, 157, 100), type,
            (int)(ParseOctal(b, 100, 8, "mode") & 0xFFF),
            ParseOctal(b, 108, 8, "uid"), ParseOctal(b, 116, 8, "gid"), ParseOctal(b, 124, 12, "size"),
            FromUnix(ParseOctal(b, 136, 12, "time")),
            realSize, extension, [.. sparse]);
    }

    private static (long Offset, long Length) ReadSparseDescriptor(byte[] b, int at) =>
        (ParseOctal(b, at, 12, "sparse offset"), ParseOctal(b, at + 12, 12, "sparse length"));

    /// <summary>Octal digits, or the base-256 form (high bit set) that GNU tar uses for numbers that don't fit.</summary>
    private static long ParseOctal(byte[] b, int at, int length, string what)
    {
        if ((b[at] & 0x80) != 0)
        {
            long value = b[at] & 0x7F;
            if ((b[at] & 0x40) != 0)
                value = -1;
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
                throw new InvalidDataException($"A header in the archive is damaged (the {what} isn't a number).");
            seen = true;
            if (result > long.MaxValue >> 3)
                throw new InvalidDataException($"A header in the archive is damaged (the {what} is too big).");
            result = result * 8 + (c - '0');
        }
        return result;
    }

    private static string DecodeString(byte[] b, int at, int length)
    {
        var end = Array.IndexOf(b, (byte)0, at, length);
        return Encoding.UTF8.GetString(b, at, (end < 0 ? at + length : end) - at);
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

    // ---- extended headers ----

    private static List<(string Key, string Value)> ParsePax(byte[] data)
    {
        var records = new List<(string, string)>();
        var at = 0;
        while (at < data.Length)
        {
            // "<length> <key>=<value>\n", the length counting the whole record, itself included.
            var space = Array.IndexOf(data, (byte)' ', at);
            if (space <= at || !long.TryParse(Encoding.ASCII.GetString(data, at, space - at), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length <= space - at + 1 || at + length > data.Length || data[(int)(at + length - 1)] != (byte)'\n')
                throw new InvalidDataException("An extended header in the archive is damaged.");
            var record = Encoding.UTF8.GetString(data, space + 1, (int)(at + length - 1 - (space + 1)));
            var eq = record.IndexOf('=');
            if (eq <= 0)
                throw new InvalidDataException("An extended header in the archive is damaged.");
            records.Add((record[..eq], record[(eq + 1)..]));
            at += (int)length;
        }
        return records;
    }

    private static long ParseDecimal(string text, string what) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException($"An extended header in the archive is damaged ({what} isn't a number).");

    private static DateTimeOffset ParseTime(string text)
    {
        var dot = text.IndexOf('.');
        var whole = dot < 0 ? text : text[..dot];
        if (!long.TryParse(whole, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds))
            throw new InvalidDataException("An extended header in the archive is damaged (a time isn't a number).");
        long ticks = 0;
        if (dot >= 0 && text.Length > dot + 1)
        {
            var digits = text[(dot + 1)..].PadRight(7, '0')[..7];
            if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var fraction))
                ticks = seconds < 0 ? -fraction : fraction;
        }
        return FromUnix(seconds).AddTicks(ticks);
    }

    private static DateTimeOffset FromUnix(long seconds) =>
        seconds is >= -62135596800 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.UnixEpoch;

    // ---- reading ----

    private async ValueTask<byte[]> ReadAllAsync(long size, MemoryStream? raw, CancellationToken ct)
    {
        if (size is < 0 or > MaxHeaderData)
            throw new InvalidDataException("An extended header in the archive is damaged (its size is not believable).");
        var padded = (int)((size + Block - 1) / Block * Block);
        var buffer = new byte[padded];
        if (await ReadUpToAsync(buffer, ct) < padded)
            throw new EndOfStreamException("The archive ends in the middle of an extended header.");
        raw?.Write(buffer);
        return buffer.AsSpan(0, (int)size).ToArray();
    }

    private async ValueTask<int> ReadUpToAsync(byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    private async ValueTask SkipAsync(long count, CancellationToken ct)
    {
        if (count <= 0)
            return;
        if (stream.CanSeek && stream.Position + count <= stream.Length)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }
        var scratch = new byte[1 << 16];
        while (count > 0)
        {
            var n = await stream.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, count)), ct);
            if (n == 0)
                throw new EndOfStreamException("The archive ends in the middle of an entry.");
            count -= n;
        }
    }

    public void Dispose()
    {
        if (!leaveOpen)
            stream.Dispose();
    }

    public ValueTask DisposeAsync() => leaveOpen ? ValueTask.CompletedTask : stream.DisposeAsync();

    // ---- what an item's data is read through ----

    /// <summary>The bytes an entry has in the archive; the reader skips whatever is left of them (and the padding) to find the next entry.</summary>
    private sealed class EntryStream(Stream inner, long size, string name) : Stream
    {
        private readonly long _size = size;
        public long Remaining { get; private set; } = size;
        public int Padding { get; } = (int)((512 - size % 512) % 512);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _size;
        public override long Position { get => _size - Remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Remaining == 0 || buffer.IsEmpty)
                return 0;
            var n = inner.Read(buffer[..(int)Math.Min(buffer.Length, Remaining)]);
            return Took(n);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Remaining == 0 || buffer.IsEmpty)
                return 0;
            var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, Remaining)], cancellationToken);
            return Took(n);
        }

        private int Took(int n)
        {
            if (n == 0)
                throw new EndOfStreamException($"The archive ends in the middle of '{name}'.");
            Remaining -= n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A sparse file read as a whole: zeros where it has holes, the stored pieces where it has data.</summary>
    private sealed class SparseStream(EntryStream stored, long realSize, List<(long Offset, long Length)>? map, bool mapInData, string name) : Stream
    {
        private List<(long Offset, long Length)>? _map = mapInData ? null : Checked(map ?? [], realSize);
        private long _position;
        private int _index;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => realSize;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _map ??= await ReadMapAsync(cancellationToken);
            if (_position >= realSize || buffer.IsEmpty)
                return 0;
            while (_index < _map.Count && _map[_index].Length == 0)
                _index++;
            if (_index >= _map.Count || _position < _map[_index].Offset)
            {
                var holeEnd = _index < _map.Count ? _map[_index].Offset : realSize;
                var n = (int)Math.Min(buffer.Length, holeEnd - _position);
                buffer.Span[..n].Clear();
                _position += n;
                return n;
            }
            var (offset, length) = _map[_index];
            var want = (int)Math.Min(buffer.Length, offset + length - _position);
            var read = await stored.ReadAsync(buffer[..want], cancellationToken);
            if (read == 0)
                throw new InvalidDataException($"The sparse file '{name}' has less data stored than its map says.");
            _position += read;
            if (_position == offset + length)
                _index++;
            return read;
        }

        /// <summary>Format 1.0 keeps the map at the start of the data: the number of pieces, then an offset and a length for each, one per line, padded to a block.</summary>
        private async ValueTask<List<(long Offset, long Length)>> ReadMapAsync(CancellationToken ct)
        {
            var text = new List<byte>();
            var block = new byte[Block];
            var lines = 0;
            long? pieces = null;
            while (pieces is null || lines < 1 + 2 * pieces)
            {
                if (await ReadFullAsync(block, ct) < Block)
                    throw new EndOfStreamException($"The archive ends in the middle of the sparse map of '{name}'.");
                text.AddRange(block);
                lines = text.Count(b => b == (byte)'\n');
                if (pieces is null && lines >= 1)
                {
                    var first = Encoding.ASCII.GetString([.. text.TakeWhile(b => b != (byte)'\n')]);
                    if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 4_000_000)
                        throw new InvalidDataException($"The sparse map of '{name}' is damaged.");
                    pieces = n;
                }
                if (text.Count > 64 << 20)
                    throw new InvalidDataException($"The sparse map of '{name}' is damaged.");
            }
            var numbers = Encoding.ASCII.GetString([.. text]).Split('\n').Take(1 + 2 * (int)pieces!).Skip(1).ToArray();
            var list = new List<(long, long)>();
            for (var i = 0; i < numbers.Length; i += 2)
            {
                if (!long.TryParse(numbers[i], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                    || !long.TryParse(numbers[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                    throw new InvalidDataException($"The sparse map of '{name}' is damaged.");
                list.Add((offset, length));
            }
            return Checked(list, realSize);
        }

        private async ValueTask<int> ReadFullAsync(byte[] buffer, CancellationToken ct)
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var n = stored.Remaining == 0 ? 0 : await stored.ReadAsync(buffer.AsMemory(total), ct);
                if (n == 0)
                    break;
                total += n;
            }
            return total;
        }

        private static List<(long Offset, long Length)> Checked(List<(long Offset, long Length)> list, long real)
        {
            long end = 0;
            foreach (var (offset, length) in list)
            {
                if (offset < end || length < 0 || offset + length > real)
                    throw new InvalidDataException("A sparse file's map is damaged (pieces overlap or run past the end).");
                end = offset + length;
            }
            return list;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
