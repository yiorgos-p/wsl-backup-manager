using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WslBackupManager.App.Views;

public partial class BackupsView : UserControl
{
    public BackupsView() => InitializeComponent();

    /// <summary>Verify is a drop-down: quick or deep. Opening the menu is pure view behaviour.</summary>
    private void OnVerifyClick(object sender, RoutedEventArgs e)
    {
        if (VerifyButton.ContextMenu is not { } menu)
            return;
        menu.PlacementTarget = VerifyButton;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }
}
