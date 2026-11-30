namespace WslBackupManager.Core.Offsite;

public sealed record RemoteFile(string Name, long Length, DateTimeOffset LastWriteUtc);

/// <summary>
/// The destination couldn't be reached or answered badly (network, share or server trouble). Worth trying again, and a
/// transfer can pick up where it stopped.
/// </summary>
public class OffsiteIoException(string message, Exception? inner = null) : WbmException(message, inner);

/// <summary>
/// A place the second copy is kept. Paths are relative to its root, written with '/' (<c>Ubuntu/Ubuntu_2026….tar.gz</c>);
/// '' is the root. Missing directories read as empty, and deleting what isn't there is not an error.
/// </summary>
public interface IOffsiteStore : IDisposable
{
    /// <summary>For messages: "folder D:\Offsite".</summary>
    string Description { get; }

    Task<IReadOnlyList<string>> ListDirectoriesAsync(string directory, CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string directory, CancellationToken cancellationToken);

    Task<RemoteFile?> StatAsync(string path, CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken);

    /// <summary>Opens <paramref name="path"/> for writing at <paramref name="offset"/>: 0 starts the file again, more continues it (and cuts it back to there).</summary>
    Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken cancellationToken);

    /// <summary>Moves a file, replacing the one already at <paramref name="to"/>.</summary>
    Task MoveAsync(string from, string to, CancellationToken cancellationToken);

    Task DeleteAsync(string path, CancellationToken cancellationToken);

    /// <summary>Creates the directory and any parents it needs.</summary>
    Task EnsureDirectoryAsync(string directory, CancellationToken cancellationToken);

    /// <summary>Removes the directory if nothing is in it (v0.12.1, for a renamed distro's old folder); not an error when it isn't there or isn't empty.</summary>
    Task RemoveDirectoryIfEmptyAsync(string directory, CancellationToken cancellationToken);
}

/// <summary>
/// Passes a destination's stream through, turning its failures (a dropped connection, a share that went away) into
/// <see cref="OffsiteIoException"/> so the transfer is tried again and continues.
/// </summary>
internal sealed class MappedStream(Stream inner, Func<Exception, Exception?> map) : Stream
{
    private T Guard<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception ex) when (map(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    private async ValueTask<T> GuardAsync<T>(Func<ValueTask<T>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (map(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => Guard(() => inner.Length);

    public override long Position
    {
        get => Guard(() => inner.Position);
        set => Guard(() =>
        {
            inner.Position = value;
            return 0;
        });
    }

    public override int Read(byte[] buffer, int offset, int count) => Guard(() => inner.Read(buffer, offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        GuardAsync(() => inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Guard(() =>
    {
        inner.Write(buffer, offset, count);
        return 0;
    });

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(GuardAsync(async () =>
        {
            await inner.WriteAsync(buffer, cancellationToken);
            return 0;
        }).AsTask());

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => Guard(() =>
    {
        inner.Flush();
        return 0;
    });

    public override Task FlushAsync(CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        await inner.FlushAsync(cancellationToken);
        return 0;
    }).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => Guard(() => inner.Seek(offset, origin));

    public override void SetLength(long value) => Guard(() =>
    {
        inner.SetLength(value);
        return 0;
    });

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                inner.Dispose();
            }
            catch (Exception ex) when (map(ex) is { } mapped)
            {
                throw mapped;
            }
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await inner.DisposeAsync();
        }
        catch (Exception ex) when (map(ex) is { } mapped)
        {
            throw mapped;
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Paths at an off-site destination: always with '/', and only names that every place the copies go can take (no '..', reserved Windows
/// names or characters).
/// </summary>
public static class RemotePath
{
    public static string Combine(params string[] parts) => string.Join('/', parts.Where(p => p.Length > 0).Select(p => p.Trim('/')).Where(p => p.Length > 0));

    public static string Parent(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Refuses anything that could leave the root or that Windows reads as something else: drive letters and streams (':'), '..' with or
    /// without trailing dots and spaces, device names (CON, NUL…), wildcards, and names ending in '.' or ' '.
    /// </summary>
    public static string Check(string path)
    {
        if (path.Contains('\\') || path.StartsWith('/') || path.Any(char.IsControl) || path.IndexOfAny([':', '<', '>', '"', '|', '?', '*']) >= 0 || path.Split('/').Any(IsBadSegment))
            throw new RemotePathException(path);
        return path;
    }

    /// <summary>A folder or file name a remote listing may safely hand on (one that <see cref="Check"/> accepts).</summary>
    public static bool IsSafeName(string name) => !name.Contains('/') && name.Length > 0 && !IsBadSegment(name) && Safe(name);

    private static bool Safe(string name)
    {
        try
        {
            Check(name);
            return true;
        }
        catch (RemotePathException)
        {
            return false;
        }
    }

    private static bool IsBadSegment(string part) =>
        part.Length == 0 || part.TrimEnd('.', ' ').Length == 0 || part[^1] is '.' or ' ' || part[0] == ' '
        || ReservedNames.Contains(part.Split('.')[0].TrimEnd(' '));
}

/// <summary>
/// A folder: on a disk, a mapped drive or a share (<c>\\nas\backups</c>; Windows does the SMB, with whatever login it has
/// for that server, or the one saved under Windows credentials in the Credential Manager).
/// </summary>
public sealed class FolderStore(string root) : IOffsiteStore
{
    private readonly string _root = Path.GetFullPath(root);

    public string Description => $"folder {_root}";

    public Task<IReadOnlyList<string>> ListDirectoriesAsync(string directory, CancellationToken cancellationToken) =>
        Io(() => Directory.Exists(Resolve(directory))
            ? (IReadOnlyList<string>)new DirectoryInfo(Resolve(directory)).EnumerateDirectories().Where(d => d.LinkTarget is null)
                .Select(d => d.Name).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : []);

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string directory, CancellationToken cancellationToken) =>
        Io(() => Directory.Exists(Resolve(directory))
            ? (IReadOnlyList<RemoteFile>)new DirectoryInfo(Resolve(directory)).EnumerateFiles().Select(Describe).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList()
            : []);

    public Task<RemoteFile?> StatAsync(string path, CancellationToken cancellationToken) =>
        Io(() => new FileInfo(Resolve(path)) is { Exists: true } info ? Describe(info) : null);

    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken) =>
        Io<Stream>(() =>
        {
            var stream = new FileStream(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            if (offset > 0)
                stream.Seek(offset, SeekOrigin.Begin);
            return new MappedStream(stream, MapFailure);
        });

    public Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken cancellationToken) =>
        Io<Stream>(() =>
        {
            // Opened where it really is, and checked before a byte of it is cut or written (v0.14.5): Resolve's link check is by path, and
            // a junction swapped in since would lead somewhere else.
            var stream = Infrastructure.Contained.OpenWrite(_root, Resolve(path), FileShare.Read, useAsync: true, 1 << 20);
            try
            {
                if (offset > stream.Length)
                    throw new OffsiteIoException($"{path} is shorter ({stream.Length} bytes) than the {offset} bytes it was meant to continue from.");
                stream.SetLength(offset);
                stream.Seek(offset, SeekOrigin.Begin);
                return new MappedStream(stream, MapFailure);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        });

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken) =>
        Io(() =>
        {
            var source = Resolve(from);
            var target = Resolve(to);
            // Checked by what is really there just before the move (v0.14.5); a move by path can't be bound to a handle, so a swap in
            // the moment between is still possible, but no longer one made any time after the copy started.
            Infrastructure.Contained.RequireInside(_root, source);
            Infrastructure.Contained.RequireFolderInside(_root, Path.GetDirectoryName(target)!);
            Infrastructure.Contained.RequireInside(_root, target);
            File.Move(source, target, overwrite: true);
            return 0;
        });

    public Task DeleteAsync(string path, CancellationToken cancellationToken) =>
        Io(() =>
        {
            // By handle, and only inside the destination (v0.14.5); not an error when the file or its folder isn't there.
            Infrastructure.Contained.DeleteFile(_root, Resolve(path));
            return 0;
        });

    public Task EnsureDirectoryAsync(string directory, CancellationToken cancellationToken) =>
        Io(() =>
        {
            var full = Resolve(directory);
            // This PC's folder at the destination is kept to you, SYSTEM and Administrators on a drive that stays in this PC, as the
            // backup folder is (v0.14.2): it holds the same backups. Since v0.14.5 also when it was already there. (Not on a share or a
            // removable drive: see CreatePrivate.)
            if (!directory.Contains('/'))
                Infrastructure.BackupFolderAccess.KeepPrivate(full);
            Directory.CreateDirectory(full);
            return 0;
        });

    public Task RemoveDirectoryIfEmptyAsync(string directory, CancellationToken cancellationToken) =>
        Io(() =>
        {
            var full = Resolve(directory);
            if (directory.Length > 0 && Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
                Directory.Delete(full, recursive: false);
            return 0;
        });

    public void Dispose()
    {
    }

    private string Resolve(string path)
    {
        if (path.Length == 0)
            return _root;
        var full = Path.GetFullPath(Path.Combine(_root, RemotePath.Check(path).Replace('/', Path.DirectorySeparatorChar)));
        // Whatever the name turns out to mean to Windows, it stays under the root.
        var root = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new RemotePathException(path);
        RefuseLinks(root, full, path);
        return full;
    }

    /// <summary>
    /// Under the root, nothing on the way may be a junction or a symbolic link (v0.14.2): one planted by whoever else can write the folder
    /// would take a copy, a move or a delete somewhere else, such as the backups themselves. (Cloud placeholders, OneDrive's, are not links.)
    /// </summary>
    private static void RefuseLinks(string root, string full, string path)
    {
        var current = root.TrimEnd(Path.DirectorySeparatorChar);
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists)
                return;
            if (info.LinkTarget is not null)
                throw new WbmException($"'{path}' at the destination goes through a link ({current}): copies never follow one. Remove the link, or choose another destination.");
        }
    }

    private static RemoteFile Describe(FileInfo file) => new(file.Name, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));

    private Task<T> Io<T>(Func<T> work)
    {
        try
        {
            return Task.FromResult(work());
        }
        catch (Exception ex) when (MapFailure(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    private Exception? MapFailure(Exception ex)
    {
        if (ex is OffsiteIoException or not (IOException or UnauthorizedAccessException))
            return null;
        var hint = _root.StartsWith(@"\\", StringComparison.Ordinal)
            ? " If the share wants a different login, save it for that server in Windows' Credential Manager (Windows credentials), or run: cmdkey /add:server /user:name /pass:…"
            : "";
        return new OffsiteIoException($"The {Description} can't be used: {ex.Message}{hint}", ex);
    }
}

/// <summary>A name the destination can't take (outside it, or one Windows reserves, such as nul.lab): one item fails, not the whole run.</summary>
public sealed class RemotePathException(string path)
    : WbmException($"'{path}' can't be used at the destination: it is outside it, or a name Windows reserves or can't take (CON, NUL, a ':' and the like).")
{
    public string RemotePath { get; } = path;
}
