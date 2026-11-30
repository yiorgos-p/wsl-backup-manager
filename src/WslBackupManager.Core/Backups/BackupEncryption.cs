using System.Security.Cryptography;
using System.Text;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.Core.Backups;

/// <summary>
/// Encrypted backups (v0.11). A backup is sealed as it is written, in the off-site copies' format (<see cref="OffsiteCrypto"/>:
/// AES-256-GCM over 1 MiB segments, each authenticated, the end marked so a cut-off file fails), with a random salt, and named with
/// <see cref="Suffix"/> after its usual extension (<c>Ubuntu_20261108-101010.tar.gz.wbme</c>). Readers know one by its first bytes,
/// so a work file (<c>.partial</c>) is recognized too.
/// </summary>
public static class BackupEncryption
{
    /// <summary>
    /// A short text (a container's settings, which hold its environment: passwords, API keys) sealed with the backup key, for a note next
    /// to an encrypted backup (v0.14.1; it was written there in the clear). AES-256-GCM with a key of its own derived from the backup key,
    /// bound to what it belongs to (a container's name), so it can't be moved to another. "nonce|ciphertext|tag", base64.
    /// </summary>
    public static string SealText(string text, OffsiteKey key, string boundTo)
    {
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        var plain = System.Text.Encoding.UTF8.GetBytes(text);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new System.Security.Cryptography.AesGcm(TextKey(key), 16))
            aes.Encrypt(nonce, plain, cipher, tag, System.Text.Encoding.UTF8.GetBytes(boundTo));
        return Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    /// <summary>Opens what <see cref="SealText"/> sealed; a wrong key, another file's note or a change all throw <see cref="WbmException"/>.</summary>
    public static string OpenText(string sealedText, OffsiteKey key, string boundTo)
    {
        try
        {
            var all = Convert.FromBase64String(sealedText);
            if (all.Length < 28)
                throw new FormatException();
            var plain = new byte[all.Length - 28];
            using (var aes = new System.Security.Cryptography.AesGcm(TextKey(key), 16))
                aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(12, plain.Length), all.AsSpan(all.Length - 16), plain, System.Text.Encoding.UTF8.GetBytes(boundTo));
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new WbmException("The saved settings in the backup's note can't be opened: the note was changed or belongs to another backup.", ex);
        }
    }

    private static byte[] TextKey(OffsiteKey key) =>
        System.Security.Cryptography.HKDF.DeriveKey(System.Security.Cryptography.HashAlgorithmName.SHA256, key.ToArray(), 32, info: "WBM sealed note text v1"u8.ToArray());

    public const string Suffix = ".wbme";

    /// <summary>The path without <see cref="Suffix"/>, if it has it.</summary>
    public static string WithoutSuffix(string path) =>
        path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? path[..^Suffix.Length] : path;

    public static bool HasSuffix(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the file starts like an encrypted backup (its first 8 bytes).</summary>
    public static bool IsEncrypted(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> start = stackalloc byte[8];
            return file.ReadAtLeast(start, 8, throwOnEndOfStream: false) == 8 && start.SequenceEqual(OffsiteCrypto.Magic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The id of the key a file was sealed with, or null when it isn't an encrypted backup.</summary>
    public static string? KeyIdOf(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[OffsiteCrypto.HeaderSize];
            return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length ? OffsiteCrypto.ParseHeader(header)?.KeyId : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a backup file for reading: its plain bytes, decrypted as they are read when it is encrypted. Throws
    /// <see cref="BackupKeyMissingException"/> when its key isn't on this PC.
    /// </summary>
    /// <param name="fileBytesRead">How far into the file (as stored) reading has got, for progress.</param>
    public static Stream OpenRead(string path, IBackupKeySource? keys, Action<long>? fileBytesRead = null)
    {
        Stream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        try
        {
            Span<byte> start = stackalloc byte[8];
            var read = file.ReadAtLeast(start, 8, throwOnEndOfStream: false);
            file.Position = 0;
            if (fileBytesRead is not null)
                file = new ReadCountingStream(file, fileBytesRead);
            if (read < 8 || !start.SequenceEqual(OffsiteCrypto.Magic))
                return file;
            return DecryptingStream.Open(file, id => keys?.Find(id), path);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

/// <summary>Where the keys of encrypted backups are found.</summary>
public interface IBackupKeySource
{
    /// <summary>The key with this id, or null when it isn't on this PC.</summary>
    OffsiteKey? Find(string keyId);
}

/// <summary>An encrypted backup whose key isn't on this PC (or a new one that would need it). Enter the key (or the password) to read it.</summary>
public sealed class BackupKeyMissingException : WbmException
{
    private const string Unlock = "Unlock it with the recovery key or the password: Settings → Encryption → Unlock, or 'wbm encryption unlock'.";

    public BackupKeyMissingException(string keyId, string? file)
        : this(keyId, $"{(file is null ? "This backup" : $"'{Path.GetFileName(file)}'")} is encrypted with key {keyId}, which isn't on this PC. {Unlock}", true)
    {
    }

    private BackupKeyMissingException(string keyId, string message, bool _) : base(message) => KeyId = keyId;

    public string KeyId { get; }

    /// <summary>A backup isn't made: encryption is on and its key isn't here (it is never written unencrypted).</summary>
    public static BackupKeyMissingException ForNewBackups(string keyId, string? hint) =>
        new(keyId, $"Backups are encrypted with key {keyId}, which isn't on this PC, so none was made (a backup is never written unencrypted). {Unlock}{hint}", true);
}

/// <summary>
/// Writes the encrypted form of what is written to it (see <see cref="BackupEncryption"/>). Call <see cref="CompleteAsync"/> once
/// everything is written: only that seals the last segment, so a stream that is merely disposed (after a failure) leaves a file that
/// can't pass for a whole one.
/// </summary>
public sealed class EncryptingStream : Stream
{
    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly AesGcm _aes;
    private readonly byte[] _nonce = new byte[OffsiteCrypto.NonceSize];
    private readonly byte[] _buffer = new byte[OffsiteCrypto.SegmentSize];
    private readonly byte[] _sealed = new byte[OffsiteCrypto.SegmentSize + OffsiteCrypto.TagSize];
    private int _buffered;
    private uint _segment;
    private bool _headerWritten;
    private readonly byte[] _header;
    private bool _completed;
    private long _plainLength;

    /// <param name="salt">
    /// Null for a random one (a backup: each gets its own file key, so a (key, nonce) pair is never used twice). The off-site copies give
    /// their own, made from the content (<see cref="OffsiteCrypto.DeriveSalt"/>), so an upload can be resumed.
    /// </param>
    /// <param name="context">Bound into the file key (the off-site copies use their group and name): opened under another, it fails.</param>
    public EncryptingStream(Stream output, OffsiteKey key, bool leaveOpen = false, byte[]? salt = null, byte[]? context = null)
    {
        if (salt is not null && salt.Length != OffsiteCrypto.SaltSize)
            throw new ArgumentException($"The salt is {OffsiteCrypto.SaltSize} bytes.", nameof(salt));
        _output = output;
        _leaveOpen = leaveOpen;
        _header = new byte[OffsiteCrypto.HeaderSize];
        OffsiteCrypto.Magic.CopyTo(_header);
        key.IdBytes.CopyTo(_header.AsSpan(8));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_header.AsSpan(8 + OffsiteCrypto.KeyIdSize), OffsiteCrypto.SegmentSize);
        if (salt is null)
            RandomNumberGenerator.Fill(_header.AsSpan(OffsiteCrypto.HeaderSize - OffsiteCrypto.SaltSize));
        else
            salt.CopyTo(_header, OffsiteCrypto.HeaderSize - OffsiteCrypto.SaltSize);
        var (fileKey, prefix) = OffsiteCrypto.DeriveFileKey(key, _header, context);
        _aes = new AesGcm(fileKey, OffsiteCrypto.TagSize);
        prefix.CopyTo(_nonce, 0);
    }

    /// <summary>Plain bytes taken in so far.</summary>
    public long PlainLength => _plainLength;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_completed;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _plainLength; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        EnsureHeader(sync: true).GetAwaiter().GetResult();
        while (buffer.Length > 0)
        {
            if (_buffered == _buffer.Length)
                SealAsync(last: false, sync: true, default).GetAwaiter().GetResult();
            var take = Math.Min(buffer.Length, _buffer.Length - _buffered);
            buffer[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            _plainLength += take;
            buffer = buffer[take..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        await EnsureHeader(sync: false, cancellationToken);
        while (buffer.Length > 0)
        {
            // A full segment is only sealed once more data comes: until then it could still be the last one.
            if (_buffered == _buffer.Length)
                await SealAsync(last: false, sync: false, cancellationToken);
            var take = Math.Min(buffer.Length, _buffer.Length - _buffered);
            buffer[..take].CopyTo(_buffer.AsMemory(_buffered));
            _buffered += take;
            _plainLength += take;
            buffer = buffer[take..];
        }
    }

    /// <summary>Seals the last segment (marked as the last) and flushes. Nothing can be written after it.</summary>
    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
            return;
        await EnsureHeader(sync: false, cancellationToken);
        await SealAsync(last: true, sync: false, cancellationToken);
        _completed = true;
        await _output.FlushAsync(cancellationToken);
    }

    public override void Flush()
    {
        // Segments are written whole; there is nothing to push out early.
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async ValueTask EnsureHeader(bool sync, CancellationToken cancellationToken = default)
    {
        if (_headerWritten)
            return;
        _headerWritten = true;
        if (sync)
            _output.Write(_header);
        else
            await _output.WriteAsync(_header, cancellationToken);
    }

    private async ValueTask SealAsync(bool last, bool sync, CancellationToken cancellationToken)
    {
        OffsiteCrypto.WriteSegmentNumber(_nonce, _segment, last);
        _aes.Encrypt(_nonce, _buffer.AsSpan(0, _buffered), _sealed.AsSpan(0, _buffered), _sealed.AsSpan(_buffered, OffsiteCrypto.TagSize));
        if (sync)
            _output.Write(_sealed, 0, _buffered + OffsiteCrypto.TagSize);
        else
            await _output.WriteAsync(_sealed.AsMemory(0, _buffered + OffsiteCrypto.TagSize), cancellationToken);
        _buffered = 0;
        if (!last)
        {
            if (_segment == uint.MaxValue)
                throw new WbmException("The backup is too big to encrypt.");
            _segment++;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _aes.Dispose();
            if (!_leaveOpen)
                _output.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        _aes.Dispose();
        if (!_leaveOpen)
            await _output.DisposeAsync();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Reads the plain bytes of an encrypted backup. Each segment is authenticated before any of it is handed out, and a file that ends
/// without its last segment fails, so a damaged or cut-off backup never reads as a whole one.
/// </summary>
public sealed class DecryptingStream : Stream
{
    private readonly Stream _input;
    private readonly bool _leaveOpen;
    private readonly AesGcm _aes;
    private readonly byte[] _nonce = new byte[OffsiteCrypto.NonceSize];
    private byte[] _current = new byte[OffsiteCrypto.SegmentSize + OffsiteCrypto.TagSize];
    private byte[] _next = new byte[OffsiteCrypto.SegmentSize + OffsiteCrypto.TagSize];
    private readonly byte[] _plain = new byte[OffsiteCrypto.SegmentSize];
    private int _currentLength = -1;
    private int _plainLength;
    private int _plainOffset;
    private uint _segment;
    private bool _finished;
    private long _position;
    private readonly string? _file;
    private readonly string? _noun;

    private DecryptingStream(Stream input, OffsiteKey key, byte[] header, bool leaveOpen, string? file, byte[]? context, string? noun)
    {
        _input = input;
        _leaveOpen = leaveOpen;
        _file = file;
        _noun = noun;
        var (fileKey, prefix) = OffsiteCrypto.DeriveFileKey(key, header, context);
        _aes = new AesGcm(fileKey, OffsiteCrypto.TagSize);
        prefix.CopyTo(_nonce, 0);
    }

    /// <summary>Reads the header and finds the key. Throws <see cref="BackupKeyMissingException"/> when <paramref name="findKey"/> has no key by that id.</summary>
    /// <param name="context">What the file was sealed with (the off-site copies' group and name).</param>
    /// <param name="noun">How messages name it ("The encrypted copy"); by default the file's name.</param>
    public static DecryptingStream Open(Stream input, Func<string, OffsiteKey?> findKey, string? file = null, bool leaveOpen = false, byte[]? context = null, string? noun = null)
    {
        var header = new byte[OffsiteCrypto.HeaderSize];
        if (input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || OffsiteCrypto.ParseHeader(header) is not { } parsed)
            throw new WbmException(noun is null
                ? $"{Name(file, null)} isn't an encrypted backup made by WSL Backup Manager (or it's damaged at the start)."
                : "This isn't an encrypted copy made by WSL Backup Manager (or it's damaged at the start).");
        if (parsed.SegmentSize != OffsiteCrypto.SegmentSize)
            throw new WbmException($"{Name(file, noun)} uses a segment size ({parsed.SegmentSize}) this version doesn't know. Update the app.");
        var key = findKey(parsed.KeyId) ?? throw new BackupKeyMissingException(parsed.KeyId, file);
        return new DecryptingStream(input, key, header, leaveOpen, file, context, noun);
    }

    private static string Name(string? file, string? noun) => noun ?? (file is null ? "The file" : $"'{Path.GetFileName(file)}'");

    private string Name() => Name(_file, _noun);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_plainOffset == _plainLength && !NextSegmentAsync(sync: true, default).GetAwaiter().GetResult())
            return 0;
        return Take(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_plainOffset == _plainLength && !await NextSegmentAsync(sync: false, cancellationToken))
            return 0;
        return Take(buffer.Span);
    }

    private int Take(Span<byte> buffer)
    {
        var take = Math.Min(buffer.Length, _plainLength - _plainOffset);
        _plain.AsSpan(_plainOffset, take).CopyTo(buffer);
        _plainOffset += take;
        _position += take;
        return take;
    }

    /// <summary>Decrypts the next segment into the plain buffer; false at the end.</summary>
    private async ValueTask<bool> NextSegmentAsync(bool sync, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_finished)
                return false;
            if (_currentLength < 0)
                _currentLength = await FillAsync(_current, sync, cancellationToken);
            if (_currentLength < OffsiteCrypto.TagSize)
                throw new WbmException($"{Name()} is cut short: its end is missing.");
            var nextLength = _currentLength == _current.Length ? await FillAsync(_next, sync, cancellationToken) : 0;
            var last = nextLength == 0;
            OffsiteCrypto.WriteSegmentNumber(_nonce, _segment, last);
            var length = _currentLength - OffsiteCrypto.TagSize;
            try
            {
                _aes.Decrypt(_nonce, _current.AsSpan(0, length), _current.AsSpan(length, OffsiteCrypto.TagSize), _plain.AsSpan(0, length));
            }
            catch (CryptographicException)
            {
                throw new WbmException(last && _segment > 0
                    ? $"{Name()} is damaged or cut short: its last part doesn't check out."
                    : $"{Name()} is damaged, or isn't sealed with the key it names (or isn't the copy it is named as): part {_segment + 1} doesn't check out.");
            }
            _plainLength = length;
            _plainOffset = 0;
            if (last)
                _finished = true;
            else
            {
                (_current, _next) = (_next, _current);
                _currentLength = nextLength;
                _segment++;
            }
            // An empty last segment (a backup of nothing, or one whose size is a whole number of segments) has nothing to hand out.
            if (length > 0)
                return true;
        }
    }

    private async ValueTask<int> FillAsync(byte[] buffer, bool sync, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = sync ? _input.Read(buffer, total, buffer.Length - total) : await _input.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _aes.Dispose();
            if (!_leaveOpen)
                _input.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        _aes.Dispose();
        if (!_leaveOpen)
            await _input.DisposeAsync();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The key written out for a person: <c>WBMK1-</c> and 11 groups of 5 characters (Crockford's base 32: no I, L, O or U, so nothing
/// reads as something else), the 32 key bytes plus a 2-byte check, so a typo is caught instead of unlocking nothing.
/// </summary>
public static class RecoveryKey
{
    public const string Prefix = "WBMK1";
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CheckBytes = 2;
    private const int Characters = 55; // (32 + 2) bytes = 272 bits, in 5-bit characters

    public static string Format(OffsiteKey key)
    {
        var bytes = new byte[OffsiteKey.Size + CheckBytes];
        key.Bytes.CopyTo(bytes);
        Check(key.Bytes).CopyTo(bytes.AsSpan(OffsiteKey.Size));
        var text = new StringBuilder(Characters);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0)
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        var groups = Enumerable.Range(0, Characters / 5).Select(i => text.ToString(i * 5, 5));
        return Prefix + "-" + string.Join('-', groups);
    }

    /// <summary>The last group, which is typed back to show the key was saved.</summary>
    public static string LastGroup(OffsiteKey key) => Format(key)[^5..];

    /// <summary>Whether the text looks like a recovery key at all (and not a password).</summary>
    public static bool LooksLikeOne(string text) =>
        Normalize(text) is { } n && (n.StartsWith(Prefix, StringComparison.Ordinal) || n.Length == Characters);

    /// <summary>Reads a recovery key typed or pasted in any case, with or without the dashes and spaces.</summary>
    public static bool TryParse(string text, out OffsiteKey? key, out string? problem)
    {
        key = null;
        problem = null;
        var normalized = Normalize(text);
        if (normalized is null)
        {
            problem = "Enter the recovery key.";
            return false;
        }
        // The prefix is left off by some; a key without it that happens to begin with the same letters is exactly 55 long.
        if (normalized.StartsWith(Prefix, StringComparison.Ordinal) && normalized.Length != Characters)
            normalized = normalized[Prefix.Length..];
        if (normalized.Length != Characters)
        {
            problem = $"A recovery key has {Characters} characters after '{Prefix}-' (11 groups of 5); this has {normalized.Length}.";
            return false;
        }
        var bytes = new byte[OffsiteKey.Size + CheckBytes];
        int buffer = 0, bits = 0, index = 0;
        foreach (var c in normalized)
        {
            var value = Alphabet.IndexOf(c);
            if (value < 0)
            {
                problem = $"'{c}' can't be in a recovery key.";
                return false;
            }
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes[index++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
            }
        }
        if ((buffer & ((1 << bits) - 1)) != 0 || !Check(bytes.AsSpan(0, OffsiteKey.Size)).SequenceEqual(bytes.AsSpan(OffsiteKey.Size)))
        {
            problem = "That recovery key doesn't check out: a character is wrong or missing.";
            return false;
        }
        key = new OffsiteKey(bytes.AsSpan(0, OffsiteKey.Size));
        return true;
    }

    private static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var builder = new StringBuilder(text.Length);
        foreach (var raw in text.ToUpperInvariant())
        {
            var c = raw switch { 'O' => '0', 'I' or 'L' => '1', _ => raw };
            if (char.IsAsciiLetterOrDigit(c))
                builder.Append(c);
        }
        return builder.Length == 0 ? null : builder.ToString();
    }

    private static byte[] Check(ReadOnlySpan<byte> key) => SHA256.HashData([.. "WBMK1 check"u8, .. key])[..CheckBytes];
}
