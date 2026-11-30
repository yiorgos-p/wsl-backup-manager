using Microsoft.Win32;

namespace WslBackupManager.Core.Wsl;

/// <summary>A distro as WSL records it under HKCU\...\Lxss\{guid}.</summary>
public sealed record DistroRegistration
{
    public const int StateInstalled = 1;

    /// <summary>Being imported (or installed): what WSL shows for a distro whose import was cut short, too, for a while or for good.</summary>
    public const int StateInstalling = 3;

    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string BasePath { get; init; }
    public int Version { get; init; } = 2;
    public int DefaultUid { get; init; }
    public int Flags { get; init; }
    public int State { get; init; } = StateInstalled;
    public string VhdFileName { get; init; } = "ext4.vhdx";
    public string? PackageFamilyName { get; init; }
    public string? Flavor { get; init; }
    public string? OsVersion { get; init; }

    /// <summary>
    /// The distro's own first-run setup (it asks for a user name and password) hasn't run yet: WSL sets RunOOBE when it installs a distro
    /// with <c>wsl --install</c> and clears it after the first interactive start. Until then it opens as root.
    /// </summary>
    public bool SetupPending { get; init; }

    /// <summary>Installed in the tar-based format of WSL 2.4+ (<c>wsl --install</c>): WSL made a Start-menu shortcut and a Terminal profile for it.</summary>
    public bool IsModern { get; init; }

    /// <summary>The Start-menu shortcut WSL made for it (named after the distro; it starts it by its id), if any.</summary>
    public string? ShortcutPath { get; init; }

    /// <summary>The Windows Terminal profile WSL made for it (a fragment file holding its name), if any.</summary>
    public string? TerminalProfilePath { get; init; }

    public string? VhdPath => Version >= 2 ? Path.Combine(BasePath, VhdFileName) : null;

    /// <summary>"Debian 13", "openSUSE Leap 16.1": what WSL recorded when it installed or imported the distro; null if it recorded nothing.</summary>
    public string? OsDescription => OsNames.Describe(Flavor, OsVersion);

    /// <summary>Installed from the Store / winget package rather than imported; its folder belongs to the package.</summary>
    public bool IsStoreInstalled => !string.IsNullOrWhiteSpace(PackageFamilyName);

    public bool IsReady => State == StateInstalled;
}

/// <summary>How a distro family is written: WSL records its os-release ID ("opensuse-leap"), which isn't how people write it.</summary>
public static class OsNames
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ubuntu"] = "Ubuntu",
        ["debian"] = "Debian",
        ["kali"] = "Kali Linux",
        ["opensuse-leap"] = "openSUSE Leap",
        ["opensuse-tumbleweed"] = "openSUSE Tumbleweed",
        ["sles"] = "SUSE Linux Enterprise",
        ["sled"] = "SUSE Linux Enterprise",
        ["almalinux"] = "AlmaLinux",
        ["rocky"] = "Rocky Linux",
        ["rhel"] = "Red Hat Enterprise Linux",
        ["fedora"] = "Fedora",
        ["centos"] = "CentOS",
        ["ol"] = "Oracle Linux",
        ["arch"] = "Arch Linux",
        ["archlinux"] = "Arch Linux",
        ["alpine"] = "Alpine",
        ["elxr"] = "eLxr",
        ["nixos"] = "NixOS",
        ["gentoo"] = "Gentoo",
        ["void"] = "Void Linux",
    };

    /// <summary>"openSUSE Leap 16.1" from ("opensuse-leap", "16.1"); null when there is no family.</summary>
    public static string? Describe(string? flavor, string? version)
    {
        if (string.IsNullOrWhiteSpace(flavor))
            return null;
        var name = Known.TryGetValue(flavor.Trim(), out var known) ? known : char.ToUpperInvariant(flavor.Trim()[0]) + flavor.Trim()[1..];
        return string.IsNullOrWhiteSpace(version) ? name : $"{name} {version.Trim()}";
    }
}

public interface IDistroRegistry
{
    IReadOnlyList<DistroRegistration> GetAll();
    Guid? GetDefaultId();
    void SetDefaultUid(Guid id, int uid);

    /// <summary>
    /// Gives the distro another name (WSL has no command for it): the registration's DistributionName, while it is stopped. WSL finds it by
    /// the new name from then on; everything that starts it by its id (its Start-menu shortcut, its Terminal profile) is unaffected.
    /// </summary>
    void Rename(Guid id, string newName) => throw new NotSupportedException($"{GetType().Name} can't rename a distro.");

    /// <summary>Points the registration at its Start-menu shortcut after the shortcut was renamed.</summary>
    void SetShortcutPath(Guid id, string path) => throw new NotSupportedException($"{GetType().Name} can't change a distro's shortcut.");

    /// <summary>
    /// Takes away the distro's reach into Windows: its drives aren't mounted, and it can't run Windows programs or see their PATH
    /// (registry Flags: interop, the Windows PATH and drive mounting cleared; whether it is WSL 2 kept). WSL reads it on the next start, and
    /// it wins over what the distro's own /etc/wsl.conf asks for (checked on WSL 3.0.3).
    /// </summary>
    void IsolateFromWindows(Guid id) => throw new NotSupportedException($"{GetType().Name} can't change a distro's flags.");

    /// <summary>
    /// Points a WSL 2 registration at a disk file somewhere else (rescue, when its file was moved by hand or its drive letter changed):
    /// BasePath becomes the file's folder and VhdFileName its name. WSL reads them on the next start. The file isn't touched.
    /// </summary>
    void SetDiskLocation(Guid id, string folder, string vhdFileName) => throw new NotSupportedException($"{GetType().Name} can't change where a distro's disk is.");
}

public static class DistroRegistryExtensions
{
    public static DistroRegistration? Find(this IDistroRegistry registry, string name) =>
        registry.GetAll().FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    public static DistroRegistration Get(this IDistroRegistry registry, string name) =>
        registry.Find(name) ?? throw new WbmException($"There's no WSL distro named '{name}'.");
}

public sealed class WindowsDistroRegistry : IDistroRegistry
{
    public const string LxssKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    public IReadOnlyList<DistroRegistration> GetAll()
    {
        using var root = Registry.CurrentUser.OpenSubKey(LxssKeyPath);
        if (root is null)
            return [];

        var result = new List<DistroRegistration>();
        foreach (var subKeyName in root.GetSubKeyNames())
        {
            if (!Guid.TryParse(subKeyName, out var id))
                continue;
            using var key = root.OpenSubKey(subKeyName);
            if (key?.GetValue("DistributionName") is not string name || name.Length == 0)
                continue;
            var basePath = NormalizePath(key.GetValue("BasePath") as string ?? "");
            var vhdFileName = key.GetValue("VhdFileName") as string is { Length: > 0 } vhd ? vhd : "ext4.vhdx";
            result.Add(new DistroRegistration
            {
                Id = id,
                Name = name,
                BasePath = basePath,
                Version = WslVersionOf(key.GetValue("Flags") as int?, GetInt(key, "Version", 2), Exists(basePath, vhdFileName, file: true), Exists(basePath, "rootfs", file: false)),
                DefaultUid = GetInt(key, "DefaultUid", 0),
                Flags = GetInt(key, "Flags", 0),
                State = GetInt(key, "State", DistroRegistration.StateInstalled),
                VhdFileName = vhdFileName,
                PackageFamilyName = key.GetValue("PackageFamilyName") as string,
                Flavor = key.GetValue("Flavor") as string,
                OsVersion = key.GetValue("OsVersion") as string,
                SetupPending = GetInt(key, "RunOOBE", 0) != 0,
                IsModern = GetInt(key, "Modern", 0) != 0,
                ShortcutPath = key.GetValue("ShortcutPath") as string is { Length: > 0 } shortcut ? shortcut : null,
                TerminalProfilePath = key.GetValue("TerminalProfilePath") as string is { Length: > 0 } profile ? profile : null,
            });
        }
        return result;
    }

    public Guid? GetDefaultId()
    {
        using var root = Registry.CurrentUser.OpenSubKey(LxssKeyPath);
        return root?.GetValue("DefaultDistribution") is string value && Guid.TryParse(value, out var id) ? id : null;
    }

    /// <summary>
    /// Imports always register the distro with uid 0 (root). Writing DefaultUid directly needs no
    /// username lookup and doesn't have to start the distro; WSL reads it on the next launch.
    /// </summary>
    public void SetDefaultUid(Guid id, int uid)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{LxssKeyPath}\{id:B}", writable: true)
            ?? throw new WbmException("Couldn't find the distro's registry entry to set its default user.");
        key.SetValue("DefaultUid", uid, RegistryValueKind.DWord);
    }

    public void Rename(Guid id, string newName)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{LxssKeyPath}\{id:B}", writable: true)
            ?? throw new WbmException("Couldn't find the distro's registry entry to rename it.");
        key.SetValue("DistributionName", newName, RegistryValueKind.String);
    }

    public void SetShortcutPath(Guid id, string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{LxssKeyPath}\{id:B}", writable: true)
            ?? throw new WbmException("Couldn't find the distro's registry entry.");
        key.SetValue("ShortcutPath", path, RegistryValueKind.String);
    }

    public void IsolateFromWindows(Guid id)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{LxssKeyPath}\{id:B}", writable: true)
            ?? throw new WbmException("Couldn't find the distro's registry entry to keep it from Windows' drives.");
        // No Flags value (an old registration): its version says whether it is WSL 2, and that must stay as it is.
        var flags = key.GetValue("Flags") as int? ?? (GetInt(key, "Version", 2) >= 2 ? VirtualMachineFlag : 0);
        key.SetValue("Flags", flags & ~WindowsAccessFlags, RegistryValueKind.DWord);
    }

    public void SetDiskLocation(Guid id, string folder, string vhdFileName)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{LxssKeyPath}\{id:B}", writable: true)
            ?? throw new WbmException("Couldn't find the distro's registry entry to point it at its disk.");
        // Written the way WSL wrote it: its own imports keep the \\?\ form.
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var basePath = key.GetValue("BasePath") is string old && old.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\" + full : full;
        key.SetValue("BasePath", basePath, RegistryValueKind.String);
        key.SetValue("VhdFileName", vhdFileName, RegistryValueKind.String);
    }

    /// <summary>The Flags bits that let a distro into Windows: interop (1), the Windows PATH (2) and drive mounting (4).</summary>
    internal const int WindowsAccessFlags = 1 | 2 | 4;

    /// <summary>The Flags bit WSL sets for a distro that runs in the virtual machine, which is what makes it WSL 2.</summary>
    internal const int VirtualMachineFlag = 8;

    /// <summary>
    /// Whether a distro is WSL 1 or 2. The registry's "Version" value does NOT say: it stays 2 for a distro that was imported as WSL 1
    /// and after "wsl --set-version 1" (checked on real WSL 3.0.3: imported with --version 1 gives Version=2, Flags=7; WSL 2 gives Flags=15).
    /// What changes is bit 8 of Flags. Without a Flags value (old registrations) the "Version" value is all there is.
    /// </summary>
    internal static int WslVersionOf(int? flags, int versionValue) => flags is { } f ? ((f & VirtualMachineFlag) != 0 ? 2 : 1) : versionValue;

    /// <summary>
    /// As above, held against what is on the disk (v0.16.1), which doesn't depend on what a later WSL makes of that bit: a WSL 2 distro
    /// is a disk file, a WSL 1 distro a rootfs folder. When exactly one of them is there, it says which; otherwise the registry does.
    /// </summary>
    internal static int WslVersionOf(int? flags, int versionValue, bool diskFile, bool rootfsFolder) =>
        diskFile != rootfsFolder ? (diskFile ? 2 : 1) : WslVersionOf(flags, versionValue);

    private static bool Exists(string folder, string name, bool file)
    {
        if (folder.Length == 0)
            return false;
        try
        {
            var path = Path.Combine(folder, name);
            return file ? File.Exists(path) : Directory.Exists(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static int GetInt(RegistryKey key, string name, int fallback) => key.GetValue(name) is int value ? value : fallback;

    internal static string NormalizePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }
}
