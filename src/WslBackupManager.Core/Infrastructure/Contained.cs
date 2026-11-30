using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WslBackupManager.Core.Infrastructure;

/// <summary>
/// Deletes and creates files so that they stay inside a folder (v0.14.5), even when someone who can write that folder swaps a part of
/// the path for a junction or a symbolic link after the app looked at it. The file is opened first, without following a link at its own
/// name, and Windows is asked where the open file really is; only one inside the folder is deleted or written. A check by path alone
/// (is this a link?) can be beaten by a swap between the check and the use; a check of the open handle can't.
/// </summary>
public static class Contained
{
    /// <summary>
    /// Deletes the file if it is there. A link at its name is deleted itself, never what it points to. Returns false when there was no
    /// file. Throws <see cref="WbmException"/> when the path leads outside <paramref name="root"/> (nothing is deleted then).
    /// </summary>
    public static bool DeleteFile(string root, string path)
    {
        using var handle = CreateFileW(Long(path), Delete | ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is FileNotFound or PathNotFound)
                return false;
            throw Failure($"{path} couldn't be opened to delete it", error);
        }
        RequireInside(root, handle, path);
        if (!MarkDeleted(handle, out var failure))
            throw Failure($"{path} couldn't be deleted", failure);
        return true;
    }

    /// <summary><see cref="DeleteFile"/> that never throws (a clean-up step).</summary>
    public static void TryDeleteFile(string root, string path)
    {
        try
        {
            DeleteFile(root, path);
        }
        catch (Exception ex) when (ex is IOException or WbmException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Creates a new file for writing. Fails if anything (a file or a link) already has the name, and when the new file turns out to be
    /// outside <paramref name="root"/> it is deleted again and <see cref="WbmException"/> is thrown.
    /// </summary>
    public static FileStream CreateNew(string root, string path, FileShare share) => Open(root, path, share, CreateNewDisposition, useAsync: false, 4096);

    /// <summary>
    /// Opens a file for writing, making it if it isn't there, only inside <paramref name="root"/>: one outside (a junction swapped in on
    /// the way), a link at the name, or a file with another name too (a hard link) is refused, and a file this made is deleted again.
    /// </summary>
    public static FileStream OpenWrite(string root, string path, FileShare share, bool useAsync, int bufferSize) =>
        Open(root, path, share, OpenAlways, useAsync, bufferSize);

    private static FileStream Open(string root, string path, FileShare share, uint disposition, bool useAsync, int bufferSize)
    {
        var handle = CreateFileW(Long(path), GenericWrite | Delete | ReadAttributes, (uint)share, IntPtr.Zero, disposition,
            OpenReparsePoint | (useAsync ? Overlapped : 0), IntPtr.Zero);
        var error = Marshal.GetLastPInvokeError();
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw Failure($"{path} couldn't be {(disposition == CreateNewDisposition ? "created" : "opened")}", error);
        }
        // OPEN_ALWAYS says ERROR_ALREADY_EXISTS when the file was there; CREATE_NEW only ever makes one.
        var made = disposition == CreateNewDisposition || error != AlreadyExists;
        try
        {
            RequireInside(root, handle, path);
            if (!GetFileInformationByHandle(handle, out var info))
                throw Failure($"{path} couldn't be looked at", Marshal.GetLastPInvokeError());
            if (info.Links != 1)
                throw new WbmException($"{path} is a link (or another name for a file elsewhere), so it was left alone.");
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
            {
                // A link (a symbolic link, a junction) is refused. A cloud placeholder (OneDrive's) or a deduplicated file carries the
                // same attribute and is the file itself (v0.16.1): it is opened again the ordinary way, so that what looks after it
                // sees the writes, and has to be that very file, still inside the folder.
                if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var tag, 8) || IsLinkTag(tag.ReparseTag))
                    throw new WbmException($"{path} is a link (or another name for a file elsewhere), so it was left alone.");
                handle.Dispose();
                handle = CreateFileW(Long(path), GenericWrite | Delete | ReadAttributes, (uint)share, IntPtr.Zero, OpenExisting, useAsync ? Overlapped : 0, IntPtr.Zero);
                if (handle.IsInvalid)
                    throw Failure($"{path} couldn't be opened", Marshal.GetLastPInvokeError());
                RequireInside(root, handle, path);
                if (!GetFileInformationByHandle(handle, out var again) || again.Links != 1
                    || again.VolumeSerial != info.VolumeSerial || again.IndexHigh != info.IndexHigh || again.IndexLow != info.IndexLow)
                    throw new WbmException($"{path} is a link (or another name for a file elsewhere), so it was left alone.");
            }
        }
        catch
        {
            if (made && !handle.IsInvalid && !handle.IsClosed)
                MarkDeleted(handle, out _);
            handle.Dispose();
            throw;
        }
        return new FileStream(handle, FileAccess.Write, bufferSize, useAsync);
    }

    /// <summary>Where the folder really is (links in its own path followed): what <see cref="RequireInside"/> compares with.</summary>
    internal static string RealPath(string folder, bool ntNames = false)
    {
        using var handle = CreateFileW(Long(folder), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw Failure($"{folder} couldn't be opened", Marshal.GetLastPInvokeError());
        return FinalPath(handle, ntNames);
    }

    /// <summary>
    /// Throws <see cref="WbmException"/> unless the file or folder at <paramref name="path"/> is really inside <paramref name="root"/>
    /// (its own name is not followed if it is a link). Something that isn't there passes: what makes it is checked then.
    /// </summary>
    public static void RequireInside(string root, string path)
    {
        using var handle = CreateFileW(Long(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            return;
        RequireInside(root, handle, path);
    }

    /// <summary>
    /// Throws <see cref="WbmException"/> unless the folder, with every link on the way to it and at it followed, is <paramref name="root"/>
    /// or inside it: where a move into it would really go.
    /// </summary>
    public static void RequireFolderInside(string root, string folder)
    {
        using var handle = CreateFileW(Long(folder), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            return;
        RequireInside(root, handle, folder, orRoot: true);
    }

    /// <summary><see cref="RequireInside(string, string)"/> for a file already open.</summary>
    public static void RequireInside(string root, SafeFileHandle handle, string path) => RequireInside(root, handle, path, orRoot: false);

    private static void RequireInside(string root, SafeFileHandle handle, string path, bool orRoot)
    {
        // The root itself may be reached through a link the owner made (a backup folder on another drive): that is followed on purpose.
        // Both sides by drive letter; on a drive Windows' mount manager doesn't know (some cloud and virtual drives), both by device name.
        string inside, real;
        try
        {
            inside = RealPath(root);
            real = FinalPath(handle, ntNames: false);
        }
        catch (IOException)
        {
            inside = RealPath(root, ntNames: true);
            real = FinalPath(handle, ntNames: true);
        }
        inside = inside.TrimEnd('\\');
        if (!(real.StartsWith(inside + "\\", StringComparison.OrdinalIgnoreCase) || orRoot && string.Equals(real.TrimEnd('\\'), inside, StringComparison.OrdinalIgnoreCase)))
            throw new WbmException($"{path} leads outside {root} (through a junction or a link), so it was left alone.");
    }

    /// <summary>
    /// Deleted when the handle closes, its name gone at once where the drive can (POSIX semantics, NTFS on Windows 10 1809 and later),
    /// so a new file can take the name straight after, as with File.Delete.
    /// </summary>
    private static bool MarkDeleted(SafeFileHandle handle, out int error)
    {
        var flags = DispositionDelete | DispositionPosix;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint)))
        {
            error = 0;
            return true;
        }
        error = Marshal.GetLastPInvokeError();
        if (error is not (InvalidParameter or NotSupported or InvalidFunction))
            return false;
        var delete = 1u;
        if (SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, sizeof(uint)))
        {
            error = 0;
            return true;
        }
        error = Marshal.GetLastPInvokeError();
        return false;
    }

    // \\?\ in front, so a path longer than 260 characters works whatever Windows' long-path setting.
    private static string Long(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    // As File.Delete says it: access denied (a read-only file, say) is UnauthorizedAccessException, the rest IOException.
    private static Exception Failure(string what, int error) => error == AccessDenied
        ? new UnauthorizedAccessException($"{what}: {new Win32Exception(error).Message}")
        : new IOException($"{what}: {new Win32Exception(error).Message}", error);

    private static string FinalPath(SafeFileHandle handle, bool ntNames)
    {
        var buffer = new char[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, ntNames ? VolumeNameNt : 0);
            if (length == 0)
                throw new IOException($"Windows couldn't say where a file is: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            if (length < buffer.Length)
                return new string(buffer, 0, (int)length);
            buffer = new char[length + 1];
        }
        throw new IOException("Windows couldn't say where a file is.");
    }

    private const uint Delete = 0x00010000, ReadAttributes = 0x80, GenericWrite = 0x40000000;
    private const uint ShareAll = 7, OpenExisting = 3, CreateNewDisposition = 1, OpenAlways = 4;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000, Overlapped = 0x40000000;
    private const uint VolumeNameNt = 2;
    private const uint DispositionDelete = 0x1, DispositionPosix = 0x2;
    private const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, InvalidFunction = 1, NotSupported = 50, InvalidParameter = 87, AlreadyExists = 183;
    private const int FileDispositionInfo = 4, FileDispositionInfoEx = 21, FileAttributeTagInfo = 9;

    /// <summary>True for a reparse tag that stands for another name (a symbolic link, a junction): Windows's own "name surrogate" bit.</summary>
    internal static bool IsLinkTag(uint reparseTag) => (reparseTag & 0x20000000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public uint Attributes, ReparseTag;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, int size);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref uint info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, char[] buffer, uint size, uint flags);
}
