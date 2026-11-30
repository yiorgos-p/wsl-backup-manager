using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>One of the ways a distro can be backed up, for the dialog's list.</summary>
public sealed record MethodChoice(BackupMethod? Method, string Label, string Description);

/// <summary>A space-waster found in the distro; ticking it adds it to the exclusions.</summary>
public sealed partial class SuggestionRow(ExclusionSuggestion suggestion, bool excluded, Action<SuggestionRow> changed) : ObservableObject
{
    public string Pattern => suggestion.Pattern;
    public string Why => suggestion.Why;
    public string SizeText => Format.Bytes(suggestion.Bytes);

    [ObservableProperty]
    public partial bool Excluded { get; set; } = excluded;

    partial void OnExcludedChanged(bool value) => changed(this);
}

/// <summary>How one distro is backed up: export or live, exclusions, and commands run inside it before and after.</summary>
public sealed partial class DistroOptionsDialogViewModel : DialogViewModel
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<ExclusionSuggestion>>>? _measure;
    private bool _syncing;

    /// <param name="measure">Finds the usual space-wasters inside the distro (starting it); null when that can't be done.</param>
    /// <param name="advanced">Show the advanced options (incremental backups, commands before and after); ones in use show anyway.</param>
    public DistroOptionsDialogViewModel(string distro, DistroOptions options, BackupMethod defaultMethod,
        Func<CancellationToken, Task<IReadOnlyList<ExclusionSuggestion>>>? measure, IncrementOptions? generalIncrements = null, bool advanced = true)
    {
        _measure = measure;
        ShowIncrements = advanced || (options.Increments ?? generalIncrements)?.Enabled == true;
        ShowCommands = advanced || !string.IsNullOrWhiteSpace(options.PreCommand) || !string.IsNullOrWhiteSpace(options.PostCommand);
        Increments = new IncrementEditor(options.Increments ?? generalIncrements ?? new IncrementOptions(), generalIncrements ?? new IncrementOptions(), followsGeneral: options.Increments is null);
        // Anything changed in the editor counts as a change here (the dialog re-checks itself when one of its own properties changes).
        Increments.Changed += () => OnPropertyChanged(nameof(IncrementsChanges));
        Distro = distro;
        Methods =
        [
            new(null, $"Same as in Settings (now: {(defaultMethod == BackupMethod.Live ? "live" : "export")})", "Follows the choice on the Settings page."),
            new(BackupMethod.Export, "Export: the distro is stopped first",
                "wsl --export. Any format, a VHDX disk image included. It stops the distro if it's running, which can interrupt work in it."),
            new(BackupMethod.Live, "Live: the distro keeps running",
                "tar runs inside the distro and the backup streams out. tar or tar.gz. What you leave out below is left out. " +
                "Files that change during the backup are as they were when read. Needs tar inside the distro."),
        ];
        SelectedMethod = Methods.First(m => m.Method == options.Method);
        Exclusions = string.Join(Environment.NewLine, options.Exclude);
        PreCommand = options.PreCommand ?? "";
        PostCommand = options.PostCommand ?? "";
        TimeoutMinutes = (options.CommandTimeoutSeconds / 60.0).ToString("0.##", CultureInfo.CurrentCulture);
        Initialized();
    }

    public string Distro { get; }
    public override string Title => $"Backup settings for {Distro}";
    public override string PrimaryButtonText => "Save";
    public override double DialogWidth => 620;

    public IReadOnlyList<MethodChoice> Methods { get; }

    /// <summary>Incremental backups for this distro: its own, or the Settings page's.</summary>
    public IncrementEditor Increments { get; }

    /// <summary>Raised when the incremental options are edited, so that the dialog checks itself again.</summary>
    public int IncrementsChanges { get; }

    public string ExportAlwaysFull => IncrementHelp.ExportAlwaysFull;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MethodIsDefault), nameof(MethodIsLive), nameof(MethodIsExport))]
    public partial MethodChoice SelectedMethod { get; set; }

    // The three choices, one radio button each (Methods holds them as default, export, live).
    public MethodChoice DefaultChoice => Methods[0];
    public MethodChoice ExportChoice => Methods[1];
    public MethodChoice LiveChoice => Methods[2];

    public bool MethodIsDefault
    {
        get => SelectedMethod.Method is null;
        set
        {
            if (value)
                SelectedMethod = DefaultChoice;
        }
    }

    public bool MethodIsLive
    {
        get => SelectedMethod.Method == BackupMethod.Live;
        set
        {
            if (value)
                SelectedMethod = LiveChoice;
        }
    }

    public bool MethodIsExport
    {
        get => SelectedMethod.Method == BackupMethod.Export;
        set
        {
            if (value)
                SelectedMethod = ExportChoice;
        }
    }

    /// <summary>One path or wildcard per line.</summary>
    [ObservableProperty]
    public partial string Exclusions { get; set; }

    [ObservableProperty]
    public partial string PreCommand { get; set; }

    /// <summary>Incremental backups are shown: the advanced options are on, or they are in use.</summary>
    public bool ShowIncrements { get; }

    /// <summary>The commands before and after are shown: the advanced options are on, or one is set.</summary>
    public bool ShowCommands { get; }

    [ObservableProperty]
    public partial string PostCommand { get; set; }

    [ObservableProperty]
    public partial string TimeoutMinutes { get; set; }

    public ObservableCollection<SuggestionRow> Suggestions { get; } = [];

    [ObservableProperty]
    public partial string? SuggestionStatus { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FindSuggestionsCommand))]
    public partial bool IsMeasuring { get; private set; }

    public bool CanMeasure => _measure is not null;

    private bool CanFindSuggestions() => _measure is not null && !IsMeasuring;

    [RelayCommand(CanExecute = nameof(CanFindSuggestions))]
    private async Task FindSuggestionsAsync()
    {
        IsMeasuring = true;
        SuggestionStatus = $"Measuring inside {Distro}…";
        try
        {
            var found = await _measure!(CancellationToken.None);
            var excluded = Lines(Exclusions).ToHashSet(StringComparer.Ordinal);
            Suggestions.Clear();
            foreach (var suggestion in found)
                Suggestions.Add(new SuggestionRow(suggestion, excluded.Contains(suggestion.Pattern), OnSuggestionChanged));
            SuggestionStatus = found.Count == 0 ? "None of the usual space-wasters are there." : "Tick the ones to leave out.";
        }
        catch (Exception ex) when (ex is WbmException or IOException or InvalidOperationException)
        {
            SuggestionStatus = $"Couldn't look inside {Distro}: {ex.Message}";
        }
        finally
        {
            IsMeasuring = false;
        }
    }

    private void OnSuggestionChanged(SuggestionRow row)
    {
        if (_syncing)
            return;
        var lines = Lines(Exclusions).ToList();
        lines.Remove(row.Pattern);
        if (row.Excluded)
            lines.Add(row.Pattern);
        Exclusions = string.Join(Environment.NewLine, lines);
    }

    partial void OnExclusionsChanged(string value)
    {
        // Typing in the box keeps the ticks in step.
        var excluded = Lines(value).ToHashSet(StringComparer.Ordinal);
        _syncing = true;
        try
        {
            foreach (var row in Suggestions)
                row.Excluded = excluded.Contains(row.Pattern);
        }
        finally
        {
            _syncing = false;
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal);

    protected override string? Validate()
    {
        if (!double.TryParse(TimeoutMinutes, NumberStyles.Float, CultureInfo.CurrentCulture, out var minutes) || double.IsNaN(minutes))
            return "Give the time limit in minutes, like 10.";
        if (Increments.Problem is { } incrementProblem)
            return incrementProblem;
        return Result().Validate();
    }

    public DistroOptions Result()
    {
        double.TryParse(TimeoutMinutes, NumberStyles.Float, CultureInfo.CurrentCulture, out var minutes);
        return new DistroOptions
        {
            Method = SelectedMethod?.Method,
            Exclude = Lines(Exclusions).ToList(),
            PreCommand = string.IsNullOrWhiteSpace(PreCommand) ? null : PreCommand.Trim(),
            PostCommand = string.IsNullOrWhiteSpace(PostCommand) ? null : PostCommand.Trim(),
            CommandTimeoutSeconds = (int)Math.Round(minutes * 60),
            Increments = Increments.Result(),
        };
    }
}
