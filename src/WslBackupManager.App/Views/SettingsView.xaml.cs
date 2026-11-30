using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Threading;
using WslBackupManager.App.ViewModels;

namespace WslBackupManager.App.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _shown;

    public SettingsView()
    {
        InitializeComponent();
        // The page is made anew each time it is opened, so the request may be there before the view is: looked at on load, and listened for after.
        Loaded += (_, _) =>
        {
            _shown = DataContext as SettingsViewModel;
            if (_shown is not null)
                _shown.PropertyChanged += OnViewModelChanged;
            ShowUpdateIfAsked();
        };
        Unloaded += (_, _) =>
        {
            if (_shown is not null)
                _shown.PropertyChanged -= OnViewModelChanged;
            _shown = null;
        };
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ShowUpdateRequested))
            ShowUpdateIfAsked();
    }

    /// <summary>The rail's "a newer version is available" line was opened: scroll to the update and put the keyboard on "Install and restart".</summary>
    private void ShowUpdateIfAsked()
    {
        if (_shown is not { ShowUpdateRequested: true } viewModel)
            return;
        viewModel.ShowUpdateRequested = false;
        // After layout: the page may only just have been made.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            UpdateBlock.BringIntoView();
            if (InstallButton.IsVisible)
            {
                InstallButton.BringIntoView();
                InstallButton.Focus();
            }
        });
    }
}
