using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

/// <summary>One distro card. Updated in place on refresh so the list doesn't flicker or lose focus.</summary>
public sealed class DistroItemViewModel : ObservableObject
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);
    private readonly TimeProvider _time;

    public DistroItemViewModel(DistroInfo info, BackupEntry? lastBackup, TimeProvider time)
    {
        _time = time;
        Info = info;
        LastBackup = lastBackup;
    }

    public DistroInfo Info { get; private set; }
    public BackupEntry? LastBackup { get; private set; }

    public string Name => Info.Name;
    public string Initials => Name.Length <= 2 ? Name : char.ToUpperInvariant(Name[0]) + Name.Substring(1, 1).ToLowerInvariant();
    public bool IsRunning => Info.IsRunning;
    public bool IsReady => Info.Registration.IsReady;
    public string StateText => Info.StateText;
    public string VersionText => $"WSL {Info.Version}";
    public bool IsDefault => Info.IsDefault;
    public bool IsStoreInstalled => Info.Registration.IsStoreInstalled;
    public string? PackageName => Info.Registration.PackageFamilyName;
    public string Location => Info.Registration.BasePath;

    /// <summary>"Debian 13": what WSL recorded about the distro; null when it recorded nothing.</summary>
    public string? OsText => Info.Registration.OsDescription;

    /// <summary>Installed but never opened: its own first-run setup (most distros ask for a user) still has to run, in a terminal.</summary>
    public bool SetupPending => Info.Registration.SetupPending;

    /// <summary>The app that manages this distro (Docker Desktop, say), or null.</summary>
    public string? ManagedBy => ToolOwnedDistros.OwnerOf(Name);

    public bool IsManagedByAnotherApp => ManagedBy is not null;

    public string DiskText => Info.DiskBytes is { } bytes ? Humanize.Bytes(bytes)
        : Info.Version < 2 ? "No virtual disk (WSL 1)"
        : "Unknown";

    public string LastBackupText => LastBackup is null ? "Never backed up" : Humanize.Ago(LastBackup.CreatedUtc, _time.GetUtcNow());
    public string? LastBackupDetail => LastBackup is null ? null : $"{Humanize.LocalTime(LastBackup.CreatedUtc)} · {LastBackup.FileName}";
    public bool BackupIsStale => LastBackup is null || _time.GetUtcNow() - LastBackup.CreatedUtc > StaleAfter;

    /// <param name="updateBackup">False keeps the current last backup (the periodic refresh doesn't rescan backups).</param>
    public void Update(DistroInfo info, BackupEntry? lastBackup, bool updateBackup)
    {
        Info = info;
        if (updateBackup)
            LastBackup = lastBackup;
        // Everything here is derived from Info/LastBackup, so tell bindings to re-read the lot.
        OnPropertyChanged(string.Empty);
    }
}
