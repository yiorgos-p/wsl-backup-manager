using System.Diagnostics;
using WslBackupManager.Core;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.App.Services;

/// <summary>This copy of the app on this PC: its updates, its Start menu shortcut and its 'wbm' command.</summary>
public interface IPortableHost
{
    string AppExe { get; }

    /// <summary>This build can write out the 'wbm' command, a console copy of itself: a release, which is one file (a development build isn't).</summary>
    bool CanMakeCommand { get; }

    bool HasShortcut { get; }

    /// <summary>The shortcut starts another copy (moved, or another download).</summary>
    string? OtherShortcutTarget { get; }

    void SetShortcut(bool on);

    bool HasCommand { get; }

    /// <summary>The 'wbm' command came from another copy.</summary>
    bool CommandIsFromAnotherCopy { get; }

    void SetCommand(bool on);

    /// <summary>At startup: brings a 'wbm' command written by an older version up to date.</summary>
    void RefreshCommand();

    Task<AvailableUpdate?> CheckAsync(string feed);

    Task DownloadAsync(string feed, AvailableUpdate update, IProgress<int> percent);

    /// <summary>Puts the downloaded version in place and starts it. False when there's nothing to start (demo).</summary>
    bool InstallAndRestart(string feed);

    /// <summary>Starts this exe again (after the data folder moved). False in demo mode.</summary>
    bool Restart();
}

public sealed class PortableHost(string appExe) : IPortableHost
{
    private readonly Integration _integration = new(appExe);

    public string AppExe => _integration.AppExe;

    public bool CanMakeCommand => !File.Exists(Path.ChangeExtension(AppExe, ".dll"));
    public bool HasShortcut => _integration.HasShortcut;
    public string? OtherShortcutTarget => _integration.OtherShortcutTarget;
    public void SetShortcut(bool on) => _integration.SetShortcut(on);
    public bool HasCommand => _integration.HasCommand;
    public bool CommandIsFromAnotherCopy => File.Exists(PortableApp.CommandPath) && !_integration.CommandIsOurs;

    public void SetCommand(bool on)
    {
        if (!on)
        {
            _integration.RemoveCommand();
            return;
        }
        using var wbm = PortableApp.OpenConsoleCopy(AppExe) ?? throw new WbmException("A development build can't make the wbm command (it isn't one file). Builds made with release.ps1 can.");
        _integration.InstallCommand(wbm);
    }

    public void RefreshCommand()
    {
        using var wbm = PortableApp.OpenConsoleCopy(AppExe);
        _integration.RefreshCommand(wbm, WbmInfo.Version);
    }

    // Off the UI thread: a share that doesn't answer would otherwise freeze the window until Windows gives up on it.
    public Task<AvailableUpdate?> CheckAsync(string feed) => Task.Run(() => new Updater(AppExe, feed).CheckAsync(WbmInfo.Version));

    public Task DownloadAsync(string feed, AvailableUpdate update, IProgress<int> percent) => Task.Run(() => new Updater(AppExe, feed).DownloadAsync(update, percent));

    public bool InstallAndRestart(string feed)
    {
        new Updater(AppExe, feed).Swap();
        return Restart();
    }

    /// <summary>Starts this exe again, with the arguments this one got (--data-dir, say).</summary>
    public bool Restart()
    {
        try
        {
            // --restarted: the new one waits for this one to let go of the window, rather than handing over to it and closing.
            var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !string.Equals(a, "--restarted", StringComparison.OrdinalIgnoreCase)).Append("--restarted");
            Process.Start(new ProcessStartInfo(AppExe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(AppExe) });
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new WbmException($"The app couldn't start again by itself ({ex.Message}). Close it and open it again.");
        }
    }

}

/// <summary>Demo mode: the switches only change here, "updates" find the next version, and nothing is installed or started.</summary>
public sealed class DemoPortableHost : IPortableHost
{
    public static string NextVersion
    {
        get
        {
            var parts = WbmInfo.Version.Split('-')[0].Split('.');
            return parts.Length == 3 && int.TryParse(parts[2], out var patch) ? $"{parts[0]}.{parts[1]}.{patch + 1}" : "99.0.0";
        }
    }

    public string AppExe => @"C:\Users\demo\Tools\WslBackupManager.exe";
    public bool CanMakeCommand => true;
    public bool HasShortcut { get; private set; }
    public string? OtherShortcutTarget => null;
    public void SetShortcut(bool on) => HasShortcut = on;
    public bool HasCommand { get; private set; }
    public bool CommandIsFromAnotherCopy => false;
    public void SetCommand(bool on) => HasCommand = on;

    public void RefreshCommand()
    {
    }

    /// <summary>For the self-test: an update file that is refused. While set, a check fails with it.</summary>
    public WbmException? CheckFailure { get; set; }

    public Task<AvailableUpdate?> CheckAsync(string feed) => CheckFailure is { } failure
        ? Task.FromException<AvailableUpdate?>(failure)
        : Task.FromResult<AvailableUpdate?>(new AvailableUpdate(NextVersion, 70_000_000,
            new UpdateManifest { Version = NextVersion, File = $"WslBackupManager-{NextVersion}.exe", Sha256 = new string('0', 64), Size = 70_000_000 }));

    public async Task DownloadAsync(string feed, AvailableUpdate update, IProgress<int> percent)
    {
        foreach (var p in new[] { 25, 50, 75, 100 })
        {
            await Task.Delay(10);
            percent.Report(p);
        }
    }

    public bool InstallAndRestart(string feed) => false;

    public bool Restart() => false;
}
