using Microsoft.Win32;

namespace WslBackupManager.Core;

/// <summary>Remembers the data folder chosen in Settings; null means the default folders.</summary>
public interface IDataFolderChoice
{
    string? Get();
    void Set(string? directory);
}

/// <summary>
/// Per user, in <c>HKCU\Software\WslBackupManager</c>, so the window, wbm and scheduled runs all find the same folder
/// whichever copy of the program they are.
/// </summary>
public sealed class RegistryDataFolderChoice : IDataFolderChoice
{
    public static RegistryDataFolderChoice Instance { get; } = new();

    private const string KeyPath = @"Software\WslBackupManager";
    private const string ValueName = "DataDirectory";

    public string? Get()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) is string { Length: > 0 } directory ? directory : null;
    }

    public void Set(string? directory)
    {
        if (directory is null)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            existing?.DeleteValue(ValueName, throwOnMissingValue: false);
            if (existing is not null && existing.ValueCount == 0 && existing.SubKeyCount == 0)
            {
                existing.Close();
                Registry.CurrentUser.DeleteSubKey(KeyPath, throwOnMissingSubKey: false);
            }
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(ValueName, directory, RegistryValueKind.String);
    }
}

/// <summary>For demo mode and tests.</summary>
public sealed class MemoryDataFolderChoice : IDataFolderChoice
{
    private string? _directory;

    public string? Get() => _directory;

    public void Set(string? directory) => _directory = directory;
}

/// <summary>The data folder chosen in Settings isn't there (a drive not connected?). Nothing starts afresh somewhere else.</summary>
public sealed class DataFolderMissingException(string directory)
    : WbmException($"The data folder {directory} can't be found. Is its drive connected? Connect it, or go back to the default folders: start the app " +
                   "(it offers to), or run 'wbm settings data-folder --default'.")
{
    public string Directory { get; } = directory;
}

/// <summary>
/// Where settings and history live: <c>--data-dir</c> or WBM_DATA_DIR if given, else a folder chosen in Settings,
/// else the defaults (%APPDATA% for settings, %LOCALAPPDATA% for history). A chosen folder holds both.
/// </summary>
public sealed class DataFolder(IDataFolderChoice choice, string defaultSettingsDirectory, string defaultHistoryDirectory, string? overrideDirectory)
{
    public const string SettingsFileName = "settings.json";
    public const string HistoryFileName = "history.jsonl";
    public const string ErrorLogFileName = "gui-errors.log";

    /// <summary>Set by --data-dir or WBM_DATA_DIR, which Settings can't change.</summary>
    public bool IsOverridden => overrideDirectory is not null;

    /// <summary>The folder chosen in Settings, or null for the defaults (or when overridden).</summary>
    public string? Chosen => overrideDirectory is null ? choice.Get() : null;

    public string SettingsDirectory => overrideDirectory ?? Chosen ?? defaultSettingsDirectory;
    public string HistoryDirectory => overrideDirectory ?? Chosen ?? defaultHistoryDirectory;

    public string SettingsFile => Path.Combine(SettingsDirectory, SettingsFileName);
    public string HistoryFile => Path.Combine(HistoryDirectory, HistoryFileName);

    /// <summary>"C:\Users\me\AppData\Roaming\WslBackupManager (settings) and ...\Local\WslBackupManager (history)", or the one folder.</summary>
    public string Describe() => SettingsDirectory == HistoryDirectory
        ? SettingsDirectory
        : $"{SettingsDirectory} (settings) and {HistoryDirectory} (history)";

    /// <summary>
    /// True for a folder (not a drive's root) with nothing in it but the app's own files (settings, history, the error log, and their
    /// copies and temp files), or nothing at all: one the app may keep to you (v0.14.5) without changing anything else's permissions.
    /// </summary>
    /// <summary>The app's own work folder in the data folder: plain work files when the backup drive keeps no permissions.</summary>
    public const string WorkFolderName = "work";

    public static bool HoldsOnlyAppFiles(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder).TrimEnd('\\');
            if (Path.GetPathRoot(full)?.TrimEnd('\\') is { } root && string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!System.IO.Directory.Exists(full))
                return true;
            return System.IO.Directory.EnumerateFileSystemEntries(full).Select(Path.GetFileName).All(name =>
                name is SettingsFileName or HistoryFileName or ErrorLogFileName or WorkFolderName
                || name!.StartsWith(SettingsFileName + ".", StringComparison.OrdinalIgnoreCase) // settings.json.bad, .<time>.bad
                || name.StartsWith("." + SettingsFileName + ".", StringComparison.OrdinalIgnoreCase)); // the temp file of a save
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Settings or history have been written here already, so moving means moving them.</summary>
    public bool HasData => File.Exists(SettingsFile) || File.Exists(HistoryFile);

    /// <summary>Throws when the chosen folder isn't there, rather than start afresh somewhere else.</summary>
    public void RequireAvailable()
    {
        if (Chosen is { } directory && !System.IO.Directory.Exists(directory))
            throw new DataFolderMissingException(directory);
    }

    /// <summary>Forgets a chosen folder (its files stay), so the defaults are used from now on.</summary>
    public void ForgetChoice()
    {
        if (!IsOverridden)
            choice.Set(null);
    }

}
