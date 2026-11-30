using System.Globalization;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Wsl;

/// <summary>What to do to one distro; <see cref="StopIfRunning"/> lets the operation stop it first (it can't run while the disk changes).</summary>
public record ManageRequest
{
    public required string Distro { get; init; }
    public bool StopIfRunning { get; init; }
}

public sealed record MoveRequest : ManageRequest
{
    public required string Folder { get; init; }

    /// <summary>Take a safety backup first (default): kept afterwards, and the way back if something goes wrong.</summary>
    public bool SafetyBackup { get; init; } = true;
}

public sealed record ResizeRequest : ManageRequest
{
    /// <summary>A size such as <c>40GB</c>, <c>512MB</c> or <c>1.5TB</c>.</summary>
    public required string Size { get; init; }

    public bool SafetyBackup { get; init; } = true;
}

public sealed record DeleteRequest : ManageRequest
{
    /// <summary>Take a safety backup first (default): kept afterwards, the way back if the distro turns out to be needed.</summary>
    public bool SafetyBackup { get; init; } = true;

    /// <summary>Delete it even though another app manages it (Docker Desktop's distro, say), which then stops working until it makes a new one.</summary>
    public bool EvenIfToolOwned { get; init; }
}

public sealed record ConvertRequest : ManageRequest
{
    /// <summary>1 or 2.</summary>
    public required int Version { get; init; }

    public bool SafetyBackup { get; init; } = true;
}

public sealed record ManageResult(string Message, BackupEntry? SafetyBackup = null, string? Warning = null);

/// <summary>
/// <c>wsl --manage</c>: default distro and user, moving a distro's disk, resizing it, compacting it. The disk operations need the distro
/// stopped and WSL to have let go of the disk, which it does about a minute after the last distro exits (only that distro is ever
/// stopped, never WSL as a whole). Moving and resizing take a safety backup first unless told not to.
/// </summary>
public sealed partial class DistroManageService(
    IWslClient wsl,
    IDistroRegistry registry,
    BackupService backups,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private const long MinimumDisk = 1L << 30;
    private const long MaximumDisk = 64L << 40;

    /// <summary>How long to wait for WSL to let go of a disk.</summary>
    public static TimeSpan VmStopTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The Start menu's Programs folder, where WSL puts a folder per distro; Delete removes the deleted distro's if it is empty. Null (tests,
    /// demo mode) leaves the Start menu alone: only the real system sets it.
    /// </summary>
    public string? StartMenuProgramsFolder { get; set; }

    public async Task<ManageResult> SetDefaultAsync(string distro, CancellationToken ct = default)
    {
        var target = registry.Get(distro);
        return await LoggedAsync("set-default", target.Name, async () =>
        {
            if (registry.GetDefaultId() == target.Id)
                return new ManageResult($"{target.Name} is already the default distro.");
            await wsl.SetDefaultAsync(target.Name, ct);
            return new ManageResult($"{target.Name} is now the default distro.");
        });
    }

    public async Task<ManageResult> SetDefaultUserAsync(string distro, string user, CancellationToken ct = default)
    {
        var target = registry.Get(distro);
        user = user.Trim();
        if (!UserName().IsMatch(user))
            throw new WbmException("Enter a user name: letters, digits, '.', '_' and '-', starting with a letter or '_'.");
        if (!(await wsl.GetCapabilitiesAsync(ct)).ManageSetDefaultUser)
            throw new WbmException("This version of WSL can't set a distro's default user. Update WSL.");
        return await LoggedAsync("default-user", target.Name, async () =>
        {
            try
            {
                await wsl.SetDefaultUserAsync(target.Name, user, ct);
            }
            catch (WslCommandException e) when (e.Output.Contains("unknown user", StringComparison.OrdinalIgnoreCase))
            {
                throw new WbmException($"There's no user '{user}' in {target.Name}.", e);
            }
            return new ManageResult($"{target.Name} now opens as {user}.");
        });
    }

    /// <summary>
    /// Starts a distro (it stays up for a while after the last shell, as WSL decides). Nothing else changes. It is started as it opens
    /// (its default user, through their shell), so a distro that can't open fails here too and can be diagnosed (v0.13); one whose
    /// first-run setup hasn't run yet is started as root, so its setup is left for its first terminal.
    /// </summary>
    public async Task<ManageResult> StartAsync(string distro, CancellationToken ct = default)
    {
        var target = registry.Get(distro);
        return await LoggedAsync("start", target.Name, async () =>
        {
            RequireReady(target);
            var result = target.SetupPending
                ? await wsl.RunInDistroAsync(target.Name, "true", TimeSpan.FromMinutes(2), ct)
                : await wsl.ProbeStartAsync(target.Name, TimeSpan.FromMinutes(2), ct);
            if (result.ExitCode != 0)
                throw new DistroWontStartException(target.Name, RescueService.Clean(result.CombinedOutput));
            // It started as root instead (the default user doesn't exist), or slowly (systemd that isn't there): worth a word.
            var warning = RescueService.Classify(0, result.CombinedOutput) is StartProblem.UserMissing or StartProblem.SystemdMissing
                ? $"WSL said: {RescueService.Clean(result.CombinedOutput)} Diagnose it to see why." : null;
            return new ManageResult($"{target.Name} is running.", null, warning);
        });
    }

    /// <summary>
    /// Stops one distro (<c>wsl --terminate</c>); everything running in it ends. Never WSL as a whole. A caller that didn't ask
    /// the person (because the distro looked stopped) passes <paramref name="stopIfRunning"/> = false, and a distro that has started
    /// since is then left running and reported, instead of being ended without a word.
    /// </summary>
    public async Task<ManageResult> StopAsync(string distro, bool stopIfRunning = true, CancellationToken ct = default)
    {
        var target = registry.Get(distro);
        return await LoggedAsync("stop", target.Name, async () =>
        {
            RequireReady(target);
            if (!(await wsl.GetRunningAsync(ct)).Contains(target.Name))
                return new ManageResult($"{target.Name} wasn't running.");
            if (!stopIfRunning)
                throw new DistroRunningException(target.Name, "Stopping it");
            await wsl.TerminateAsync(target.Name, ct);
            return new ManageResult($"Stopped {target.Name}.");
        });
    }

    /// <summary>
    /// Removes a distro and its disk (<c>wsl --unregister</c>). A safety backup is taken first unless told not to, and if it can't be
    /// taken nothing is removed. The distro's earlier backups in the backup folder are never touched.
    /// </summary>
    public async Task<ManageResult> DeleteAsync(DeleteRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var target = registry.Get(request.Distro);
        return await LoggedAsync("delete", target.Name, async () =>
        {
            RequireReady(target);
            if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool && !request.EvenIfToolOwned)
                throw new WbmException($"{target.Name} belongs to {tool}, which made it and expects to find it: deleting it here breaks {tool} until it makes a new one. " +
                                       $"{tool}'s own settings can reset it properly. Nothing was deleted.");
            var wasDefault = registry.GetDefaultId() == target.Id;
            await RequireMayStopAsync(target, request.StopIfRunning, "Deleting it", ct);
            var safety = request.SafetyBackup
                ? await SafetyBackupAsync(target, "pre-delete", $"Automatic safety backup before deleting {target.Name}", request.StopIfRunning, progress, reporter, ct)
                : null;

            // Point of no return: from here the distro is going. The backup may have taken minutes: if it was started in the meantime
            // and it wasn't agreed to stop it, nothing is deleted (the safety backup stays).
            reporter.Cancellable = false;
            if ((await wsl.GetRunningAsync(CancellationToken.None)).Contains(target.Name))
            {
                if (!request.StopIfRunning)
                    throw new DistroRunningException(target.Name, "Deleting it");
                reporter.Stage(OperationStage.Stopping, $"Stopping {target.Name}");
                await wsl.TerminateAsync(target.Name, CancellationToken.None);
            }
            reporter.Stage(OperationStage.Configuring, $"Deleting {target.Name}");
            await wsl.UnregisterAsync(target.Name, CancellationToken.None);
            if (registry.Find(target.Name) is not null)
                throw new WbmException($"WSL reported success, but {target.Name} is still registered.");

            // WSL removes the disk and leaves its folder behind. An empty one goes; anything else in it is none of our business.
            if (!target.IsStoreInstalled)
                FileOps.TryDeleteEmptyDirectory(target.BasePath);
            // WSL also makes a Start-menu folder for a distro the first time it starts (for its Linux apps' shortcuts) and leaves that
            // behind too (checked on WSL 3.0.3): an empty one goes.
            // Only a folder directly in Programs whose name is exactly the distro's ("Ubuntu." would otherwise be Windows' "Ubuntu").
            if (StartMenuProgramsFolder is { } programs && Path.GetFullPath(Path.Combine(programs, target.Name)) is var menu
                && string.Equals(Path.GetDirectoryName(menu), Path.TrimEndingDirectorySeparator(Path.GetFullPath(programs)), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(menu), target.Name, StringComparison.Ordinal))
                FileOps.TryDeleteEmptyDirectory(menu);
            reporter.Report(new OperationProgress(OperationStage.Done, $"Deleted {target.Name}"), force: true);
            var message = $"Deleted {target.Name}." + (safety is null ? " No safety backup was taken." : "");
            string? warning = null;
            if (wasDefault)
                warning = "It was the default distro: no distro is the default now. Make another one the default from its Manage menu.";
            return new ManageResult(message, safety, warning);
        });
    }

    /// <summary>Converts a distro between WSL 1 and WSL 2 (<c>wsl --set-version</c>), stopped, after a safety backup. It can take minutes.</summary>
    public async Task<ManageResult> ConvertAsync(ConvertRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var target = registry.Get(request.Distro);
        return await LoggedAsync("convert", target.Name, async () =>
        {
            RequireReady(target);
            RequireNotToolOwned(target, "converted");
            if (request.Version is not (1 or 2))
                throw new WbmException("A distro can be WSL 1 or WSL 2.");
            if (target.Version == request.Version)
                return new ManageResult($"{target.Name} is already WSL {request.Version}.");
            await RequireMayStopAsync(target, request.StopIfRunning, "Converting it", ct);
            var safety = request.SafetyBackup
                ? await SafetyBackupAsync(target, "pre-convert", $"Automatic safety backup before converting {target.Name} to WSL {request.Version}", request.StopIfRunning, progress, reporter, ct)
                : null;
            await WhileStoppedAsync(target, request.StopIfRunning, "Converting it", reporter, $"Converting {target.Name} to WSL {request.Version} (this can take several minutes)",
                () => wsl.SetVersionAsync(target.Name, request.Version, ct), ct);
            var after = registry.Find(target.Name);
            if (after is null || after.Version != request.Version)
                throw new WbmException($"WSL reported success, but {target.Name} is not WSL {request.Version}.");
            reporter.Report(new OperationProgress(OperationStage.Done, $"Converted {target.Name}"), force: true);
            return new ManageResult($"{target.Name} is now WSL {request.Version}.", safety,
                request.Version == 1 ? "WSL 1 has no disk image: Move, Resize and Compact don't apply to it, and some Linux features (systemd, Docker) don't work." : null);
        });
    }

    public async Task<ManageResult> MoveAsync(MoveRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var target = RequireDisk(request.Distro, "moved");
        return await LoggedAsync("move", target.Name, async () =>
        {
            if (!(await wsl.GetCapabilitiesAsync(ct)).ManageMove)
                throw new WbmException("This version of WSL can't move a distro. Update WSL.");
            if (string.IsNullOrWhiteSpace(request.Folder))
                throw new WbmException("Choose the folder to move it to.");
            var folder = Path.GetFullPath(request.Folder);
            var vhd = target.VhdPath!;
            CheckFolder(target, folder);
            var size = FileOps.TryGetLength(vhd) ?? 0;
            if (DiskSpace.GetAvailableBytes(folder) is { } free && free < size + (64L << 20))
                throw new InsufficientSpaceException(folder, size + (64L << 20), free);

            // Asked before anything is done: the safety backup would stop a running distro, which only a yes may do.
            await RequireMayStopAsync(target, request.StopIfRunning, "Moving it", ct);
            var safety = request.SafetyBackup ? await SafetyBackupAsync(target, "pre-move", $"Automatic safety backup before moving {target.Name} to {folder}", request.StopIfRunning, progress, reporter, ct) : null;
            await WhileStoppedAsync(target, request.StopIfRunning, "Moving it", reporter, $"Moving {target.Name} to {folder}",
                () => wsl.MoveAsync(target.Name, folder, ct), ct);

            // WSL leaves the old, now empty, folder behind. An empty one goes; anything else in it is none of our business.
            var old = target.BasePath;
            // Only if it is still empty at the moment it goes (not recursive), and never a Store package's folder.
            if (!target.IsStoreInstalled)
                FileOps.TryDeleteEmptyDirectory(old);
            var moved = registry.Find(target.Name);
            if (moved is null || !string.Equals(Path.GetFullPath(moved.BasePath).TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new WbmException($"WSL reported success, but {target.Name} isn't registered in {folder}.");
            reporter.Report(new OperationProgress(OperationStage.Done, $"Moved {target.Name}"), force: true);
            return new ManageResult($"Moved {target.Name} to {folder}.", safety,
                target.IsStoreInstalled ? $"{target.Name} was installed from the Store; its Start-menu launcher may not find it any more. Open it from this app or with 'wsl -d {target.Name}'." : null);
        });
    }

    public async Task<ManageResult> ResizeAsync(ResizeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var target = RequireDisk(request.Distro, "resized");
        return await LoggedAsync("resize", target.Name, async () =>
        {
            if (!(await wsl.GetCapabilitiesAsync(ct)).ManageResize)
                throw new WbmException("This version of WSL can't resize a distro's disk. Update WSL.");
            if (TryParseSize(request.Size, out var bytes, out var sizeText) is { } problem)
                throw new WbmException(problem);
            var current = target.VhdPath is { } path ? VhdxInfo.TryReadVirtualSize(path) : null;

            await RequireMayStopAsync(target, request.StopIfRunning, "Resizing its disk", ct);
            var safety = request.SafetyBackup ? await SafetyBackupAsync(target, "pre-resize", $"Automatic safety backup before resizing {target.Name} to {Format.Bytes(bytes)}", request.StopIfRunning, progress, reporter, ct) : null;
            await WhileStoppedAsync(target, request.StopIfRunning, "Resizing its disk", reporter, $"Resizing {target.Name}'s disk to {Format.Bytes(bytes)}",
                async () =>
                {
                    try
                    {
                        await ResizeWithRetryAsync(target.Name, sizeText, ct);
                    }
                    catch (WslCommandException e) when (TooSmall(e.Output) is { } minimum)
                    {
                        throw new WbmException($"{target.Name}'s files need more room than that: the disk can't be made smaller than about {Format.Bytes(minimum)}.", e);
                    }
                }, ct);
            reporter.Report(new OperationProgress(OperationStage.Done, $"Resized {target.Name}"), force: true);
            var shrunk = current is { } before && bytes < before;
            return new ManageResult(
                $"{target.Name}'s disk can now grow to {Format.Bytes(bytes)}{(current is { } c ? $" (it was {Format.Bytes(c)})" : "")}.",
                safety, shrunk ? "The disk file on Windows only gets smaller after Compact." : null);
        });
    }

    public async Task<ManageResult> CompactAsync(ManageRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var target = RequireDisk(request.Distro, "compacted");
        return await LoggedAsync("compact", target.Name, async () =>
        {
            if (!(await wsl.GetCapabilitiesAsync(ct)).ManageCompact)
                throw new WbmException("This version of WSL can't compact a distro's disk (it came with WSL 3). Update WSL.");
            var before = FileOps.TryGetLength(target.VhdPath!);
            await WhileStoppedAsync(target, request.StopIfRunning, "Compacting its disk", reporter, $"Compacting {target.Name}'s disk",
                () => wsl.CompactAsync(target.Name, ct), ct);
            var after = FileOps.TryGetLength(target.VhdPath!);
            reporter.Report(new OperationProgress(OperationStage.Done, $"Compacted {target.Name}"), force: true);
            if (before is { } b && after is { } a)
                return new ManageResult(a < b
                    ? $"Compacted {target.Name}'s disk from {Format.Bytes(b)} to {Format.Bytes(a)} (freed {Format.Bytes(b - a)})."
                    : $"Compacted {target.Name}'s disk; it was already as small as it gets ({Format.Bytes(a)}).");
            return new ManageResult($"Compacted {target.Name}'s disk.");
        });
    }

    // ---- sizes ----

    /// <summary>Returns an error for the user, or null and the size in bytes and as WSL is given it.</summary>
    public static string? TryParseSize(string? text, out long bytes, out string wslText)
    {
        bytes = 0;
        wslText = "";
        var match = SizeText().Match(text ?? "");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            return "Enter a size such as 40GB, 512MB or 1.5TB.";
        var unit = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "MB" or "M" => 1L << 20,
            "TB" or "T" => 1L << 40,
            _ => 1L << 30,
        };
        var requested = number * unit;
        if (requested > MaximumDisk)
            return "A WSL disk can be at most 64 TB.";
        var megabytes = (long)Math.Round(requested / (1 << 20));
        bytes = megabytes << 20;
        if (bytes < MinimumDisk)
            return "A disk smaller than 1 GB isn't useful; enter at least 1GB.";
        if (bytes > MaximumDisk)
            return "A WSL disk can be at most 64 TB.";
        wslText = $"{megabytes}MB";
        return null;
    }

    private static long? TooSmall(string output)
    {
        var match = MinimumBlocks().Match(output);
        return match.Success && long.TryParse(match.Groups[1].Value, out var blocks) ? blocks * 4096 : null;
    }

    /// <summary>
    /// Before WSL 3.0.4, <c>--resize</c> counted e2fsck's exit code 1 ("errors were found and fixed") as a failure. The
    /// filesystem is fixed by then, so the same command a second time runs a clean check and goes through.
    /// </summary>
    private async Task ResizeWithRetryAsync(string distro, string size, CancellationToken ct)
    {
        try
        {
            await wsl.ResizeAsync(distro, size, ct);
        }
        catch (WslCommandException e) when (OnlyTheFilesystemCheckFailed(e.Output))
        {
            await wsl.ResizeAsync(distro, size, ct);
        }
    }

    /// <summary>
    /// e2fsck ran and resize2fs didn't: WSL before 3.0.4 took e2fsck's "errors found and fixed" for a failure. Told by those two names,
    /// which come from Linux and aren't translated; WSL's own "Failed to resize disk." is, on a Windows in another language (v0.14.1).
    /// </summary>
    internal static bool OnlyTheFilesystemCheckFailed(string output) =>
        output.Contains("e2fsck", StringComparison.OrdinalIgnoreCase) && !output.Contains("resize2fs", StringComparison.OrdinalIgnoreCase);

    // ---- common steps ----

    private static void RequireReady(DistroRegistration target)
    {
        if (!target.IsReady)
            throw new WbmException($"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.");
    }

    /// <summary>Another app's distro (Docker Desktop's, say) has a disk that app manages: changing it here would break that app.</summary>
    private static void RequireNotToolOwned(DistroRegistration target, string verb)
    {
        if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool)
            throw new WbmException($"{target.Name} belongs to {tool}, which manages its disk itself, so it isn't {verb} here. Use {tool}'s own settings.");
    }

    private DistroRegistration RequireDisk(string distro, string verb)
    {
        var target = registry.Get(distro);
        if (!target.IsReady)
            throw new WbmException($"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.");
        RequireNotToolOwned(target, verb);
        if (target.Version < 2 || target.VhdPath is null)
            throw new WbmException($"'{target.Name}' is a WSL 1 distro, which has no disk image to be {verb}.");
        return target;
    }

    private static void CheckFolder(DistroRegistration target, string folder)
    {
        var current = Path.GetFullPath(target.BasePath).TrimEnd('\\');
        var wanted = folder.TrimEnd('\\');
        if (string.Equals(current, wanted, StringComparison.OrdinalIgnoreCase))
            throw new WbmException($"{target.Name} is already in {folder}.");
        if (wanted.StartsWith(current + "\\", StringComparison.OrdinalIgnoreCase))
            throw new WbmException("Choose a folder outside the distro's present one.");
        if (File.Exists(Path.Combine(folder, "ext4.vhdx")))
            throw new WbmException($"'{folder}' already contains a WSL disk (ext4.vhdx). Pick another folder.");
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new WbmException($"'{folder}' isn't empty. Pick an empty or new folder.");
        if (File.Exists(folder))
            throw new WbmException($"'{folder}' is a file, not a folder.");
    }

    private async Task RequireMayStopAsync(DistroRegistration target, bool stopIfRunning, string action, CancellationToken ct)
    {
        if (!stopIfRunning && (await wsl.GetRunningAsync(ct)).Contains(target.Name))
            throw new DistroRunningException(target.Name, action);
    }

    internal async Task<BackupEntry?> SafetyBackupAsync(DistroRegistration target, string tag, string notes, bool mayStop, IProgress<OperationProgress>? progress, ProgressReporter reporter, CancellationToken ct)
    {
        var capabilities = await wsl.GetCapabilitiesAsync(ct);
        // A WSL 1 distro has no disk image to copy: it is backed up as a tar.
        var format = target.Version >= 2 && capabilities.Supports(BackupFormat.Vhd) ? BackupFormat.Vhd : capabilities.Supports(BackupFormat.TarGz) ? BackupFormat.TarGz : BackupFormat.Tar;
        BackupRequest Request(BackupFormat f) => new()
        {
            DistroName = target.Name,
            Format = f,
            Kind = BackupKind.Safety,
            // Never stops a distro that its owner didn't agree to stop (it was checked to be stopped, or allowed, before this).
            WhenRunning = mayStop ? RunningDistroPolicy.Stop : RunningDistroPolicy.Fail,
            FileTag = tag,
            Notes = notes,
            // The whole distro as it is: not its usual live backup with its exclusions and before/after commands. A "safety" backup that
            // left things out would be no way back (most of all for Delete).
            Method = BackupMethod.Export,
            IgnoreDistroOptions = true,
        };
        reporter.Stage(OperationStage.Exporting, $"Backing up {target.Name} first");
        BackupResult result;
        try
        {
            result = await backups.BackupAsync(Request(format), progress, ct);
        }
        catch (DiskInUseException) when (format == BackupFormat.Vhd)
        {
            result = await backups.BackupAsync(Request(capabilities.Supports(BackupFormat.TarGz) ? BackupFormat.TarGz : BackupFormat.Tar), progress, ct);
        }
        return result.Entry ?? throw new WbmException("Couldn't take the safety backup, so nothing was changed.");
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the distro stopped. Stopping it isn't enough: WSL keeps the disk attached to its VM until
    /// the VM stops, about a minute after the last distro exits, so this waits for that (and says so if other distros keep it up).
    /// </summary>
    internal async Task WhileStoppedAsync(DistroRegistration target, bool stopIfRunning, string action, ProgressReporter reporter, string message, Func<Task> work, CancellationToken ct)
    {
        var running = await wsl.GetRunningAsync(ct);
        if (running.Contains(target.Name))
        {
            if (!stopIfRunning)
                throw new DistroRunningException(target.Name, action);
            reporter.Stage(OperationStage.Stopping, $"Stopping {target.Name}");
            await wsl.TerminateAsync(target.Name, ct);
        }

        reporter.Stage(OperationStage.Configuring, message);
        try
        {
            await work();
            return;
        }
        catch (WslCommandException e) when (DiskHeld(e.Output))
        {
        }

        var others = await wsl.GetRunningAsync(ct);
        if (others.Count > 0)
            throw new DiskInUseException(target.Name, others.Order(StringComparer.OrdinalIgnoreCase).ToList(), null);
        reporter.Stage(OperationStage.Preparing, $"Waiting for WSL to release {target.Name}'s disk (WSL stops about a minute after the last distro exits)");
        if (!await wsl.WaitForVmToStopAsync(VmStopTimeout, ct))
            throw new DiskInUseException(target.Name, (await wsl.GetRunningAsync(ct)).Order(StringComparer.OrdinalIgnoreCase).ToList(), null);
        reporter.Stage(OperationStage.Configuring, message);
        try
        {
            await work();
        }
        catch (WslCommandException e) when (DiskHeld(e.Output))
        {
            throw new DiskInUseException(target.Name, [], null);
        }
    }

    private static bool DiskHeld(string output) =>
        output.Contains("WSL_E_DISTRO_NOT_STOPPED", StringComparison.OrdinalIgnoreCase)
        || output.Contains("ERROR_SHARING_VIOLATION", StringComparison.OrdinalIgnoreCase)
        || output.Contains("currently in use", StringComparison.OrdinalIgnoreCase);

    private async Task<ManageResult> LoggedAsync(string operation, string target, Func<Task<ManageResult>> work)
    {
        try
        {
            var result = await work();
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, true, result.Message));
            return result;
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9._-]{0,31}\$?\z")]
    private static partial Regex UserName();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*(MB|M|GB|G|TB|T)\s*\z", RegexOptions.IgnoreCase)]
    private static partial Regex SizeText();

    [GeneratedRegex(@"smaller than minimum \((\d+)\)")]
    private static partial Regex MinimumBlocks();
}
