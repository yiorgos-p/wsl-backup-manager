using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace WslBackupManager.App.Services;

/// <summary>Explorer, browser and clipboard: the bits of Windows the view models need.</summary>
public interface IShellService
{
    /// <summary>Opens <paramref name="path"/> in Explorer; false if it doesn't exist.</summary>
    bool OpenFolder(string path);

    /// <summary>Opens Explorer with <paramref name="filePath"/> selected; false if it doesn't exist.</summary>
    bool ShowInExplorer(string filePath);

    void OpenUrl(string url);

    bool CopyText(string text);

    /// <summary>Opens a terminal in a distro (Windows Terminal if it is there, else a console window); false if none could be started.</summary>
    bool OpenTerminal(string distro);

    /// <summary>
    /// A terminal as root in <paramref name="distro"/>, with <paramref name="shell"/> run directly (<c>wsl -u root --exec</c>): past the
    /// default user, their shell and the login, for repairs (v0.13).
    /// </summary>
    bool OpenRootTerminal(string distro, IReadOnlyList<string> shell);

    /// <summary>Opens the distro's own files (<c>\\wsl.localhost\&lt;distro&gt;</c>) in Explorer; WSL starts the distro for it.</summary>
    bool OpenDistroFiles(string distro);

    /// <summary>VS Code is installed (its command-line launcher was found).</summary>
    bool HasVsCode { get; }

    /// <summary>Opens VS Code connected to the distro (<c>code --remote wsl+&lt;distro&gt;</c>, which needs its WSL extension).</summary>
    bool OpenVsCode(string distro);

    /// <summary>Microsoft's WSL Settings app (it came with WSL 2.3) is there.</summary>
    bool HasWslSettings { get; }

    /// <summary>Opens Microsoft's WSL Settings app, which edits .wslconfig (memory, processors, networking…).</summary>
    bool OpenWslSettings();
}

public sealed class ShellService : IShellService
{
    public bool OpenFolder(string path)
    {
        if (!Directory.Exists(path))
            return false;
        return Start("explorer.exe", $"\"{path}\"");
    }

    public bool ShowInExplorer(string filePath)
    {
        if (!File.Exists(filePath))
            return Directory.Exists(Path.GetDirectoryName(filePath)) && OpenFolder(Path.GetDirectoryName(filePath)!);
        return Start("explorer.exe", $"/select,\"{filePath}\"");
    }

    public void OpenUrl(string url) => Start(url, null);

    public bool CopyText(string text) => TryCopy(text);

    public bool OpenTerminal(string distro)
    {
        // Windows Terminal's launcher lives in the user's WindowsApps folder (an app execution alias); without it a plain console does.
        var terminal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(terminal)
            ? Start(terminal, $"wsl.exe -d \"{distro}\"")
            : Start("wsl.exe", $"-d \"{distro}\"");
    }

    public bool OpenRootTerminal(string distro, IReadOnlyList<string> shell)
    {
        var args = $"-d \"{distro}\" -u root --exec {string.Join(' ', shell.Select(a => $"\"{a}\""))}";
        var terminal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(terminal) ? Start(terminal, "wsl.exe " + args) : Start("wsl.exe", args);
    }

    // No backslash before the closing quote: it would escape the quote.
    public bool OpenDistroFiles(string distro) => Start("explorer.exe", $"\"\\\\wsl.localhost\\{distro}\"");

    private static readonly Lazy<string?> VsCodeLauncher = new(FindVsCode);

    public bool HasVsCode => VsCodeLauncher.Value is not null;

    public bool OpenVsCode(string distro)
    {
        if (VsCodeLauncher.Value is not { } code)
            return false;
        try
        {
            // code.cmd is a batch file: run it without a console window flashing up.
            // cmd.exe from System32 (not one beside the app), and the distro's name quoted: it is passed through cmd's own parsing.
            using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                { Arguments = $"/d /c \"\"{code}\" --remote \"wsl+{distro}\"\"", UseShellExecute = false, CreateNoWindow = true });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <summary>VS Code's launcher: a per-user install first, then a machine-wide one, then whatever 'code.cmd' is on the PATH.</summary>
    private static string? FindVsCode()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "bin", "code.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "bin", "code.cmd"),
        ];
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(folder, "code.cmd");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    private static string WslSettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslsettings", "wslsettings.exe");

    public bool HasWslSettings => File.Exists(WslSettingsPath);

    public bool OpenWslSettings() => HasWslSettings && Start(WslSettingsPath, null);

    /// <summary>The clipboard can be briefly locked by another app; a failed copy isn't worth an error.</summary>
    public static bool TryCopy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static bool Start(string fileName, string? arguments)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(fileName) { Arguments = arguments ?? "", UseShellExecute = true });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
