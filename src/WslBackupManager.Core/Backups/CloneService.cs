using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

public sealed record CloneRequest
{
    public required string SourceDistro { get; init; }
    public required string NewName { get; init; }
    public string? InstallDirectory { get; init; }

    /// <summary>Exporting stops the source; <see cref="RunningDistroPolicy.Skip"/> behaves like Fail here.</summary>
    public RunningDistroPolicy WhenRunning { get; init; } = RunningDistroPolicy.Fail;
}

/// <summary>Copies a distro under a new name: its disk image copied as it is when WSL can, else exported and imported.</summary>
public sealed class CloneService(
    IWslClient wsl,
    IDistroRegistry registry,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<DistroRegistration> CloneAsync(CloneRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var clone = await CloneCoreAsync(request, new ProgressReporter(progress, _time), cancellationToken);
            Log(request.SourceDistro, true, $"Cloned {request.SourceDistro} as {clone.Name}.");
            return clone;
        }
        catch (Exception ex)
        {
            Log(request.SourceDistro, false, ex is OperationCanceledException ? "Cancelled." : ex.Message);
            throw;
        }
    }

    private async Task<DistroRegistration> CloneCoreAsync(CloneRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        if (DistroNames.Validate(request.NewName) is { } nameError)
            throw new WbmException(nameError);
        if (registry.Find(request.NewName) is not null)
            throw new WbmException($"A distro named '{request.NewName}' already exists.");
        var source = registry.Get(request.SourceDistro);
        if (!source.IsReady)
            throw new WbmException($"'{source.Name}' is busy (installing, converting or uninstalling). Try again later.");

        var capabilities = await wsl.GetCapabilitiesAsync(ct);
        var running = await wsl.GetRunningAsync(ct);
        if (running.Contains(source.Name))
        {
            if (request.WhenRunning != RunningDistroPolicy.Stop)
                throw new DistroRunningException(source.Name);
            reporter.Stage(OperationStage.Stopping, $"Stopping {source.Name}");
            await wsl.TerminateAsync(source.Name, ct);
        }

        var directory = Path.GetFullPath(request.InstallDirectory ?? Path.Combine(settings().InstallRoot, request.NewName));
        var created = DistroInstaller.PrepareDirectory(directory, allowNonEmpty: false);
        try
        {
            var cloned = false;
            if (source.Version >= 2 && capabilities.Supports(BackupFormat.Vhd) && capabilities.ImportInPlace)
            {
                // Fast path: copy the disk image straight into place and register it there. One sequential
                // copy, no tar packing/unpacking, and the filesystem comes across exactly.
                var vhd = Path.Combine(directory, "ext4.vhdx");
                try
                {
                    await VhdExport.ExportAsync(wsl, source.Name, vhd, $"Copying {source.Name}'s disk",
                        source.VhdPath is { } sourceVhd ? FileOps.TryGetLength(sourceVhd) : null, reporter, ct);
                    FileOps.EnsureNonEmptyFile(vhd, "wsl --export");
                    reporter.Stage(OperationStage.Importing, $"Registering {request.NewName}");
                    await wsl.ImportInPlaceAsync(request.NewName, vhd, ct);
                    cloned = true;
                }
                catch (DiskInUseException)
                {
                    // WSL won't release the disk right now; a tar copy goes through WSL itself and works regardless.
                    FileOps.TryDelete(vhd);
                    reporter.Stage(OperationStage.Exporting, $"{source.Name}'s disk is in use, so copying it file by file instead");
                }
            }
            if (!cloned)
            {
                var tar = Path.Combine(directory, $"clone-{Guid.NewGuid().ToString("N")[..8]}.tar{BackupCatalog.PartialSuffix}");
                try
                {
                    await FileProgress.RunAsync(
                        () => wsl.ExportAsync(source.Name, tar, BackupFormat.Tar, ct),
                        tar, OperationStage.Exporting, $"Exporting {source.Name}", null, reporter);
                    FileOps.EnsureNonEmptyFile(tar, "wsl --export");
                    await FileProgress.RunAsync(
                        () => wsl.ImportAsync(request.NewName, directory, tar, new ImportOptions(capabilities.ImportVersionOption ? source.Version : null), ct),
                        Path.Combine(directory, "ext4.vhdx"), OperationStage.Importing, $"Importing {request.NewName}", null, reporter);
                }
                finally
                {
                    FileOps.TryDelete(tar);
                }
            }
        }
        catch
        {
            if (created)
                FileOps.TryDeleteDirectory(directory);
            else
                FileOps.TryDelete(Path.Combine(directory, "ext4.vhdx"));
            throw;
        }

        var clone = registry.Find(request.NewName)
            ?? throw new WbmException("WSL reported success, but the clone isn't registered.");
        DistroInstaller.ApplyDefaultUid(registry, clone, source.DefaultUid);
        reporter.Report(new OperationProgress(OperationStage.Done, $"Cloned {source.Name} as {clone.Name}"), force: true);
        return registry.Find(clone.Name) ?? clone;
    }

    private void Log(string source, bool success, string message) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), "clone", source, success, message));
}
