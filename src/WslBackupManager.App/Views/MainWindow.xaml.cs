using System.ComponentModel;
using System.Windows;
using WslBackupManager.App.ViewModels;

namespace WslBackupManager.App.Views;

public partial class MainWindow : Window
{
    private WindowState _restoreState = WindowState.Normal;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        // On a small screen (1024×768, a VM's) the usual size runs off it: it is fitted to the screen's work area instead.
        var area = SystemParameters.WorkArea;
        if (area.Width > 0 && area.Height > 0)
        {
            MinWidth = Math.Min(MinWidth, area.Width);
            MinHeight = Math.Min(MinHeight, area.Height);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
        }
        ViewModel = viewModel;
        DataContext = viewModel;
        IsVisibleChanged += (_, _) => UpdateVisibility();
    }

    public MainViewModel ViewModel { get; }

    /// <summary>Set by the app when it really is exiting; until then the close button asks the app first.</summary>
    public bool AllowClose { get; set; }

    public event EventHandler? ExitRequested;
    public event EventHandler? MinimizedToTray;

    public void Restore()
    {
        Show();
        WindowState = _restoreState;
        Activate();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            // Minimizing sends the app to the notification area instead of the taskbar.
            Hide();
            MinimizedToTray?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _restoreState = WindowState;
        }
        UpdateVisibility();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
        base.OnClosing(e);
    }

    private void UpdateVisibility() => ViewModel.IsWindowVisible = IsVisible && WindowState != WindowState.Minimized;
}
