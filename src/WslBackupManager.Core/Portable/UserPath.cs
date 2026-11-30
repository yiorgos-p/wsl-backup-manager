using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WslBackupManager.Core.Portable;

/// <summary>
/// The user's own PATH (HKCU\Environment), which the installer extends so 'wbm' works in any new terminal.
/// The machine PATH is never touched, so no admin rights are needed.
/// </summary>
public static class UserPath
{
    // Both leave every other character of the PATH as it was (even empty entries), so that removing restores exactly
    // what adding started from.

    /// <summary><paramref name="path"/> with <paramref name="directory"/> appended, unless it's already there.</summary>
    public static string Add(string? path, string directory)
    {
        if (Contains(path, directory))
            return path ?? "";
        return string.IsNullOrEmpty(path) ? directory : path + ";" + directory;
    }

    /// <summary>
    /// <paramref name="path"/> without the entries spelled exactly <paramref name="entry"/> (ignoring case): what
    /// <see cref="Add"/> appended. Other spellings of the same folder (%VARIABLES%, quotes) are someone else's.
    /// </summary>
    public static string Remove(string? path, string entry) =>
        string.Join(';', (path ?? "").Split(';').Where(e => !string.Equals(e, entry, StringComparison.OrdinalIgnoreCase)));

    public static bool Contains(string? path, string directory) => (path ?? "").Split(';').Any(e => SameDirectory(e, directory));

    private static bool SameDirectory(string entry, string directory)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;
        var expanded = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
        return string.Equals(Path.TrimEndingDirectorySeparator(expanded), Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads the user PATH as stored: unexpanded, so %VARIABLES% survive a rewrite. Kind is Unknown when there's none.</summary>
    public static (string? Value, RegistryValueKind Kind) Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        if (key is null || !key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase))
            return (null, RegistryValueKind.Unknown);
        return (key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, key.GetValueKind("Path"));
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the user PATH. Returns whether it changed anything. A PATH stored as
    /// anything but a string is left alone: rewriting it would lose what's in it.
    /// </summary>
    public static bool Update(Func<string?, string> change)
    {
        var (current, kind) = Read();
        if (kind is not (RegistryValueKind.Unknown or RegistryValueKind.String or RegistryValueKind.ExpandString))
            return false;
        var updated = change(current);
        if (string.Equals(updated, current ?? "", StringComparison.Ordinal))
            return false;
        using (var key = Registry.CurrentUser.CreateSubKey("Environment"))
        {
            if (updated.Length == 0)
                key.DeleteValue("Path", throwOnMissingValue: false);
            else
                key.SetValue("Path", updated, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
        }
        BroadcastEnvironmentChange();
        return true;
    }

    /// <summary>Tells Explorer (and so terminals started from it later) that the environment changed.</summary>
    private static void BroadcastEnvironmentChange()
    {
        const int HwndBroadcast = 0xffff;
        const int WmSettingChange = 0x001A;
        const int SmtoAbortIfHung = 0x0002;
        SendMessageTimeout(HwndBroadcast, WmSettingChange, 0, "Environment", SmtoAbortIfHung, 2000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint hWnd, int msg, nint wParam, string lParam, int flags, int timeout, out nint result);
}
