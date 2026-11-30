using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

public static class AfterBackup
{
    /// <summary>
    /// The off-site copy after a backup made in the app (v0.16.3). Cancelling it, or its failing in a way of its own, doesn't make the
    /// backup before it one that was cancelled or failed: it is said as the copy's problem.
    /// </summary>
    public static async Task<Core.Offsite.OffsiteAfterBackup?> CopyAfterBackupAsync(this AppSession session, IProgress<Core.OperationProgress> progress, CancellationToken ct)
    {
        try
        {
            return await session.Services.Offsite.CopyAfterBackupAsync(progress, ct);
        }
        catch (OperationCanceledException)
        {
            return new Core.Offsite.OffsiteAfterBackup(true, ["The off-site copy was cancelled: Copy now on the Off-site page sends what is left."], null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new Core.Offsite.OffsiteAfterBackup(true, [$"Off-site copy failed: {ex.Message}"], null);
        }
    }
}

public enum MessageSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>What every page needs: Core services, dialogs, the shell and the one shared operation runner.</summary>
public sealed class AppSession(AppEnvironment environment, IDialogService dialogs, IShellService shell)
{
    public AppEnvironment Environment => environment;
    public WbmServices Services => environment.Services;
    public IDialogService Dialogs => dialogs;
    public IShellService Shell => shell;
    public OperationViewModel Operation { get; } = new(dialogs);
    public TimeProvider Time { get; } = TimeProvider.System;

    /// <summary>Detected once at startup from <c>wsl --help</c>; minimal until then (or if WSL is missing).</summary>
    public WslCapabilities Capabilities { get; set; } = WslCapabilities.Minimal;

    /// <summary>Versions, features, policy and wslc storage, probed at startup; null until then.</summary>
    public WslEnvironment? WslEnvironment { get; set; }

    public AppSettings Settings => Services.Settings.Current;

    /// <summary>The advanced options are shown (Settings → App).</summary>
    public bool Advanced => Settings.Advanced;

    /// <summary>There are container backups in the backup folder: the Containers page is shown for them even with its switch off.</summary>
    public bool HasContainerBackups { get; set; }

    /// <summary>The Containers page is shown: switched on, or there are container backups to see.</summary>
    public bool ShowsContainers => Settings.ShowContainers || HasContainerBackups;

    /// <summary>Raised after anything that changes distros or backups, so every page can refresh.</summary>
    public event EventHandler? DataChanged;

    // The UI thread's context, from when the session was made (on it): every page refresh runs there.
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private int _pending;

    /// <summary>
    /// Asks every page to refresh. Always on the UI thread (a settings save from an operation's worker thread raised it there, and the
    /// pages' lists can't be changed from another thread), and once for several asks in a row: an operation's end, its settings saves and
    /// the page that ran it all ask, and one refresh answers them all.
    /// </summary>
    public void NotifyDataChanged()
    {
        if (_ui is null)
        {
            DataChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (Interlocked.Exchange(ref _pending, 1) == 1)
            return;
        _ui.Post(_ =>
        {
            Interlocked.Exchange(ref _pending, 0);
            DataChanged?.Invoke(this, EventArgs.Empty);
        }, null);
    }

    /// <summary>Names of every registered distro, for "is this name free?" checks.</summary>
    public IReadOnlyList<string> DistroNames()
    {
        try
        {
            return Services.Registry.GetAll().Select(d => d.Name).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }
}
