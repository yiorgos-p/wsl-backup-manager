using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.Smoke;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.Views;

namespace WslBackupManager.App;

public partial class App : Application
{
    private readonly DialogService _dialogs = new();
    private MainViewModel? _main;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private bool _exitWhenIdle;
    private bool _showingError;
    private bool _trayHintShown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ThemeText.Start();
        // The app must never crash: UI-thread exceptions are logged and shown, background ones logged.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var options = AppOptions.Parse(e.Args);
        AppEnvironment environment;
        try
        {
            if (options.Smoke)
            {
                Shutdown(await SmokeTest.RunAsync(options));
                return;
            }
            environment = await AppEnvironment.CreateAsync(options);
        }
        catch (WslBackupManager.Core.DataFolderMissingException missing) when (!options.Smoke)
        {
            // An unplugged drive mustn't lock the user out: offer the defaults, leaving the chosen folder's files alone.
            if (!_dialogs.Confirm("Your data folder can't be found", missing.Message.Split(" Connect it,")[0] +
                    $"\n\nUse the default folders instead? Your settings and history in {missing.Directory} stay there for when it's back.",
                    "Use the default folders"))
            {
                Shutdown(1);
                return;
            }
            WslBackupManager.Core.AppPaths.Choice.Set(null);
            environment = await AppEnvironment.CreateAsync(options);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Startup");
            // The self-check runs unattended: report and fail rather than wait on a dialog nobody will see.
            if (options.Smoke)
                Console.Error.WriteLine($"SMOKE FAILED: couldn't start: {ex}");
            else
                _dialogs.ShowError("WSL Backup Manager couldn't start", ex);
            Shutdown(1);
            return;
        }

        ErrorLog.FilePath = environment.ErrorLogPath;
        var main = _main = new MainViewModel(new AppSession(environment, _dialogs, new ShellService()));
        var window = _window = new MainWindow(main);
        MainWindow = window;
        window.ExitRequested += (_, _) => RequestExit();
        window.MinimizedToTray += (_, _) => OnMinimizedToTray();

        _tray = new TrayIcon(main.AppTitle, ShowMainWindow, BackUpAllFromTray, RequestExit);
        main.Operation.Completed += OnOperationCompleted;
        main.Operation.PropertyChanged += OnOperationPropertyChanged;
        main.Settings.UpdateFound += OnUpdateFound;
        main.Settings.ExitRequested += (_, _) => ExitNow();

        window.Show();
        await main.InitializeAsync();
        await main.Settings.OnAppStartedAsync();
    }

    private void OnUpdateFound(object? sender, WslBackupManager.Core.Portable.AvailableUpdate update)
    {
        if (_window is { IsActive: false })
            _tray?.ShowBalloon("Update available", $"Version {update.Version} is available. Install it from Settings.", MessageSeverity.Info);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Without this the icon lingers in the notification area until the mouse passes over it.
        _tray?.Dispose();
        _tray = null;
        base.OnExit(e);
    }

    private void ShowMainWindow() => _window?.Restore();

    /// <summary>The app was started again (the Start menu, while this one sits in the tray): this window comes forward instead.</summary>
    public void ShowFromAnotherStart()
    {
        if (_window is null)
            return;
        _window.Restore();
        _window.Activate();
    }

    private async void BackUpAllFromTray()
    {
        if (_main is null)
            return;
        if (_main.Operation.IsRunning)
        {
            _tray?.ShowBalloon("Busy", $"{_main.Operation.Title} is still running.", MessageSeverity.Info);
            return;
        }
        try
        {
            await _main.Distros.BackUpAllAsync(interactive: false);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Back up all from the tray");
            _tray?.ShowBalloon("Back up all didn't run", ex.Message, MessageSeverity.Error);
        }
    }

    private void OnMinimizedToTray()
    {
        if (_trayHintShown)
            return;
        _trayHintShown = true;
        _tray?.ShowBalloon("Still here", "WSL Backup Manager is in the notification area. Click the icon to open it.", MessageSeverity.Info);
    }

    private void OnOperationCompleted(object? sender, OperationCompletedEventArgs e)
    {
        if (e.Status != OperationStatus.Cancelled && _window is { IsActive: false })
            _tray?.ShowBalloon(WslBackupManager.Core.WbmInfo.ProductName, e.Outcome.Message, e.Outcome.Severity);
        if (_exitWhenIdle)
            Dispatcher.BeginInvoke(ExitNow, DispatcherPriority.Background);
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OperationViewModel.IsRunning) && _tray is not null && _main is not null)
            _tray.BackUpAllEnabled = !_main.Operation.IsRunning;
    }

    /// <summary>Close button and tray Exit. A running operation is cancelled first, or allowed to finish if it can't be.</summary>
    private void RequestExit()
    {
        if (_main?.Operation is { IsRunning: true } operation)
        {
            ShowMainWindow();
            if (!operation.CanCancel)
            {
                _dialogs.ShowMessage("Finishing up",
                    $"{operation.Title} can't be stopped at this point. WSL Backup Manager will close as soon as it's done.", MessageSeverity.Warning);
                _exitWhenIdle = true;
                return;
            }
            if (!_dialogs.Confirm("Exit while an operation is running?",
                    $"{operation.Title} is still running. Exiting cancels it, and anything half-written is cleaned up.", "Cancel it and exit", destructive: true))
                return;
            _exitWhenIdle = true;
            operation.CancelCommand.Execute(null);
            return;
        }
        ExitNow();
    }

    private void ExitNow()
    {
        if (_window is not null)
            _window.AllowClose = true;
        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_showingError)
        {
            ErrorLog.Write(e.Exception, "UI");
            return;
        }
        _showingError = true;
        try
        {
            // Logs it too (unless it's a user-facing WbmException).
            _dialogs.ShowError("Something went wrong", e.Exception);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Showing an error");
        }
        finally
        {
            _showingError = false;
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        ErrorLog.Write(e.Exception, "Background task");
        e.SetObserved();
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            ErrorLog.Write(ex, "Fatal");
    }
}
