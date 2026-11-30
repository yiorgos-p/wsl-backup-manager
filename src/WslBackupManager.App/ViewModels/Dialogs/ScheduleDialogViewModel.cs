using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.Core.Alerts;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed record TargetChoice(ScheduleTarget Target, string Label);

public sealed record RunningChoice(RunningDistroPolicy Policy, string Label);

/// <summary>A distro, container or image the schedule can back up.</summary>
public sealed partial class SourceChoice(string name, bool isChecked, Action changed) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;

    partial void OnIsCheckedChanged(bool value) => changed();
}

public sealed partial class DayChoice(DayOfWeek day, bool isChecked, Action changed) : ObservableObject
{
    public DayOfWeek Day { get; } = day;
    public string Label { get; } = ScheduleTrigger.ShortName(day);

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;

    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>Somewhere the schedule reports to, as edited in the dialog.</summary>
public sealed partial class AlertRow : ObservableObject
{
    private readonly Action _changed;

    public AlertRow(AlertTarget target, Action changed)
    {
        _changed = changed;
        Kind = target.Kind;
        Url = target.Url;
        OnSuccess = target.OnSuccess;
        Token = target.Token ?? "";
    }

    public static IReadOnlyList<AlertKind> Kinds { get; } = [AlertKind.Ntfy, AlertKind.Healthchecks, AlertKind.Webhook];

    [ObservableProperty]
    public partial AlertKind Kind { get; set; }

    [ObservableProperty]
    public partial string Url { get; set; }

    [ObservableProperty]
    public partial bool OnSuccess { get; set; }

    [ObservableProperty]
    public partial string Token { get; set; }

    [ObservableProperty]
    public partial string? TestResult { get; set; }

    [ObservableProperty]
    public partial bool IsTesting { get; set; }

    public string Hint => Kind switch
    {
        AlertKind.Ntfy => "An ntfy topic URL, like https://ntfy.sh/your-topic. Its app shows the failures on your phone.",
        AlertKind.Healthchecks => "A Healthchecks ping URL, like https://hc-ping.com/<uuid>. Every run pings it, so it notices when backups stop.",
        _ => "Any URL that takes a POST; it gets the run as JSON.",
    };

    partial void OnKindChanged(AlertKind value)
    {
        OnPropertyChanged(nameof(Hint));
        _changed();
    }

    partial void OnUrlChanged(string value) => _changed();

    public AlertTarget ToTarget() => new()
    {
        Kind = Kind,
        Url = Url.Trim(),
        OnSuccess = OnSuccess,
        Token = string.IsNullOrWhiteSpace(Token) ? null : Token.Trim(),
    };
}

/// <summary>Adds or changes a schedule: what it backs up, when, how, and where its runs are reported.</summary>
public sealed partial class ScheduleDialogViewModel : DialogViewModel
{
    private readonly IReadOnlyCollection<string> _takenNames;
    private readonly IReadOnlyList<string> _distros;
    private readonly IReadOnlyList<string> _containers;
    private readonly IReadOnlyList<string> _images;
    private readonly IReadOnlyList<string> _volumes;
    private readonly Func<AlertTarget, Task<string?>> _testAlert;
    private readonly bool _elevated;
    private readonly bool _wasElevated;
    private bool _loading = true;

    /// <param name="existing">The schedule to change, or null for a new one.</param>
    /// <param name="testAlert">Sends a test report; returns the problem, or null when it went.</param>
    /// <param name="elevated">This app runs as administrator: container schedules then see its elevated containers.</param>
    /// <param name="showContainers">Offer containers, images and volumes (the Containers page is shown).</param>
    /// <param name="advanced">Offer the advanced choices: restore tests, plain tar and tar.xz, running while signed out.</param>
    public ScheduleDialogViewModel(BackupSchedule? existing, IReadOnlyList<AlertTarget> alerts, IReadOnlyCollection<string> takenNames,
        IReadOnlyList<string> distros, IReadOnlyList<string> containers, IReadOnlyList<string> images,
        Func<AlertTarget, Task<string?>> testAlert, bool elevated, IReadOnlyList<string>? volumes = null, bool showContainers = true, bool advanced = true)
    {
        _takenNames = takenNames;
        _distros = distros;
        _containers = containers;
        _images = images;
        _volumes = volumes ?? [];
        _testAlert = testAlert;
        _elevated = elevated;
        _wasElevated = existing?.Elevated == true;
        IsNew = existing is null;
        var s = existing ?? new BackupSchedule { Name = "", Trigger = ScheduleTrigger.Daily(new TimeOnly(3, 0)) };
        Name = s.Name;
        // What isn't offered stays offered for a schedule that already uses it.
        Targets = new TargetChoice[] { new(ScheduleTarget.Distros, "Distros"), new(ScheduleTarget.Containers, "Containers"), new(ScheduleTarget.Images, "Images"), new(ScheduleTarget.Volumes, "Volumes (their data)"), new(ScheduleTarget.RestoreTest, "Restore test (of distros)") }
            .Where(t => t.Target == s.Target || t.Target == ScheduleTarget.Distros
                        || t.Target is ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes && showContainers
                        || t.Target == ScheduleTarget.RestoreTest && advanced)
            .ToList();
        ShowRunWhenLoggedOff = advanced || s.RunWhenLoggedOff;
        SelectedTarget = Targets.First(t => t.Target == s.Target);
        AllSources = s.All && s.Target != ScheduleTarget.Images;
        Time = s.Trigger.At.ToString("HH:mm", CultureInfo.InvariantCulture);
        Weekly = s.Trigger.Frequency == ScheduleFrequency.Weekly;
        Days = ScheduleTrigger.WeekOrder.Select(d => new DayChoice(d, s.Trigger.Days.Contains(d), Changed)).ToList();
        Formats = [new FormatOption(null, "The default format"), .. BackupFormatExtensions.All.Where(f => advanced || FormatChoice.IsEveryday(f) || f == s.Format).Select(f => new FormatOption(f, f.DisplayName()))];
        SelectedFormat = Formats.First(f => f.Format == s.Format);
        RunningChoices =
        [
            new(RunningDistroPolicy.Skip, "Leave it out"),
            new(RunningDistroPolicy.Stop, "Stop it for the backup"),
            new(RunningDistroPolicy.Fail, "Count it as failed"),
        ];
        SelectedRunning = RunningChoices.First(r => r.Policy == s.WhenRunning);
        PruneAfter = s.PruneAfter;
        FromOffsite = s.FromOffsite;
        Enabled = s.Enabled;
        RunWhenLoggedOff = s.RunWhenLoggedOff;
        _dataDirectory = s.DataDirectory;
        Alerts = new ObservableCollection<AlertRow>(alerts.Select(a => new AlertRow(a, Changed)));
        LoadSources(s.Sources);
        _loading = false;
        Initialized();
    }

    private readonly string? _dataDirectory;

    public bool IsNew { get; }
    public override string Title => IsNew ? "New schedule" : $"Change {Name}";
    public override string PrimaryButtonText => IsNew ? "Create" : "Save";
    public override double DialogWidth => 640;

    [ObservableProperty]
    public partial string Name { get; set; }

    public IReadOnlyList<TargetChoice> Targets { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDistros), nameof(IsImages), nameof(IsRestoreTest), nameof(CanBackUpAll), nameof(SourcesLabel), nameof(ShowsRunning), nameof(ShowsPrune), nameof(SessionNote))]
    public partial TargetChoice SelectedTarget { get; set; }

    public bool IsDistros => SelectedTarget.Target == ScheduleTarget.Distros;
    public bool IsImages => SelectedTarget.Target == ScheduleTarget.Images;
    public bool IsRestoreTest => SelectedTarget.Target == ScheduleTarget.RestoreTest;
    public bool CanBackUpAll => !IsImages;
    public bool ShowsRunning => !IsImages && !IsRestoreTest;

    /// <summary>A restore test makes no backups, so there is nothing to clean up after it.</summary>
    public bool ShowsPrune => !IsRestoreTest;

    /// <summary>Restore tests can test the off-site copy instead of the one on this PC.</summary>
    [ObservableProperty]
    public partial bool FromOffsite { get; set; }

    public string SourcesLabel => SelectedTarget.Target switch
    {
        ScheduleTarget.Containers => "All containers, including ones made later",
        ScheduleTarget.Volumes => "All volumes, including ones made later",
        ScheduleTarget.RestoreTest => "Every distro that has a backup, including ones added later (the leave-out list in Settings applies)",
        _ => "All distros, including ones installed later (the leave-out list in Settings applies)",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSourceList))]
    public partial bool AllSources { get; set; }

    public bool ShowsSourceList => IsImages || !AllSources;

    public ObservableCollection<SourceChoice> Sources { get; } = [];

    [ObservableProperty]
    public partial string Time { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Daily))]
    public partial bool Weekly { get; set; }

    /// <summary>The other radio button of the pair.</summary>
    public bool Daily
    {
        get => !Weekly;
        set => Weekly = !value;
    }

    public IReadOnlyList<DayChoice> Days { get; }

    public IReadOnlyList<FormatOption> Formats { get; }

    [ObservableProperty]
    public partial FormatOption SelectedFormat { get; set; }

    public IReadOnlyList<RunningChoice> RunningChoices { get; }

    [ObservableProperty]
    public partial RunningChoice SelectedRunning { get; set; }

    [ObservableProperty]
    public partial bool PruneAfter { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionNote))]
    public partial bool RunWhenLoggedOff { get; set; }

    /// <summary>Running while signed out is an advanced choice (it can't read encryption keys then); shown when it's on already.</summary>
    public bool ShowRunWhenLoggedOff { get; }

    /// <summary>Which containers a container schedule sees, when that's not what a normal window sees.</summary>
    public string? SessionNote =>
        IsDistros || IsRestoreTest ? null
        : _elevated ? "The app runs as administrator, so this schedule will too, and back up the containers an elevated window sees."
        : _wasElevated ? "This schedule runs as administrator, so it backs up the containers an elevated window sees. Saved from here, it would back up the ones a normal window sees instead: to keep it as it is, change it from the app run as administrator."
        : RunWhenLoggedOff ? "Running while you're signed out gives an administrator account its full rights, so it backs up the containers an elevated window sees."
        : null;

    public ObservableCollection<AlertRow> Alerts { get; }

    partial void OnSelectedTargetChanged(TargetChoice value)
    {
        if (_loading)
            return;
        if (value.Target == ScheduleTarget.Images)
            AllSources = false;
        LoadSources([]);
        Changed();
    }

    private void LoadSources(IReadOnlyList<string> chosen)
    {
        var names = SelectedTarget.Target switch
        {
            ScheduleTarget.Containers => _containers,
            ScheduleTarget.Images => _images,
            ScheduleTarget.Volumes => _volumes,
            _ => _distros,
        };
        Sources.Clear();
        // Ones chosen before that aren't here now stay listed, so saving doesn't drop them quietly.
        foreach (var name in names.Concat(chosen.Where(c => !names.Contains(c, StringComparer.OrdinalIgnoreCase))))
            Sources.Add(new SourceChoice(name, chosen.Contains(name, StringComparer.OrdinalIgnoreCase), Changed));
    }

    private void Changed()
    {
        if (!_loading)
            OnPropertyChanged(nameof(Sources));
    }

    [RelayCommand]
    private void AddAlert()
    {
        Alerts.Add(new AlertRow(new AlertTarget { Kind = AlertKind.Ntfy, Url = "" }, Changed));
        Changed();
    }

    [RelayCommand]
    private void RemoveAlert(AlertRow? row)
    {
        if (row is not null && Alerts.Remove(row))
            Changed();
    }

    [RelayCommand]
    private async Task TestAlertAsync(AlertRow? row)
    {
        if (row is null)
            return;
        if (row.ToTarget().Validate() is { } error)
        {
            row.TestResult = error;
            return;
        }
        row.IsTesting = true;
        row.TestResult = "Sending a test…";
        try
        {
            row.TestResult = await _testAlert(row.ToTarget()) is { } problem ? $"Not sent: {problem}" : "Sent. Check that it arrived.";
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    protected override string? Validate()
    {
        if (IsNew && _takenNames.Contains(Name.Trim(), StringComparer.OrdinalIgnoreCase))
            return $"There's a schedule named '{Name.Trim()}' already.";
        if (!TimeOnly.TryParseExact(Time.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return "Give the time as 24-hour HH:mm, like 02:30.";
        if (Weekly && !Days.Any(d => d.IsChecked))
            return "Pick at least one day.";
        if (ShowsSourceList && !Sources.Any(s => s.IsChecked))
            return IsImages ? "Pick the images to back up." : "Pick what to back up, or tick All.";
        foreach (var alert in Alerts)
        {
            if (alert.ToTarget().Validate() is { } error)
                return error;
        }
        return Result().Schedule.Validate();
    }

    public (BackupSchedule Schedule, List<AlertTarget> Alerts) Result()
    {
        TimeOnly.TryParseExact(Time.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at);
        var days = Days.Where(d => d.IsChecked).Select(d => d.Day).ToList();
        var schedule = new BackupSchedule
        {
            Name = Name.Trim(),
            Trigger = Weekly && days.Count is > 0 and < 7 ? ScheduleTrigger.Weekly(at, days) : ScheduleTrigger.Daily(at),
            Target = SelectedTarget.Target,
            Sources = ShowsSourceList ? Sources.Where(s => s.IsChecked).Select(s => s.Name).ToList() : [],
            Format = IsDistros ? SelectedFormat.Format : null,
            WhenRunning = IsImages || IsRestoreTest ? RunningDistroPolicy.Skip : SelectedRunning.Policy,
            PruneAfter = !IsRestoreTest && PruneAfter,
            FromOffsite = IsRestoreTest && FromOffsite,
            Enabled = Enabled,
            RunWhenLoggedOff = RunWhenLoggedOff,
            Elevated = SelectedTarget.Target is ScheduleTarget.Containers or ScheduleTarget.Images or ScheduleTarget.Volumes && _elevated,
            // A new schedule runs with the data folder this app runs with (v0.16.3), as one made with wbm does: without it, an app started
            // with --data-dir made tasks that ran with the default folder's settings (another backup folder, no encryption). One that
            // is changed keeps its own.
            DataDirectory = IsNew ? WslBackupManager.Core.AppPaths.DataDirectoryOverride : _dataDirectory,
        };
        return (schedule, Alerts.Select(a => a.ToTarget()).ToList());
    }
}

public sealed record FormatOption(BackupFormat? Format, string Label);
