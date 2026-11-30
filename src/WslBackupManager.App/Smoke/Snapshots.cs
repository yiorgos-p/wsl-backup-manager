using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.App.Views;
using WslBackupManager.Core;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;

namespace WslBackupManager.App.Smoke;

/// <summary>
/// Renders every page and dialog to PNG, in light and dark mode, so the UI can be reviewed without
/// clicking through it. Windows are placed off-screen; nothing is shown to the user.
/// </summary>
internal static class Snapshots
{
    public static async Task CaptureAsync(MainViewModel main, AppEnvironment environment, ScriptedDialogService dialogs, string directory, SmokeLog log)
    {
        log.Step($"Snapshots to {directory}");
        Directory.CreateDirectory(directory);
        var app = Application.Current;
        var window = new MainWindow(main)
        {
            AllowClose = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        window.Show();
        try
        {
            log.Check("the Fluent theme is loaded", app.TryFindResource("AccentButtonStyle") is Style);
            await SeedSchedulesAsync(main);
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                app.ThemeMode = theme;
                ThemeText.Apply();
                await SettleAsync();
                foreach (var page in main.Pages)
                {
                    main.CurrentPage = page;
                    await SettleAsync(400);
                    if (page == main.Backups && main.Backups.Backups.Count > 2)
                    {
                        main.Backups.Selected = main.Backups.Backups[2];
                        await SettleAsync(100);
                    }
                    if (page == main.Containers && main.Containers.Backups.Count > 1)
                    {
                        main.Containers.Selected = main.Containers.Backups[1];
                        await SettleAsync(100);
                    }
                    Save(window, Path.Combine(directory, $"{theme.Value}-page-{page.Title}.png"), log);
                    CheckChoices(window, $"{theme.Value} {page.Title} page", log);
                    if (page == main.Distros)
                        await CaptureMoreMenuAsync(window, Path.Combine(directory, $"{theme.Value}-menu-more.png"), log);
                    if (page == main.Settings)
                    {
                        var revert = ButtonsBoundTo(window, main.Settings.RevertCommand).ToList();
                        log.Check("Revert is disabled on screen with nothing to revert", revert.Count == 1 && !revert[0].IsEnabled,
                            string.Join(", ", revert.Select(b => $"{b.IsEnabled}/{(b.Foreground as SolidColorBrush)?.Color}")));
                        // "This PC" is at the bottom of the page.
                        foreach (var scroller in FindAll<System.Windows.Controls.ScrollViewer>(window).Where(s => s.ScrollableHeight > 0))
                            scroller.ScrollToEnd();
                        await SettleAsync(200);
                        Save(window, Path.Combine(directory, $"{theme.Value}-page-Settings-this-pc.png"), log);
                    }
                }

                if (theme == ThemeMode.Light)
                    await CheckFilterRebuildAsync(main, window, log);

                await CaptureContainersWithoutWslcAsync(main, environment, directory, theme, log);

                main.CurrentPage = main.Distros;
                await SettleAsync(200);
                await CaptureRunningOperationAsync(main, environment, dialogs, window, Path.Combine(directory, $"{theme.Value}-operation.png"), log);

                foreach (var (name, dialog) in await SampleDialogsAsync(main, environment))
                {
                    var dialogWindow = new DialogWindow(dialog)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -20000,
                        Top = 0,
                        ShowActivated = false,
                    };
                    dialogWindow.Show();
                    // Long enough for the theme's check and expand animations to finish, so the picture shows the end state.
                    await SettleAsync(300);
                    CheckChoices(dialogWindow, $"{theme.Value} {name} dialog", log);
                    Save(dialogWindow, Path.Combine(directory, $"{theme.Value}-dialog-{name}.png"), log);
                    dialogWindow.Close();
                }
            }
        }
        finally
        {
            app.ThemeMode = ThemeMode.System;
            ThemeText.Apply();
            window.Close();
        }
    }

    /// <summary>
    /// With the Backups page on screen, a distro's last backup disappears: the filter list is rebuilt under
    /// a bound ComboBox, which writes null back mid-rebuild. The choice must survive without duplicates.
    /// </summary>
    private static async Task CheckFilterRebuildAsync(MainViewModel main, Window window, SmokeLog log)
    {
        var backups = main.Backups;
        main.CurrentPage = backups;
        await SettleAsync(300);
        backups.SelectedDistro = "Debian";
        await SettleAsync(100);
        foreach (var entry in main.Session.Services.Catalog.ScanDistro("Alma-clone"))
            BackupCatalog.Delete(entry);
        await backups.RefreshAsync();
        await SettleAsync(200);
        var combo = FindAll<System.Windows.Controls.ComboBox>(window).FirstOrDefault(c => ReferenceEquals(c.ItemsSource, backups.DistroFilter));
        log.Check("the distro filter survives a rebuild while on screen",
            backups.DistroFilter.Distinct().Count() == backups.DistroFilter.Count && !backups.DistroFilter.Contains("Alma-clone")
            && backups.SelectedDistro == "Debian" && combo?.SelectedItem as string == "Debian"
            && backups.Backups.All(b => b.Distro == "Debian"),
            $"{string.Join("|", backups.DistroFilter)}; selected {backups.SelectedDistro}; combo {combo?.SelectedItem}");
        backups.SelectedDistro = BackupsViewModel.AllDistros;
    }

    /// <summary>The Containers page without wslc: on its own, and with container backups already on disk.</summary>
    private static async Task CaptureContainersWithoutWslcAsync(MainViewModel main, AppEnvironment environment, string directory, ThemeMode theme, SmokeLog log)
    {
        foreach (var (name, backupRoot) in new[] { ("unavailable", (string?)null), ("unavailable-with-backups", main.Session.Settings.BackupRoot) })
        {
            var folder = Path.Combine(environment.SandboxDirectory!, $"snapshot-{name}-{theme.Value}");
            var settings = new SettingsStore(Path.Combine(folder, "settings.json"));
            settings.Save(new AppSettings { BackupRoot = backupRoot ?? Path.Combine(folder, "Backups"), InstallRoot = Path.Combine(folder, "Installed") });
            var wsl = environment.Fake!;
            var other = new MainViewModel(new AppSession(new AppEnvironment
            {
                Services = WbmServices.Create(wsl, wsl, settings, new ActivityLog(Path.Combine(folder, "history.jsonl")), TimeProvider.System,
                    new FakeWslc { IsInstalled = false }, new MemorySecretStore(), openOffsite: _ => new MemoryOffsiteStore()),
                ErrorLogPath = Path.Combine(folder, "gui-errors.log"),
                IsDemo = true,
                Host = new DemoPortableHost(),
                Data = new DataFolder(new MemoryDataFolderChoice(), folder, folder, overrideDirectory: null),
                SandboxDirectory = folder,
            }, main.Session.Dialogs, main.Session.Shell));
            other.CurrentPage = other.Containers;
            await other.Containers.RefreshAsync();
            var window = new MainWindow(other)
            {
                AllowClose = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = 0,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            window.Show();
            try
            {
                await SettleAsync(300);
                Save(window, Path.Combine(directory, $"{theme.Value}-page-Containers-{name}.png"), log);
            }
            finally
            {
                window.Close();
            }
        }
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in FindAll<T>(child))
                yield return nested;
        }
    }

    private static async Task CaptureRunningOperationAsync(MainViewModel main, AppEnvironment environment, ScriptedDialogService dialogs,
        Window window, string path, SmokeLog log)
    {
        var fake = environment.Fake!;
        var delay = fake.OperationDelay;
        fake.OperationDelay = TimeSpan.FromSeconds(8);
        dialogs.Expect<BackupDialogViewModel>(d => d.Notes = "snapshot");
        var debian = main.Distros.Distros.First(d => d.Name == "Debian");
        var running = main.Distros.BackupCommand.ExecuteAsync(debian);
        var deadline = Environment.TickCount64 + 10000;
        while (main.Operation.Transfer is null && Environment.TickCount64 < deadline)
            await Task.Delay(50);
        await Task.Delay(1200);
        await SettleAsync();
        Save(window, path, log);
        // A UI-level check, beyond the view models: the actual buttons must be disabled while busy.
        var clones = ButtonsBoundTo(window, main.Distros.BackupNowCommand).ToList();
        log.Check("Back up now buttons are disabled on screen during an operation", clones.Count > 0 && clones.All(b => !b.IsEnabled),
            string.Join(", ", clones.Select(b => $"{b.IsEnabled}/{(b.Foreground as SolidColorBrush)?.Color}")));
        main.Operation.CancelCommand.Execute(null);
        await running;
        fake.OperationDelay = delay;
    }

    // A fixed key, so the pictures don't change from run to run.
    private static readonly Core.Offsite.OffsiteKey SampleKey = new(Enumerable.Range(0, 32).Select(i => (byte)(i * 37 + 11)).ToArray());

    private static EncryptionSetupDialogViewModel EncryptionSetupSample()
    {
        var dialog = new EncryptionSetupDialogViewModel(SampleKey, sameAsOffsite: true, new KeyActions(_ => true, () => true)) { UsePassword = true, Saved = true, LastGroup = "AB" };
        dialog.CopyKeyCommand.Execute(null);
        return dialog;
    }

    private static async Task<List<(string Name, DialogViewModel Dialog)>> SampleDialogsAsync(MainViewModel main, AppEnvironment environment)
    {
        var services = environment.Services;
        var session = main.Session;
        var settings = session.Settings;
        var distros = await services.Distros.ListAsync();
        var byName = distros.ToDictionary(d => d.Name);
        var names = distros.Select(d => d.Name).ToList();
        var backups = services.Catalog.Scan();
        var backup = backups.First(b => b.Metadata is not null && b.DistroName == "Debian");
        environment.Fake!.SetRunning("Ubuntu-24.04", true);
        var withRunning = await services.Distros.ListAsync();

        var clone = new CloneDialogViewModel(byName["Debian"], names, settings.InstallRoot, session.Dialogs) { NewName = "Debian" };
        var replace = new ReplaceDialogViewModel(backup, distros, settings) { SafetySnapshot = false, ConfirmationText = "Deb" };

        var containers = await services.Wslc.ListContainersAsync();
        var images = await services.Wslc.ListImagesAsync();
        var catalog = services.Containers.Catalog;
        var containerBackups = catalog.Scan();
        var dbBackup = containerBackups.First(b => b.Source == "db" && b.CanRecreateContainer);
        var imageBackup = containerBackups.First(b => b.Kind == ContainerBackupKind.Image && b.Source == "postgres:17");
        var handCopied = containerBackups.First(b => b.Kind == ContainerBackupKind.Container && b.Metadata is null);
        ContainerRestoreDialogViewModel RestoreDialog(ContainerBackupEntry entry) =>
            new(entry, services.Containers.DefaultImageReference(entry.Source), containers, images, settings);
        // v0.13: Diagnose, on a distro whose user's shell is gone and on one whose disk is damaged (the fake's measured faults).
        var fake = environment.Fake!;
        var debian = Core.Wsl.DistroRegistryExtensions.Get(fake, "Debian");
        fake.PasswdOf["Debian"] = [(0, "root", "/bin/sh"), (1000, "user", "/bin/zsh")];
        fake.MissingInside["Debian"] = ["/bin/zsh"];
        fake.SetDefaultUid(debian.Id, 1000);
        var rescueShell = new RescueDialogViewModel(await services.Rescue.DiagnoseAsync("Debian"), session.Dialogs);
        fake.MissingInside.Remove("Debian");
        fake.PasswdOf.Remove("Debian");
        fake.SetDefaultUid(debian.Id, debian.DefaultUid);
        fake.DamagedDisks.Add("AlmaLinux-10");
        var rescueDamaged = new RescueDialogViewModel(await services.Rescue.DiagnoseAsync("AlmaLinux-10"), session.Dialogs);
        fake.DamagedDisks.Remove("AlmaLinux-10");
        var rescueHealthy = new RescueDialogViewModel(await services.Rescue.DiagnoseAsync("Debian"), session.Dialogs);

        var restoreInvalid = RestoreDialog(dbBackup);
        restoreInvalid.ImageReference = "Postgres DB";
        restoreInvalid.RecreateName = "API";
        return
        [
            ("container-backup-running", ContainerBackupDialogViewModel.ForContainer(containers.First(c => c.IsRunning), catalog)),
            ("image-backup", ContainerBackupDialogViewModel.ForImage(images.First(i => i.Reference == "postgres:17"), catalog)),
            ("container-restore", RestoreDialog(dbBackup)),
            ("container-restore-invalid", restoreInvalid),
            ("container-restore-no-settings", RestoreDialog(handCopied)),
            ("image-restore", RestoreDialog(imageBackup)),
            ("backup-running", new BackupDialogViewModel(withRunning.First(d => d.Name == "Ubuntu-24.04"), session.Capabilities, settings, session.Dialogs)),
            ("backup-wsl1", new BackupDialogViewModel(byName["Legacy-WSL1"], session.Capabilities, settings, session.Dialogs)),
            ("delete-running-default", new DeleteDialogViewModel(withRunning.First(d => d.Name == "Debian"))),
            ("delete-stopped", new DeleteDialogViewModel(byName["AlmaLinux-10"])),
            ("convert-running", new ConvertDialogViewModel(withRunning.First(d => d.Name == "Ubuntu-24.04"))),
            ("convert-wsl1", new ConvertDialogViewModel(byName["Legacy-WSL1"])),
            ("update-running", new UpdateDialogViewModel([withRunning.First(d => d.Name == "Ubuntu-24.04")])),
            ("update-all", new UpdateDialogViewModel(withRunning.Where(d => services.Updates.Check(d.Name) is null).ToList(),
                withRunning.Where(d => services.Updates.Check(d.Name) is not null).Select(d => services.Updates.Check(d.Name)!).ToList())),
            ("delete-managed", new DeleteDialogViewModel(byName["docker-desktop"])),
            ("install-list", new InstallDialogViewModel(services.Install, session.Dialogs, await services.Install.ListOnlineAsync(), null, names,
                settings.InstallRoot, session.Capabilities, 2) { Search = "u" }),
            ("install-taken-name", new InstallDialogViewModel(services.Install, session.Dialogs, await services.Install.ListOnlineAsync(), null, names,
                settings.InstallRoot, session.Capabilities, 2) { SelectedDistro = new Core.Wsl.OnlineDistro("Debian", "Debian GNU/Linux"), Name = "Debian", LimitDisk = true, ShowOptions = true }),
            ("install-offline", new InstallDialogViewModel(services.Install, session.Dialogs, null,
                "Couldn't get the list of distros to install. Is this PC online? WSL said: Error code: Wsl/WININET_E_NAME_NOT_RESOLVED", names,
                settings.InstallRoot, session.Capabilities, 2)),
            ("install-join-schedule", new InstallDialogViewModel(services.Install, session.Dialogs, null, null, names,
                settings.InstallRoot, session.Capabilities, 2,
                [new Core.Scheduling.ScheduledBackup { Name = "nightly", TaskPath = @"\WSL Backup Manager\nightly", Enabled = true,
                    Schedule = new Core.Scheduling.BackupSchedule { Name = "nightly", Trigger = Core.Scheduling.ScheduleTrigger.Daily(new TimeOnly(3, 0)), Sources = ["Ubuntu-24.04"] } }])
                { FromFile = true, FilePath = @"D:\Downloads\alpine-minirootfs.tar.gz", JoinSchedule = true }),
            ("encryption-setup", EncryptionSetupSample()),
            ("encryption-recovery-key", new RecoveryKeyDialogViewModel(Core.Backups.RecoveryKey.Format(SampleKey), new KeyActions(_ => true, () => true))),
            ("encryption-password", new EncryptionPasswordDialogViewModel(PasswordDialogMode.Change, hasPassword: true, "The password is wrong.")),
            ("encryption-unlock", new UnlockDialogViewModel(() => null, "The password is wrong.", "WBMK1-8AM9T-3WQDQ")),
            ("backup-all", new BackupAllDialogViewModel(BatchPlan.Create(withRunning, settings.ExcludePatterns), session.Capabilities, settings)),
            ("clone-invalid", clone),
            ("restore", new RestoreDialogViewModel(backup, names, settings, session.Dialogs)),
            ("rescue-shell-missing", rescueShell),
            ("rescue-disk-damaged", rescueDamaged),
            ("rescue-healthy", rescueHealthy),
            ("replace-no-snapshot", replace),
            ("notes", new NotesDialogViewModel(backup.FileName, "Known-good dev setup")),
            ("prune", new PruneDialogViewModel(services.Prune.Plan(), settings.Retention, null)),
            ("container-prune", new ContainerPruneDialogViewModel(services.Containers.PlanPrune(policy: new Core.Backups.RetentionPolicy { KeepLast = 1, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 }), settings.Retention)),
            ("distro-options", DistroOptions()),
            ("offsite-folder", new OffsiteSettingsDialogViewModel(new Core.Offsite.OffsiteSettings(), services.Offsite, session.Dialogs, backupsEncrypted: true)
                { FolderPath = @"\\nas\backups\wsl" }),
            ("offsite-old-sftp", new OffsiteSettingsDialogViewModel(new Core.Offsite.OffsiteSettings { Enabled = true, Kind = Core.Offsite.OffsiteKind.Sftp, Encrypt = true },
                services.Offsite, session.Dialogs, backupsEncrypted: false)),
            ("restore-test", new RestoreTestDialogViewModel(names.Where(n => n is "Debian" or "AlmaLinux-10" or "Ubuntu-24.04").ToList(), offsiteReady: true, fromOffsite: true)),
            ("schedule-new", new ScheduleDialogViewModel(null, [], [], names, ["myapp_api", "myapp_db"], ["postgres:17", "nginx:1.27"], _ => Task.FromResult<string?>(null), elevated: false)),
            ("schedule-containers", new ScheduleDialogViewModel(
                new Core.Scheduling.BackupSchedule
                {
                    Name = "containers", Trigger = Core.Scheduling.ScheduleTrigger.Weekly(new TimeOnly(4, 15), [DayOfWeek.Monday, DayOfWeek.Thursday]),
                    Target = Core.Scheduling.ScheduleTarget.Containers, Sources = ["myapp_db"], RunWhenLoggedOff = true,
                },
                [new Core.Alerts.AlertTarget { Kind = Core.Alerts.AlertKind.Ntfy, Url = "https://ntfy.sh/my-backups" },
                 new Core.Alerts.AlertTarget { Kind = Core.Alerts.AlertKind.Healthchecks, Url = "https://hc-ping.com/0f9b2c1e" }],
                [], names, ["myapp_api", "myapp_db"], ["postgres:17"], _ => Task.FromResult<string?>(null), elevated: false)),
            ("confirm-delete", MessageDialogViewModel.Confirmation("Delete this backup?",
                $"{backup.FileName} (412 KB) will be deleted permanently. This can't be undone.", "Delete", destructive: true)),
            ("error-unexpected", MessageDialogViewModel.Failure("Couldn't back up Debian", "Something unexpected went wrong: Simulated bug",
                new InvalidOperationException("Simulated bug").ToString())),
            ("error-wbm", MessageDialogViewModel.Notice("Couldn't replace Debian",
                "The restore failed, so 'Debian' was put back from the safety snapshot. Cause: 'wsl --import' failed: Simulated import failure",
                MessageSeverity.Error)),
        ];
    }

    /// <summary>Two schedules for the Schedules page: one that ran, one that's off, with an alert.</summary>
    private static async Task SeedSchedulesAsync(MainViewModel main)
    {
        var schedules = main.Session.Environment.CreateSchedules();
        await schedules.CreateAsync(new Core.Scheduling.BackupSchedule { Name = "nightly", Trigger = Core.Scheduling.ScheduleTrigger.Daily(new TimeOnly(3, 0)) }, replace: true);
        await schedules.CreateAsync(new Core.Scheduling.BackupSchedule
        {
            Name = "containers", Trigger = Core.Scheduling.ScheduleTrigger.Weekly(new TimeOnly(4, 15), [DayOfWeek.Saturday]),
            Target = Core.Scheduling.ScheduleTarget.Containers, Enabled = false, RunWhenLoggedOff = true,
        }, replace: true);
        await schedules.RunAsync("nightly");
        var settings = main.Session.Settings;
        main.Session.Services.Settings.Save(settings with
        {
            ScheduleAlerts = new(StringComparer.OrdinalIgnoreCase) { ["nightly"] = [new Core.Alerts.AlertTarget { Kind = Core.Alerts.AlertKind.Ntfy, Url = "https://ntfy.sh/my-backups" }] },
        });
    }

    private static DistroOptionsDialogViewModel DistroOptions()
    {
        var found = Core.Backups.ExclusionSuggestions.Parse("524288\t/home/*/.cache\n180224\t/var/cache/apt/archives/*.deb\n2048\t/tmp/*\n");
        var dialog = new DistroOptionsDialogViewModel("Ubuntu-24.04",
            new Core.Backups.DistroOptions { Method = Core.Backups.BackupMethod.Live, Exclude = ["/home/*/.cache"], PreCommand = "systemctl stop postgresql", PostCommand = "systemctl start postgresql" },
            Core.Backups.BackupMethod.Export, _ => Task.FromResult(found), new Core.Backups.IncrementOptions { Enabled = true, EveryBackups = 7 });
        dialog.FindSuggestionsCommand.Execute(null);
        return dialog;
    }

    private static IEnumerable<System.Windows.Controls.Button> ButtonsBoundTo(DependencyObject root, System.Windows.Input.ICommand command) =>
        FindAll<System.Windows.Controls.Button>(root).Where(b => ReferenceEquals(b.Command, command));

    /// <summary>
    /// Every choice (radio button) on screen shows what its view model holds, and is still bound to it. WPF's named radio groups reach across
    /// windows: a dialog shown a second time once lost both its version choices' bindings to the first one's (found in v0.10), which looks
    /// like nothing is chosen while the model says otherwise.
    /// </summary>
    private static void CheckChoices(DependencyObject root, string where, SmokeLog log)
    {
        var radios = FindAll<System.Windows.Controls.RadioButton>(root).Where(r => r.IsVisible).ToList();
        if (radios.Count == 0)
            return;
        var problems = new List<string>();
        foreach (var radio in radios)
        {
            var name = System.Windows.Automation.AutomationProperties.GetName(radio) is { Length: > 0 } n ? n : radio.Content?.ToString() ?? "?";
            var binding = System.Windows.Data.BindingOperations.GetBindingExpression(radio, System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty);
            if (binding is null)
            {
                problems.Add($"{name}: no longer bound");
                continue;
            }
            if (binding.ResolvedSource is { } source && binding.ResolvedSourcePropertyName is { } property
                && source.GetType().GetProperty(property)?.GetValue(source) is bool value && value != (radio.IsChecked == true))
                problems.Add($"{name}: shows {radio.IsChecked}, the model says {value}");
        }
        log.Check($"{where}: every choice shows what it holds", problems.Count == 0, string.Join(" | ", problems));
    }

    private static async Task SettleAsync(int extraMs = 0)
    {
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        if (extraMs > 0)
            await Task.Delay(extraMs);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
    }

    /// <summary>Renders the window's content over the theme's solid background (the real window uses Mica).</summary>
    /// <summary>The "More" menu of the first distro row, opened and drawn by itself (a menu is a window of its own, which a window snapshot doesn't hold).</summary>
    private static async Task CaptureMoreMenuAsync(Window window, string path, SmokeLog log)
    {
        var button = FindAll<System.Windows.Controls.Button>(window).FirstOrDefault(b => b.Name == "MoreButton");
        if (button?.ContextMenu is not { } menu)
        {
            log.Fail("snapshot", "the More button of a distro row wasn't found");
            return;
        }
        menu.PlacementTarget = button;
        menu.IsOpen = true;
        await SettleAsync(200);
        try
        {
            log.Check("the More menu lists what is behind it", menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(i => i.Header?.ToString()).SequenceEqual(
                ["Back up with other options…", "Backup settings…", "Open a terminal", "Open its files in Explorer", "Open in VS Code", "Start", "Stop", "Diagnose… (it won't start)", "Clone…", "Manage… (default, user, rename, move, resize, compact)", "Edit its wsl.conf…", "Convert to WSL 1 or 2…", "Update its packages…", "Open the folder of its disk", "Delete…"]),
                string.Join(" | ", menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(i => i.Header)));
            log.Check("and its items are bound to the row's distro and can be used", menu.Items.OfType<System.Windows.Controls.MenuItem>().All(i => i.Command is not null && i.CommandParameter is not null && i.IsEnabled),
                string.Join(" | ", menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(i => $"{i.Header}: {i.Command is not null}/{i.CommandParameter is not null}/{i.IsEnabled}")));
            var width = (int)Math.Ceiling(menu.ActualWidth);
            var height = (int)Math.Ceiling(menu.ActualHeight);
            if (width < 1 || height < 1)
                return;
            var background = window.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
            var area = new Rect(0, 0, width, height);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(background, null, area);
                context.DrawRectangle(new VisualBrush(menu) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area, Stretch = Stretch.None }, null, area);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(path);
            encoder.Save(file);
            log.Line($"      saved {Path.GetFileName(path)}");
        }
        finally
        {
            menu.IsOpen = false;
        }
    }

    private static void Save(Window window, string path, SmokeLog log)
    {
        if (window.Content is not FrameworkElement root || root.ActualWidth < 1 || root.ActualHeight < 1)
        {
            log.Fail("snapshot", $"{Path.GetFileName(path)}: nothing to render");
            return;
        }
        var width = (int)Math.Ceiling(root.ActualWidth);
        var height = (int)Math.Ceiling(root.ActualHeight);
        var background = window.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
        var area = new Rect(0, 0, width, height);
        // An absolute viewbox maps the element 1:1; the default maps its drawn bounds, which can shift things.
        var content = new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area, Stretch = Stretch.None };
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(background, null, area);
            context.DrawRectangle(content, null, area);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        if (SoftwareRenderer.IsBlank(bitmap))
        {
            // WPF can't rasterize in this process (no desktop or GPU access, e.g. a sandboxed shell).
            SoftwareRenderer.SavePng(root, width, height, background, path);
            log.Line($"      saved {Path.GetFileName(path)} (software fallback)");
            return;
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
        log.Line($"      saved {Path.GetFileName(path)}");
    }
}
