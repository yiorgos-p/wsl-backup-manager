using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace WslBackupManager.Core.Wsl;

public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Arguments)
{
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Text written to the program's standard input before it's closed (a script for <c>sh -s</c>, say).</summary>
    public string? StandardInput { get; init; }

    /// <summary>A file whose bytes are written to the program's standard input (a tar archive for <c>tar -x</c>).</summary>
    public string? StandardInputFile { get; init; }

    /// <summary>
    /// Opens the stream whose bytes are written to the program's standard input (an encrypted backup, decrypted as it is read). Opened
    /// only once the program has started; an error reading it (a damaged backup) stops the program and is what gets reported.
    /// </summary>
    public Func<Stream>? StandardInputSource { get; init; }

    /// <summary>Appended to the error when the executable can't be started, e.g. "Is WSL installed?".</summary>
    public string? StartFailureHint { get; init; }

    public override string ToString() =>
        string.Join(' ', new[] { Path.GetFileNameWithoutExtension(FileName) }.Concat(Arguments.Select(Quote)));

    private static string Quote(string arg) => arg.Length == 0 || arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg;
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public string CombinedOutput => string.Join("\n", new[] { StandardError, StandardOutput }.Where(s => s.Length > 0));
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the program with its standard output going to <paramref name="output"/> as raw bytes (a tar stream, say).
    /// The result's StandardOutput is empty.
    /// </summary>
    Task<ProcessResult> StreamAsync(ProcessSpec spec, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't stream a program's output.");
}

/// <summary>
/// Starts a program with its arguments as a list (never through a shell), feeds it input from a file or stream, and collects its output.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>How long a program whose input broke off is given to end by itself, its input closed, before it is stopped.</summary>
    internal static TimeSpan InputFailureGrace { get; set; } = TimeSpan.FromMinutes(2);

    public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => RunCoreAsync(spec, null, cancellationToken);

    public Task<ProcessResult> StreamAsync(ProcessSpec spec, Stream output, CancellationToken cancellationToken = default) =>
        RunCoreAsync(spec, output, cancellationToken);

    private static async Task<ProcessResult> RunCoreAsync(ProcessSpec spec, Stream? output, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in spec.Arguments)
            startInfo.ArgumentList.Add(arg);
        if (spec.Environment is not null)
        {
            foreach (var (key, value) in spec.Environment)
                startInfo.Environment[key] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new WbmException($"Couldn't start '{spec.FileName}': {ex.Message}.{(spec.StartFailureHint is { } hint ? " " + hint : "")}", ex);
        }

        // The readers first: a program that writes a lot before it reads its input can't block on a full pipe, and one that ends at once
        // (the distro gone, WSL refusing) still has its say.
        var stdout = output is null ? ReadAllAsync(process.StandardOutput.BaseStream) : CopyAsync(process.StandardOutput.BaseStream, output, cancellationToken);
        var stderr = ReadAllAsync(process.StandardError.BaseStream);
        // Nothing we run is interactive; a closed stdin makes any unexpected prompt fail fast instead of hanging.
        if (spec.StandardInput is { } input)
        {
            // Unix line ends and no byte-order mark: it's read by a Linux shell.
            var bytes = new System.Text.UTF8Encoding(false).GetBytes(input.Replace("\r\n", "\n"));
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken);
            }
            catch (IOException)
            {
                // It stopped reading (it ended already): its exit code and its error output say why, and they are what gets reported.
            }
        }
        var openInput = spec.StandardInputSource
            ?? (spec.StandardInputFile is { } inputFile ? () => new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true) : null);
        if (openInput is not null)
        {
            Stream? source = null;
            try
            {
                source = openInput();
                var buffer = new byte[1 << 20];
                int read;
                // Reading and writing apart: a failed write means the program stopped reading (it says why on its error output, which is
                // what gets reported), but a failed read is the input's fault, and the program mustn't take what it got for the whole.
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    try
                    {
                        await process.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    catch (IOException)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // Cancelled, or the input couldn't be read (a damaged or locked backup). The input is closed first, whatever happens next:
                // with `wsl --import -`, WSL's service reads this very pipe and waits for its end, so stopping wsl.exe alone leaves the
                // distro 'installing' (and impossible to unregister) for as long as the pipe stays open (seen on WSL 3.0.3). Closed, the
                // import ends at once and fails on its own; the program is only stopped when it was cancelled, or doesn't end.
                try { process.StandardInput.Close(); } catch (IOException) { } catch (ObjectDisposedException) { }
                if (!cancellationToken.IsCancellationRequested)
                {
                    using var grace = new CancellationTokenSource(InputFailureGrace);
                    try
                    {
                        await process.WaitForExitAsync(grace.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
                await Task.WhenAll(stdout, stderr).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                throw;
            }
            finally
            {
                if (source is not null)
                    await source.DisposeAsync();
            }
        }
        try { process.StandardInput.Close(); } catch (IOException) { } // a broken pipe: it ended already
        var exited = process.WaitForExitAsync(cancellationToken);

        try
        {
            // When the output can't be written (a full disk, say), nothing reads it any more and the program would
            // wait on a full pipe for ever: stop it then, instead of waiting for it to exit.
            if (await Task.WhenAny(stdout, exited) == stdout && !stdout.IsCompletedSuccessfully)
                await stdout;
            await exited;
        }
        catch (Exception)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
            // The readers end with the program; let them, so nothing is still writing to the output once the caller
            // disposes it. Their own errors are no news after this one.
            await Task.WhenAll(stdout, stderr).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }

        return new ProcessResult(process.ExitCode, OutputDecoder.Decode(await stdout), OutputDecoder.Decode(await stderr));
    }

    private static async Task<byte[]> CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        await from.CopyToAsync(to, 1 << 20, cancellationToken);
        return [];
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}

/// <summary>
/// wsl.exe writes UTF-16LE unless WSL_UTF8=1 is set (and some builds ignore it), so decode by
/// inspecting the bytes instead of trusting either.
/// </summary>
public static class OutputDecoder
{
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        string text;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            text = Encoding.Unicode.GetString(bytes[2..(bytes.Length & ~1)]);
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            text = Encoding.UTF8.GetString(bytes[3..]);
        else if (LooksLikeUtf16(bytes))
            text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        else
            text = Encoding.UTF8.GetString(bytes);
        return text.Replace("\0", "").Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> bytes)
    {
        var sample = bytes[..Math.Min(bytes.Length, 1024)];
        if (sample.Length < 2)
            return false;
        int oddZeros = 0, controls = 0;
        for (var i = 0; i < sample.Length; i++)
        {
            if ((i & 1) == 1 && sample[i] == 0)
                oddZeros++;
            if (sample[i] < 0x20 && sample[i] is not (0x09 or 0x0A or 0x0D))
                controls++;
        }
        if (oddZeros > sample.Length / 4)
            return true;
        // Non-Latin UTF-16LE (Greek, Cyrillic, CJK) has few zero bytes, but read as UTF-8 it is full of
        // control characters (high bytes 0x03/0x04) or invalid sequences; real UTF-8 text has neither.
        // A sample cut mid-character can end in an incomplete sequence, so the tail is left out.
        var validityWindow = sample.Length == bytes.Length ? sample : sample[..^4];
        return controls > sample.Length / 8 || !System.Text.Unicode.Utf8.IsValid(validityWindow);
    }
}
