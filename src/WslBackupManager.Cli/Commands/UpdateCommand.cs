using System.CommandLine;
using System.Diagnostics;
using WslBackupManager.Core;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm update': the command-line way to what the app's Settings > App does.</summary>
internal static class UpdateCommand
{
    public static Command Create()
    {
        var apply = new Option<bool>("--apply")
        {
            Description = "Download it and put it in place of the app's exe. The app, if it's open, keeps running the old one until it's restarted.",
        };
        var feed = new Option<string?>("--feed") { Description = "Look in this web address or folder instead of the updateFeed setting.", HelpName = "url-or-folder" };
        var json = CliOptions.Json();
        var command = new Command("update", "Check the update folder for a newer version of the app, and with --apply install it.")
        {
            apply, feed, json,
        };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings();
            if (ctx.Demo is not null)
                throw new WbmException("Demo mode doesn't update anything.");
            var app = ctx.AppExe
                ?? throw new WbmException($"This wbm.exe doesn't belong to a copy of the app, so there's nothing to update. Update {PortableApp.AppExeName} instead.");
            var source = ctx.Get(feed) ?? Updater.FeedFor(settings)
                ?? throw new WbmException("There's no update folder. Set one with 'wbm settings set updateFeed <url-or-folder>', or pass --feed.");

            var updater = new Updater(app, source);
            var found = await updater.CheckAsync(WbmInfo.Version, ctx.Cancellation);
            var installed = false;
            if (found is not null && ctx.Get(apply))
            {
                ctx.Info($"Downloading version {found.Version}...");
                await updater.DownloadAsync(found, null, ctx.Cancellation);
                updater.Swap();
                installed = true;
                // The new version brings its own wbm command up to date (this one may be it, so it's renamed out of the way).
                if (!string.Equals(Environment.ProcessPath, app, StringComparison.OrdinalIgnoreCase))
                    await RefreshCommandAsync(app);
            }

            if (ctx.Get(json))
            {
                ctx.WriteJson(new { Version = WbmInfo.Version, App = app, Feed = source, Available = found?.Version, found?.SizeBytes, Installed = installed });
                return ExitCodes.Success;
            }
            if (found is null)
                ctx.WriteLine($"You have the latest version ({WbmInfo.Version}).");
            else if (installed)
                ctx.WriteLine($"Version {found.Version} is in place: {app}. An open app window keeps the old version until it's restarted.");
            else
                ctx.WriteLine($"Version {found.Version} is available ({Format.Bytes(found.SizeBytes)}). Run 'wbm update --apply' to install it.");
            return ExitCodes.Success;
        });
    }

    private static async Task RefreshCommandAsync(string app)
    {
        using var process = Process.Start(new ProcessStartInfo(app, ["setup", "refresh"]) { UseShellExecute = false, CreateNoWindow = true });
        if (process is not null)
            await process.WaitForExitAsync();
    }
}

/// <summary>'wbm setup': where this copy shows up on the PC. The same switches as the app's Settings > App.</summary>
internal static class SetupCommand
{
    public static Command Create()
    {
        var command = new Command("setup", "Show or change the Start menu shortcut and the wbm command for this copy of the app.")
        {
            Switch("shortcut", "The Start menu shortcut, starting this copy of the app.", (integration, on) => integration.SetShortcut(on)),
            Switch("command", "The wbm command in new terminals (written out from the app, and put on your PATH).", SetCommand),
            Refresh(),
        };
        return command.Handle(ctx =>
        {
            if (ctx.Demo is not null)
            {
                ctx.WriteLine("Demo mode: nothing is set up on the PC.");
                return ExitCodes.Success;
            }
            if (ctx.AppExe is not { } app)
            {
                ctx.WriteLine("This wbm.exe doesn't belong to a copy of the app.");
                return ExitCodes.Success;
            }
            var integration = new Integration(app);
            ctx.WriteLine($"App:      {app}");
            ctx.WriteLine($"Shortcut: {(integration.HasShortcut ? "on" : integration.OtherShortcutTarget is { } other ? $"starts another copy ({other})" : "off")}");
            ctx.WriteLine($"Command:  {(integration.HasCommand ? (integration.CommandIsOurs ? $"on ({PortableApp.CommandPath})" : "belongs to another copy") : "off")}");
            ctx.WriteLine($"Data:     {ctx.DataFolder.Describe()}");
            return ExitCodes.Success;
        });
    }

    private static Command Switch(string name, string description, Action<Integration, bool> set)
    {
        var state = new Argument<string>("on|off") { Description = "on or off" };
        state.AcceptOnlyFromAmong("on", "off");
        var command = new Command(name, description) { state };
        return command.Handle(ctx =>
        {
            if (ctx.Demo is not null)
                throw new WbmException("Demo mode doesn't change anything on the PC.");
            var app = ctx.AppExe ?? throw new WbmException("This wbm.exe doesn't belong to a copy of the app.");
            var on = ctx.Get(state) == "on";
            set(new Integration(app), on);
            ctx.WriteLine($"{char.ToUpperInvariant(name[0])}{name[1..]} {(on ? "on" : "off")}.");
            return ExitCodes.Success;
        });
    }

    private static void SetCommand(Integration integration, bool on)
    {
        if (!on)
        {
            integration.RemoveCommand();
            return;
        }
        using var wbm = PortableApp.OpenConsoleCopy(integration.AppExe)
            ?? throw new WbmException("A development build can't make the wbm command (it isn't one file). Builds made with release.ps1 can.");
        integration.InstallCommand(wbm);
    }

    private static Command Refresh()
    {
        var command = new Command("refresh", "Bring the wbm command up to this version of the app (done after updates).") { Hidden = true };
        return command.Handle(ctx =>
        {
            if (ctx.Demo is null && ctx.AppExe is { } app)
            {
                using var wbm = PortableApp.OpenConsoleCopy(app);
                new Integration(app).RefreshCommand(wbm, WbmInfo.Version);
            }
            return ExitCodes.Success;
        });
    }

}
