using System.Runtime.InteropServices;

namespace WslBackupManager.Core.Infrastructure;

/// <summary>A program that has a file open, as Windows' Restart Manager names it.</summary>
public sealed record FileHolder(int ProcessId, string Name);

/// <summary>
/// Which programs have a file open (the Restart Manager, as Explorer's "file in use" dialog asks it). It needs no administrator; a process
/// of another account is still named, without being touched.
/// </summary>
public static class FileHolders
{
    /// <summary>The programs holding <paramref name="path"/> open; empty when none, or when Windows couldn't say.</summary>
    public static IReadOnlyList<FileHolder> Find(string path)
    {
        if (!OperatingSystem.IsWindows())
            return [];
        var key = new char[33]; // CCH_RM_SESSION_KEY + 1
        if (RmStartSession(out var session, 0, key) != 0)
            return [];
        try
        {
            if (RmRegisterResources(session, 1, [path], 0, null, 0, null) != 0)
                return [];
            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            var result = RmGetList(session, out needed, ref count, null, ref reasons);
            if (result == 0 || needed == 0)
                return [];
            if (result != ErrorMoreData)
                return [];
            var processes = new RmProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out needed, ref count, processes, ref reasons) != 0)
                return [];
            return processes.Take((int)count)
                .Select(p => new FileHolder(p.Process.ProcessId, string.IsNullOrWhiteSpace(p.AppName) ? $"process {p.Process.ProcessId}" : p.AppName))
                .ToList();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }
        finally
        {
            _ = RmEndSession(session);
        }
    }

    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, char[] strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications,
        RmUniqueProcess[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RmProcessInfo[]? rgAffectedApps, ref uint lpdwRebootReasons);
}
