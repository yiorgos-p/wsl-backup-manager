using System.Security.AccessControl;
using System.Security.Principal;

namespace WslBackupManager.Core.Infrastructure;

/// <summary>
/// Whether a program could be changed by something running without administrator rights (v0.14.2): a scheduled task that runs it with full
/// rights would then run what that put there. Program Files and the Windows folder can't be; a folder in your profile (Downloads, say) can,
/// by any program you run.
/// </summary>
public static class ProgramFolderAccess
{
    private static readonly SecurityIdentifier[] Trusted =
    [
        new(WellKnownSidType.LocalSystemSid, null),
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new(WellKnownSidType.CreatorOwnerSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // NT SERVICE\TrustedInstaller
    ];

    private const FileSystemRights FileChange = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
                                                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    // Creating a file in the folder is enough to put a DLL beside the program; deleting what is in it, to replace the program.
    private const FileSystemRights FolderChange = FileSystemRights.CreateFiles | FileSystemRights.DeleteSubdirectoriesAndFiles
                                                  | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>True when the program, or the folder it is in, can be changed without administrator rights (or that can't be told).</summary>
    public static bool ChangeableWithoutAdmin(string program)
    {
        try
        {
            var full = Path.GetFullPath(program);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return true; // on a share: who can change it is set on the server
            return Grants(new FileInfo(full).GetAccessControl(), FileChange)
                   || Grants(new DirectoryInfo(Path.GetDirectoryName(full)!).GetAccessControl(), FolderChange);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool Grants(FileSystemSecurity security, FileSystemRights rights) =>
        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Any(r => r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & rights) != 0
                      && !Trusted.Contains((SecurityIdentifier)r.IdentityReference));
}
