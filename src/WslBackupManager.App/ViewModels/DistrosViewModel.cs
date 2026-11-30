using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

public sealed partial class DistrosViewModel : PageViewModel
{
    public const string InstallHelpUrl = "https://learn.microsoft.com/windows/wsl/install";

    private readonly AppSession _session;
    private Task? _refresh;
    private bool _refreshQueued;
    private bool _queuedIncludesBackups;

    public DistrosViewModel(AppSession session) : base("Distros", "")
    {
        _session = session;
        Summary = "Loading…";
        IsLoading = true;
    }

    public ObservableCollection<DistroItemViewModel> Distros { get; } = [];

    /// <summary>Distros deleted after a safety backup, newest first: Bring back restores one.</summary>
    public ObservableCollection<DeletedDistroItem> Deleted { get; } = [];

    public bool HasDeleted => Deleted.Count > 0;

    /// <summary>WSL's list of distros to install is being fetched (before the Install dialog opens).</summary>
    [ObservableProperty]
    public partial bool IsFetchingList { get; private set; }

    public bool HasVsCode => _session.Shell.HasVsCode;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownLoadError))]
    public partial string? LoadError { get; private set; }

    /// <summary>Set at startup when wsl.exe is missing or broken; explains how to install WSL.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownLoadError))]
    public partial string? WslProblem { get; set; }

    /// <summary>When WSL itself is missing, listing fails too; one explanation is enough.</summary>
    public string? ShownLoadError => WslProblem is null ? LoadError : null;

    /// <summary>WSL's default-distro setting can point at a distro that no longer exists; say so rather than guess.</summary>
    [ObservableProperty]
    public partial bool NoDefault { get; private set; }

    [ObservableProperty]
    public partial BatchSummaryViewModel? BatchSummary { get; private set; }

    public bool IsEmpty => !IsLoading && Distros.Count == 0 && LoadError is null;

    public override Task OnNavigatedToAsync() => RefreshAsync();

    public override void OnOperationStateChanged()
    {
        BackupNowCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        DiagnoseCommand.NotifyCanExecuteChanged();
        ConvertCommand.NotifyCanExecuteChanged();
        UpdateCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        BackupCommand.NotifyCanExecuteChanged();
        CloneCommand.NotifyCanExecuteChanged();
        ManageCommand.NotifyCanExecuteChanged();
        EditWslConfCommand.NotifyCanExecuteChanged();
        BackupAllCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        BringBackCommand.NotifyCanExecuteChanged();
        ForgetDeletedCommand.NotifyCanExecuteChanged();
    }

    /// <param name="includeBackups">False for the periodic running-state refresh, which skips the backup folder scan.</param>
    public Task RefreshAsync(bool includeBackups = true)
    {
        // Coalesce overlapping refreshes (timer + navigation + operation finished) into one extra pass;
        // every caller awaits the same work, so it still sees fresh data when the await returns.
        if (_refresh is { IsCompleted: false })
        {
            _refreshQueued = true;
            _queuedIncludesBackups |= includeBackups;
            return _refresh;
        }
        return _refresh = RefreshLoopAsync(includeBackups);
    }

    private async Task RefreshLoopAsync(bool includeBackups)
    {
        try
        {
            do
            {
                _refreshQueued = false;
                var services = _session.Services;
                var (distros, latest, deleted) = await Task.Run(async () =>
                {
                    var list = await services.Distros.ListAsync();
                    return (list, includeBackups ? LatestBackups(services) : null, includeBackups ? services.Deleted.List() : null);
                });
                Apply(distros, latest);
                if (deleted is not null)
                {
                    ApplyDeleted(deleted);
                    await RefreshAttentionAsync();
                }
                LoadError = null;
                includeBackups = _queuedIncludesBackups;
                _queuedIncludesBackups = false;
            }
            while (_refreshQueued);
        }
        catch (Exception ex)
        {
            if (ex is not WbmException)
                ErrorLog.Write(ex, "Listing distros");
            LoadError = ex is WbmException ? ex.Message : $"Couldn't list your distros: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnOperationStateChanged();
        }
    }

    private static Dictionary<string, BackupEntry> LatestBackups(WbmServices services) =>
        services.Catalog.Scan()
            .GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.CreatedUtc)!, StringComparer.OrdinalIgnoreCase);

    private void Apply(IReadOnlyList<DistroInfo> distros, Dictionary<string, BackupEntry>? latest)
    {
        var existing = Distros.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        var ordered = distros.Select(info =>
        {
            var last = latest?.GetValueOrDefault(info.Name);
            if (existing.TryGetValue(info.Name, out var item))
            {
                item.Update(info, last, updateBackup: latest is not null);
                return item;
            }
            return new DistroItemViewModel(info, last, _session.Time);
        }).ToList();

        if (!ordered.SequenceEqual(Distros))
        {
            Distros.Clear();
            foreach (var item in ordered)
                Distros.Add(item);
        }

        var running = distros.Count(d => d.IsRunning);
        Summary = distros.Count == 0 ? "No distros installed"
            : $"{Humanize.Plural(distros.Count, "distro")} · {running} running";
        NoDefault = distros.Count > 0 && !distros.Any(d => d.IsDefault);
    }

    private void ApplyDeleted(IReadOnlyList<DeletedDistro> deleted)
    {
        var now = _session.Time.GetUtcNow();
        Deleted.Clear();
        foreach (var d in deleted)
            Deleted.Add(new DeletedDistroItem(d, now));
        OnPropertyChanged(nameof(HasDeleted));
    }

    private bool CanOperate(DistroItemViewModel? item) => item is { IsReady: true } && !_session.Operation.IsRunning;

    private bool CanRunOperation() => !_session.Operation.IsRunning;

    private bool CanRunOperationOn(DeletedDistroItem? item) => item is not null && !_session.Operation.IsRunning;

    /// <summary>
    /// Install a distro: WSL's online list is fetched first (a second or two; without it a file can still be installed), then the dialog, then
    /// the install. The result says whether a schedule already backs the new distro up, so it is protected from day one.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunOperation))]
    private async Task InstallAsync()
    {
        IReadOnlyList<OnlineDistro>? online = null;
        string? listProblem = null;
        int? defaultVersion = null;
        IReadOnlyList<ScheduledBackup> schedules = [];
        IsFetchingList = true;
        try
        {
            var services = _session.Services;
            schedules = await Task.Run(() => ListSchedulesAsync(CancellationToken.None)); // Task Scheduler, off the UI thread
            (online, listProblem, defaultVersion) = await Task.Run(async () =>
            {
                int? version = null;
                try
                {
                    version = (await services.Host.GetStatusAsync()).DefaultVersion;
                }
                catch (Exception ex) when (ex is WbmException or WslCommandException)
                {
                }
                try
                {
                    return (await services.Install.ListOnlineAsync(), (string?)null, version);
                }
                catch (Exception ex) when (ex is WbmException or WslCommandException)
                {
                    return ((IReadOnlyList<OnlineDistro>?)null, ex.Message, version);
                }
            });
        }
        finally
        {
            IsFetchingList = false;
        }

        var dialog = new InstallDialogViewModel(_session.Services.Install, _session.Dialogs, online, listProblem, _session.DistroNames(),
            _session.Settings.InstallRoot, _session.Capabilities, defaultVersion, schedules, _session.Settings.ExcludePatterns);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        var join = dialog.ScheduleToAddTo;
        await _session.Operation.RunAsync(
            new OperationSpec($"Installing {request.Name}", $"Couldn't install {request.Name}"),
            async (progress, ct) =>
            {
                var result = await _session.Services.Install.InstallAsync(request, progress, ct);
                // Installed now: a Cancel from here on mustn't make it look as if it weren't.
                string? joinProblem = null;
                if (join is not null)
                {
                    try
                    {
                        await ScheduleCoverage.AddAsync(_session.Environment.CreateSchedules(), join, result.Distro.Name, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
                    {
                        joinProblem = $" It couldn't be added to the schedule {join}: {ex.Message}";
                    }
                }
                return (Result: result, Covered: await SchedulesCoveringAsync(result.Distro.Name, CancellationToken.None), JoinProblem: joinProblem);
            },
            done => new OperationOutcome(done.Result.Message + done.JoinProblem + " " + (done.Covered.Count > 0
                ? $"The schedule{(done.Covered.Count == 1 ? "" : "s")} {string.Join(", ", done.Covered)} back{(done.Covered.Count == 1 ? "s" : "")} it up."
                : "No schedule backs it up yet: Back up now on its row, or add a schedule on the Schedules page (one for every distro covers new ones too).")));
        await RefreshAsync();
        _session.NotifyDataChanged();
    }

    private async Task<IReadOnlyList<string>> SchedulesCoveringAsync(string distro, CancellationToken ct) =>
        ScheduleCoverage.Covering(await ListSchedulesAsync(ct), distro, _session.Settings.ExcludePatterns);

    /// <summary>This PC's schedules; none when Task Scheduler can't be read (the advice to back up stands then).</summary>
    private async Task<IReadOnlyList<ScheduledBackup>> ListSchedulesAsync(CancellationToken ct)
    {
        try
        {
            return await _session.Environment.CreateSchedules().ListAsync(ct);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The distro's own first-run setup, in a terminal (most distros ask for a user name and password there).</summary>
    [RelayCommand]
    private void FinishSetup(DistroItemViewModel? item) => OpenTerminal(item);

    [RelayCommand]
    private void OpenFiles(DistroItemViewModel? item)
    {
        if (item is not null && !_session.Shell.OpenDistroFiles(item.Name))
            _session.Dialogs.ShowMessage("Couldn't open its files", $"Windows couldn't open \\\\wsl.localhost\\{item.Name}. You can type that into Explorer's address bar.", MessageSeverity.Warning);
    }

    [RelayCommand]
    private void OpenVsCode(DistroItemViewModel? item)
    {
        if (item is not null && !_session.Shell.OpenVsCode(item.Name))
            _session.Dialogs.ShowMessage("Couldn't open VS Code", $"VS Code couldn't be started. With its WSL extension you can open it yourself: code --remote wsl+{item.Name}", MessageSeverity.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanRunOperationOn))]
    private async Task BringBackAsync(DeletedDistroItem? item)
    {
        if (item is null)
            return;
        var folder = _session.Services.Deleted.DefaultFolder(item.Model);
        if (!_session.Dialogs.Confirm($"Bring {item.Name} back?",
                $"{item.Name} is restored from the safety backup taken just before it was {(item.Model.ReplaceCutShort ? "being replaced" : "deleted")} ({Humanize.LocalTime(item.Model.DeletedUtc)}), into {folder}, with its user. The safety backup stays.",
                "Bring it back"))
            return;
        await _session.Operation.RunAsync(
            new OperationSpec($"Bringing {item.Name} back", $"Couldn't bring {item.Name} back"),
            (progress, ct) => _session.Services.Deleted.BringBackAsync(item.Name, folder, progress, ct),
            distro => new OperationOutcome($"{distro.Name} is back, in {distro.BasePath}."));
        await RefreshAsync();
        _session.NotifyDataChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRunOperationOn))]
    private async Task ForgetDeletedAsync(DeletedDistroItem? item)
    {
        if (item is null)
            return;
        if (_session.Services.Deleted.CantForget(item.Name) is { } why)
        {
            _session.Dialogs.ShowMessage($"Remove {item.Name} for good?", why);
            return;
        }
        var plan = _session.Services.Deleted.ForgetPlan(item.Name);
        var pinned = plan.Count(b => b.Pinned);
        var what = plan.Count == 1
            ? $"Its safety backup ({plan[0].FileName}, {Humanize.Bytes(plan[0].SizeBytes)}{(pinned > 0 ? ", pinned" : "")}) is deleted from this PC"
            : $"Its {plan.Count} safety backups from deletions ({Humanize.Bytes(plan.Sum(b => b.SizeBytes))}{(pinned > 0 ? $", {pinned} of them pinned" : "")}) are deleted from this PC";
        var offsite = _session.Settings.Offsite.Enabled
            ? " Copies already sent off-site stay there until you remove them on the Off-site page."
            : "";
        if (!_session.Dialogs.Confirm($"Remove {item.Name} for good?",
                $"{what}, and {item.Name} can't be brought back from here afterwards.{offsite}",
                "Remove for good", destructive: true))
            return;
        await _session.Operation.RunAsync(
            new OperationSpec($"Removing {item.Name}'s safety backup", $"Couldn't remove {item.Name}'s safety backup") { MessagesOnly = true },
            (progress, ct) => Task.Run(() => _session.Services.Deleted.Forget(item.Name), ct),
            count => new OperationOutcome($"Removed {item.Name}'s safety backup{(count == 1 ? "" : "s")}. It can't be brought back now."));
        await RefreshAsync();
        _session.NotifyDataChanged();
    }

    private bool CanBackUpAll() => !_session.Operation.IsRunning && Distros.Count > 0;

    [RelayCommand]
    private Task Refresh() => RefreshAsync();

    /// <summary>
    /// The one-click backup: as the distro's own options (or the Settings page) say, with no questions. A running distro that an export
    /// would stop is the one thing it asks about first, by showing the full dialog.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task BackupNowAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var settings = _session.Settings;
        var method = settings.MethodFor(item.Name);
        if (method == BackupMethod.Export && item.IsRunning)
        {
            await BackupAsync(item);
            return;
        }
        var format = FormatChoice.Preferred(FormatChoice.For(_session.Capabilities, item.Info.Version), settings.DefaultFormat).Format;
        if (method == BackupMethod.Live && format is not (BackupFormat.Tar or BackupFormat.TarGz))
            format = BackupFormat.TarGz;
        await RunBackupAsync(item, new BackupRequest { DistroName = item.Name, Format = format, Method = method });
    }

    /// <summary>The dialog with every choice: how (live or export), the format, a note, another folder, a new full backup.</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task BackupAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = new BackupDialogViewModel(item.Info, _session.Capabilities, _session.Settings, _session.Dialogs);
        if (!_session.Dialogs.Show(dialog))
            return;
        await RunBackupAsync(item, dialog.ToRequest());
    }

    private async Task RunBackupAsync(DistroItemViewModel item, BackupRequest request)
    {
        OffsiteAfterBackup? offsite = null;
        await _session.Operation.RunAsync(
            new OperationSpec($"Backing up {item.Name}", $"Couldn't back up {item.Name}"),
            async (progress, ct) =>
            {
                var result = await _session.Services.Backups.BackupAsync(request, progress, ct);
                // Not for a backup put in another folder: the copies are of the backup folder.
                if (result.Outcome == BackupOutcome.Created && request.DestinationRoot is null)
                    offsite = await _session.CopyAfterBackupAsync(progress, ct);
                return result;
            },
            result => WithOffsite(result.Warning is { } warning
                ? new OperationOutcome($"{result.Message} {warning}", MessageSeverity.Warning)
                : new OperationOutcome(result.Message), offsite));
    }

    /// <summary>The copy after a backup (v0.16.3), said with the backup's own result: a copy that failed makes it a warning.</summary>
    internal static OperationOutcome WithOffsite(OperationOutcome outcome, OffsiteAfterBackup? offsite) =>
        offsite is null ? outcome
        : new OperationOutcome($"{outcome.Message} {string.Join(" ", offsite.Lines)}",
            offsite.Problem && outcome.Severity < MessageSeverity.Warning ? MessageSeverity.Warning : outcome.Severity);

    [RelayCommand]
    private void BackupOptions(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var settings = _session.Settings;
        var dialog = new DistroOptionsDialogViewModel(item.Name, settings.OptionsFor(item.Name), settings.DefaultMethod,
            ct => ExclusionSuggestions.MeasureAsync(_session.Services.Wsl, item.Name, ct), settings.Increments, settings.Advanced);
        if (!_session.Dialogs.Show(dialog))
            return;
        var distros = new Dictionary<string, DistroOptions>(settings.Distros, StringComparer.OrdinalIgnoreCase);
        distros.Remove(item.Name);
        if (dialog.Result() is { IsEmpty: false } options)
            distros[item.Name] = options;
        try
        {
            _session.Services.Settings.Save(settings with { Distros = distros });
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            _session.Dialogs.ShowError("Couldn't save the backup options", ex);
        }
    }

    [RelayCommand(CanExecute = nameof(CanBackUpAll))]
    private Task BackupAllAsync() => BackUpAllAsync(interactive: true);

    /// <summary>
    /// Backs up every distro the exclude patterns allow. Interactive runs ask first (format, whether to stop
    /// running distros); the tray's "Back up all now" uses the defaults and skips running distros.
    /// </summary>
    public async Task BackUpAllAsync(bool interactive)
    {
        IReadOnlyList<DistroInfo> distros;
        try
        {
            // "All" means all that WSL has (v0.16.3, as 'wbm backup --all' since v0.16.1): if the app sees fewer, it says so and stops
            // rather than back up some and call it all.
            if (await Task.Run(() => _session.Services.Distros.UnseenByTheAppAsync()) is { } unseen)
            {
                _session.Dialogs.ShowMessage("Not every distro can be seen", unseen + " Nothing was backed up.", MessageSeverity.Warning);
                return;
            }
            distros = await Task.Run(() => _session.Services.Distros.ListAsync());
        }
        catch (Exception ex)
        {
            _session.Dialogs.ShowError("Couldn't list your distros", ex);
            return;
        }

        var settings = _session.Settings;
        var plan = BatchPlan.Create(distros, settings.ExcludePatterns);
        var format = FormatChoice.Preferred(FormatChoice.For(_session.Capabilities), settings.DefaultFormat).Format;
        var stopRunning = false;
        if (interactive)
        {
            var dialog = new BackupAllDialogViewModel(plan, _session.Capabilities, settings);
            if (!_session.Dialogs.Show(dialog))
                return;
            format = dialog.SelectedFormat.Format;
            stopRunning = dialog.StopRunning;
        }
        else if (plan.Included.Count == 0)
        {
            _session.Dialogs.ShowMessage("Nothing to back up", "No distro is installed, or every one is left out (the exclude patterns in Settings) or busy.", MessageSeverity.Warning);
            return;
        }

        BatchSummary = null;
        var byName = plan.Included.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        var names = plan.Included.Select(d => d.Name).ToList();
        IReadOnlyList<BatchItemResult>? finishedBeforeCancel = null;
        OffsiteAfterBackup? offsite = null;
        var result = await _session.Operation.RunAsync(
            new OperationSpec("Backing up all distros", "Back up all didn't finish"),
            async (progress, ct) =>
            {
                var index = 0;
                var counted = new CallbackProgress<OperationProgress>(p => progress.Report(p with { Message = $"{p.Message} ({index} of {names.Count})" }));
                try
                {
                    var done = await _session.Services.Backups.BackupManyAsync(names, name =>
                    {
                        index++;
                        return new BackupRequest
                        {
                            DistroName = name,
                            Format = BatchPlan.FormatFor(byName[name], format),
                            WhenRunning = stopRunning ? RunningDistroPolicy.Stop : RunningDistroPolicy.Skip,
                        };
                    }, counted, ct);
                    if (done.Any(r => r.Result?.Outcome == BackupOutcome.Created))
                        offsite = await _session.CopyAfterBackupAsync(progress, ct);
                    return done;
                }
                catch (BatchCancelledException cancelled)
                {
                    // Still show what got backed up before Cancel was pressed.
                    finishedBeforeCancel = cancelled.Completed;
                    throw;
                }
            },
            results =>
            {
                var summary = BatchSummaryViewModel.Create(results, plan.Excluded);
                return WithOffsite(new OperationOutcome(summary.Headline, summary.Severity), offsite);
            });

        if (result is { Succeeded: true, Value: { } results })
            BatchSummary = BatchSummaryViewModel.Create(results, plan.Excluded);
        else if (finishedBeforeCancel is { Count: > 0 })
            BatchSummary = BatchSummaryViewModel.Create(finishedBeforeCancel, plan.Excluded);
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task CloneAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = new CloneDialogViewModel(item.Info, _session.DistroNames(), _session.Settings.InstallRoot, _session.Dialogs);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        await _session.Operation.RunAsync(
            new OperationSpec($"Cloning {item.Name} as {request.NewName}", $"Couldn't clone {item.Name}"),
            (progress, ct) => _session.Services.Clone.CloneAsync(request, progress, ct),
            clone => new OperationOutcome($"Cloned {item.Name} as {clone.Name}."));
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task ManageAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        // Renaming edits WSL's registration and Windows Terminal's profiles itself: an advanced choice (v0.14).
        var dialog = new ManageDialogViewModel(item.Info, _session.Capabilities, _session.Dialogs, _session.Advanced ? _session.Services.Rename : null);
        if (dialog.Choices.Count == 0)
        {
            _session.Dialogs.ShowMessage("Nothing to change", $"{item.Name} is already the default distro, and this version of WSL has no other settings to change.");
            return;
        }
        if (!_session.Dialogs.Show(dialog))
            return;
        var (title, run) = dialog.ToOperation();
        await _session.Operation.RunAsync(
            new OperationSpec(title, $"Couldn't change {item.Name}"),
            (progress, ct) => run(_session.Services, _session.Environment.CreateSchedules, progress, ct),
            result => new OperationOutcome(
                (result.SafetyBackup is { } backup ? $"{result.Message} A safety backup was taken first ({backup.FileName})." : result.Message)
                    + (result.Warning is { } warning ? " " + warning : ""),
                result.Warning is null ? MessageSeverity.Success : MessageSeverity.Warning)
            { });
        await RefreshAsync();
    }

    /// <summary>v0.12: its /etc/wsl.conf as settings. Reading it starts the distro (a command runs in it).</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task EditWslConfAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var name = item.Name;
        var read = await _session.Operation.RunAsync(
            new OperationSpec($"Reading {name}'s wsl.conf", $"Couldn't read {name}'s wsl.conf") { MessagesOnly = true },
            (_, ct) => _session.Services.WslConf.ReadAsync(name, ct),
            _ => new OperationOutcome($"Read {name}'s wsl.conf.", MessageSeverity.Info));
        if (!read.Succeeded || read.Value is null)
            return;
        var dialog = new WslConfDialogViewModel(item.Info, read.Value);
        if (!_session.Dialogs.Show(dialog))
            return;
        var change = new WslConfChange(name, dialog.Changes) { Restart = dialog.RestartNow };
        await _session.Operation.RunAsync(
            new OperationSpec($"Changing {name}'s wsl.conf", $"Couldn't change {name}'s wsl.conf") { MessagesOnly = true },
            (_, ct) => _session.Services.WslConf.ChangeAsync(change, ct),
            result => new OperationOutcome(result.Message));
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenTerminal(DistroItemViewModel? item)
    {
        if (item is not null && !_session.Shell.OpenTerminal(item.Name))
            _session.Dialogs.ShowMessage("Couldn't open a terminal", $"Windows couldn't start one. You can open it yourself with: wsl -d {item.Name}", MessageSeverity.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task StartAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var started = await _session.Operation.RunAsync(
            new OperationSpec($"Starting {item.Name}", $"Couldn't start {item.Name}") { MessagesOnly = true, CallerShowsError = e => e is DistroWontStartException },
            (progress, ct) => _session.Services.Manage.StartAsync(item.Name, ct),
            result => result.Warning is { } warning ? new OperationOutcome($"{result.Message} {warning}", MessageSeverity.Warning) : new OperationOutcome(result.Message));
        await RefreshAsync();
        await OfferDiagnoseAsync(started.Error);
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task StopAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        // The list is a snapshot (a terminal opened a moment ago may have started it), so what is running is asked again, and only
        // a yes lets a running distro be stopped: the service refuses one that started after the question wasn't asked.
        bool running;
        try
        {
            running = (await _session.Services.Wsl.GetRunningAsync()).Contains(item.Name);
        }
        catch (WbmException ex)
        {
            _session.Dialogs.ShowError($"Couldn't stop {item.Name}", ex);
            return;
        }
        if (running && !_session.Dialogs.Confirm($"Stop {item.Name}?",
                $"Everything running inside {item.Name} ends (terminals, servers, editors). Other distros and WSL itself keep running.", "Stop it"))
            return;
        var agreed = running;
        await _session.Operation.RunAsync(
            new OperationSpec($"Stopping {item.Name}", $"Couldn't stop {item.Name}") { MessagesOnly = true },
            (progress, ct) => _session.Services.Manage.StopAsync(item.Name, agreed, ct),
            result => new OperationOutcome(result.Message));
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task ConvertAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = new ConvertDialogViewModel(item.Info);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        await _session.Operation.RunAsync(
            new OperationSpec($"Converting {item.Name} to WSL {request.Version}", $"Couldn't convert {item.Name}"),
            (progress, ct) => _session.Services.Manage.ConvertAsync(request, progress, ct),
            result =>
            {
                var text = result.SafetyBackup is { } backup ? $"{result.Message} A safety backup was taken first ({backup.FileName})." : result.Message;
                return new OperationOutcome(result.Warning is { } warning ? $"{text} {warning}" : text, result.Warning is null ? MessageSeverity.Success : MessageSeverity.Warning);
            });
        await RefreshAsync();
    }

    /// <summary>Update one distro's packages (v0.16), after a safety backup; one that doesn't start afterwards is offered its way back.</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task UpdateAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        if (_session.Services.Updates.Check(item.Name) is { } why)
        {
            _session.Dialogs.ShowMessage($"Update {item.Name}'s packages", why);
            return;
        }
        var dialog = new UpdateDialogViewModel([item.Info]);
        if (!_session.Dialogs.Show(dialog))
            return;
        await RunUpdatesAsync(dialog.ToRequests());
    }

    /// <summary>Update every distro that can be (not another app's, not one whose setup isn't finished), one after the other.</summary>
    [RelayCommand(CanExecute = nameof(CanRunOperation))]
    private async Task UpdateAllAsync()
    {
        // "All" means all that WSL has (v0.16.5), as for "Back up all".
        if (await Task.Run(() => _session.Services.Distros.UnseenByTheAppAsync()) is { } unseen)
        {
            _session.Dialogs.ShowMessage("Not every distro can be seen", unseen + " Nothing was updated.", MessageSeverity.Warning);
            return;
        }
        var updates = _session.Services.Updates;
        var all = Distros.Select(d => d.Info).ToList();
        var can = all.Where(d => updates.Check(d.Name) is null).ToList();
        var leftOut = all.Where(d => updates.Check(d.Name) is not null).Select(d => updates.Check(d.Name)!).ToList();
        var dialog = new UpdateDialogViewModel(can, leftOut);
        if (!_session.Dialogs.Show(dialog))
            return;
        await RunUpdatesAsync(dialog.ToRequests());
    }

    private async Task RunUpdatesAsync(IReadOnlyList<UpdateRequest> requests)
    {
        var single = requests.Count == 1;
        var done = await _session.Operation.RunAsync(
            new OperationSpec(single ? $"Updating {requests[0].Distro}'s packages" : "Updating every distro's packages",
                single ? $"Couldn't update {requests[0].Distro}" : "Couldn't update the distros"),
            async (progress, ct) =>
            {
                var results = new List<UpdateResult>();
                var failed = new List<string>();
                foreach (var request in requests)
                {
                    try
                    {
                        var result = await _session.Services.Updates.UpdateAsync(request, progress, ct);
                        results.Add(result);
                        if (result.Cancelled)
                            break;
                    }
                    catch (OperationCanceledException) when (results.Count > 0)
                    {
                        // What finished before Cancel is still said, with any way back it has.
                        failed.Add($"Cancelled before {request.Distro}.");
                        break;
                    }
                    catch (Exception ex) when (!single && ex is not OperationCanceledException)
                    {
                        failed.Add($"{request.Distro}: {ex.Message}"); // the others still go ahead
                    }
                }
                return (Results: results, Failed: failed);
            },
            r =>
            {
                var text = string.Join(" ", r.Results.Select(x => x.Message).Concat(r.Failed));
                var severity = r.Results.Any(x => !x.Starts) || r.Failed.Count > 0 ? MessageSeverity.Error
                    : r.Results.Any(x => !x.Updated) ? MessageSeverity.Warning : MessageSeverity.Success;
                return new OperationOutcome(text, severity);
            });
        await RefreshAsync();
        _session.NotifyDataChanged();
        if (!done.Succeeded || done.Value.Results is not { } results)
            return;
        foreach (var broken in results.Where(r => r.CanPutBack))
        {
            if (!_session.Dialogs.Confirm($"Put {broken.Distro} back as it was?",
                    $"{broken.Distro} {(broken.Starts ? "may be half-updated" : "doesn't start after the update")}. Its safety backup from just before ({broken.SafetyBackup!.FileName}) can replace it: " +
                    "what changed in it since then, the update included, is lost. Or keep it as it is and look at it with Diagnose (More menu).",
                    "Put it back", destructive: true))
                continue;
            await _session.Operation.RunAsync(
                new OperationSpec($"Putting {broken.Distro} back", $"Couldn't put {broken.Distro} back"),
                (progress, ct) => _session.Services.Restore.ReplaceAsync(new ReplaceRequest { Backup = broken.SafetyBackup!, TargetDistro = broken.Distro, SafetySnapshot = false }, progress, ct),
                r => r.Warning is { } warning
                    ? new OperationOutcome($"{broken.Distro} is back as it was before the update. {warning}", MessageSeverity.Warning)
                    : new OperationOutcome($"{broken.Distro} is back as it was before the update."));
            await RefreshAsync();
            _session.NotifyDataChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task DeleteAsync(DistroItemViewModel? item)
    {
        if (item is null)
            return;
        var dialog = new DeleteDialogViewModel(item.Info);
        if (!_session.Dialogs.Show(dialog))
            return;
        var request = dialog.ToRequest();
        await _session.Operation.RunAsync(
            new OperationSpec($"Deleting {item.Name}", $"Couldn't delete {item.Name}"),
            (progress, ct) => _session.Services.Manage.DeleteAsync(request, progress, ct),
            result =>
            {
                var text = result.SafetyBackup is { } backup ? $"{result.Message} A safety backup was taken first ({backup.FileName}): it is under Recently deleted, where Bring back restores it." : result.Message;
                return new OperationOutcome(result.Warning is { } warning ? $"{text} {warning}" : text, result.Warning is null ? MessageSeverity.Success : MessageSeverity.Warning);
            });
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenFolder(DistroItemViewModel? item)
    {
        if (item is not null && !_session.Shell.OpenFolder(item.Location))
            _session.Dialogs.ShowMessage("Folder not found", $"{item.Location} doesn't exist or can't be opened.", MessageSeverity.Warning);
    }

    [RelayCommand]
    private void DismissSummary() => BatchSummary = null;

    [RelayCommand]
    private void OpenInstallHelp() => _session.Shell.OpenUrl(InstallHelpUrl);
}

/// <summary>An <see cref="IProgress{T}"/> that calls straight through (no context hop), for wrapping another progress.</summary>
internal sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
