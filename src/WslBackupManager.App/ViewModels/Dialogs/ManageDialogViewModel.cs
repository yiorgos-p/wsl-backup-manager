using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

public enum ManageAction
{
    MakeDefault,
    DefaultUser,
    Move,
    Resize,
    Compact,
    Rename,
}

public sealed record ManageChoice(ManageAction Action, string Label, string Description);

/// <summary>One dialog for what <c>wsl --manage</c> can do to a distro: the choice, then only the fields that choice needs.</summary>
public sealed partial class ManageDialogViewModel : DialogViewModel
{
    private readonly IDialogService _dialogs;

    private readonly RenameService? _rename;

    public ManageDialogViewModel(DistroInfo distro, WslCapabilities capabilities, IDialogService dialogs, RenameService? rename = null)
    {
        Distro = distro;
        _dialogs = dialogs;
        _rename = rename;
        var choices = new List<ManageChoice>();
        if (!distro.IsDefault)
            choices.Add(new(ManageAction.MakeDefault, "Make it the default distro", "The distro that 'wsl' and new terminals open."));
        if (capabilities.ManageSetDefaultUser)
            choices.Add(new(ManageAction.DefaultUser, "Choose the user it opens as", "The user has to exist in the distro already."));
        if (distro.Version >= 2)
        {
            if (capabilities.ManageMove)
                choices.Add(new(ManageAction.Move, "Move its disk to another folder or drive", "Frees space on this drive. The distro is stopped for a moment."));
            if (capabilities.ManageResize)
                choices.Add(new(ManageAction.Resize, "Change how large its disk may grow", "Enlarge it if it's running out of room; shrinking works only down to what its files need."));
            if (capabilities.ManageCompact)
                choices.Add(new(ManageAction.Compact, "Compact its disk", "Gives unused space back to Windows; the disk file gets smaller."));
        }
        if (rename is not null)
        {
            // Offered even when it can't be done (a Store or Docker distro), with the reason, so nobody wonders where it went.
            var why = rename.CanRename(distro.Name);
            choices.Add(new(ManageAction.Rename, "Rename it", why ?? "Its files stay as they are; its backups, options, schedules, Start-menu shortcut and Terminal profile follow the new name."));
            RenameBlocked = why;
        }
        Choices = choices;
        NewName = distro.Name;
        SelectedChoice = choices.FirstOrDefault();
        Size = ReadVirtualSize() is { } virtualSize ? ExactSize(virtualSize) : "";
        Initialized();
    }

    public DistroInfo Distro { get; }
    public IReadOnlyList<ManageChoice> Choices { get; }
    public override string Title => $"Manage {Distro.Name}";
    public override bool IsDestructive => false;

    public override string PrimaryButtonText => Action switch
    {
        ManageAction.MakeDefault => "Make default",
        ManageAction.DefaultUser => "Set user",
        ManageAction.Move => "Move",
        ManageAction.Resize => "Resize",
        ManageAction.Compact => "Compact",
        ManageAction.Rename => "Rename",
        _ => "OK",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Action), nameof(PrimaryButtonText), nameof(IsDefaultUser), nameof(IsMove), nameof(IsResize), nameof(IsCompact),
        nameof(IsRename), nameof(NeedsStopped), nameof(WaitsForDisk), nameof(ShowRunningWarning), nameof(UsesSafetyBackup), nameof(Description), nameof(DiskText))]
    public partial ManageChoice? SelectedChoice { get; set; }

    public ManageAction Action => SelectedChoice?.Action ?? ManageAction.MakeDefault;
    public string Description => SelectedChoice?.Description ?? "";
    public bool IsDefaultUser => Action == ManageAction.DefaultUser;
    public bool IsMove => Action == ManageAction.Move;
    public bool IsResize => Action == ManageAction.Resize;
    public bool IsCompact => Action == ManageAction.Compact;
    public bool IsRename => Action == ManageAction.Rename && RenameBlocked is null;

    /// <summary>Why this distro can't be renamed at all (Store, another app's), or null.</summary>
    public string? RenameBlocked { get; }

    [ObservableProperty]
    public partial string NewName { get; set; }

    /// <summary>These change the disk file, so the distro (and WSL's hold on its disk) has to be let go of first.</summary>
    public bool NeedsStopped => Action is ManageAction.Move or ManageAction.Resize or ManageAction.Compact or ManageAction.Rename;
    /// <summary>The disk operations wait for WSL to let go of the disk.</summary>
    public bool WaitsForDisk => Action is ManageAction.Move or ManageAction.Resize or ManageAction.Compact;
    public bool UsesSafetyBackup => Action is ManageAction.Move or ManageAction.Resize;
    public bool IsRunning => Distro.IsRunning;
    public bool ShowRunningWarning => NeedsStopped && IsRunning;

    public string DiskText
    {
        get
        {
            var onDisk = Distro.DiskBytes is { } bytes ? $"{Humanize.Bytes(bytes)} on disk" : "size unknown";
            return ReadVirtualSize() is { } max ? $"{onDisk}, may grow to {Humanize.Bytes(max)}" : onDisk;
        }
    }

    public string Location => Distro.Registration.BasePath;

    [ObservableProperty]
    public partial string User { get; set; } = "";

    [ObservableProperty]
    public partial string Folder { get; set; } = "";

    [ObservableProperty]
    public partial string Size { get; set; }

    [ObservableProperty]
    public partial bool SafetyBackup { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRunningWarning))]
    public partial bool StopAndContinue { get; set; }

    [RelayCommand]
    private void BrowseFolder()
    {
        if (_dialogs.PickFolder($"Choose the new folder for {Distro.Name}'s disk", Folder.Length > 0 ? Folder : null) is { } picked)
            Folder = Path.Combine(picked, Distro.Name);
    }

    protected override string? Validate()
    {
        if (NeedsStopped && IsRunning && !StopAndContinue)
            return "";
        return Action switch
        {
            ManageAction.DefaultUser when User.Trim().Length == 0 => "",
            ManageAction.Move when Folder.Trim().Length == 0 => "",
            ManageAction.Resize => DistroManageService.TryParseSize(Size, out _, out _),
            ManageAction.Rename when RenameBlocked is not null => "",
            ManageAction.Rename when NewName.Trim() == Distro.Name => "",
            ManageAction.Rename => _rename?.Check(Distro.Name, NewName),
            _ => null,
        };
    }

    /// <summary>The size as typed back in gives the same size: whole GB or TB when it is, else MB (a rounded "1.0 TB" would resize the disk).</summary>
    private static string ExactSize(long bytes) =>
        bytes % (1L << 40) == 0 ? $"{bytes >> 40}TB" : bytes % (1L << 30) == 0 ? $"{bytes >> 30}GB" : $"{bytes >> 20}MB";

    private long? ReadVirtualSize() => Distro.Registration.VhdPath is { } path ? VhdxInfo.TryReadVirtualSize(path) : null;

    /// <summary>What the dialog asked for, as a title for the progress panel and the call that does it.</summary>
    public (string Title, Func<WbmServices, Func<ScheduleService>, IProgress<OperationProgress>, CancellationToken, Task<ManageResult>> Run) ToOperation()
    {
        var newName = NewName.Trim();
        var name = Distro.Name;
        var stop = StopAndContinue;
        var backup = SafetyBackup;
        var folder = Folder.Trim();
        var size = Size;
        var user = User.Trim();
        return Action switch
        {
            ManageAction.MakeDefault => ($"Making {name} the default distro", (s, _, _, ct) => s.Manage.SetDefaultAsync(name, ct)),
            ManageAction.DefaultUser => ($"Setting {name}'s user", (s, _, _, ct) => s.Manage.SetDefaultUserAsync(name, user, ct)),
            ManageAction.Move => ($"Moving {name}", (s, _, p, ct) => s.Manage.MoveAsync(new MoveRequest { Distro = name, Folder = folder, SafetyBackup = backup, StopIfRunning = stop }, p, ct)),
            ManageAction.Resize => ($"Resizing {name}'s disk", (s, _, p, ct) => s.Manage.ResizeAsync(new ResizeRequest { Distro = name, Size = size, SafetyBackup = backup, StopIfRunning = stop }, p, ct)),
            ManageAction.Rename => ($"Renaming {name} to {newName}", async (s, schedules, _, ct) =>
            {
                var renamed = await s.Rename.RenameAsync(new RenameRequest { Distro = name, NewName = newName, StopIfRunning = stop }, schedules(), ct);
                return new ManageResult(renamed.Message, Warning: renamed.Warning);
            }),
            _ => ($"Compacting {name}'s disk", (s, _, p, ct) => s.Manage.CompactAsync(new ManageRequest { Distro = name, StopIfRunning = stop }, p, ct)),
        };
    }
}
