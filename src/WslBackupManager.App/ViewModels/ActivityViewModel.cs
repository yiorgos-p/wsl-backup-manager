using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;

namespace WslBackupManager.App.ViewModels;

public sealed class ActivityItemViewModel(ActivityRecord record, DateTimeOffset now)
{
    public ActivityRecord Record { get; } = record;
    public bool Success => Record.Success;

    /// <summary>Stopped by the user: not a failure, so it doesn't get the red mark.</summary>
    public bool IsCancelled => !Record.Success && Record.Message.StartsWith("Cancelled", StringComparison.Ordinal);

    public string Operation => ActivityOperations.Label(Record.Operation);
    public string OperationGlyph => ActivityOperations.Glyph(Record.Operation);
    public string Target => Record.Target;
    public string Message => Record.Message;
    public string? Path => Record.Path;
    public string TimeText => Humanize.LocalTime(Record.TimestampUtc);
    public string AgoText => Humanize.Ago(Record.TimestampUtc, now);
}

/// <summary>How the operation names Core (and the app) write to the history read on the Activity page.</summary>
public static class ActivityOperations
{
    public static string Label(string operation) => operation switch
    {
        "backup" => "Backup",
        "verify" => "Verify",
        "restore" => "Restore",
        "replace" => "Replace",
        "clone" => "Clone",
        "prune" => "Clean-up",
        "container-backup" => "Container backup",
        "image-backup" => "Image backup",
        "container-restore" => "Container restore",
        "image-restore" => "Image restore",
        "volume-backup" => "Volume backup",
        "volume-restore" => "Volume restore",
        "extract" => "Files taken out of a backup",
        "put-back" => "Files put back into a distro",
        "move" => "Move a distro's disk",
        "resize" => "Resize a distro's disk",
        "compact" => "Compact a distro's disk",
        "default-user" => "Set a distro's user",
        "start" => "Start a distro",
        "stop" => "Stop a distro",
        "delete" => "Delete a distro",
        "convert" => "Convert a distro (WSL 1 or 2)",
        "rename" => "Rename a distro",
        "wsl-conf" => "Change a distro's wsl.conf",
        "default-version" => "Version for new distros",
        "wsl-update" => "Update WSL",
        "wsl-shutdown" => "Shut WSL down",
        "wsl-version" => "WSL's version changed",
        "install" => "Install a distro",
        "undelete" => "Bring a deleted distro back",
        "forget-deleted" => "Remove a deleted distro for good",
        "set-default" => "Set the default distro",
        "bundle-create" => "Bundle made",
        "bundle-apply" => "PC set up from a bundle",
        "scheduled-run" => "Scheduled run",
        "pre-command" => "Command before a backup",
        "post-command" => "Command after a backup",
        ContainersViewModel.VerifyOperation => "Container verify",
        "" => "",
        // Something newer (or another tool's): "foo-bar" reads as "Foo bar".
        _ => char.ToUpper(operation[0], CultureInfo.CurrentCulture) + operation[1..].Replace('-', ' '),
    };

    /// <summary>A Segoe Fluent Icons glyph: the action's own for distros, the container or image one for wslc backups.</summary>
    public static string Glyph(string operation) => operation switch
    {
        "backup" => "",
        "verify" or ContainersViewModel.VerifyOperation => "",
        "restore" or "container-restore" => "",
        "replace" => "",
        "clone" => "",
        "prune" => "",
        "container-backup" => ContainerGlyphs.Container,
        "image-backup" => ContainerGlyphs.Image,
        _ => "",
    };
}

/// <summary>Recent history, shared with the CLI, so scheduled runs show up here too.</summary>
public sealed partial class ActivityViewModel : PageViewModel
{
    private const int MaxEntries = 200;
    private readonly AppSession _session;

    public ActivityViewModel(AppSession session) : base("Activity", "")
    {
        _session = session;
        HistoryFile = session.Services.Activity.FilePath;
    }

    public ObservableCollection<ActivityItemViewModel> Items { get; } = [];
    public string HistoryFile { get; }
    public string Caption => $"The latest {MaxEntries} operations from this app and the wbm command line, newest first.";

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    public override Task OnNavigatedToAsync() => RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var activity = _session.Services.Activity;
        var records = await Task.Run(() => activity.ReadRecent(MaxEntries));
        var now = _session.Time.GetUtcNow();
        Items.Clear();
        foreach (var record in records)
            Items.Add(new ActivityItemViewModel(record, now));
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private void ShowInExplorer(ActivityItemViewModel? item)
    {
        if (item?.Path is { } path && !_session.Shell.ShowInExplorer(path))
            _session.Dialogs.ShowMessage("File not found", $"{path} no longer exists.", MessageSeverity.Warning);
    }
}
