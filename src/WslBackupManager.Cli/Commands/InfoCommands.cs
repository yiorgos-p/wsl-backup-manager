using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Fakes;
using WslBackupManager.Core.Portable;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

internal static class InfoCommands
{
    public static Command History()
    {
        var limit = new Option<int>("--limit")
        {
            Description = "How many recent entries to show.",
            DefaultValueFactory = _ => 20,
            HelpName = "n",
        };
        limit.Validators.Add(result =>
        {
            int value;
            try
            {
                value = result.GetValueOrDefault<int>();
            }
            catch (InvalidOperationException)
            {
                return; // not a number: the parser reports that itself
            }
            if (value < 1)
                result.AddError("--limit must be at least 1.");
        });
        var json = CliOptions.Json();
        var command = new Command("history", "Show recent operations, including scheduled runs and those made in the app.") { limit, json };
        return command.Handle(ctx =>
        {
            // ReadRecent is newest first; show oldest first so the latest ends up next to the prompt.
            var records = ctx.Services.Activity.ReadRecent(ctx.Get(limit)).Reverse().ToList();
            if (ctx.Get(json))
            {
                ctx.WriteJson(records);
                return ExitCodes.Success;
            }
            if (records.Count == 0)
            {
                ctx.WriteLine("No history yet.");
                return ExitCodes.Success;
            }
            var table = new TextTable("TIME", "OPERATION", "TARGET", "RESULT", "MESSAGE");
            foreach (var r in records)
                table.Add(Text.LocalTime(r.TimestampUtc), OperationName(r), r.Target, r.Success ? "ok" : "FAILED", Text.OneLine(r.Message));
            table.Write(ctx.Out);
            return ExitCodes.Success;
        });
    }

    /// <summary>
    /// Restoring either kind of container backup is logged as "container-restore"; one from an image
    /// backup loads an image, so call it that. (--json shows the record as logged.)
    /// </summary>
    private static string OperationName(ActivityRecord record) =>
        record is { Operation: "container-restore", Path: { } path } && ContainerCatalog.KindFromPath(path) == ContainerBackupKind.Image
            ? "image-restore"
            : record.Operation;

    public static Command Version()
    {
        var json = CliOptions.Json();
        var command = new Command("version", "Show the wbm version and what this PC's WSL and wslc support.") { json };
        return command.Handle(async ctx =>
        {
            var services = ctx.Services;
            var environment = await WslEnvironment.ProbeAsync(services.Wsl, services.Wslc,
                ctx.Demo is null ? null : () => WslPolicyState.None,
                ctx.Demo is null ? null : _ => FakeWslc.DemoStorage,
                cancellationToken: ctx.Cancellation);
            var formats = BackupFormatExtensions.All.Where(environment.Capabilities.Supports).Select(f => f.WslFormatName()).ToList();
            var storage = environment.WslcStorage;
            var app = ctx.AppExe;
            var updateFeed = Updater.FeedFor(ctx.LoadSettings());
            var data = ctx.DataFolder;

            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    Version = WbmInfo.Version,
                    App = new { Path = app, UpdateFeed = updateFeed, DataFolder = data.Describe(), DataFolderChosen = data.Chosen, DataFolderOverridden = data.IsOverridden },
                    WslVersion = environment.Version?.WslVersion,
                    KernelVersion = environment.Version?.KernelVersion,
                    WindowsVersion = environment.Version?.WindowsVersion,
                    WslError = environment.VersionError,
                    OlderThanSupported = environment.IsOlderThanSupported,
                    NewerThanTested = environment.Version?.IsNewerThanTested ?? false,
                    WslDisabledByPolicy = environment.Policy.WslDisabled,
                    MinimumSupportedWslVersion = WslEnvironment.MinimumSupportedVersion.ToString(),
                    ExportFormats = formats,
                    Features = environment.Capabilities.Describe().ToDictionary(f => f.Feature, f => f.Available),
                    Containers = new
                    {
                        Availability = environment.Containers.ToString(),
                        Problem = environment.ContainersProblem,
                        WslcVersion = environment.Wslc.Version,
                        CanCopyFiles = environment.Wslc.CanCopyFiles,
                        Session = environment.WslcSessionName,
                        Elevated = environment.IsElevated,
                        SettingsFile = storage?.SettingsFile,
                        StorageRoot = storage?.StorageRoot,
                        CustomStorageLocation = storage?.IsCustomLocation,
                        StorageBytes = storage?.TotalBytes,
                        Sessions = storage?.Disks.Select(d => new { d.Session, Path = d.VhdPath, d.Bytes }).ToList(),
                        RegistryAllowlist = environment.Policy.RegistryAllowlist,
                    },
                });
                return ExitCodes.Success;
            }

            ctx.WriteLine($"wbm {WbmInfo.Version} ({WbmInfo.ProductName})");
            ctx.WriteLine(app is not null
                ? $"App: {app}, updates from {updateFeed ?? "nowhere (no update folder set)"}"
                : "A wbm.exe on its own (a development build): no app to update");
            ctx.WriteLine($"Data: {data.Describe()}");
            if (environment.VersionError is { } error)
            {
                ctx.WriteLine($"WSL: unavailable ({error})");
                return ExitCodes.Success;
            }
            var info = environment.Version;
            ctx.WriteLine(info is null
                ? environment.VersionText
                : $"{environment.VersionText}, kernel {info.KernelVersion ?? "?"}, Windows {info.WindowsVersion ?? "?"}");
            if (environment.IsOlderThanSupported)
                ctx.WriteLine($"  This WSL is older than {WslEnvironment.MinimumSupportedVersion}; some features are missing. Run 'wsl --update'.");
            if (environment.NewerThanTestedNote is { } newer)
                ctx.WriteLine("  " + newer);
            if (environment.WslProblem is { } blocked)
                ctx.WriteLine($"  {blocked}");
            ctx.WriteLine("Distro features:");
            foreach (var (feature, available) in environment.Capabilities.Describe())
                ctx.WriteLine($"  [{(available ? "x" : " ")}] {feature}");

            ctx.WriteLine(environment.Wslc.Version is { } wslcVersion ? $"Containers (wslc {wslcVersion}):" : "Containers:");
            ctx.WriteLine(environment.ContainersProblem is { } problem ? $"  Unavailable: {problem}" : $"  Available, session {environment.WslcSessionName}");
            if (environment.ContainersProblem is null && environment.IsElevated)
                ctx.WriteLine("  Running as administrator: this is wslc's administrator session, not the one a normal window uses. Container schedules made from this prompt use it too.");
            if (storage is not null)
            {
                ctx.WriteLine($"  Storage: {storage.SessionsFolder}{(storage.IsCustomLocation ? " (custom location)" : "")}, "
                    + $"{Format.Bytes(storage.TotalBytes)} in {storage.Disks.Count} session{(storage.Disks.Count == 1 ? "" : "s")}");
                foreach (var disk in storage.Disks.Where(d => !d.VhdPath.StartsWith(storage.SessionsFolder, StringComparison.OrdinalIgnoreCase)))
                    ctx.WriteLine($"  Also: {disk.VhdPath} ({Format.Bytes(disk.Bytes)}), left behind when the location changed");
                ctx.WriteLine($"  Settings: {storage.SettingsFile}");
            }
            if (environment.Policy.RegistryAllowlist is { } allowlist)
                ctx.WriteLine($"  Image pulls are limited by policy to: {string.Join(", ", allowlist)}");
            return ExitCodes.Success;
        });
    }
}
