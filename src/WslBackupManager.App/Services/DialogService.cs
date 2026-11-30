using System.Windows;
using Microsoft.Win32;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.App.Views;

namespace WslBackupManager.App.Services;

public sealed class DialogService : IDialogService
{
    public bool Show(DialogViewModel dialog)
    {
        var window = new DialogWindow(dialog);
        if (Owner() is { } owner)
            window.Owner = owner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return window.ShowModal() == true;
    }

    public string? PickFolder(string title, string? initialDirectory)
    {
        var picker = new OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            picker.InitialDirectory = initialDirectory;
        var owner = Owner();
        var picked = owner is null ? picker.ShowDialog() : picker.ShowDialog(owner);
        return picked == true ? picker.FolderName : null;
    }

    public string? PickSaveFile(string title, string fileName, string filter)
    {
        var picker = new SaveFileDialog { Title = title, FileName = fileName, Filter = filter, OverwritePrompt = true };
        var owner = Owner();
        var picked = owner is null ? picker.ShowDialog() : picker.ShowDialog(owner);
        return picked == true ? picker.FileName : null;
    }

    public string? PickOpenFile(string title, string filter)
    {
        var picker = new OpenFileDialog { Title = title, Filter = filter, Multiselect = false };
        var owner = Owner();
        var picked = owner is null ? picker.ShowDialog() : picker.ShowDialog(owner);
        return picked == true ? picker.FileName : null;
    }

    /// <summary>The active window, else the main window if it's on screen; null while the app is in the tray.</summary>
    private static Window? Owner()
    {
        var app = Application.Current;
        if (app is null)
            return null;
        var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible);
        if (active is not null)
            return active;
        return app.MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized } main ? main : null;
    }
}
