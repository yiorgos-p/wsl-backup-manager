namespace WslBackupManager.Core.Infrastructure;

/// <summary>
/// Keeps a backup from filling the drive it is written to. A backup folder on C: sits next to Windows and, often, next to the disk of a
/// distro that is running and growing; a full drive breaks both. So the free space is watched while the backup is written, and the backup
/// is stopped (its unfinished file removed) once less than a reserve would be left.
/// </summary>
internal sealed class SpaceGuard : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _watch;

    private SpaceGuard(string folder, long reserve, CancellationToken outer, TimeSpan interval, Func<string, long?> freeSpace)
    {
        Folder = folder;
        Reserve = reserve;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        // On the thread pool: started from the window's thread, its awaits would need that thread, which the backup holds.
        _watch = Task.Run(() => WatchAsync(interval, freeSpace));
    }

    public string Folder { get; }

    public long Reserve { get; }

    /// <summary>Cancelled when the space runs low, or when the caller's token is.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>The space ran low and the work was stopped because of it.</summary>
    public bool Tripped { get; private set; }

    public long? FreeWhenTripped { get; private set; }

    /// <summary>
    /// The free space a drive keeps: 2% of it, at least 1 GiB and at most 10 GiB. A small system drive keeps 1 GiB; a 4 TB backup drive 10 GiB.
    /// </summary>
    public static long ReserveFor(string path, Func<string, long?>? totalSpace = null)
    {
        var total = (totalSpace ?? DiskSpace.GetTotalBytes)(path);
        var twoPercent = total is { } t ? t / 50 : 0;
        return Math.Clamp(twoPercent, 1L << 30, 10L << 30);
    }

    public static SpaceGuard Start(string folder, long reserve, CancellationToken outer, Func<string, long?>? freeSpace = null, TimeSpan? interval = null) =>
        new(folder, reserve, outer, interval ?? TimeSpan.FromSeconds(2), freeSpace ?? DiskSpace.GetAvailableBytes);

    private async Task WatchAsync(TimeSpan interval, Func<string, long?> freeSpace)
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (freeSpace(Folder) is { } free && free < Reserve)
                {
                    Tripped = true;
                    FreeWhenTripped = free;
                    await _cts.CancelAsync();
                    return;
                }
                await Task.Delay(interval, _cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>What to tell the person when <see cref="Tripped"/>.</summary>
    public WbmException Failure(string what) =>
        new LowSpaceException(Folder, Reserve, FreeWhenTripped ?? 0,
            $"Stopped {what}: only {Format.Bytes(FreeWhenTripped ?? 0)} was left free where it was written ({Folder}), and a backup never takes the last " +
            $"{Format.Bytes(Reserve)} of a drive (Windows and running distros need room too). The unfinished file was removed. Free some space, or choose another backup folder.");

    /// <summary>Stops the watch without waiting for it; the token source goes once the watch has seen it.</summary>
    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _watch.ContinueWith(_ => _cts.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

/// <summary>A backup stopped because the drive it was written to was nearly full.</summary>
public sealed class LowSpaceException(string folder, long reserveBytes, long freeBytes, string message) : WbmException(message)
{
    public string Folder { get; } = folder;
    public long ReserveBytes { get; } = reserveBytes;
    public long FreeBytes { get; } = freeBytes;
}
