using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly AppSession _session;
    private bool _loading;

    public SettingsViewModel(AppSession session) : base("Settings", "\uE713")
    {
        Wsl = new WslViewModel(session);
        _session = session;
        _loading = true;
        Increments.Changed += () =>
        {
            if (_loading)
                return;
            IsDirty = true;
            SavedMessage = null;
            Error = null;
        };
        BackupRoot = InstallRoot = ExcludePatterns = RetentionSummary = "";
        KeepLast = KeepDaily = KeepWeekly = KeepMonthly = "";
        Formats = [];
        DefaultFormat = new FormatChoice(BackupFormat.TarGz);
        Load();
    }

    public override bool IsFooter => true;

    /// <summary>Incremental backups: on or off, and when a new full backup starts.</summary>
    public IncrementEditor Increments { get; } = new(new IncrementOptions());

    public string SettingsFile => _session.Services.Settings.FilePath;

    [ObservableProperty]
    public partial string? LoadWarning { get; private set; }

    [ObservableProperty]
    public partial string BackupRoot { get; set; }

    [ObservableProperty]
    public partial string InstallRoot { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<FormatChoice> Formats { get; private set; }

    [ObservableProperty]
    public partial FormatChoice DefaultFormat { get; set; }

    /// <summary>One wildcard pattern per line.</summary>
    [ObservableProperty]
    public partial string ExcludePatterns { get; set; }

    [ObservableProperty]
    public partial string KeepLast { get; set; }

    [ObservableProperty]
    public partial string KeepDaily { get; set; }

    [ObservableProperty]
    public partial string KeepWeekly { get; set; }

    [ObservableProperty]
    public partial string KeepMonthly { get; set; }

    [ObservableProperty]
    public partial bool VerifyBeforeRestore { get; set; }

    /// <summary>Saved setting: the Containers page is shown.</summary>
    [ObservableProperty]
    public partial bool ShowContainers { get; set; }

    /// <summary>Incremental backups are shown: the advanced options are on (saved), or they are in use.</summary>
    [ObservableProperty]
    public partial bool ShowIncrements { get; private set; }

    /// <summary>Saved setting: the advanced options are shown.</summary>
    [ObservableProperty]
    public partial bool Advanced { get; set; }

    /// <summary>Back distros up live (tar inside them) unless their own Backup settings say otherwise.</summary>
    [ObservableProperty]
    public partial bool DefaultLive { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RevertCommand))]
    public partial bool IsDirty { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial string? SavedMessage { get; private set; }

    [ObservableProperty]
    public partial string RetentionSummary { get; private set; }

    /// <summary>WSL itself (the version new distros get, WSL Settings), under This PC.</summary>
    public WslViewModel Wsl { get; }

    public override async Task OnNavigatedToAsync()
    {
        await Wsl.RefreshAsync();
        // Capabilities arrive after startup; refresh the format list unless the user is mid-edit.
        if (!IsDirty)
            Load();
        ShowSwitches();
        ShowEncryption();
        if (UpdateStatus.Length == 0)
            ShowUpdateSource();
        // Once per run: the probe asks wslc's service too. "Check again" is there for later changes.
        if (!_systemChecked && CheckSystemCommand.CanExecute(null))
            await CheckSystemCommand.ExecuteAsync(null);
    }

    public override void OnOperationStateChanged()
    {
        Wsl.OnOperationStateChanged();
        SaveCommand.NotifyCanExecuteChanged();
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    public void Load()
    {
        _loading = true;
        try
        {
            var store = _session.Services.Settings;
            var settings = store.Current;
            LoadWarning = store.LoadWarning;
            BackupRoot = settings.BackupRoot;
            InstallRoot = settings.InstallRoot;
            var formats = FormatChoice.For(_session.Capabilities, advanced: settings.Advanced, keep: settings.DefaultFormat).ToList();
            if (formats.All(f => f.Format != settings.DefaultFormat))
                formats.Add(new FormatChoice(settings.DefaultFormat, true, "Your WSL can't create this format; backups will fail until you pick another."));
            Formats = formats;
            DefaultFormat = formats.First(f => f.Format == settings.DefaultFormat);
            ExcludePatterns = string.Join(Environment.NewLine, settings.ExcludePatterns);
            KeepLast = settings.Retention.KeepLast.ToString(CultureInfo.CurrentCulture);
            KeepDaily = settings.Retention.KeepDaily.ToString(CultureInfo.CurrentCulture);
            KeepWeekly = settings.Retention.KeepWeekly.ToString(CultureInfo.CurrentCulture);
            KeepMonthly = settings.Retention.KeepMonthly.ToString(CultureInfo.CurrentCulture);
            VerifyBeforeRestore = settings.VerifyBeforeRestore;
            DefaultLive = settings.DefaultMethod == BackupMethod.Live;
            Increments.Set(settings.Increments);
            UpdateFeed = settings.UpdateFeed ?? "";
            CheckForUpdates = settings.CheckForUpdates;
            KeepConfigCopy = settings.KeepConfigCopy;
            ShowContainers = settings.ShowContainers;
            Advanced = settings.Advanced;
            ShowIncrements = settings.Advanced || settings.Increments.Enabled;
            ShowDataFolder();
            ShowEncryption();
            Error = null;
            IsDirty = false;
            RetentionSummary = RetentionText.Describe(settings.Retention);
        }
        finally
        {
            _loading = false;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading || e.PropertyName is nameof(IsDirty) or nameof(Error) or nameof(SavedMessage) or nameof(LoadWarning) or nameof(ShowIncrements)
            or nameof(RetentionSummary) or nameof(Formats) || IsSystemProperty(e.PropertyName) || IsAppProperty(e.PropertyName) || IsDataProperty(e.PropertyName)
            || IsEncryptionProperty(e.PropertyName))
            return;
        IsDirty = true;
        SavedMessage = null;
        if (TryBuild(out var settings, out _))
        {
            RetentionSummary = RetentionText.Describe(settings.Retention);
            // The last Save's complaint no longer applies once the input is valid.
            Error = null;
        }
    }

    private bool CanSave() => IsDirty && !_session.Operation.IsRunning;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (!TryBuild(out var settings, out var error))
        {
            Error = error;
            return;
        }
        try
        {
            _session.Services.Settings.Save(settings, replaceUnreadable: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("Couldn't save your settings", ex);
            return;
        }
        Load();
        SavedMessage = "Settings saved.";
        _copyRefresh = RefreshConfigCopyAsync();
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Revert()
    {
        Load();
        SavedMessage = null;
    }

    [RelayCommand]
    private void BrowseBackupRoot()
    {
        if (_session.Dialogs.PickFolder("Choose the backup folder", BackupRoot) is { } folder)
            BackupRoot = folder;
    }

    [RelayCommand]
    private void BrowseInstallRoot()
    {
        if (_session.Dialogs.PickFolder("Choose where restored and cloned distros go", InstallRoot) is { } folder)
            InstallRoot = folder;
    }

    [RelayCommand]
    private void OpenSettingsFolder()
    {
        if (Path.GetDirectoryName(SettingsFile) is { } folder && !_session.Shell.OpenFolder(folder))
            _session.Dialogs.ShowMessage("Folder not found", $"{folder} doesn't exist yet. It's created the first time settings are saved.");
    }

    private bool TryBuild(out AppSettings settings, out string? error)
    {
        settings = _session.Settings;
        error = Problem(BackupRoot, "backup folder") ?? Problem(InstallRoot, "install folder");
        if (error is not null)
            return false;
        if (!TryCount(KeepLast, "Keep the newest", out var last, out error) || !TryCount(KeepDaily, "Daily", out var daily, out error)
            || !TryCount(KeepWeekly, "Weekly", out var weekly, out error) || !TryCount(KeepMonthly, "Monthly", out var monthly, out error))
            return false;

        if (Increments.Problem is { } incrementProblem)
        {
            error = incrementProblem;
            return false;
        }

        var patterns = ExcludePatterns.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings = settings with
        {
            BackupRoot = BackupRoot.Trim(),
            InstallRoot = InstallRoot.Trim(),
            // A ComboBox can briefly write null while its list is replaced; keep the saved format then.
            DefaultFormat = DefaultFormat?.Format ?? settings.DefaultFormat,
            ExcludePatterns = patterns,
            Retention = new RetentionPolicy { KeepLast = last, KeepDaily = daily, KeepWeekly = weekly, KeepMonthly = monthly },
            VerifyBeforeRestore = VerifyBeforeRestore,
            DefaultMethod = DefaultLive ? BackupMethod.Live : BackupMethod.Export,
            Increments = Increments.Options() ?? settings.Increments,
            UpdateFeed = UpdateFeed,
            CheckForUpdates = CheckForUpdates,
            KeepConfigCopy = KeepConfigCopy,
            ShowContainers = ShowContainers,
            Advanced = Advanced,
        };
        return true;
    }

    private static string? Problem(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path))
            return $"Choose a {what}.";
        try
        {
            return Path.IsPathFullyQualified(path.Trim()) && Path.GetFullPath(path.Trim()).Length > 0 ? null : $"The {what} must be a full path, like D:\\WSL-Backups.";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"The {what} isn't a valid path.";
        }
    }

    private static bool TryCount(string text, string label, out int value, out string? error)
    {
        error = null;
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value is >= 0 and <= 1000)
            return true;
        error = $"\"{label}\" needs a whole number from 0 to 1000.";
        return false;
    }
}
