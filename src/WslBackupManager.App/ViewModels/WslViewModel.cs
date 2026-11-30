using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core;

namespace WslBackupManager.App.ViewModels;

/// <summary>
/// WSL itself, as against one distro, in Settings → This PC (v0.14; it was a page of its own): the version new distros get, and
/// Microsoft's WSL Settings app for .wslconfig. Updating and shutting WSL down are left to WSL (the Store, Windows Update, wsl.exe).
/// </summary>
public sealed partial class WslViewModel(AppSession session) : ObservableObject
{
    private readonly AppSession _session = session;
    private bool _loading;

    public bool HasWslSettings => _session.Shell.HasWslSettings;

    [ObservableProperty]
    public partial string? Problem { get; private set; }

    /// <summary>The version new distros get, as the choice is now (not yet applied).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyDefaultVersionCommand))]
    [NotifyPropertyChangedFor(nameof(NewDistrosWsl1))]
    public partial bool NewDistrosWsl2 { get; set; } = true;

    public bool NewDistrosWsl1
    {
        get => !NewDistrosWsl2;
        set
        {
            if (value)
                NewDistrosWsl2 = false;
        }
    }

    /// <summary>What WSL says the version for new distros is now (null if it couldn't be read).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyDefaultVersionCommand))]
    public partial int? CurrentDefaultVersion { get; private set; }

    public void OnOperationStateChanged() => ApplyDefaultVersionCommand.NotifyCanExecuteChanged();

    private bool CanRun() => !_session.Operation.IsRunning;

    public async Task RefreshAsync()
    {
        try
        {
            var status = await _session.Services.Host.GetStatusAsync();
            _loading = true;
            try
            {
                CurrentDefaultVersion = status.DefaultVersion;
                if (status.DefaultVersion is { } v)
                    NewDistrosWsl2 = v == 2;
                Problem = null;
            }
            finally
            {
                _loading = false;
            }
        }
        catch (Exception ex) when (ex is WbmException or WslCommandException or IOException)
        {
            Problem = ex.Message;
        }
        ApplyDefaultVersionCommand.NotifyCanExecuteChanged();
    }

    private bool CanApplyDefaultVersion() => CanRun() && !_loading && CurrentDefaultVersion is { } current && current != (NewDistrosWsl2 ? 2 : 1);

    [RelayCommand(CanExecute = nameof(CanApplyDefaultVersion))]
    private async Task ApplyDefaultVersionAsync()
    {
        var version = NewDistrosWsl2 ? 2 : 1;
        await _session.Operation.RunAsync(
            new OperationSpec($"Setting the version for new distros to WSL {version}", "Couldn't change the version for new distros") { MessagesOnly = true },
            (progress, ct) => _session.Services.Host.SetDefaultVersionAsync(version, ct),
            message => new OperationOutcome(message));
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenWslSettings()
    {
        if (!_session.Shell.OpenWslSettings())
            _session.Dialogs.ShowMessage("Couldn't open WSL Settings", "Microsoft's WSL Settings app wasn't found. It comes with WSL 2.3 and later.", MessageSeverity.Warning);
    }
}
