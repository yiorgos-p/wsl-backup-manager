using System.Globalization;
using System.Text;
using WslBackupManager.Core;

namespace WslBackupManager.Cli;

internal enum ProgressMode
{
    None,
    /// <summary>Occasional plain lines, for logs and redirected stderr.</summary>
    Plain,
    /// <summary>One line redrawn in place, for a person at a console.</summary>
    Live,
}

/// <summary>Renders <see cref="OperationProgress"/> to stderr. Reports may arrive from any thread.</summary>
internal sealed class ConsoleProgress(TextWriter writer, ProgressMode mode, TimeProvider time) : IProgress<OperationProgress>, IDisposable
{
    private static readonly TimeSpan PlainInterval = TimeSpan.FromSeconds(2);
    private const int BarWidth = 20;

    private readonly Lock _gate = new();
    private string? _step;
    private long _stepStarted;
    private long? _stepStartBytes;
    private long _lastPlainLine;
    private long? _lastPlainBytes;
    private int _drawnLength;

    /// <summary>Live on a console, plain when stderr is redirected. WBM_PROGRESS=live|plain|none overrides (for testing).</summary>
    public static ProgressMode DetectMode() => Environment.GetEnvironmentVariable("WBM_PROGRESS")?.Trim().ToLowerInvariant() switch
    {
        "live" => ProgressMode.Live,
        "plain" => ProgressMode.Plain,
        "none" => ProgressMode.None,
        _ => Console.IsErrorRedirected ? ProgressMode.Plain : ProgressMode.Live,
    };

    public void Report(OperationProgress value)
    {
        lock (_gate)
        {
            if (mode == ProgressMode.None)
                return;
            if (value.Stage == OperationStage.Done)
            {
                ClearLine();
                _step = null;
                return;
            }

            var now = time.GetTimestamp();
            var step = $"{value.Stage}|{value.Message}";
            var isNewStep = step != _step;
            if (isNewStep)
            {
                _step = step;
                _stepStarted = now;
                _stepStartBytes = value.BytesDone;
            }
            var elapsed = time.GetElapsedTime(_stepStarted, now);

            if (mode == ProgressMode.Live)
            {
                Draw(DescribeLive(value, elapsed));
            }
            else if (isNewStep)
            {
                writer.WriteLine(value.Message + "...");
                _lastPlainLine = now;
                _lastPlainBytes = value.BytesDone;
            }
            else if (value.BytesDone is { } done && done != _lastPlainBytes && time.GetElapsedTime(_lastPlainLine, now) >= PlainInterval)
            {
                writer.WriteLine($"{value.Message}: {Amounts(value, elapsed)}");
                _lastPlainLine = now;
                _lastPlainBytes = done;
            }
        }
    }

    /// <summary>Removes the live line so other output starts on a clean line.</summary>
    public void Clear()
    {
        lock (_gate)
            ClearLine();
    }

    public void Dispose() => Clear();

    private void ClearLine()
    {
        if (_drawnLength == 0)
            return;
        writer.Write("\r" + new string(' ', _drawnLength) + "\r");
        writer.Flush();
        _drawnLength = 0;
    }

    private void Draw(string text)
    {
        var width = Math.Max(20, ConsoleWidth() - 1);
        if (text.Length > width)
            text = text[..(width - 3)] + "...";
        // Pad over the previous text; anything beyond it is already blank.
        writer.Write("\r" + text.PadRight(_drawnLength));
        writer.Flush();
        _drawnLength = text.Length;
    }

    private string DescribeLive(OperationProgress value, TimeSpan elapsed)
    {
        var line = new StringBuilder(value.Message);
        if (value.Fraction is { } fraction)
        {
            var filled = (int)Math.Round(fraction * BarWidth);
            line.Append("  [").Append('#', filled).Append('-', BarWidth - filled).Append(']');
        }
        if (value.BytesDone is not null)
            line.Append("  ").Append(Amounts(value, elapsed));
        else
            line.Append("...");
        return line.Append("  ").Append(Elapsed(elapsed)).ToString();
    }

    /// <summary>"45%  3.6 MB of 8.0 MB  1.2 MB/s", leaving out whatever isn't known.</summary>
    private string Amounts(OperationProgress value, TimeSpan elapsed)
    {
        var parts = new List<string>();
        if (value.Fraction is { } fraction)
            parts.Add(((int)(fraction * 100)).ToString(CultureInfo.InvariantCulture) + "%");
        if (value.BytesDone is { } done)
            parts.Add(value.BytesTotal is > 0 ? $"{Format.Bytes(done)} of {Format.Bytes(value.BytesTotal.Value)}" : Format.Bytes(done));
        if (value.BytesDone is { } bytes && elapsed >= TimeSpan.FromSeconds(1) && bytes > (_stepStartBytes ?? 0))
            parts.Add(Format.Bytes((long)((bytes - (_stepStartBytes ?? 0)) / elapsed.TotalSeconds)) + "/s");
        return string.Join("  ", parts);
    }

    private static string Elapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static int ConsoleWidth()
    {
        try
        {
            return Console.WindowWidth > 0 ? Console.WindowWidth : 80;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            return 80;
        }
    }
}
