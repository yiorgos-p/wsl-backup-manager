using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

public sealed record RestoreTestRequest
{
    /// <summary>The distros to test. Empty: every distro that has a backup, except the ones "back up all" leaves out.</summary>
    public IReadOnlyList<string> Distros { get; init; } = [];

    /// <summary>Test the copy at the off-site destination (downloaded, decrypted and checked) instead of the one on this PC.</summary>
    public bool FromOffsite { get; init; }
}

public sealed record RestoreTestResult(string Distro, string? BackupFile, bool Success, string Message, TimeSpan Duration);

/// <summary>
/// Proves a backup can really be restored: imports the newest one into a throwaway distro, checks that the distro starts and
/// a shell answers, and removes it again. The throwaway is kept from Windows: its drives aren't mounted and it can't run Windows programs
/// (<see cref="IDistroRegistry.IsolateFromWindows"/>), and for a tar backup its own /etc/fstab doesn't mount anything either (its wsl.conf
/// is set aside on the way in, v0.14.1: WSL has no registry flag for that), so what the backup starts (its services, its cron jobs) doesn't
/// reach this PC's files by way of /mnt/c, a Windows folder its fstab names, or a Windows program. A disk image (and tar.xz) can't be
/// changed before it starts, so for those its fstab still applies, and the result says so. It is not a sandbox: root inside could still
/// mount a drive on purpose (checked on WSL 3.0.3).
/// Only the distro it made itself (named <c>wbm-restoretest-…</c>, and not there before)
/// is ever unregistered. With <see cref="RestoreTestRequest.FromOffsite"/> it tests the second copy end to end: download,
/// decryption, checksums, then the restore.
/// </summary>
public sealed class RestoreTestService(
    IWslClient wsl,
    IDistroRegistry registry,
    RestoreService restore,
    OffsiteService offsite,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    public const string TestPrefix = "wbm-restoretest-";

    /// <summary>What runs inside the restored distro: it must have a shell and an /etc, and say so.</summary>
    public const string CheckScript = """
        test -x /bin/sh || { echo "no /bin/sh"; exit 11; }
        test -d /etc || { echo "no /etc"; exit 12; }
        echo wbm-restore-test-ok
        (. /etc/os-release 2>/dev/null && echo "$PRETTY_NAME") || true
        while read -r mount; do case "$mount" in *drvfs*) echo wbm-windows-folders-mounted; break;; esac; done < /proc/mounts 2>/dev/null || true
        """;

    /// <summary>What the check prints when a Windows drive or folder is mounted in the test distro: it says so, rather than take it on trust (v0.16.1).</summary>
    internal const string MountedMark = "wbm-windows-folders-mounted";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Tests each distro in turn. One failing doesn't stop the others; the results say which.</summary>
    public async Task<IReadOnlyList<RestoreTestResult>> RunAsync(RestoreTestRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var current = settings();
        var names = request.Distros.Count > 0
            ? request.Distros.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new BackupCatalog(current.BackupRoot).Scan().Where(e => e.Kind != BackupKind.Safety).Select(e => e.DistroName)
                .Where(n => !Wildcard.MatchesAny(n, current.ExcludePatterns)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var results = new List<RestoreTestResult>();
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await TestAsync(name, request.FromOffsite, progress, cancellationToken));
        }
        return results;
    }

    public async Task<RestoreTestResult> TestAsync(string distro, bool fromOffsite, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var started = _time.GetTimestamp();
        string? backupName = null;
        try
        {
            var message = await RunTestAsync(distro, fromOffsite, progress, v => backupName = v, cancellationToken);
            var result = new RestoreTestResult(distro, backupName, true, message, _time.GetElapsedTime(started));
            Log(result);
            return result;
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            var result = new RestoreTestResult(distro, backupName, false, ex.Message, _time.GetElapsedTime(started));
            Log(result);
            return result;
        }
    }

    private async Task<string> RunTestAsync(string distro, bool fromOffsite, IProgress<OperationProgress>? progress, Action<string> named, CancellationToken ct)
    {
        var current = settings();
        var reporter = new ProgressReporter(progress, _time);
        var work = Path.Combine(current.InstallRoot, ".restore-tests", Guid.NewGuid().ToString("N")[..8]);
        // A name of its own, so two tests at once (a scheduled one and one by hand) can never clean up after each other.
        var name = $"{TestPrefix}{_time.GetLocalNow().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
        var existingBefore = registry.GetAll().Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installDirectory = Path.Combine(work, name);

        // Everything that makes files or a distro is inside this try, so whatever happens (a failed or cancelled download, no room,
        // a restore that stops half way) is cleaned up.
        try
        {
            BackupEntry entry;
            var origin = "on this PC";
            if (fromOffsite)
            {
                reporter.Stage(OperationStage.Preparing, $"Looking for the newest off-site copy of {distro}");
                var listing = await offsite.ListAsync(null, ct);
                var newest = listing.Backups.Where(b => b.Manifest.Kind == "distro" && string.Equals(b.Manifest.Source, distro, StringComparison.OrdinalIgnoreCase))
                                 .OrderByDescending(b => b.Manifest.CreatedUtc).FirstOrDefault()
                             ?? throw new WbmException($"There is no off-site copy of {distro} to test.");
                named(newest.Manifest.FileName);
                // The copy is downloaded and then restored: room for both, checked before anything is downloaded.
                RequireRoom(current, newest.Manifest.FileName, newest.Manifest.SourceSize, downloaded: true);
                Directory.CreateDirectory(work);
                var (path, _) = await offsite.FetchAsync(newest, Path.Combine(work, "download"), progress, ct);
                entry = BackupCatalog.Load(path);
                origin = "from the off-site copy";
            }
            else
            {
                entry = new BackupCatalog(current.BackupRoot).ScanDistro(distro).Where(e => e.Kind != BackupKind.Safety).OrderByDescending(e => e.CreatedUtc).FirstOrDefault()
                        ?? throw new WbmException($"There is no backup of {distro} to test.");
                named(entry.FileName);
                RequireRoom(current, entry.FileName, ChainBytes(entry), downloaded: false);
            }

            reporter.Stage(OperationStage.Importing, $"Restoring {entry.FileName} as a test distro");
            var outcome = await restore.RestoreAsNewWithNoteAsync(new RestoreRequest
            {
                Backup = entry,
                DistroName = name,
                InstallDirectory = installDirectory,
                VerifyFirst = true,
                RestoreDefaultUser = false,
                IsolateFromWindows = true,
            }, progress, ct);

            reporter.Stage(OperationStage.Verifying, "Starting the restored distro");
            var check = await wsl.RunInDistroAsync(name, CheckScript, TimeSpan.FromMinutes(3), ct);
            if (check.ExitCode != 0 || !check.StandardOutput.Contains("wbm-restore-test-ok", StringComparison.Ordinal))
                throw new WbmException($"{entry.FileName} was restored, but the distro doesn't work: " +
                                       (WithoutTranslateWarning(check.CombinedOutput) is { Length: > 0 } output ? output
                                        : check.ExitCode != 0 ? $"the check exited with code {check.ExitCode}"
                                        : "the check ran, but didn't report that a shell answered") + ".");
            var said = check.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var os = said.Skip(1).FirstOrDefault(line => line != MountedMark);
            var mounted = said.Contains(MountedMark);
            // Its own fstab set aside and Windows' drives there all the same: WSL no longer keeps them away. The backup is good, but a
            // test that runs what is in a backup next to your files has to be heard about, so it fails (v0.16.2).
            if (outcome.Fixes?.WslConfSetAside == true && mounted)
                throw new WbmException($"{entry.FileName} was restored and started{(os is null ? "" : $" ({os})")}, so the backup is good, but the test distro was NOT kept from " +
                                       "Windows' drives though the app asked WSL for it: this version of WSL mounts them all the same. Update the app before the next restore test.");
            var kept = (outcome.Fixes?.WslConfSetAside == true, mounted) switch
            {
                (true, _) => "kept from Windows' drives and folders (systemd off, as it mounts /etc/fstab's folders itself)",
                (false, false) => "kept from Windows' drives (though not from folders its own /etc/fstab mounts: a disk-image or tar.xz backup can't be changed before it starts)",
                (false, true) => "with Windows folders mounted in it (by its own /etc/fstab, which a disk-image or tar.xz backup keeps, or because this version of WSL doesn't keep the drives away)",
            };
            return $"Restored {entry.FileName} ({origin}) into a throwaway distro, {kept}; it started and a shell answered{(os is null ? "" : $" ({os})")}. " +
                   $"The test distro was removed.{(outcome.Note is { } note ? " " + note : "")}";
        }
        finally
        {
            await CleanUpAsync(name, existingBefore, work);
        }
    }

    /// <summary>
    /// wsl.exe starts a command in the Linux form of Windows' current folder; with the drives kept away it can't, and says so ("wsl: Failed
    /// to translate 'C:\…'"). That is the isolation working, not the backup failing: it is left out of what is reported.
    /// </summary>
    internal static string WithoutTranslateWarning(string output) =>
        string.Join('\n', output.Split('\n').Where(l => !l.TrimStart().StartsWith("wsl: Failed to translate", StringComparison.Ordinal))).Trim();

    /// <summary>The size of everything restoring this backup reads: for an increment, its whole chain.</summary>
    private static long ChainBytes(BackupEntry entry) =>
        entry.IsIncrement && BackupChains.Resolve(entry, new BackupCatalog(Path.GetDirectoryName(entry.FilePath)!).Scan()) is { Ok: true } chain
            ? chain.Members.Sum(m => m.SizeBytes)
            : entry.SizeBytes;

    /// <summary>
    /// A distro restored from a backup takes about twice the backup's size (a disk image, about as much), and a copy brought back
    /// from off-site is on disk as well while it is restored.
    /// </summary>
    private static void RequireRoom(AppSettings current, string fileName, long size, bool downloaded)
    {
        var isDisk = BackupFormatExtensions.FromPath(fileName) == BackupFormat.Vhd;
        var needed = (isDisk ? (long)(size * 1.1) : size * 2) + (downloaded ? size : 0);
        if (DiskSpace.GetAvailableBytes(current.InstallRoot) is { } free && free < needed)
            throw new WbmException($"There is not enough room to restore {fileName} into a test distro: about {Format.Bytes(needed)} are needed in {current.InstallRoot}, {Format.Bytes(free)} are free.");
    }

    /// <summary>
    /// Removes what the test made: the test distro (only if it is new, has this test's name and is registered), then its files and any
    /// download. If the distro couldn't be removed, its files stay, so that unregistering it by hand still works.
    /// </summary>
    private async Task CleanUpAsync(string name, HashSet<string> existingBefore, string work)
    {
        var removed = true;
        try
        {
            if (name.StartsWith(TestPrefix, StringComparison.Ordinal) && !existingBefore.Contains(name) && registry.Find(name) is not null)
            {
                try
                {
                    await wsl.TerminateAsync(name, CancellationToken.None);
                }
                catch (WbmException)
                {
                    // unregistering stops it anyway
                }
                await wsl.UnregisterAsync(name, CancellationToken.None);
            }
        }
        catch (WbmException ex)
        {
            removed = false;
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "restore-test", name, false, $"The test distro {name} couldn't be removed: {ex.Message} Remove it with: wsl --unregister {name}"));
        }
        if (removed)
            FileOps.TryDeleteDirectory(work);
    }

    private void Log(RestoreTestResult result) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), "restore-test", result.Distro, result.Success,
            result.Success ? result.Message : $"Restore test failed: {result.Message}"));
}
