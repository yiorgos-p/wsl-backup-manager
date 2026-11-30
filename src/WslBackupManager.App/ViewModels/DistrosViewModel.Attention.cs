using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Attention;

namespace WslBackupManager.App.ViewModels;

/// <summary>One line of Needs attention, with the one thing to do about it when there is one.</summary>
public sealed record AttentionRow(AttentionItem Item, string? ActionText)
{
    public string Title => Item.Title;
    public string Detail => Item.Detail;
    public bool HasAction => ActionText is not null;
    public MessageSeverity Severity => Item.Kind is AttentionKind.EncryptionLocked or AttentionKind.EncryptedScheduleSignedOut or AttentionKind.SupportEnded or AttentionKind.DiskMissing
        ? MessageSeverity.Error : MessageSeverity.Warning;
}

/// <summary>Needs attention, at the top of the Distros page.</summary>
public sealed partial class DistrosViewModel
{
    public ObservableCollection<AttentionRow> Attention { get; } = [];

    public bool HasAttention => Attention.Count > 0;

    public string AttentionHeader => $"Needs attention ({Attention.Count})";

    [ObservableProperty]
    public partial bool AttentionExpanded { get; set; } = true;

    /// <summary>Works the list out again (it looks inside running distros only; it never starts one).</summary>
    public async Task RefreshAttentionAsync()
    {
        try
        {
            var attention = _session.Services.Attention;
            attention.SignedOutSchedules ??= async ct => (await _session.Environment.CreateSchedules().ListAsync(ct)).Where(s => s.Schedule?.RunWhenLoggedOff == true).Select(s => s.Name).ToList();
            var items = await Task.Run(() => attention.CheckAsync());
            Attention.Clear();
            foreach (var item in items)
                Attention.Add(new AttentionRow(item, ActionFor(item)));
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(ex, "Needs attention");
        }
        OnPropertyChanged(nameof(HasAttention));
        OnPropertyChanged(nameof(AttentionHeader));
    }

    private static string? ActionFor(AttentionItem item) => item.Kind switch
    {
        AttentionKind.NotBackedUp => "Back up…",
        AttentionKind.DiskMuchBigger => "Manage…",
        AttentionKind.BackupFolderReadable => "Keep it to me",
        AttentionKind.EncryptionLocked => "Unlock…",
        AttentionKind.DiskMissing => "Diagnose…",
        AttentionKind.ReplaceCutShort => "Bring it back…",
        _ => null,
    };

    [RelayCommand]
    private async Task AttentionActionAsync(AttentionRow? row)
    {
        if (row is null)
            return;
        var distro = row.Item.Distro is { } name ? Distros.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) : null;
        switch (row.Item.Kind)
        {
            case AttentionKind.NotBackedUp when distro is not null && BackupCommand.CanExecute(distro):
                await BackupCommand.ExecuteAsync(distro);
                break;
            case AttentionKind.DiskMuchBigger when distro is not null && ManageCommand.CanExecute(distro):
                await ManageCommand.ExecuteAsync(distro);
                break;
            case AttentionKind.BackupFolderReadable:
                var folder = _session.Settings.BackupRoot;
                if (!_session.Dialogs.Confirm("Keep the backup folder to you?",
                        $"Only you, SYSTEM and the Administrators group will be able to open {folder} and what is in it. Other accounts on this PC lose access to the backups.",
                        "Keep it to me"))
                    return;
                try
                {
                    _session.Services.Attention.KeepBackupFolderPrivate();
                }
                catch (WbmException ex)
                {
                    _session.Dialogs.ShowError("Couldn't change the folder's permissions", ex);
                }
                break;
            case AttentionKind.DiskMissing when row.Item.Distro is { } missing:
                await DiagnoseByNameAsync(missing);
                break;
            case AttentionKind.EncryptionLocked:
                SettingsViewModel.Unlock(_session);
                break;
            case AttentionKind.ReplaceCutShort when row.Item.Distro is { } gone && Deleted.FirstOrDefault(d => string.Equals(d.Name, gone, StringComparison.OrdinalIgnoreCase)) is { } item:
                await BringBackCommand.ExecuteAsync(item);
                break;
        }
        await RefreshAttentionAsync();
    }
}
