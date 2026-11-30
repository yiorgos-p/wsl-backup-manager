using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

/// <summary>
/// Copies a WSL 2 distro's disk image. WSL keeps a disk attached to its VM from the distro's first use
/// (or import) until the VM stops, and an attached disk can't be exported (ERROR_SHARING_VIOLATION),
/// even after <c>--terminate</c>. When nothing is running the VM stops by itself about a minute later,
/// so that case waits and retries; with other distros running it never would, so it fails clearly.
/// </summary>
internal static class VhdExport
{
    public static TimeSpan VmStopTimeout { get; set; } = TimeSpan.FromMinutes(3);

    public static async Task ExportAsync(IWslClient wsl, string distro, string file, string message, long? expectedBytes,
        ProgressReporter reporter, CancellationToken ct)
    {
        if (await TryExportAsync(wsl, distro, file, message, expectedBytes, reporter, ct))
            return;

        var running = await wsl.GetRunningAsync(ct);
        if (running.Count > 0)
            throw new DiskInUseException(distro, running.Order(StringComparer.OrdinalIgnoreCase).ToList());

        reporter.Stage(OperationStage.Preparing, $"Waiting for WSL to release {distro}'s disk (WSL stops about a minute after the last distro exits)");
        if (!await wsl.WaitForVmToStopAsync(VmStopTimeout, ct) || !await TryExportAsync(wsl, distro, file, message, expectedBytes, reporter, ct))
            throw new DiskInUseException(distro, (await wsl.GetRunningAsync(ct)).Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static async Task<bool> TryExportAsync(IWslClient wsl, string distro, string file, string message, long? expectedBytes,
        ProgressReporter reporter, CancellationToken ct)
    {
        try
        {
            await FileProgress.RunAsync(() => wsl.ExportAsync(distro, file, BackupFormat.Vhd, ct),
                file, OperationStage.Exporting, message, expectedBytes, reporter);
            return true;
        }
        // Error codes such as Wsl/Service/ERROR_SHARING_VIOLATION aren't translated, unlike the text before them.
        catch (WslCommandException e) when (e.Output.Contains("ERROR_SHARING_VIOLATION", StringComparison.OrdinalIgnoreCase))
        {
            FileOps.TryDelete(file);
            return false;
        }
    }
}
