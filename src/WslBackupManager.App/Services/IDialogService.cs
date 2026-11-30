using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;

namespace WslBackupManager.App.Services;

/// <summary>Shows dialogs on behalf of view models, so they never touch windows directly (and the smoke test can script them).</summary>
public interface IDialogService
{
    /// <summary>Shows <paramref name="dialog"/> modally; true when the user accepted it.</summary>
    bool Show(DialogViewModel dialog);

    /// <summary>A folder picker; null when cancelled.</summary>
    string? PickFolder(string title, string? initialDirectory);

    /// <summary>A file to save to; null when cancelled. <paramref name="filter"/> is like "Settings (*.json)|*.json".</summary>
    string? PickSaveFile(string title, string fileName, string filter);

    /// <summary>A file to open; null when cancelled.</summary>
    string? PickOpenFile(string title, string filter);
}

public static class DialogServiceExtensions
{
    public static void ShowMessage(this IDialogService dialogs, string title, string message, MessageSeverity severity = MessageSeverity.Info) =>
        dialogs.Show(MessageDialogViewModel.Notice(title, message, severity));

    public static bool Confirm(this IDialogService dialogs, string title, string message, string confirmText, bool destructive = false) =>
        dialogs.Show(MessageDialogViewModel.Confirmation(title, message, confirmText, destructive));

    /// <summary>
    /// <see cref="WbmException"/> messages are written for users and shown as they are. Anything else is a
    /// bug or an environment problem, so it also gets the full details and a Copy button.
    /// </summary>
    public static void ShowError(this IDialogService dialogs, string title, Exception error)
    {
        if (error is WbmException)
        {
            dialogs.Show(MessageDialogViewModel.Notice(title, error.Message, MessageSeverity.Error));
            return;
        }
        ErrorLog.Write(error, title);
        dialogs.Show(MessageDialogViewModel.Failure(title, Unexpected(error), error.ToString()));
    }

    private static string Unexpected(Exception error) => error switch
    {
        IOException or UnauthorizedAccessException => error.Message,
        _ => $"Something unexpected went wrong: {error.Message}",
    };
}
