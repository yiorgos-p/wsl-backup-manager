using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels;

/// <summary>One of the ways to say when a new full backup starts.</summary>
public sealed record RuleChoice(NewFullRule Rule, string Label, string Description);

/// <summary>
/// The incremental-backup options, edited: on the Settings page, and (with <see cref="CanFollowGeneral"/>) in a distro's backup options,
/// where they can instead follow the Settings page.
/// </summary>
public sealed partial class IncrementEditor : ObservableObject
{
    private IncrementOptions _general;
    private bool _loading;

    public IncrementEditor(IncrementOptions options, IncrementOptions? general = null, bool followsGeneral = false)
    {
        _general = general ?? options;
        CanFollowGeneral = general is not null;
        Rules =
        [
            new(NewFullRule.EveryBackups, "After this many backups", IncrementHelp.RuleBackups),
            new(NewFullRule.EveryDays, "After this many days", IncrementHelp.RuleDays),
            new(NewFullRule.Monthly, "At the first backup of each month", IncrementHelp.RuleMonthly),
            new(NewFullRule.Never, "Only when I ask for one", IncrementHelp.RuleNever),
        ];
        SelectedRule = Rules[0];
        EveryBackups = "";
        EveryDays = "";
        Set(followsGeneral ? _general : options, followsGeneral);
    }

    public bool CanFollowGeneral { get; }
    public IReadOnlyList<RuleChoice> Rules { get; }

    public string IncrementalHelp => IncrementHelp.Incremental;
    public string NewFullHelp => IncrementHelp.NewFull;

    /// <summary>Raised when anything the user can set changes.</summary>
    public event Action? Changed;

    /// <summary>Distro options only: use what the Settings page says.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    public partial bool UseGeneral { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsRule))]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBackups), nameof(ShowsDays), nameof(RuleDescription))]
    public partial RuleChoice SelectedRule { get; set; }

    [ObservableProperty]
    public partial string EveryBackups { get; set; }

    [ObservableProperty]
    public partial string EveryDays { get; set; }

    public bool IsEditable => !UseGeneral;
    public bool ShowsRule => Enabled;
    public bool ShowsBackups => SelectedRule?.Rule == NewFullRule.EveryBackups;
    public bool ShowsDays => SelectedRule?.Rule == NewFullRule.EveryDays;
    public string RuleDescription => SelectedRule is null ? "" : "A new full backup starts " + SelectedRule.Description + ".";

    /// <summary>Shows these values (loading, or when following the general ones).</summary>
    public void Set(IncrementOptions options, bool followsGeneral = false)
    {
        _loading = true;
        try
        {
            UseGeneral = followsGeneral && CanFollowGeneral;
            Enabled = options.Enabled;
            SelectedRule = Rules.First(r => r.Rule == options.NewFull);
            EveryBackups = options.EveryBackups.ToString(CultureInfo.CurrentCulture);
            EveryDays = options.EveryDays.ToString(CultureInfo.CurrentCulture);
        }
        finally
        {
            _loading = false;
        }
    }


    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading)
            return;
        if (e.PropertyName == nameof(UseGeneral) && UseGeneral)
        {
            // Following the Settings page: show what it says.
            Set(_general, followsGeneral: true);
        }
        if (e.PropertyName is nameof(UseGeneral) or nameof(Enabled) or nameof(SelectedRule) or nameof(EveryBackups) or nameof(EveryDays))
            Changed?.Invoke();
    }

    /// <summary>Why these can't be saved, or null.</summary>
    public string? Problem => UseGeneral ? null : Options() is { } options ? options.Validate() : "Give whole numbers for the new full backup rule.";

    /// <summary>The options as shown; null when a number can't be read.</summary>
    public IncrementOptions? Options()
    {
        if (!int.TryParse(EveryBackups.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var backups)
            || !int.TryParse(EveryDays.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var days))
            return null;
        return new IncrementOptions { Enabled = Enabled, NewFull = SelectedRule?.Rule ?? NewFullRule.EveryBackups, EveryBackups = backups, EveryDays = days };
    }

    /// <summary>For a distro: its own options, or null to follow the Settings page.</summary>
    public IncrementOptions? Result() => UseGeneral ? null : Options();
}
