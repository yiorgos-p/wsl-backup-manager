using CommunityToolkit.Mvvm.ComponentModel;

namespace WslBackupManager.App.ViewModels.Dialogs;

public sealed partial class NotesDialogViewModel : DialogViewModel
{
    public NotesDialogViewModel(string fileName, string? notes)
    {
        FileName = fileName;
        Notes = notes ?? "";
        Initialized();
    }

    public string FileName { get; }
    public override string Title => "Edit notes";
    public override string PrimaryButtonText => "Save";

    [ObservableProperty]
    public partial string Notes { get; set; }

    /// <summary>Blank notes are stored as none.</summary>
    public string? Result => string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim();
}
