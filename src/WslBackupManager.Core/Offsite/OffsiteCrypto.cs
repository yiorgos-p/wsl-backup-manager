using System.Buffers.Binary;
using System.Security.Cryptography;

namespace WslBackupManager.Core.Offsite;

/// <summary>A 256-bit key for off-site copies. <see cref="Id"/> names it without revealing it.</summary>
public sealed class OffsiteKey
{
    public const int Size = 32;

    private readonly byte[] _bytes;

    public OffsiteKey(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
            throw new ArgumentException($"A key is {Size} bytes.", nameof(bytes));
        _bytes = bytes.ToArray();
        IdBytes = SHA256.HashData([.. "WBME key id v1"u8, .. _bytes])[..OffsiteCrypto.KeyIdSize];
        Id = Convert.ToHexString(IdBytes).ToLowerInvariant();
    }

    public static OffsiteKey Generate() => new(RandomNumberGenerator.GetBytes(Size));

    /// <summary>16 hex characters; stored in each encrypted copy so the right key can be found.</summary>
    public string Id { get; }

    internal byte[] IdBytes { get; }

    internal ReadOnlySpan<byte> Bytes => _bytes;

    public byte[] ToArray() => (byte[])_bytes.Clone();
}

/// <summary>What the start of an encrypted copy says: which key, and how it is cut into segments.</summary>
public sealed record EncryptedHeader(string KeyId, int SegmentSize);

/// <summary>
/// The format of an encrypted off-site copy (<c>.wbme</c>): AES-256-GCM over 1 MiB segments, built as in Tink's
/// AES256_GCM_HKDF streaming (and Rogaway's STREAM):
/// <list type="bullet">
/// <item>Header, 52 bytes: <c>"WBME1\0\0\0"</c>, key id (8), segment size (4, big endian), salt (32).</item>
/// <item>A file key (32 bytes) and a nonce prefix (7 bytes) come from HKDF-SHA256 over the master key, with the salt
/// and the header's first 20 bytes, plus an optional <em>context</em> (the app uses the copy's group and file name).
/// Changing any of the header, or opening a copy under another name, changes the key, so it fails: a copy can't be swapped for another
/// valid copy by editing its note.</item>
/// <item>Each segment is sealed with the nonce <c>prefix (7) | segment number (4, big endian) | last-segment flag (1)</c>.
/// Reordering a segment changes its nonce, and cutting the file short loses the last-segment flag, so both are caught.</item>
/// <item>The salt is not random but HMAC(key, SHA-256 of the content): the same content under the same key gives
/// the same bytes, which lets an interrupted upload resume (by encrypting again and skipping what is already there).
/// Different content gives a different salt, so a (key, nonce) pair is never used for two different texts.</item>
/// </list>
/// </summary>
public static class OffsiteCrypto
{
    public const int SegmentSize = 1 << 20;
    public const int TagSize = 16;
    public const int SaltSize = 32;
    public const int KeyIdSize = 8;
    public const int HeaderSize = 8 + KeyIdSize + 4 + SaltSize;

    internal const int NonceSize = 12;
    internal const int NoncePrefixSize = 7;
    internal static ReadOnlySpan<byte> Magic => "WBME1\0\0\0"u8;

    /// <summary>The salt for content with this SHA-256 (see the class remarks).</summary>
    public static byte[] DeriveSalt(OffsiteKey key, ReadOnlySpan<byte> contentSha256) =>
        HMACSHA256.HashData(key.Bytes, [.. "WBME1 salt"u8, .. contentSha256]);

    /// <summary>The size of the encrypted file for content of this length.</summary>
    public static long EncryptedLength(long plainLength)
    {
        var segments = Math.Max(1, (plainLength + SegmentSize - 1) / SegmentSize);
        return HeaderSize + plainLength + segments * TagSize;
    }

    /// <summary>Encrypts <paramref name="plain"/> into <paramref name="output"/>. <paramref name="salt"/> from <see cref="DeriveSalt"/>.</summary>
    public static async Task EncryptAsync(Stream plain, Stream output, OffsiteKey key, byte[] salt, Action<long>? plainBytesDone = null, CancellationToken cancellationToken = default,
        byte[]? context = null)
    {
        // One implementation of the format for the backups and their off-site copies (Backups.EncryptingStream).
        await using var sealing = new Backups.EncryptingStream(output, key, leaveOpen: true, salt, context);
        var buffer = new byte[SegmentSize];
        long done = 0;
        int read;
        while ((read = await ReadFullAsync(plain, buffer, cancellationToken)) > 0)
        {
            await sealing.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            done += read;
            plainBytesDone?.Invoke(done);
        }
        await sealing.CompleteAsync(cancellationToken);
        if (done == 0)
            plainBytesDone?.Invoke(0);
    }

    /// <summary>
    /// Reads the header of an encrypted copy, or returns null when <paramref name="encrypted"/> doesn't start like one.
    /// </summary>
    public static async Task<EncryptedHeader?> ReadHeaderAsync(Stream encrypted, CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderSize];
        if (await ReadFullAsync(encrypted, header, cancellationToken) < HeaderSize)
            return null;
        return ParseHeader(header);
    }

    /// <summary>
    /// Decrypts <paramref name="encrypted"/> into <paramref name="output"/>. <paramref name="findKey"/> gets the key id the
    /// copy names; it returns null when that key isn't available. Nothing is trusted until its segment is authenticated,
    /// and a copy that ends early fails, so a damaged or cut-off copy never passes for a whole one.
    /// </summary>
    public static async Task DecryptAsync(Stream encrypted, Stream output, Func<string, OffsiteKey?> findKey, Action<long>? plainBytesDone = null, CancellationToken cancellationToken = default,
        byte[]? context = null)
    {
        Backups.DecryptingStream opened;
        try
        {
            opened = Backups.DecryptingStream.Open(encrypted, findKey, leaveOpen: true, context: context, noun: "The encrypted copy");
        }
        catch (Backups.BackupKeyMissingException missing)
        {
            throw new WbmException($"This copy was encrypted with key {missing.KeyId}, which isn't on this PC. Import the key file (wbm offsite key import) and try again.");
        }
        await using (opened)
        {
            var buffer = new byte[SegmentSize];
            long done = 0;
            int read;
            while ((read = await opened.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                done += read;
                plainBytesDone?.Invoke(done);
            }
        }
    }

    internal static EncryptedHeader? ParseHeader(ReadOnlySpan<byte> header)
    {
        if (!header[..8].SequenceEqual(Magic))
            return null;
        return new EncryptedHeader(Convert.ToHexString(header.Slice(8, KeyIdSize)).ToLowerInvariant(), BinaryPrimitives.ReadInt32BigEndian(header.Slice(8 + KeyIdSize, 4)));
    }

    internal static (byte[] FileKey, byte[] NoncePrefix) DeriveFileKey(OffsiteKey key, byte[] header, byte[]? context)
    {
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, key.Bytes.ToArray(), OffsiteKey.Size + NoncePrefixSize,
            header.AsSpan(HeaderSize - SaltSize).ToArray(), [.. header.AsSpan(0, HeaderSize - SaltSize), .. context ?? []]);
        return (material[..OffsiteKey.Size], material[OffsiteKey.Size..]);
    }

    internal static void WriteSegmentNumber(byte[] nonce, uint number, bool last)
    {
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(NoncePrefixSize, 4), number);
        nonce[NonceSize - 1] = last ? (byte)1 : (byte)0;
    }

    /// <summary>Reads until the buffer is full or the stream ends; returns how much it got.</summary>
    internal static async Task<int> ReadFullAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }
}
