using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WslBackupManager.App.ViewModels.Dialogs;

namespace WslBackupManager.App.Views;

/// <summary>Hosts any <see cref="DialogViewModel"/>; the body is the matching view found by <c>ViewLocator</c>.</summary>
public partial class DialogWindow : Window
{
    private bool _modal;

    public DialogWindow(DialogViewModel dialog)
    {
        InitializeComponent();
        Dialog = dialog;
        DataContext = dialog;
        Width = dialog.DialogWidth;
        PrimaryButton.SetResourceReference(StyleProperty, dialog.IsDestructive ? "DangerButton" : "AccentButtonStyle");
        if (dialog.CloseButtonText is null)
        {
            // A lone OK sits on the right, where the eye ends up after reading.
            Grid.SetColumn(PrimaryButton, 1);
            PrimaryButton.Margin = new Thickness(4, 0, 0, 0);
        }
        dialog.CloseRequested += OnCloseRequested;
        Closed += (_, _) => dialog.CloseRequested -= OnCloseRequested;
        Loaded += (_, _) => MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    public DialogViewModel Dialog { get; }

    public bool? ShowModal()
    {
        _modal = true;
        return ShowDialog();
    }

    private void OnCloseRequested(object? sender, bool accepted)
    {
        // DialogResult can only be set on a modal window; the snapshot tool shows dialogs modelessly.
        if (_modal)
            DialogResult = accepted;
        else
            Close();
    }
}
