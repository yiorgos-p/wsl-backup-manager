using System.Globalization;
using WslBackupManager.App.Services;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App;

/// <summary>Builds the demo sandbox: five fake distros, a few containers and images, plus a history of backups so every page has something to show.</summary>
internal static class DemoData
{
    public const string RunningDistro = "Ubuntu-24.04";

    public static async Task<AppEnvironment> CreateEnvironmentAsync(TimeSpan? operationDelay = null)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var sandbox = Path.Combine(Path.GetTempPath(), "WslBackupManager-demo", $"{stamp}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(sandbox);

        var fake = FakeWsl.CreateDemo(sandbox);
        // "Find space-wasters" in the demo finds a cache and some downloaded packages.
        fake.OnRunInDistro = (_, script) =>
            script == ExclusionSuggestions.MeasureScript() ? new ProcessResult(0, "524288\t/home/*/.cache\n180224\t/var/cache/apt/archives/*.deb\n2048\t/tmp/*\n", "")
            // A restored demo distro starts and answers.
            : script == RestoreTestService.CheckScript ? new ProcessResult(0, "wbm-restore-test-ok\nDemo Linux 1.0\n", "")
            : null;
        var wslc = FakeWslc.CreateDemo();
        var offsiteStore = new MemoryOffsiteStore();
        var settings = new SettingsStore(Path.Combine(sandbox, "settings.json"));
        // The defaults point at the user's real backup and install folders; the demo must never write there.
        settings.Save(new AppSettings
        {
            BackupRoot = Path.Combine(sandbox, "Backups"),
            InstallRoot = Path.Combine(sandbox, "Installed"),
        });
        var activity = new ActivityLog(Path.Combine(sandbox, "history.jsonl"));

        await SeedAsync(fake, wslc, settings.Current, activity);
        if (operationDelay is { } delay)
        {
            fake.OperationDelay = delay;
            wslc.OperationDelay = delay;
        }

        var secrets = new MemorySecretStore();
        return new AppEnvironment
        {
            // The off-site destination is in memory: the demo never touches a real share or server.
            Services = WbmServices.Create(fake, fake, settings, activity, TimeProvider.System, wslc, secrets, openOffsite: _ => offsiteStore),
            Secrets = secrets,
            IsDemo = true,
            SandboxDirectory = sandbox,
            Fake = fake,
            FakeWslc = wslc,
            ErrorLogPath = Path.Combine(sandbox, "gui-errors.log"),
            Host = new DemoPortableHost(),
            Data = new DataFolder(new MemoryDataFolderChoice(), sandbox, sandbox, overrideDirectory: null),
        };
    }

    private sealed record Seed(string Distro, TimeSpan Age, BackupFormat Format, BackupKind Kind = BackupKind.Manual, bool Pinned = false, string? Notes = null);

    private static async Task SeedAsync(FakeWsl fake, FakeWslc wslc, AppSettings settings, ActivityLog activity)
    {
        var (delay, padding) = (fake.OperationDelay, fake.ArchivePaddingBytes);
        fake.OperationDelay = TimeSpan.Zero;
        fake.ArchivePaddingBytes = 384 * 1024;
        try
        {
            Seed[] seeds =
            [
                new("Debian", TimeSpan.FromDays(70), BackupFormat.TarGz, Notes: "Before upgrading to trixie"),
                new("Debian", TimeSpan.FromDays(45), BackupFormat.TarGz),
                new("AlmaLinux-10", TimeSpan.FromDays(20), BackupFormat.TarGz),
                new(RunningDistro, TimeSpan.FromDays(12), BackupFormat.Vhd, BackupKind.Safety,
                    Notes: "Automatic safety snapshot before restoring Ubuntu-24.04_20261015-091200.tar.gz"),
                new("Debian", TimeSpan.FromDays(10), BackupFormat.TarGz),
                new("AlmaLinux-10", TimeSpan.FromDays(6), BackupFormat.Vhd, Notes: "Disk image before the kernel update"),
                new("Debian", TimeSpan.FromDays(3), BackupFormat.TarGz, Pinned: true, Notes: "Known-good dev setup"),
                new(RunningDistro, TimeSpan.FromDays(3), BackupFormat.TarGz, BackupKind.Scheduled),
                new("Debian", TimeSpan.FromHours(29), BackupFormat.TarGz),
                new("Debian", TimeSpan.FromHours(28), BackupFormat.TarGz),
                new("Debian", TimeSpan.FromHours(26), BackupFormat.TarGz),
                new(RunningDistro, TimeSpan.FromHours(7), BackupFormat.TarXz, BackupKind.Scheduled),
                new("Debian", TimeSpan.FromHours(5), BackupFormat.TarGz),
            ];

            var catalog = new BackupCatalog(settings.BackupRoot);
            var now = DateTimeOffset.Now;
            var history = new List<ActivityRecord>
            {
                new(now.AddHours(-30).ToUniversalTime(), "backup", RunningDistro, false, new DistroRunningException(RunningDistro).Message),
            };
            foreach (var seed in seeds)
            {
                var created = now - seed.Age;
                var path = catalog.CreateTargetPath(seed.Distro, seed.Format, created.LocalDateTime,
                    seed.Kind == BackupKind.Safety ? "pre-restore" : null);
                if (seed.Format == BackupFormat.Vhd)
                {
                    // Like real WSL, the fake VM holds a disk once its distro has run, and a held disk can't be copied;
                    // stop everything and let the VM shut down first, the way BackupService does.
                    fake.SetRunning(RunningDistro, false);
                    await fake.WaitForVmToStopAsync(TimeSpan.Zero);
                }
                await fake.ExportAsync(seed.Distro, path, seed.Format);
                var distro = fake.Get(seed.Distro);
                var size = new FileInfo(path).Length;
                BackupCatalog.WriteMetadata(path, new BackupMetadata
                {
                    ToolVersion = WbmInfo.Version,
                    DistroName = seed.Distro,
                    CreatedUtc = created.ToUniversalTime(),
                    Format = seed.Format,
                    Kind = seed.Kind,
                    WslVersion = distro.Version,
                    DefaultUid = distro.DefaultUid,
                    Flavor = distro.Flavor,
                    OsVersion = distro.OsVersion,
                    SourceBasePath = distro.BasePath,
                    SizeBytes = size,
                    Sha256 = await Hashing.Sha256Async(path),
                    Notes = seed.Notes,
                    Pinned = seed.Pinned,
                    LastVerifiedUtc = seed.Age > TimeSpan.FromDays(5) ? created.ToUniversalTime().AddMinutes(3) : null,
                    LastVerifyOk = seed.Age > TimeSpan.FromDays(5) ? true : null,
                });
                File.SetLastWriteTimeUtc(path, created.UtcDateTime);
                history.Add(new ActivityRecord(created.ToUniversalTime(), "backup", seed.Distro, true,
                    $"Backed up {seed.Distro} ({Core.Format.Bytes(size)}).", path));
            }
            await SeedContainersAsync(wslc, settings, now, history);
            // The log is append-only and read back in file order, so write it oldest first.
            foreach (var record in history.OrderBy(r => r.TimestampUtc))
                activity.Append(record);

            // A hand-copied export with no sidecar, the way a simple script would name it.
            var handCopied = Path.Combine(catalog.Root, $"Debian-{now.AddDays(-58):yyyy-MM-dd}.tar");
            await fake.ExportAsync("Debian", handCopied, BackupFormat.Tar);
            File.SetLastWriteTimeUtc(handCopied, now.AddDays(-58).UtcDateTime);

            // And one whose sidecar got mangled, so the "metadata couldn't be read" flag has something to show.
            var damaged = catalog.CreateTargetPath("AlmaLinux-10", BackupFormat.TarGz, now.AddDays(-33).LocalDateTime);
            await fake.ExportAsync("AlmaLinux-10", damaged, BackupFormat.TarGz);
            File.WriteAllText(BackupCatalog.MetadataPathFor(damaged), "{ \"distroName\": \"AlmaLinux-10\", ");
            File.SetLastWriteTimeUtc(damaged, now.AddDays(-33).UtcDateTime);
        }
        finally
        {
            fake.OperationDelay = delay;
            fake.ArchivePaddingBytes = padding;
            // Exporting stops a distro, just like real WSL; put the demo's running one back.
            fake.SetRunning(RunningDistro, true);
        }
    }

    private sealed record ContainerSeed(ContainerBackupKind Kind, string Source, TimeSpan Age, bool Pinned = false, bool Verified = false, string? Notes = null);

    /// <summary>
    /// Container and image backups made by the real <see cref="ContainerBackupService"/> against the fake wslc, with
    /// the clock wound back so they get past timestamps in their names and sidecars, like the distro seeds above.
    /// </summary>
    private static async Task SeedContainersAsync(FakeWslc wslc, AppSettings settings, DateTimeOffset now, List<ActivityRecord> history)
    {
        var delay = wslc.OperationDelay;
        wslc.OperationDelay = TimeSpan.Zero;
        try
        {
            ContainerSeed[] seeds =
            [
                new(ContainerBackupKind.Container, "db", TimeSpan.FromDays(9), Verified: true, Notes: "Before the schema migration"),
                new(ContainerBackupKind.Image, "postgres:17", TimeSpan.FromDays(9), Verified: true),
                new(ContainerBackupKind.Container, "api", TimeSpan.FromDays(2), Pinned: true, Notes: "Release 1.4.2, known good"),
                new(ContainerBackupKind.Image, "myapp/api:1.4.2", TimeSpan.FromDays(2)),
                new(ContainerBackupKind.Volume, "pgdata", TimeSpan.FromDays(9), Verified: true, Notes: "Before the schema migration"),
                new(ContainerBackupKind.Volume, "uploads", TimeSpan.FromDays(2)),
            ];

            // A backup of a running container is refused unless stopping it was allowed; the Activity page shows that too.
            try
            {
                await ContainerServiceAt(wslc, settings, now.AddDays(-2).AddMinutes(-5))
                    .BackupAsync(new ContainerBackupRequest { Kind = ContainerBackupKind.Container, Source = "api" });
            }
            catch (WbmException refused)
            {
                history.Add(new ActivityRecord(now.AddDays(-2).AddMinutes(-5).ToUniversalTime(), "container-backup", "api", false, refused.Message));
            }

            foreach (var seed in seeds)
            {
                var created = now - seed.Age;
                var service = ContainerServiceAt(wslc, settings, created);
                var result = await service.BackupAsync(new ContainerBackupRequest
                {
                    Kind = seed.Kind,
                    Source = seed.Source,
                    Notes = seed.Notes,
                    WhenRunning = RunningDistroPolicy.Stop,
                });
                var entry = result.Entry!;
                if (seed.Pinned)
                    entry = ContainerCatalog.UpdateMetadata(entry, m => m with { Pinned = true });
                File.SetLastWriteTimeUtc(entry.FilePath, created.UtcDateTime);
                var operation = ContainerBackupService.BackupOperation(seed.Kind);
                history.Add(new ActivityRecord(created.ToUniversalTime(), operation, seed.Source, true, result.Message, entry.FilePath));
                if (seed.Verified)
                {
                    var verified = await service.VerifyAsync(entry, deep: true);
                    history.Add(new ActivityRecord(created.AddMinutes(3).ToUniversalTime(), ViewModels.ContainersViewModel.VerifyOperation,
                        seed.Source, verified.Ok, verified.Summary, entry.FilePath));
                }
            }

            // A hand-copied export with no sidecar: listed, but without saved settings it can only come back as an image.
            var catalog = new ContainerCatalog(settings.BackupRoot);
            var handCopied = Path.Combine(catalog.FolderFor(ContainerBackupKind.Container), "scratchpad", "scratchpad-export.tar");
            await wslc.ExportContainerAsync("scratchpad", handCopied);
            File.SetLastWriteTimeUtc(handCopied, now.AddDays(-16).UtcDateTime);
        }
        finally
        {
            wslc.OperationDelay = delay;
        }
    }

    private static ContainerBackupService ContainerServiceAt(FakeWslc wslc, AppSettings settings, DateTimeOffset time) =>
        new(wslc, () => settings, activity: null, time: new FixedTime(time));

    /// <summary>A clock stuck at one moment, for backdating seeded backups.</summary>
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}
