using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Information, confirmation and error messages.</summary>
public sealed partial class MessageDialogViewModel : DialogViewModel
{
    private readonly string _primary;
    private readonly string? _close;
    private readonly bool _destructive;

    private MessageDialogViewModel(string title, string message, MessageSeverity severity, string primary, string? close,
        bool destructive, string? details, bool isConfirmation)
    {
        Title = title;
        Message = message;
        Severity = severity;
        Details = details;
        IsConfirmation = isConfirmation;
        _primary = primary;
        _close = close;
        _destructive = destructive;
        Initialized();
    }

    public override string Title { get; }
    public override string PrimaryButtonText => _primary;
    public override string? CloseButtonText => _close;
    public override bool IsDestructive => _destructive;
    public override double DialogWidth => Details is null ? 460 : 560;

    public string Message { get; }
    public MessageSeverity Severity { get; }

    /// <summary>Technical details (stack trace) for unexpected errors.</summary>
    public string? Details { get; }

    public bool IsConfirmation { get; }

    [ObservableProperty]
    public partial string? CopyStatus { get; private set; }

    [RelayCommand]
    private void CopyDetails()
    {
        if (Details is not null)
            CopyStatus = ShellService.TryCopy($"{Title}\n{Message}\n\n{Details}") ? "Copied to the clipboard." : "Couldn't reach the clipboard; try again.";
    }

    public static MessageDialogViewModel Notice(string title, string message, MessageSeverity severity = MessageSeverity.Info) =>
        new(title, message, severity, "OK", null, false, null, false);

    public static MessageDialogViewModel Confirmation(string title, string message, string confirmText, bool destructive = false) =>
        new(title, message, destructive ? MessageSeverity.Warning : MessageSeverity.Info, confirmText, "Cancel", destructive, null, true);

    public static MessageDialogViewModel Failure(string title, string message, string details) =>
        new(title, message, MessageSeverity.Error, "OK", null, false, details, false);
}
