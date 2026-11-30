using System.Security.Cryptography;
using System.Text;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.App;

/// <summary>
/// The entry point. With wbm's arguments (as scheduled tasks pass them) this exe is wbm, without a window or console;
/// otherwise it opens the window.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // What the last update left: the old exe (deleted once nothing runs it), a broken download.
        if (Environment.ProcessPath is { } exe)
            Updater.CleanUp(exe);

        // The 'wbm' command is a copy of this exe marked a console program (v0.14.4): under that name it is always wbm, with the
        // terminal's console to draw progress on, and with no arguments it shows wbm's help, not the window.
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), PortableApp.WbmExeName, StringComparison.OrdinalIgnoreCase))
            return Cli.WbmCli.RunAsync(args).GetAwaiter().GetResult();

        if (PortableApp.IsCommandLine(args, Cli.WbmCli.CommandNames))
        {
            // There's no console to draw progress on; results still go to the history log.
            Environment.SetEnvironmentVariable("WBM_PROGRESS", "none");
            return Cli.WbmCli.RunAsync(args).GetAwaiter().GetResult();
        }

        var options = AppOptions.Parse(args);
        // One window per data folder: a second start (the Start menu while it sits in the tray) brings the first one forward instead of
        // opening a second app whose operations would run alongside the first one's. Demo mode and the self-test have their own sandboxes.
        using var single = options.Demo ? null : SingleInstance.Claim(options.DataDirectory ?? Environment.GetEnvironmentVariable(Core.AppPaths.DataDirectoryVariable), options.Restarted);
        if (single is { IsFirst: false })
        {
            single.ShowTheFirst();
            return 0;
        }

        var app = new App();
        app.InitializeComponent();
        single?.ListenForOthers(() => app.Dispatcher.BeginInvoke(app.ShowFromAnotherStart));
        return app.Run();
    }
}

/// <summary>The one running window for a data folder: a named mutex to hold, and an event a second start sets to bring it forward.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly bool _owned;
    private RegisteredWaitHandle? _listening;

    private SingleInstance(Mutex mutex, EventWaitHandle show, bool owned)
    {
        _mutex = mutex;
        _show = show;
        _owned = owned;
    }

    public bool IsFirst => _owned;

    /// <param name="restarted">Started by the app itself (after an update or a move of the data folder): the old one is still closing, so wait for it.</param>
    public static SingleInstance Claim(string? dataDirectory, bool restarted)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((dataDirectory?.Trim() ?? "").ToUpperInvariant())))[..16];
        var mutex = new Mutex(false, $@"Local\WslBackupManager-app-{key}");
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\WslBackupManager-show-{key}");
        bool owned;
        try
        {
            owned = mutex.WaitOne(restarted ? TimeSpan.FromSeconds(30) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            owned = true; // the last one ended without letting go (killed): this one is the window now
        }
        return new SingleInstance(mutex, show, owned);
    }

    public void ShowTheFirst() => _show.Set();

    public void ListenForOthers(Action show) =>
        _listening = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _listening?.Unregister(null);
        if (_owned)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Released already, or by another thread (the app's own thread ends it): nothing to do.
            }
        }
        _mutex.Dispose();
        _show.Dispose();
    }
}
