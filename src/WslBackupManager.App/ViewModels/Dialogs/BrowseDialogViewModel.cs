using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>One row of the backup's contents: a file or folder with a tick box.</summary>
public sealed partial class BrowseItemViewModel(BrowseEntry entry, Func<string, bool> isChecked, Action<string, bool> setChecked, bool showPath) : ObservableObject
{
    public BrowseEntry Entry { get; } = entry;
    public string Name => showPath ? Entry.DisplayPath : Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;
    public string Glyph => Entry.Kind switch { BrowseKind.Directory => "\uE8B7", BrowseKind.Link or BrowseKind.HardLink => "\uE71B", BrowseKind.Special => "\uE783", _ => "\uE8A5" };
    public string SizeText => Entry.Kind == BrowseKind.File ? Humanize.Bytes(Entry.Size) : "";
    public string ModifiedText => Entry.Modified == default ? "" : Humanize.LocalTime(Entry.Modified);
    public string ModeText => Entry.ModeText;

    /// <summary>Links and devices can be listed, and put back into a distro, but not made into files on Windows.</summary>
    public string? Note => Entry.Kind switch
    {
        BrowseKind.Link => $"link to {Entry.LinkTarget}",
        BrowseKind.HardLink => $"hard link to /{Entry.LinkTarget}",
        BrowseKind.Special => "device or pipe",
        _ => null,
    };

    public void Refresh() => OnPropertyChanged(nameof(IsChecked));

    public bool IsChecked
    {
        get => isChecked(Entry.Path);
        set
        {
            if (value == IsChecked)
                return;
            setChecked(Entry.Path, value);
            OnPropertyChanged();
        }
    }
}

public enum RestoreTo
{
    Folder,
    Distro,
}

/// <summary>Look inside a backup, tick what to take, and say where it goes: a folder on this PC, or back into a distro.</summary>
public sealed partial class BrowseDialogViewModel : DialogViewModel
{
    private readonly BackupIndex _index;
    private readonly IDialogService _dialogs;
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);

    /// <param name="intoDistro">Offer putting files back into a distro (an advanced option: it writes into the distro as root).</param>
    public BrowseDialogViewModel(BackupEntry backup, BackupIndex index, IReadOnlyList<string> distros, string suggestedFolder, IDialogService dialogs, bool intoDistro = true)
    {
        CanPutBack = intoDistro;
        Backup = backup;
        _index = index;
        _dialogs = dialogs;
        Distros = distros;
        Destination = suggestedFolder;
        SelectedDistro = distros.FirstOrDefault(d => string.Equals(d, backup.DistroName, StringComparison.OrdinalIgnoreCase)) ?? distros.FirstOrDefault();
        Show("");
        Initialized();
    }

    public BackupEntry Backup { get; }
    public IReadOnlyList<string> Distros { get; }

    /// <summary>"Back into a distro" is offered (the advanced options are on).</summary>
    public bool CanPutBack { get; }
    public override string Title => $"Browse {Backup.FileName}";
    public override double DialogWidth => 780;
    public override string PrimaryButtonText => Mode == RestoreTo.Folder ? "Take out" : "Put back";
    public ObservableCollection<BrowseItemViewModel> Items { get; } = [];

    public string Summary => $"{Format.Plural(_index.Count, "item")} · {Humanize.Bytes(_index.TotalBytes)}"
        + (_index.UnsafeEntries > 0 ? $" · {Format.Plural(_index.UnsafeEntries, "entry", "entries")} with unsafe names hidden" : "");

    /// <summary>The folder being looked at, with a slash in front ("/" is the top).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoUp), nameof(FolderText))]
    public partial string CurrentFolder { get; private set; } = "";

    public string FolderText => "/" + CurrentFolder;
    public bool CanGoUp => CurrentFolder.Length > 0 || IsSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(CanGoUp), nameof(ListHeading))]
    public partial string SearchText { get; set; } = "";

    public bool IsSearching => SearchText.Trim().Length > 0;
    public string ListHeading => IsSearching ? $"Matches for '{SearchText.Trim()}'" + (Items.Count >= 500 ? " (the first 500)" : "") : FolderText;

    public bool IsEmpty => Items.Count == 0;
    public string EmptyText => IsSearching ? "Nothing matches." : "This folder is empty.";

    public int CheckedCount => _checked.Count;

    public string CheckedText
    {
        get
        {
            if (_checked.Count == 0)
                return "Tick what you want to take.";
            var chosen = _index.Select(_checked);
            var bytes = chosen.Where(e => e.Kind == BrowseKind.File).Sum(e => e.Size);
            return $"{Format.Plural(_checked.Count, "item")} ticked ({Format.Plural(chosen.Count(e => e.Kind == BrowseKind.File), "file")}, {Humanize.Bytes(bytes)})";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText), nameof(ToFolder), nameof(ToDistro), nameof(OverwriteWarning), nameof(OverwriteText))]
    public partial RestoreTo Mode { get; set; }

    public bool ToFolder
    {
        get => Mode == RestoreTo.Folder;
        set
        {
            if (value)
                Mode = RestoreTo.Folder;
        }
    }

    public bool ToDistro
    {
        get => Mode == RestoreTo.Distro;
        set
        {
            if (value)
                Mode = RestoreTo.Distro;
        }
    }
    public bool HasDistros => Distros.Count > 0;

    [ObservableProperty]
    public partial string Destination { get; set; }

    [ObservableProperty]
    public partial string? SelectedDistro { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverwriteWarning))]
    public partial bool Overwrite { get; set; }

    public string? OverwriteWarning => !Overwrite ? null : ToFolder
        ? "Files already in that folder will be replaced by the backup's versions."
        : $"Files that exist in {SelectedDistro} now will be replaced by the backup's versions. Folders are left as they are.";

    public string OverwriteText => ToFolder ? "Replace files that are already in the folder" : "Replace files that exist in the distro now";

    // ---- looking around ----

    [RelayCommand]
    private void Open(BrowseItemViewModel? item)
    {
        if (item is { IsDirectory: true })
        {
            SearchText = "";
            Show(item.Entry.Path);
        }
    }

    [RelayCommand]
    private void GoUp()
    {
        if (IsSearching)
        {
            SearchText = "";
            return;
        }
        Show(CurrentFolder.LastIndexOf('/') is var i and >= 0 ? CurrentFolder[..i] : "");
    }

    [RelayCommand]
    private void GoTop()
    {
        SearchText = "";
        Show("");
    }

    [RelayCommand]
    private void ClearTicks()
    {
        _checked.Clear();
        Refresh();
    }

    partial void OnSearchTextChanged(string value) => Show(CurrentFolder);

    private void Show(string folder)
    {
        CurrentFolder = folder;
        Items.Clear();
        var searching = IsSearching;
        foreach (var entry in searching ? _index.Search(SearchText) : _index.Children(folder))
            Items.Add(new BrowseItemViewModel(entry, p => _checked.Contains(p), SetChecked, searching));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(ListHeading));
        OnPropertyChanged(nameof(FolderText));
    }

    private void SetChecked(string path, bool value)
    {
        if (value)
            _checked.Add(path);
        else
            _checked.Remove(path);
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(CheckedText));
        Revalidate();
    }

    private void Refresh()
    {
        foreach (var item in Items)
            item.Refresh();
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(CheckedText));
        Revalidate();
    }

    [RelayCommand]
    private void BrowseDestination()
    {
        if (_dialogs.PickFolder("Choose where to put the files", Destination.Length > 0 ? Destination : null) is { } picked)
            Destination = picked;
    }

    protected override string? Validate()
    {
        if (_checked.Count == 0)
            return "";
        if (ToFolder && Destination.Trim().Length == 0)
            return "";
        if (ToFolder && !Path.IsPathFullyQualified(Destination.Trim()))
            return "Enter a full path, such as C:\\Restored.";
        if (ToDistro && SelectedDistro is null)
            return "";
        return null;
    }

    // ---- what it asks for ----

    public IReadOnlyList<string> CheckedPaths => _checked.Order(StringComparer.Ordinal).ToList();

    public ExtractRequest ToExtract() => new()
    {
        Backup = Backup,
        Paths = CheckedPaths,
        Destination = Destination.Trim(),
        Overwrite = Overwrite,
    };

    public PutBackRequest ToPutBack() => new()
    {
        Backup = Backup,
        Paths = CheckedPaths,
        Distro = SelectedDistro!,
        Overwrite = Overwrite,
    };

    /// <summary>Ticks things from outside (the self-test, and a "restore this one" shortcut).</summary>
    public void Check(params string[] paths)
    {
        foreach (var path in paths)
            _checked.Add(BackupIndex.NormalizeFolder(path));
        Refresh();
    }
}
