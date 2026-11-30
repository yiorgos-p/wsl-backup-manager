using System.Text;

namespace WslBackupManager.Cli;

internal static class ConsoleSetup
{
    public static void ConfigureEncoding()
    {
        // Lets .NET encode for legacy console code pages (437, 737, 850, ...) instead of guessing, so
        // piped output decodes correctly in PowerShell and cmd; unmappable characters become '?'.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            // On a real console, UTF-16 makes .NET write through WriteConsoleW: every character shows and
            // the console's code page is left alone (setting UTF-8 would change it for the whole window).
            // Redirected output keeps the console code page, which is what the reading shell expects.
            if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
                Console.OutputEncoding = Encoding.Unicode;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException)
        {
            // Keep the default encoding; output still works, just with '?' for unusual characters.
        }
    }
}

/// <summary>
/// First Ctrl+C cancels the running operation through its CancellationToken so it can clean up
/// (partial files are deleted, a replace rolls back). A second Ctrl+C ends the process at once.
/// </summary>
internal sealed class CtrlCHandler : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _presses;

    public CtrlCHandler() => Console.CancelKeyPress += OnCancelKeyPress;

    public CancellationToken Token => _cts.Token;

    public bool IsCancellationRequested => _cts.IsCancellationRequested;

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        if (Interlocked.Increment(ref _presses) > 1)
            return;
        e.Cancel = true;
        Console.Error.WriteLine();
        Console.Error.WriteLine("Cancelling... (press Ctrl+C again to quit at once, which can leave the operation half-done)");
        _cts.Cancel();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        _cts.Dispose();
    }
}
