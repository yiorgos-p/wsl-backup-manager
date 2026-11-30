using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;

namespace WslBackupManager.App.ViewModels;

public enum OperationStatus
{
    Succeeded,
    Failed,
    Cancelled,
}

public sealed record OperationResult<T>(OperationStatus Status, T? Value, Exception? Error)
{
    public bool Succeeded => Status == OperationStatus.Succeeded;
}

/// <summary>How the finished operation is summed up in the result bar (and the tray balloon).</summary>
public sealed record OperationOutcome(string Message, MessageSeverity Severity = MessageSeverity.Success);

public sealed record OperationSpec(string Title, string FailureTitle)
{
    public bool CanCancel { get; init; } = true;

    /// <summary>
    /// Once this returns true for a progress update, Cancel is disabled for good. Core already marks such
    /// updates with <see cref="OperationProgress.Cancellable"/> = false; this is for app-side rules on top.
    /// </summary>
    public Func<OperationProgress, bool>? IsPastPointOfNoReturn { get; init; }

    public string PointOfNoReturnNote { get; init; } = "This step can't be cancelled.";

    /// <summary>
    /// Show progress messages without the stage in front. For operations whose messages already say what's happening
    /// ("Saving image alpine", "Starting web again"), where "Exporting: ..." or "Configuring: ..." would only get in the way.
    /// </summary>
    public bool MessagesOnly { get; init; }

    /// <summary>Errors the caller shows itself (with a way forward), so no error dialog is shown for them here.</summary>
    public Func<Exception, bool>? CallerShowsError { get; init; }
}

public sealed class OperationCompletedEventArgs(string title, OperationOutcome outcome, OperationStatus status) : EventArgs
{
    public string Title { get; } = title;
    public OperationOutcome Outcome { get; } = outcome;
    public OperationStatus Status { get; } = status;
}

/// <summary>
/// Runs the one long operation allowed at a time and drives the progress panel: stage, message,
/// determinate or indeterminate bar, bytes and speed, elapsed time and Cancel. Errors are shown here,
/// so callers only deal with success.
/// </summary>
public sealed partial class OperationViewModel : ObservableObject
{
    private readonly IDialogService _dialogs;
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _stopwatch = new();
    private readonly SpeedMeter _speed = new();
    private CancellationTokenSource? _cancellation;
    private OperationSpec _spec = new("", "");
    private int _runId;

    public OperationViewModel(IDialogService dialogs)
    {
        _dialogs = dialogs;
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => Elapsed = Humanize.Elapsed(_stopwatch.Elapsed);
        Title = "";
        Stage = "";
        Message = "";
        Detail = "";
        Elapsed = "0:00";
    }

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; }

    [ObservableProperty]
    public partial string Stage { get; private set; }

    [ObservableProperty]
    public partial string Message { get; private set; }

    /// <summary>Stage and message as one line, e.g. "Exporting Debian" or "Verifying: Checking checksum".</summary>
    [ObservableProperty]
    public partial string Detail { get; private set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; private set; }

    [ObservableProperty]
    public partial double Percent { get; private set; }

    /// <summary>"1.2 GB of 3.4 GB · 85 MB/s", or null when no byte counts are known.</summary>
    [ObservableProperty]
    public partial string? Transfer { get; private set; }

    [ObservableProperty]
    public partial string Elapsed { get; private set; }

    [ObservableProperty]
    public partial string? Note { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    public partial bool CanCancel { get; private set; }

    /// <summary>True once the current (or last) run passed its point of no return.</summary>
    [ObservableProperty]
    public partial bool PastPointOfNoReturn { get; private set; }

    [ObservableProperty]
    public partial string? ResultMessage { get; private set; }

    [ObservableProperty]
    public partial MessageSeverity ResultSeverity { get; private set; }

    [ObservableProperty]
    public partial OperationStatus? LastStatus { get; private set; }

    public event EventHandler<OperationCompletedEventArgs>? Completed;

    public async Task<OperationResult<T>> RunAsync<T>(
        OperationSpec spec,
        Func<IProgress<OperationProgress>, CancellationToken, Task<T>> work,
        Func<T, OperationOutcome>? describe = null)
    {
        if (IsRunning)
        {
            _dialogs.ShowMessage("Please wait", $"{Title} is still running. Try again when it's finished.", MessageSeverity.Warning);
            return new OperationResult<T>(OperationStatus.Failed, default, null);
        }

        var runId = ++_runId;
        _spec = spec;
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        Title = spec.Title;
        Stage = "Starting";
        Message = "";
        Detail = "Starting…";
        IsIndeterminate = true;
        Percent = 0;
        Transfer = null;
        Note = null;
        ResultMessage = null;
        PastPointOfNoReturn = false;
        CanCancel = spec.CanCancel;
        _speed.Reset();
        _stopwatch.Restart();
        Elapsed = Humanize.Elapsed(TimeSpan.Zero);
        _clock.Start();
        IsRunning = true;

        // Progress<T> captures the UI context here, so reports land on the UI thread in order.
        var progress = new Progress<OperationProgress>(p =>
        {
            if (runId == _runId && IsRunning)
                Apply(p);
        });

        try
        {
            // Core does file hashing and copying inline; keep it off the UI thread.
            var value = await Task.Run(() => work(progress, token), CancellationToken.None);
            Finish(OperationStatus.Succeeded, describe?.Invoke(value) ?? new OperationOutcome($"{spec.Title}: done."));
            return new OperationResult<T>(OperationStatus.Succeeded, value, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Finish(OperationStatus.Cancelled, new OperationOutcome($"{spec.Title}: cancelled.", MessageSeverity.Info));
            return new OperationResult<T>(OperationStatus.Cancelled, default, null);
        }
        catch (Exception ex)
        {
            var failed = new OperationOutcome($"{spec.FailureTitle}. {ex.Message}", MessageSeverity.Error);
            Finish(OperationStatus.Failed, failed, raiseCompleted: false);
            if (spec.CallerShowsError?.Invoke(ex) != true)
                _dialogs.ShowError(spec.FailureTitle, ex);
            // Only after the error was seen: an exit waiting for the operation (Close during a step that can't be stopped) would otherwise
            // close the app as the error opened.
            Completed?.Invoke(this, new OperationCompletedEventArgs(Title, failed, OperationStatus.Failed));
            return new OperationResult<T>(OperationStatus.Failed, default, ex);
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (_cancellation is null || PastPointOfNoReturn)
            return;
        _cancellation.Cancel();
        CanCancel = false;
        Note = "Cancelling…";
    }

    [RelayCommand]
    private void DismissResult() => ResultMessage = null;

    private void Apply(OperationProgress progress)
    {
        Stage = StageText(progress.Stage);
        Message = progress.Message;
        // Core's messages usually start with the stage already ("Exporting Debian"); don't say it twice.
        var firstWord = Stage.Split(' ')[0];
        Detail = Message.Length == 0 ? Stage
            : _spec.MessagesOnly || Message.StartsWith(firstWord, StringComparison.OrdinalIgnoreCase) ? Message
            : $"{Stage}: {Message}";
        if (progress.Fraction is { } fraction)
        {
            IsIndeterminate = false;
            Percent = fraction * 100;
        }
        else
        {
            IsIndeterminate = true;
        }

        var speed = _speed.Add(progress.Stage, progress.BytesDone);
        Transfer = progress.BytesDone is not { } done ? null
            : (progress.BytesTotal is > 0 ? $"{Humanize.Bytes(done)} of {Humanize.Bytes(progress.BytesTotal.Value)}" : Humanize.Bytes(done))
              + (speed is { } bytesPerSecond ? $" · {Humanize.Speed(bytesPerSecond)}" : "");

        if (!PastPointOfNoReturn && (!progress.Cancellable || _spec.IsPastPointOfNoReturn?.Invoke(progress) == true))
        {
            PastPointOfNoReturn = true;
            CanCancel = false;
            Note = _spec.PointOfNoReturnNote;
        }
    }

    private void Finish(OperationStatus status, OperationOutcome outcome, bool raiseCompleted = true)
    {
        _clock.Stop();
        _stopwatch.Stop();
        IsRunning = false;
        CanCancel = false;
        LastStatus = status;
        ResultMessage = outcome.Message;
        ResultSeverity = outcome.Severity;
        if (raiseCompleted)
            Completed?.Invoke(this, new OperationCompletedEventArgs(Title, outcome, status));
    }

    private static string StageText(OperationStage stage) => stage switch
    {
        OperationStage.Preparing => "Preparing",
        OperationStage.Stopping => "Stopping the distro",
        OperationStage.Exporting => "Exporting",
        OperationStage.Compressing => "Compressing",
        OperationStage.Hashing => "Computing checksum",
        OperationStage.Importing => "Importing",
        OperationStage.Uploading => "Copying off-site",
        OperationStage.Downloading => "Downloading",
        OperationStage.Decrypting => "Decrypting",
        OperationStage.Verifying => "Verifying",
        OperationStage.Configuring => "Configuring",
        OperationStage.RollingBack => "Rolling back",
        OperationStage.Reading => "Reading the backup",
        OperationStage.Extracting => "Taking files out",
        OperationStage.Done => "Done",
        _ => stage.ToString(),
    };
}

/// <summary>Transfer speed over the last few seconds, from successive byte counts.</summary>
internal sealed class SpeedMeter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(4);
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private OperationStage? _stage;

    public void Reset()
    {
        _samples.Clear();
        _stage = null;
    }

    /// <returns>Bytes per second, or null until there's enough history to say.</returns>
    public double? Add(OperationStage stage, long? bytes)
    {
        if (bytes is not { } current)
            return null;
        // Each stage counts its own bytes from zero (export, then hashing...), so start over.
        if (stage != _stage || (_samples.Count > 0 && current < _samples.Last().Bytes))
        {
            _samples.Clear();
            _stage = stage;
        }
        var now = Stopwatch.GetTimestamp();
        _samples.Enqueue((now, current));
        while (_samples.Count > 2 && Stopwatch.GetElapsedTime(_samples.Peek().Timestamp, now) > Window)
            _samples.Dequeue();

        var (firstTime, firstBytes) = _samples.Peek();
        var seconds = Stopwatch.GetElapsedTime(firstTime, now).TotalSeconds;
        return seconds >= 0.75 && current > firstBytes ? (current - firstBytes) / seconds : null;
    }
}
