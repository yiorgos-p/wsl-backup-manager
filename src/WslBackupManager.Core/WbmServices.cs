using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core;

/// <summary>Composition root shared by the GUI and the CLI.</summary>
public sealed class WbmServices
{
    public required IWslClient Wsl { get; init; }
    public required IDistroRegistry Registry { get; init; }
    public required SettingsStore Settings { get; init; }
    public required ActivityLog Activity { get; init; }
    public required DistroService Distros { get; init; }
    public required BackupService Backups { get; init; }
    public required VerifyService Verifier { get; init; }
    public required RestoreService Restore { get; init; }
    public required CloneService Clone { get; init; }
    public required DistroManageService Manage { get; init; }
    public required InstallService Install { get; init; }
    public required PackageUpdateService Updates { get; init; }
    public required DeletedDistros Deleted { get; init; }
    public required WslHostService Host { get; init; }
    public required BackupBrowser Browser { get; init; }
    public required PruneService Prune { get; init; }
    public required IWslcClient Wslc { get; init; }
    public required ContainerBackupService Containers { get; init; }
    public required OffsiteService Offsite { get; init; }
    public required Portable.BundleService Bundles { get; init; }
    public required RestoreTestService RestoreTests { get; init; }
    public required BackupKeys Encryption { get; init; }
    public required Attention.AttentionService Attention { get; init; }
    public required RenameService Rename { get; init; }
    public required WslConfService WslConf { get; init; }
    public required RescueService Rescue { get; init; }

    public BackupCatalog Catalog => new(Settings.Current.BackupRoot);

    /// <summary>The real system, with the data folder in effect. Throws <see cref="DataFolderMissingException"/> if a chosen one isn't there.</summary>
    public static WbmServices CreateDefault()
    {
        var data = AppPaths.Data;
        data.RequireAvailable();
        var services = Create(new WslClient(new ProcessRunner()), new WindowsDistroRegistry(),
            new SettingsStore(data.SettingsFile), new ActivityLog(data.HistoryFile), TimeProvider.System,
            new WslcClient(new ProcessRunner()), new WindowsCredentialStore(), WslPolicyState.Read);
        // Only the real system tidies the real Start menu (tests and demo mode never touch it).
        services.Manage.StartMenuProgramsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Programs) is { Length: > 0 } programs ? programs : null;
        services.Bundles.WslConfigPath = Path.Combine(AppPaths.UserProfile, ".wslconfig");
        services.Rename.StartMenuProgramsFolder = services.Manage.StartMenuProgramsFolder;
        services.Rename.TouchWindowsFiles = true;
        return services;
    }

    /// <param name="wslc">
    /// Required on purpose: a quiet default once left a real-data launch with an empty fake container list.
    /// Pass <c>new WslcClient(...)</c> for the real system or a <see cref="FakeWslc"/> for tests and demo mode.
    /// </param>
    /// <param name="secrets">
    /// Required on purpose, like <paramref name="wslc"/>: a quiet in-memory default would let a real launch "keep" an encryption key
    /// or a password that is gone when the program ends. Pass a <see cref="WindowsCredentialStore"/> for the real system, a <see cref="MemorySecretStore"/> for tests and demo mode.
    /// </param>
    /// <param name="readPolicy">The machine's WSL policy, checked before containers are used; pass <see cref="WslPolicyState.Read"/> for the real system.</param>
    public static WbmServices Create(IWslClient wsl, IDistroRegistry registry, SettingsStore settings, ActivityLog activity, TimeProvider time,
        IWslcClient wslc, ISecretStore secrets, Func<WslPolicyState>? readPolicy = null, Func<OffsiteSettings, IOffsiteStore>? openOffsite = null)
    {
        Func<AppSettings> current = () => settings.Current;
        var keys = new BackupKeys(secrets, settings, activity, time);
        var indexer = new ArchiveIndexer(() => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.FilePath))!, "index"), time) { Keys = keys };
        var backups = new BackupService(wsl, registry, current, activity, time, indexer, keys);
        var verifier = new VerifyService(activity, time, keys);
        var offsite = new OffsiteService(current, secrets, openOffsite, activity, time);
        var restore = new RestoreService(wsl, registry, backups, verifier, current, activity, time, keys);
        var distros = new DistroService(wsl, registry);
        var manage = new DistroManageService(wsl, registry, backups, activity, time);
        var containers = new ContainerBackupService(wslc, current, activity, time, readPolicy, keys);
        var browser = new BackupBrowser(wsl, registry, indexer, activity, time);
        var wslConf = new WslConfService(wsl, registry, activity, time);
        var bundles = new Portable.BundleService(registry, distros, manage, restore, containers, wslc, offsite, settings, secrets, activity, time);
        return new WbmServices
        {
            Wsl = wsl,
            Registry = registry,
            Settings = settings,
            Activity = activity,
            Distros = distros,
            Backups = backups,
            Verifier = verifier,
            Restore = restore,
            Clone = new CloneService(wsl, registry, current, activity, time),
            Manage = manage,
            Install = new InstallService(wsl, registry, current, activity, time),
            Updates = new PackageUpdateService(wsl, registry, manage, activity, time),
            Deleted = new DeletedDistros(registry, current, restore, activity, time, wsl),
            Host = new WslHostService(wsl, registry, activity, time),
            Browser = browser,
            Prune = new PruneService(current, activity, time),
            Wslc = wslc,
            Containers = containers,
            Offsite = offsite,
            Bundles = bundles,
            RestoreTests = new RestoreTestService(wsl, registry, restore, offsite, current, activity, time),
            Encryption = keys,
            Rename = new RenameService(wsl, registry, settings, activity, time),
            WslConf = wslConf,
            Rescue = new RescueService(wsl, registry, manage, wslConf, browser, current, activity, time),
            Attention = new Attention.AttentionService(wsl, registry, current, keys,
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.FilePath))!, "distro-facts.json"), time),
        };
    }
}
