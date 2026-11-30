using System.Security.AccessControl;
using System.Security.Principal;

namespace WslBackupManager.Core.Infrastructure;

/// <summary>Who besides you can read a backup folder. <see cref="Known"/> is false where Windows keeps no permissions (FAT, exFAT) or can't tell (a share).</summary>
/// <param name="Others">The accounts and groups, as Windows names them ("BUILTIN\Users", "NT AUTHORITY\Authenticated Users").</param>
/// <param name="Why">When <see cref="Known"/> is false: why not.</param>
public sealed record FolderAccess(bool Known, IReadOnlyList<string> Others, string? Why = null, bool NoPermissionsAtAll = false)
{
    public bool IsPrivate => Known && Others.Count == 0;
}

/// <summary>
/// The backup folder kept to its owner (v0.11): on a local NTFS or ReFS drive, only you, SYSTEM and the Administrators group can open it,
/// so another account on this PC can't read your distros' files out of the backups. A folder the app makes for backups is made like that;
/// one that already exists is looked at, and fixed when asked (Needs attention).
/// </summary>
public static class BackupFolderAccess
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);

    private const FileSystemRights ReadRights = FileSystemRights.ReadData | FileSystemRights.ListDirectory;

    public static FolderAccess Inspect(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new FolderAccess(false, [], "It is a network share: who can read it is set on the server.");
        try
        {
            var root = Path.GetPathRoot(full)!;
            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network)
                return new FolderAccess(false, [], "It is on a network drive: who can read it is set on the server.");
            if (drive.IsReady && drive.DriveFormat is not ("NTFS" or "ReFS"))
                return new FolderAccess(false, [], $"The drive is {drive.DriveFormat}, which keeps no permissions: anyone who has the drive can read everything on it.", NoPermissionsAtAll: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new FolderAccess(false, [], $"Its drive couldn't be looked at: {ex.Message}");
        }
        if (!Directory.Exists(full))
            return new FolderAccess(true, []); // made private when it is made
        try
        {
            var me = WindowsIdentity.GetCurrent().User!;
            var rules = new DirectoryInfo(full).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            var others = rules.OfType<FileSystemAccessRule>()
                .Where(r => r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & ReadRights) != 0)
                .Select(r => (SecurityIdentifier)r.IdentityReference)
                .Where(sid => sid != me && sid != System && sid != Administrators && sid != CreatorOwner)
                .Distinct()
                .Select(Name)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new FolderAccess(true, others);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            return new FolderAccess(false, [], $"Its permissions couldn't be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Leaves the folder (and everything in it, through inheritance) to you, SYSTEM and the Administrators group, with nothing inherited
    /// from the drive. Throws <see cref="WbmException"/> when that isn't possible.
    /// </summary>
    public static void LockDown(string folder)
    {
        var full = Path.GetFullPath(folder);
        var access = Inspect(full);
        if (!access.Known)
            throw new WbmException($"The backup folder can't be kept to you: {access.Why}");
        try
        {
            Directory.CreateDirectory(full);
            var me = WindowsIdentity.GetCurrent().User!;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { me, System, Administrators })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            // Windows passes the new permissions down to what is in it (unless something there has protected permissions of its own).
            new DirectoryInfo(full).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException or InvalidOperationException)
        {
            throw new WbmException($"The permissions of {full} couldn't be changed: {ex.Message}");
        }
    }

    /// <summary>
    /// True for a real folder (not a junction or a link) whose owner is you (or Administrators or SYSTEM). Its owner can always change who may read it, so a folder
    /// someone else made is never private to you, whatever it says now.
    /// </summary>
    public static bool IsOwnFolder(string folder)
    {
        try
        {
            var info = new DirectoryInfo(Path.GetFullPath(folder));
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            // An elevated run makes folders owned by the Administrators group: that one is fine too (they can open anything anyway).
            return owner is SecurityIdentifier sid && (sid == WindowsIdentity.GetCurrent().User || sid == Administrators || sid == System);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Creates the folder if it isn't there, kept to you from the start (where the drive keeps permissions). Returns true when it made it.
    /// Never fails a backup: a folder that can't be locked down is still made.
    /// </summary>
    public static bool CreatePrivate(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (Directory.Exists(full))
            return false;
        Directory.CreateDirectory(full);
        LockDownOnFixedDrive(full);
        return true;
    }

    /// <summary>
    /// <see cref="CreatePrivate"/> for a folder that only the app uses (v0.14.5): one that is already there is locked down too, not only
    /// one the app makes. For the data folder when it was moved off %APPDATA% (settings.json holds alert tokens), this PC's folder at an
    /// off-site destination, and a distro's install folder. Never throws.
    /// </summary>
    public static void KeepPrivate(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            if (!CreatePrivate(full))
                LockDownOnFixedDrive(full);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The caller's own write says what is wrong with the folder, if anything.
        }
    }

    /// <summary>
    /// Permissions for a file kept to you, SYSTEM and Administrators (nothing inherited), for a file written into
    /// <paramref name="folder"/>; null where the drive keeps none or who can read it is set elsewhere (FAT, a share), and on a drive that
    /// doesn't stay in this PC (one locked to this PC's account couldn't be opened on another PC), as with <see cref="CreatePrivate"/>.
    /// </summary>
    public static FileSecurity? PrivateFileSecurity(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed || !Inspect(full).Known)
                return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return null;
        }
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, System, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static void LockDownOnFixedDrive(string full)
    {
        try
        {
            // Only on a drive that stays in this PC: a removable one locked to this PC's account couldn't be opened on another PC.
            // (A share's root isn't a drive DriveInfo takes; Inspect says a share can't be told, and it is left alone.)
            if (!full.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Fixed
                && Inspect(full) is { Known: true, IsPrivate: false })
                LockDown(full);
        }
        catch (Exception ex) when (ex is WbmException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Said by Needs attention, which also offers to try again; never a reason for a backup to fail.
        }
    }

    private static string Name(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
