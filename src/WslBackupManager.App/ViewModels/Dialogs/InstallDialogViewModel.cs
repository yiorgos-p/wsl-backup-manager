using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Install a distro: one from WSL's online list, or a file (a .wsl package or a root file system archive). The name and folder are checked as
/// they are typed (by the same rules the install itself uses), so WSL's own cryptic refusals never come up.
/// </summary>
public sealed partial class InstallDialogViewModel : DialogViewModel
{
    private readonly InstallService _install;
    private readonly IDialogService _dialogs;
    private readonly IReadOnlyList<string> _existing;
    private readonly string _installRoot;
    private readonly IReadOnlyList<ScheduledBackup> _schedules;
    private readonly IReadOnlyList<string> _excludePatterns;
    private bool _nameTouched;
    private bool _settingName;

    /// <param name="online">WSL's list, or null when it couldn't be had (<paramref name="listProblem"/> says why); a file can still be installed then.</param>
    /// <param name="schedules">This PC's schedules (none when Task Scheduler couldn't be read): the dialog says which back the new distro up.</param>
    public InstallDialogViewModel(InstallService install, IDialogService dialogs, IReadOnlyList<OnlineDistro>? online, string? listProblem,
        IReadOnlyList<string> existingNames, string installRoot, WslCapabilities capabilities, int? defaultVersion,
        IReadOnlyList<ScheduledBackup>? schedules = null, IReadOnlyList<string>? excludePatterns = null)
    {
        _install = install;
        _schedules = schedules ?? [];
        _excludePatterns = excludePatterns ?? [];
        JoinableSchedules = ScheduleCoverage.Joinable(_schedules);
        ScheduleToJoin = JoinableSchedules.FirstOrDefault();
        _dialogs = dialogs;
        _existing = existingNames;
        _installRoot = installRoot;
        Distros = online ?? [];
        ListProblem = listProblem;
        CanChooseVersion = capabilities.InstallVersion;
        CanLimitDisk = capabilities.InstallDiskSize;
        CanInstallFile = capabilities.InstallFromFile;
        DefaultVersion = defaultVersion is 1 ? 1 : 2;
        Wsl2 = DefaultVersion == 2;
        Search = "";
        Name = "";
        DiskSize = "256GB";
        FromList = Distros.Count > 0 || !CanInstallFile;
        // The most common choice, as WSL's own default is: Ubuntu, if it is on the list.
        SelectedDistro = Distros.FirstOrDefault(d => d.Name == "Ubuntu") ?? Distros.FirstOrDefault();
        // Setting the fields above isn't the person typing a name: from here the name follows the choice until they do.
        _nameTouched = false;
        SuggestName();
        Initialized();
    }

    public override string Title => "Install a distro";
    public override string PrimaryButtonText => "Install";
    public override double DialogWidth => 640;

    public IReadOnlyList<OnlineDistro> Distros { get; }

    public string? ListProblem { get; }

    public bool HasListProblem => ListProblem is not null;

    public bool CanChooseVersion { get; }

    public bool CanLimitDisk { get; }

    public bool CanInstallFile { get; }

    /// <summary>WSL's version for new distros (wsl --set-default-version sets it).</summary>
    public int DefaultVersion { get; }

    // ---- where from ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FromFile))]
    public partial bool FromList { get; set; }

    public bool FromFile
    {
        get => !FromList;
        set
        {
            if (value)
                FromList = false;
        }
    }

    partial void OnFromListChanged(bool value) => SuggestName();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownDistros))]
    public partial string Search { get; set; }

    /// <summary>The list as the search narrows it (name or what it is).</summary>
    public IReadOnlyList<OnlineDistro> ShownDistros => string.IsNullOrWhiteSpace(Search)
        ? Distros
        : Distros.Where(d => d.Name.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

    [ObservableProperty]
    public partial OnlineDistro? SelectedDistro { get; set; }

    partial void OnSelectedDistroChanged(OnlineDistro? value) => SuggestName();

    [ObservableProperty]
    public partial string? FilePath { get; set; }

    partial void OnFilePathChanged(string? value) => SuggestName();

    [RelayCommand]
    private void BrowseFile()
    {
        if (_dialogs.PickOpenFile("Choose a distro to install", "Distro packages and archives (*.wsl, *.tar, *.tar.gz, *.tgz, *.tar.xz)|*.wsl;*.tar;*.tar.gz;*.tgz;*.tar.xz|All files (*.*)|*.*") is { } file)
        {
            FilePath = file;
            FromList = false;
        }
    }

    // ---- name and folder ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory), nameof(CoveredBy), nameof(IsCovered), nameof(CanJoinSchedule), nameof(ProtectionNote))]
    public partial string Name { get; set; }

    partial void OnNameChanged(string value)
    {
        if (!_settingName)
            _nameTouched = true;
    }

    /// <summary>Until the name is typed in, it follows what is chosen: the list's name for it, or the file's name.</summary>
    private void SuggestName()
    {
        if (_nameTouched)
            return;
        var baseName = FromList
            ? SelectedDistro?.Name
            : FilePath is { Length: > 0 } file ? SafeName(StripExtensions(Path.GetFileName(file))) : null;
        if (string.IsNullOrWhiteSpace(baseName))
            return;
        _settingName = true;
        try
        {
            Name = NewDistroName.Suggest(baseName, _existing);
        }
        finally
        {
            _settingName = false;
        }
    }

    private static string StripExtensions(string name)
    {
        foreach (var ext in InstallService.FileExtensions.OrderByDescending(e => e.Length))
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return name[..^ext.Length];
        }
        return name;
    }

    private static string SafeName(string text)
    {
        var chars = text.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length > 48 ? name[..48] : name.Length == 0 ? "distro" : name;
    }

    /// <summary>The parent folder; null for the install folder from Settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallDirectory), nameof(IsCustomLocation))]
    public partial string? Location { get; set; }

    public bool IsCustomLocation => Location is not null;

    public string InstallDirectory => Path.Combine(Location ?? _installRoot, Name.Trim());

    [RelayCommand]
    private void BrowseLocation()
    {
        if (_dialogs.PickFolder("Choose where to put the new distro", Location ?? _installRoot) is { } folder)
            Location = folder;
    }

    [RelayCommand]
    private void UseDefaultLocation() => Location = null;

    // ---- version and disk ----

    /// <summary>The version and disk options, folded away until wanted (most installs need neither).</summary>
    [ObservableProperty]
    public partial bool ShowOptions { get; set; }

    public string OptionsHeader => $"More options (WSL {(Wsl2 ? 2 : 1)}{(DiskApplies && LimitDisk ? $", disk at most {DiskSize.Trim()}" : "")})";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Wsl1), nameof(DiskApplies), nameof(OptionsHeader))]
    public partial bool Wsl2 { get; set; }

    public bool Wsl1
    {
        get => !Wsl2;
        set
        {
            if (value)
                Wsl2 = false;
        }
    }

    public string Wsl2Help => "A real Linux kernel in a lightweight virtual machine: Linux files are fast, systemd and Docker work. What most people want.";

    public string Wsl1Help => "Translates Linux calls into Windows ones: no virtual machine and quick access to Windows files, but no systemd or Docker.";

    /// <summary>A disk size only means something for WSL 2 (WSL 1 has no disk image).</summary>
    public bool DiskApplies => CanLimitDisk && Wsl2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OptionsHeader))]
    public partial bool LimitDisk { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OptionsHeader))]
    public partial string DiskSize { get; set; }

    [ObservableProperty]
    public partial bool FixedDisk { get; set; }

    public string DiskHelp => "By default a disk can grow to 1 TB and takes only the room its files use. A limit keeps it smaller; a fixed size reserves all of it now.";

    // ---- protected from day one (v0.15) ----

    /// <summary>The enabled schedules that would back the new distro up as it is: those for every distro (unless an exclusion leaves this name out).</summary>
    public IReadOnlyList<string> CoveredBy => ScheduleCoverage.Covering(_schedules, Name.Trim(), _excludePatterns);

    public bool IsCovered => CoveredBy.Count > 0;

    /// <summary>Schedules that list their distros: the new one can be added to one of them.</summary>
    public IReadOnlyList<string> JoinableSchedules { get; }

    public bool CanJoinSchedule => !IsCovered && JoinableSchedules.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProtectionNote))]
    public partial bool JoinSchedule { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProtectionNote))]
    public partial string? ScheduleToJoin { get; set; }

    /// <summary>The schedule to add the new distro to once it is installed; null for none.</summary>
    public string? ScheduleToAddTo => CanJoinSchedule && JoinSchedule ? ScheduleToJoin : null;

    public string ProtectionNote => IsCovered
        ? $"Backed up from day one: the schedule{(CoveredBy.Count == 1 ? "" : "s")} {string.Join(", ", CoveredBy)} back{(CoveredBy.Count == 1 ? "s" : "")} up every distro, this one too."
        : CanJoinSchedule
            ? JoinSchedule ? "It is added to that schedule once it is installed." : "No schedule backs it up yet."
            : "No schedule backs it up yet. Add one on the Schedules page (one for every distro covers new ones too), or back it up from its row.";

    public string AfterwardsNote => "It isn't opened. Open it once in a terminal (its row will say Finish setup) to finish its setup: most distros ask you to create your user there. Downloads are about 50 MB to 1.4 GB.";

    protected override string? Validate()
    {
        if (FromList && SelectedDistro is null)
            return Distros.Count == 0 ? "" : "Choose a distro from the list.";
        if (FromFile && string.IsNullOrWhiteSpace(FilePath))
            return "";
        return _install.Check(ToRequest());
    }

    public InstallRequest ToRequest() => new()
    {
        Distro = FromList ? SelectedDistro?.Name : null,
        FriendlyName = FromList ? SelectedDistro?.FriendlyName : null,
        FromFile = FromFile ? FilePath?.Trim() : null,
        Name = Name.Trim(),
        Location = Location is null ? null : InstallDirectory,
        Version = CanChooseVersion ? (Wsl2 ? 2 : 1) : null,
        DiskSize = DiskApplies && LimitDisk ? DiskSize.Trim() : null,
        FixedSizeDisk = DiskApplies && LimitDisk && FixedDisk,
    };
}
