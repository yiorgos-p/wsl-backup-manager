using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

/// <summary>One row of "Recently deleted": a distro deleted after a safety backup, which Bring back restores.</summary>
public sealed class DeletedDistroItem(DeletedDistro model, DateTimeOffset now)
{
    public DeletedDistro Model { get; } = model;

    public string Name => Model.Name;

    public string DeletedText => Model.ReplaceCutShort
        ? $"Replacing it was cut short {Humanize.Ago(Model.DeletedUtc, now)}"
        : $"Deleted {Humanize.Ago(Model.DeletedUtc, now)}";

    public string Detail => string.Join(" · ", new[]
    {
        Model.OsDescription,
        $"WSL {Model.WslVersion}",
        $"safety backup {Humanize.Bytes(Model.Backup.SizeBytes)}",
    }.Where(s => !string.IsNullOrEmpty(s)));

    public string DetailToolTip => $"{Humanize.LocalTime(Model.DeletedUtc)} · {Model.Backup.FilePath}";
}
