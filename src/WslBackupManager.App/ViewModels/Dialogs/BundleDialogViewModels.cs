using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Make a bundle: the passphrase that seals the secrets in it, if it has any.</summary>
public sealed partial class BundleCreateDialogViewModel : DialogViewModel
{
    public BundleCreateDialogViewModel(bool hasSecrets, string summary)
    {
        HasSecrets = hasSecrets;
        Summary = summary;
        Initialized();
    }

    public bool HasSecrets { get; }
    public string Summary { get; }
    public override string Title => "Make a bundle for a new PC";
    public override string PrimaryButtonText => "Make the bundle";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsksForPassphrase))]
    public partial bool LeaveSecretsOut { get; set; }

    public bool AsksForPassphrase => HasSecrets && !LeaveSecretsOut;

    [ObservableProperty]
    public partial string Passphrase { get; set; } = "";

    [ObservableProperty]
    public partial string Again { get; set; } = "";

    protected override string? Validate()
    {
        if (!AsksForPassphrase)
            return null;
        if (Passphrase.Length == 0)
            return "";
        if (Passphrase.Length < OffsiteKeyring.MinimumPassphraseLength)
            return $"Use at least {OffsiteKeyring.MinimumPassphraseLength} characters.";
        return Passphrase == Again ? null : Again.Length == 0 ? "" : "The two passphrases differ.";
    }

    /// <summary>The passphrase to seal the secrets with, or null to leave them out (or when there are none).</summary>
    public string? Result => AsksForPassphrase ? Passphrase : null;
}

public sealed partial class BundleItemChoice(BundlePlanItem plan, Action changed) : ObservableObject
{
    public BundlePlanItem Plan { get; } = plan;
    public string Name => $"{Plan.Item.Kind} {Plan.Item.Name}{(Plan.Item.IsDefault ? " (default)" : "")}";
    public string Detail => Plan.Detail;
    public bool CanRestore => Plan.CanRestore;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>Set this PC up from a bundle: what to take from it, and what to bring back.</summary>
public sealed partial class BundleImportDialogViewModel : DialogViewModel
{
    private readonly IDialogService _dialogs;
    private readonly BundleService _bundles;
    private readonly string _defaultRoot;

    public BundleImportDialogViewModel(IDialogService dialogs, BundleService bundles, string currentBackupRoot)
    {
        _dialogs = dialogs;
        _bundles = bundles;
        _defaultRoot = currentBackupRoot;
        Initialized();
    }

    public override string Title => "Set this PC up from a bundle";
    public override string PrimaryButtonText => "Set this PC up";
    public override double DialogWidth => 640;
    public override bool IsDestructive => ReplaceSettings;

    public ObservableCollection<BundleItemChoice> Items { get; } = [];
    public PcBundle? Bundle { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBundle))]
    public partial string FilePath { get; set; } = "";

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial string? LoadProblem { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    public bool HasBundle => Bundle is not null;
    public bool HasSecrets => Bundle?.HasSecrets == true;
    public bool HasSchedules => Bundle?.Config.Schedules.Count > 0;

    /// <summary>The bundle has the old PC's .wslconfig (WSL's own settings).</summary>
    public bool HasWslConfig => Bundle?.WslConfig is { Length: > 0 };

    [ObservableProperty]
    public partial bool BringWslConfig { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDestructive))]
    public partial bool ReplaceSettings { get; set; } = true;

    // What is brought back depends on where the backups are looked for, which depends on this.
    partial void OnReplaceSettingsChanged(bool value)
    {
        if (Bundle is not null)
            _ = LoadAsync();
    }

    [ObservableProperty]
    public partial bool SetUpSchedules { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsksForPassphrase))]
    public partial bool PutSecretsBack { get; set; } = true;

    public bool AsksForPassphrase => HasSecrets && PutSecretsBack;

    [ObservableProperty]
    public partial string Passphrase { get; set; } = "";

    /// <summary>Where this PC keeps backups, if not where the old PC did (empty: as in the bundle, or as it is now when settings aren't replaced).</summary>
    [ObservableProperty]
    public partial string BackupRoot { get; set; } = "";

    /// <summary>Where distros are installed on this PC, if not where the old PC had them.</summary>
    [ObservableProperty]
    public partial string InstallRoot { get; set; } = "";

    public string CheckedText => Items.Count(i => i.IsChecked) switch
    {
        0 => "Nothing will be brought back; the settings and schedules only.",
        var n => $"{Format.Plural(n, "item")} will be brought back, from the backup folder or the off-site copies.",
    };

    [RelayCommand]
    private async Task ChooseFileAsync()
    {
        if (_dialogs.PickOpenFile("Choose a bundle, or the settings copy kept with the backups", $"Bundles (*{PcBundle.FileExtension})|*{PcBundle.FileExtension}|Settings copies (*.json)|*.json|All files (*.*)|*.*") is { } file)
        {
            FilePath = file;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task ChooseBackupRootAsync()
    {
        if (_dialogs.PickFolder("Where this PC keeps its backups", BackupRoot.Length > 0 ? BackupRoot : _defaultRoot) is { } folder)
        {
            BackupRoot = folder;
            if (Bundle is not null)
                await LoadAsync();
        }
    }

    [RelayCommand]
    private void ChooseInstallRoot()
    {
        if (_dialogs.PickFolder("Where distros are installed on this PC", InstallRoot.Length > 0 ? InstallRoot : null) is { } folder)
            InstallRoot = folder;
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        LoadProblem = null;
        IsLoading = true;
        try
        {
            var bundle = PcBundleFile.Read(FilePath.Trim());
            var root = BackupRoot.Trim().Length > 0 ? Path.GetFullPath(BackupRoot.Trim()) : ReplaceSettings ? bundle.Config.Settings.BackupRoot : null;
            var plan = await Task.Run(() => _bundles.PlanAsync(bundle, root));
            Bundle = bundle;
            Items.Clear();
            foreach (var p in plan)
                Items.Add(new BundleItemChoice(p, () => { OnPropertyChanged(nameof(CheckedText)); Revalidate(); }) { IsChecked = p.CanRestore });
            Summary = $"From {bundle.PcName}, made {Humanize.LocalTime(bundle.CreatedUtc)} by version {bundle.ToolVersion}. "
                + $"{Format.Plural(bundle.Items.Count, "item")}, {Format.Plural(bundle.Config.Schedules.Count, "schedule")}"
                + (bundle.HasSecrets ? ", and secrets sealed with a passphrase." : ".");
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            Bundle = null;
            Items.Clear();
            Summary = "";
            LoadProblem = ex.Message;
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasBundle));
            OnPropertyChanged(nameof(HasSecrets));
            OnPropertyChanged(nameof(HasSchedules));
        OnPropertyChanged(nameof(HasWslConfig));
            OnPropertyChanged(nameof(AsksForPassphrase));
            OnPropertyChanged(nameof(CheckedText));
            Revalidate();
        }
    }

    protected override string? Validate()
    {
        if (Bundle is null)
            return "";
        if (AsksForPassphrase && Passphrase.Length == 0)
            return "";
        return null;
    }

    public BundleApplyOptions ToOptions() => new()
    {
        Settings = ReplaceSettings,
        Schedules = SetUpSchedules && HasSchedules,
        WslConfig = BringWslConfig && HasWslConfig,
        Secrets = PutSecretsBack,
        Passphrase = AsksForPassphrase ? Passphrase : null,
        BackupRoot = BackupRoot.Trim().Length > 0 ? BackupRoot.Trim() : null,
        InstallRoot = InstallRoot.Trim().Length > 0 ? InstallRoot.Trim() : null,
        Restore = Items.Where(i => i.IsChecked && i.CanRestore).Select(i => i.Plan.Item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase),
    };
}
