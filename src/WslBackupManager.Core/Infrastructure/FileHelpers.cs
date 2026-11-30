using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WslBackupManager.Core.Infrastructure;

internal static class AtomicFile
{
    /// <summary>
    /// Writes via a temp file + rename so readers never see a half-written file. With <paramref name="security"/> the file has those
    /// permissions from the moment it is made (the rename keeps them).
    /// </summary>
    public static void WriteAllText(string path, string contents, System.Security.AccessControl.FileSecurity? security = null)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            // Flushed to disk before the rename, so a power cut leaves the old file or the new one, never an empty one.
            using (var stream = security is null
                       ? new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                       : new FileInfo(tmp).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write | System.Security.AccessControl.FileSystemRights.ReadData,
                           FileShare.None, 4096, FileOptions.None, security))
            {
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            FileOps.TryDelete(tmp);
            throw;
        }
    }
}

internal static class FileOps
{
    public static long? TryGetLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Best-effort delete; retries briefly because wsl.exe may still hold the handle.</summary>
    public static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Removes a folder only if it is empty: the delete itself is not recursive, so it fails (and leaves the folder) if anything was put in
    /// it since it was last looked at. Returns whether it is gone.
    /// </summary>
    public static bool TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return true;
            if (Directory.EnumerateFileSystemEntries(path).Any())
                return false;
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void EnsureNonEmptyFile(string path, string producedBy)
    {
        var length = TryGetLength(path);
        if (length is null)
            throw new WbmException($"{producedBy} reported success but didn't create '{path}'.");
        if (length == 0)
            throw new WbmException($"{producedBy} reported success but '{path}' is empty.");
    }

    /// <summary>
    /// Has Windows write what it still holds of a file to the disk. Best effort: a place that can't do it (some shares) is no reason to
    /// fail what was written.
    /// </summary>
    public static void FlushToDisk(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// Renames a finished file without ever overwriting a backup that claimed the name meanwhile. It is written out to the disk first
    /// (v0.16.4): a power cut just after "Backed up" could otherwise leave a damaged file under a finished backup's name.
    /// </summary>
    public static string MoveToFreeName(string source, string target, Func<string> nextTarget)
    {
        FlushToDisk(source);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, target);
                return target;
            }
            catch (IOException) when (attempt < 20 && File.Exists(target))
            {
                target = nextTarget();
            }
        }
    }

    public static async Task GzipAsync(string source, string destination, ProgressReporter reporter, CancellationToken ct)
    {
        const int bufferSize = 1 << 20;
        var total = new FileInfo(source).Length;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous);
        await using var gzip = new GZipStream(output, CompressionLevel.Optimal);
        var buffer = new byte[bufferSize];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await gzip.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            reporter.Report(new OperationProgress(OperationStage.Compressing, "Compressing", done, total));
        }
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd('.');
        return result.Length == 0 ? "_" : result;
    }
}

internal static class DiskSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    /// <summary>Free bytes available to this user on the volume holding <paramref name="path"/> (works for UNC paths).</summary>
    public static long? GetAvailableBytes(string path)
    {
        var dir = Path.GetFullPath(path);
        while (!Directory.Exists(dir))
        {
            var parent = Path.GetDirectoryName(dir);
            if (parent is null)
                return null;
            dir = parent;
        }
        if (!dir.EndsWith(Path.DirectorySeparatorChar))
            dir += Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceEx(dir, out var free, out _, out _) ? (long)free : null;
    }

    /// <summary>The size of the volume holding <paramref name="path"/>.</summary>
    public static long? GetTotalBytes(string path)
    {
        var dir = Path.GetFullPath(path);
        while (!Directory.Exists(dir))
        {
            var parent = Path.GetDirectoryName(dir);
            if (parent is null)
                return null;
            dir = parent;
        }
        if (!dir.EndsWith(Path.DirectorySeparatorChar))
            dir += Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceEx(dir, out _, out var total, out _) ? (long)total : null;
    }
}

public static class Hashing
{
    private const int BufferSize = 1 << 20;

    public static async Task<string> Sha256Async(string path, Action<long>? onBytesRead = null, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
                onBytesRead?.Invoke(total);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

public static class Wildcard
{
    public static bool IsMatch(string text, string pattern)
    {
        var regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static bool MatchesAny(string text, IEnumerable<string> patterns) => patterns.Any(p => IsMatch(text, p));
}
