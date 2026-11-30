namespace WslBackupManager.Core.Infrastructure;

/// <summary>Rate-limits progress so byte-level callbacks don't flood a UI thread.</summary>
internal sealed class ProgressReporter(IProgress<OperationProgress>? inner, TimeProvider time)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
    private long _lastTimestamp;

    /// <summary>Once cleared, every later update is marked <see cref="OperationProgress.Cancellable"/> = false.</summary>
    public bool Cancellable { get; set; } = true;

    public void Report(OperationProgress progress, bool force = false)
    {
        if (inner is null)
            return;
        if (!Cancellable)
            progress = progress with { Cancellable = false };
        var now = time.GetTimestamp();
        if (!force && _lastTimestamp != 0 && time.GetElapsedTime(_lastTimestamp, now) < Interval)
            return;
        _lastTimestamp = now;
        inner.Report(progress);
    }

    public void Stage(OperationStage stage, string message) => Report(new OperationProgress(stage, message), force: true);
}

internal static class FileProgress
{
    /// <summary>
    /// Runs <paramref name="work"/> while polling the size of the file it writes. wsl.exe gives no
    /// progress of its own, but its output file grows steadily, which is good enough for a bar.
    /// </summary>
    public static async Task RunAsync(Func<Task> work, string watchedFile, OperationStage stage, string message,
        long? expectedBytes, ProgressReporter reporter)
    {
        reporter.Report(new OperationProgress(stage, message, 0, expectedBytes), force: true);
        var task = work();
        while (true)
        {
            var finished = await Task.WhenAny(task, Task.Delay(500)) == task;
            reporter.Report(new OperationProgress(stage, message, FileOps.TryGetLength(watchedFile), expectedBytes));
            if (finished)
                break;
        }
        await task;
    }
}

/// <summary>A write-only stream that counts what passes through it into <paramref name="inner"/>, for progress.</summary>
internal sealed class CountingStream(Stream inner, Action<long> written) : Stream
{
    private long _total;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _total;
    public override long Position { get => _total; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        written(_total += buffer.Length);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken);
        written(_total += buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
