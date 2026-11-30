using System.Text;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Infrastructure;

/// <summary>
/// Passes an archive on as it is written and remembers how it starts (v0.16.1), so that what a program sent on its standard output can be
/// told from an archive afterwards. A later WSL that printed a notice into the stream would otherwise have its text sealed, checksummed
/// and kept as a good backup, and only a restore would find out.
/// </summary>
internal sealed class ArchiveHead(Stream inner) : Stream
{
    private readonly byte[] _head = new byte[512];
    private int _count;

    /// <summary>Throws unless what went through starts as a <paramref name="format"/> archive (null: a tar, plain or gzipped).</summary>
    public void Require(string sender, BackupFormat? format)
    {
        if (Problem(_head.AsSpan(0, _count), format) is { } problem)
            throw new WbmException($"{sender} didn't send {(format is { } f ? "a " + f.DisplayName() : "a tar")} archive ({problem}), so nothing was kept of it. " +
                                   "This version of WSL may write something else there: update the app.");
    }

    /// <summary>What is wrong with the start of an archive, or null when it starts as one should.</summary>
    internal static string? Problem(ReadOnlySpan<byte> head, BackupFormat? format)
    {
        if (head.Length == 0)
            return "it sent nothing";
        var gzip = head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B;
        var xz = head.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]);
        var tar = head.Length >= 262 && head.Slice(257, 5).SequenceEqual("ustar"u8);
        var ok = format switch
        {
            BackupFormat.TarGz => gzip,
            BackupFormat.TarXz => xz,
            BackupFormat.Tar => tar,
            _ => tar || gzip,
        };
        if (ok)
            return null;
        var text = new string(Encoding.Latin1.GetString(head[..Math.Min(head.Length, 80)]).TakeWhile(c => c is >= ' ' and <= '~').ToArray()).Trim();
        return text.Length >= 4 ? $"it starts with \"{text}\"" : "it doesn't start as one";
    }

    private void Keep(ReadOnlySpan<byte> data)
    {
        var take = Math.Min(data.Length, _head.Length - _count);
        if (take <= 0)
            return;
        data[..take].CopyTo(_head.AsSpan(_count));
        _count += take;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Keep(buffer.AsSpan(offset, count));
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Keep(buffer);
        inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Keep(buffer.AsSpan(offset, count));
        return inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Keep(buffer.Span);
        return inner.WriteAsync(buffer, cancellationToken);
    }

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
