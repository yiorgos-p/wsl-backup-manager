using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WslBackupManager.App.Views;

public partial class DistrosView : UserControl
{
    public DistrosView() => InitializeComponent();

    // The "..." button opens its menu on a plain click.
    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}
