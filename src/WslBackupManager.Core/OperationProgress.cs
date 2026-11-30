namespace WslBackupManager.Core;

public enum OperationStage
{
    Preparing,
    Stopping,
    Exporting,
    Compressing,
    Hashing,
    Importing,
    Uploading,
    Downloading,
    Decrypting,
    Verifying,
    Configuring,
    RollingBack,
    Reading,
    Extracting,
    Done,
}

/// <summary>
/// A progress update from a long-running operation. <see cref="BytesTotal"/> is null when the
/// final size can't be known in advance (e.g. a compressed export with no previous backup).
/// </summary>
public sealed record OperationProgress(OperationStage Stage, string Message, long? BytesDone = null, long? BytesTotal = null)
{
    /// <summary>
    /// False once the operation has passed a point of no return (Replace, after the original distro is
    /// unregistered): it now finishes or rolls back on its own and ignores cancellation.
    /// </summary>
    public bool Cancellable { get; init; } = true;

    public double? Fraction => BytesTotal is > 0 && BytesDone is { } done
        ? Math.Clamp((double)done / BytesTotal.Value, 0, 1)
        : null;
}
