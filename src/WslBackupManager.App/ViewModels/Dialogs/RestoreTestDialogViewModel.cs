using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed partial class RestoreTestChoice(string name, bool isChecked, Action changed) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;

    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>Which distros' newest backups to restore into a throwaway distro, and whether to test the off-site copy.</summary>
public sealed partial class RestoreTestDialogViewModel : DialogViewModel
{
    public RestoreTestDialogViewModel(IReadOnlyList<string> distros, bool offsiteReady, bool fromOffsite)
    {
        Choices = new ObservableCollection<RestoreTestChoice>(distros.Select(d => new RestoreTestChoice(d, true, () => Revalidate())));
        OffsiteReady = offsiteReady;
        FromOffsite = offsiteReady && fromOffsite;
        Initialized();
    }

    public override string Title => "Test a restore";
    public override string PrimaryButtonText => "Run the test";
    public override double DialogWidth => 560;

    public ObservableCollection<RestoreTestChoice> Choices { get; }

    /// <summary>Off-site copies are set up, so the second copy can be tested too.</summary>
    public bool OffsiteReady { get; }

    [ObservableProperty]
    public partial bool FromOffsite { get; set; }

    public string Explanation => "Each chosen distro's newest backup is restored into a throwaway distro, which has to start and answer a command, and is then removed. "
        + "Your distros aren't touched. It needs room for a copy of each one and takes about as long as a restore.";

    public IReadOnlyList<string> Chosen => Choices.Where(c => c.IsChecked).Select(c => c.Name).ToList();

    protected override string? Validate() => Choices.Any(c => c.IsChecked) ? null : "Choose at least one distro.";
}
