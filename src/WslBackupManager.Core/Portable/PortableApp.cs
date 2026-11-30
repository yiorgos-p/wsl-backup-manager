using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WslBackupManager.Core.Portable;

/// <summary>
/// The app is one portable exe, run from wherever the user keeps it. It's also what scheduled tasks run: given wbm's
/// arguments it works like wbm.exe, without a window. The 'wbm' command for terminals is a copy of wbm.exe that the
/// app carries inside it and writes out on request, with a note of which app it belongs to.
/// </summary>
public static class PortableApp
{
    public const string AppExeName = "WslBackupManager.exe";
    public const string WbmExeName = "wbm.exe";

    /// <summary>The app's exe under any name a release gives it: WslBackupManager.exe, WslBackupManager-0.4.1.exe...</summary>
    /// <summary>
    /// The 'wbm' command as written out (v0.14.4): this app's own exe with one field of its Windows header saying console program, so a
    /// terminal waits for it and shows what it prints, and the app runs as wbm under that name (see the App's Program). Before, the app
    /// carried a second wbm.exe with its own copy of .NET: 38 MB of every download. Null for a development build, whose exe is a small
    /// stub beside its DLLs and can't be copied on its own.
    /// </summary>
    public static Stream? OpenConsoleCopy(string appExe)
    {
        if (File.Exists(Path.ChangeExtension(appExe, ".dll")))
            return null;
        var file = File.OpenRead(appExe);
        try
        {
            var head = new byte[4096];
            file.ReadExactly(head);
            var pe = BitConverter.ToInt32(head, 0x3C);
            // The subsystem is at the same place in 32- and 64-bit headers: 68 bytes into the optional header, which follows the
            // 4-byte signature and the 20-byte file header.
            const int SubsystemOffset = 4 + 20 + 68;
            if (pe < 0 || pe + SubsystemOffset + 2 > head.Length || head[pe] != 'P' || head[pe + 1] != 'E' || head[pe + 2] != 0 || head[pe + 3] != 0)
                throw new WbmException($"{appExe} isn't a Windows program this app knows how to copy as the wbm command.");
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(pe + SubsystemOffset), 3); // IMAGE_SUBSYSTEM_WINDOWS_CUI
            return new HeadThenRest(head, file);
        }
        catch (Exception ex) when (ex is EndOfStreamException)
        {
            file.Dispose();
            throw new WbmException($"{appExe} isn't a Windows program this app knows how to copy as the wbm command.");
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Reads <paramref name="head"/>, then the rest of <paramref name="rest"/> from where it is.</summary>
    private sealed class HeadThenRest(byte[] head, Stream rest) : Stream
    {
        private int _at;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= head.Length)
                return rest.Read(buffer, offset, count);
            var n = Math.Min(count, head.Length - _at);
            Array.Copy(head, _at, buffer, offset, n);
            _at += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                rest.Dispose();
            base.Dispose(disposing);
        }
    }

    public static bool IsAppExe(string? path) =>
        Path.GetFileName(path) is { } file
        && file.StartsWith("WslBackupManager", StringComparison.OrdinalIgnoreCase)
        && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the 'wbm' command goes when it's turned on: the usual per-user programs folder, apart from the data.</summary>
    public static string CommandDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppPaths.FolderName);

    public static string CommandPath => Path.Combine(CommandDirectory, WbmExeName);

    /// <summary>Next to the 'wbm' command: the full path of the app it came from.</summary>
    public static string AppPathFile => Path.Combine(CommandDirectory, "app-path.txt");

    /// <summary>Written when the app added <see cref="CommandDirectory"/> to the PATH, so turning it off takes off that entry and only that.</summary>
    public static string PathMarker => Path.Combine(CommandDirectory, "path-entry.txt");

    public static string StartMenuShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), WbmInfo.ProductName + ".lnk");

    /// <summary>
    /// The program scheduled tasks run, for a wbm running as <paramref name="processPath"/>: the app itself when this
    /// is the app (or a 'wbm' command written out by one that's still there), since it runs without a window;
    /// otherwise this wbm.exe.
    /// </summary>
    public static string ScheduleProgram(string processPath, string? appPathFile = null)
    {
        if (IsAppExe(processPath))
            return processPath;
        var noteFile = appPathFile ?? Path.Combine(Path.GetDirectoryName(processPath) ?? "", "app-path.txt");
        try
        {
            // Only the app itself (v0.14.2): a schedule runs what this names, maybe with full rights.
            if (File.Exists(noteFile) && File.ReadAllText(noteFile).Trim() is { Length: > 0 } app && File.Exists(app) && IsAppExe(app))
                return app;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        // A development build: the app's own output folder is a sibling of wbm's.
        var sibling = Path.Combine(Path.GetDirectoryName(processPath) ?? "", AppExeName);
        return File.Exists(sibling) ? sibling : processPath;
    }

    /// <summary>
    /// Arguments meant for wbm rather than the window: one of wbm's <paramref name="commands"/>, after any options (and
    /// an option's value). "--demo" opens the window in demo mode; "--demo list" lists distros; a file dropped on the
    /// exe opens the window.
    /// </summary>
    public static bool IsCommandLine(IReadOnlyList<string> args, IReadOnlyCollection<string> commands)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) || arg.Equals("--snapshots", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }
            if (!arg.StartsWith('-'))
                return commands.Contains(arg, StringComparer.OrdinalIgnoreCase);
        }
        return false;
    }

}

/// <summary>Where this copy shows up on the PC: the Start menu shortcut and the 'wbm' command. Both per user, no admin rights.</summary>
public sealed class Integration(string appExe)
{
    public string AppExe { get; } = Path.GetFullPath(appExe);

    public bool HasShortcut => ShortcutTarget() is { } target && string.Equals(target, AppExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>A shortcut that starts another copy (one moved, or another download).</summary>
    public string? OtherShortcutTarget => ShortcutTarget() is { } target && !string.Equals(target, AppExe, StringComparison.OrdinalIgnoreCase) ? target : null;

    public void SetShortcut(bool on)
    {
        if (!on)
        {
            if (File.Exists(PortableApp.StartMenuShortcut))
                File.Delete(PortableApp.StartMenuShortcut);
            return;
        }
        UseShell(shell =>
        {
            dynamic link = shell.CreateShortcut(PortableApp.StartMenuShortcut);
            link.TargetPath = AppExe;
            link.WorkingDirectory = Path.GetDirectoryName(AppExe);
            link.IconLocation = AppExe + ",0";
            link.Description = "Back up and restore WSL distros and containers";
            link.Save();
            return true;
        });
    }

    /// <summary>The 'wbm' command is written out and its folder is on the PATH.</summary>
    public bool HasCommand => File.Exists(PortableApp.CommandPath) && UserPath.Contains(UserPath.Read().Value, PortableApp.CommandDirectory);

    /// <summary>The 'wbm' command belongs to this copy (or there is none).</summary>
    public bool CommandIsOurs => !File.Exists(PortableApp.AppPathFile) || ReadAppPath() is not { } owner
        || string.Equals(owner, AppExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes wbm.exe from <paramref name="wbmExe"/> and puts its folder on the user PATH.</summary>
    public void InstallCommand(Stream wbmExe)
    {
        WriteCommand(wbmExe);
        // A PATH that already has the folder (in any spelling) is the user's doing, and stays theirs.
        if (UserPath.Update(path => UserPath.Add(path, PortableApp.CommandDirectory)))
            File.WriteAllText(PortableApp.PathMarker, PortableApp.CommandDirectory);
    }

    /// <summary>
    /// Brings the 'wbm' command up to this copy's version after an update. Only this copy's command is touched (or one
    /// whose copy is gone): another copy started from Downloads or a USB stick mustn't take it over. Nothing happens
    /// if it's turned off. Returns whether it was rewritten.
    /// </summary>
    public bool RefreshCommand(Stream? wbmExe, string version)
    {
        if (wbmExe is null || !File.Exists(PortableApp.CommandPath))
            return false;
        if (ReadAppPath() is { } owner && !string.Equals(owner, AppExe, StringComparison.OrdinalIgnoreCase) && File.Exists(owner))
            return false;
        var current = FileVersionInfo.GetVersionInfo(PortableApp.CommandPath).ProductVersion?.Split('+')[0];
        if (current == version && ReadAppPath() is not null)
            return false;
        WriteCommand(wbmExe);
        return true;
    }

    public void RemoveCommand()
    {
        if (File.Exists(PortableApp.PathMarker) && File.ReadAllText(PortableApp.PathMarker).Trim() is { Length: > 0 } added)
            UserPath.Update(path => UserPath.Remove(path, added));
        foreach (var file in new[] { PortableApp.CommandPath, PortableApp.AppPathFile, PortableApp.PathMarker, PortableApp.CommandPath + ".old" })
            DeleteOrSetAside(file);
        try
        {
            if (Directory.Exists(PortableApp.CommandDirectory) && !Directory.EnumerateFileSystemEntries(PortableApp.CommandDirectory).Any())
                Directory.Delete(PortableApp.CommandDirectory);
        }
        catch (IOException)
        {
        }
    }

    private void WriteCommand(Stream wbmExe)
    {
        Directory.CreateDirectory(PortableApp.CommandDirectory);
        // A wbm.exe that's running can't be overwritten, but it can be renamed out of the way.
        DeleteOrSetAside(PortableApp.CommandPath);
        var temp = PortableApp.CommandPath + ".new";
        using (var file = File.Create(temp))
            wbmExe.CopyTo(file);
        File.Move(temp, PortableApp.CommandPath, overwrite: true);
        File.WriteAllText(PortableApp.AppPathFile, AppExe);
        try
        {
            File.Delete(PortableApp.CommandPath + ".old");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still running; it goes next time.
        }
    }

    private static void DeleteOrSetAside(string file)
    {
        if (!File.Exists(file))
            return;
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Move(file, file + ".old", overwrite: true);
        }
    }

    private static string? ReadAppPath()
    {
        try
        {
            return File.Exists(PortableApp.AppPathFile) ? File.ReadAllText(PortableApp.AppPathFile).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ShortcutTarget() =>
        File.Exists(PortableApp.StartMenuShortcut)
            ? UseShell(shell => (string?)shell.CreateShortcut(PortableApp.StartMenuShortcut).TargetPath)
            : null;

    private static T UseShell<T>(Func<dynamic, T> action)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new WbmException("Windows Script Host isn't available, so the shortcut can't be made.");
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(type)!;
            return action(shell);
        }
        catch (COMException ex)
        {
            throw new WbmException($"The Start menu shortcut couldn't be changed: {ex.Message}", ex);
        }
        finally
        {
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.FinalReleaseComObject(shell);
        }
    }
}
