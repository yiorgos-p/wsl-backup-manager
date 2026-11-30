using System.CommandLine;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm distro …': what <c>wsl --manage</c> does, with the safety nets: default distro and user, move, resize, compact; and start, stop, delete, convert.</summary>
internal static partial class ManageCommands
{
    public static Command Create() => new("distro", "Manage a distro: install one, start or stop it, diagnose and fix one that won't start, make it the default, set its user, move its disk, resize it, compact it, convert it between WSL 1 and 2, update its packages, rename it, change its wsl.conf, delete it and bring it back.")
    {
        Online(), Install(), Start(), Stop_(), Diagnose(), Fix(), Default(), DefaultUser(), Move(), Resize(), Compact(), Convert(), Update(), Rename(), WslConf(), Delete(), Deleted(), Undelete(), Forget(),
    };

    private static Command Start()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to start." };
        var command = new Command("start", "Start a distro (it stays up until WSL stops it after a while, or until you stop it).") { distro };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            try
            {
                var started = await ctx.Services.Manage.StartAsync(ctx.Get(distro), ctx.Cancellation);
                ctx.WriteLine(started.Message);
                if (started.Warning is { } warning)
                    ctx.Warn(warning);
            }
            catch (Core.DistroWontStartException e)
            {
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine($"  wbm distro diagnose {Quote(e.DistroName)}");
                return ExitCodes.Failure;
            }
            return ExitCodes.Success;
        });
    }

    private static Command Stop_()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to stop." };
        var command = new Command("stop", "Stop one distro (wsl --terminate). Everything running in it ends; other distros and WSL itself keep running.") { distro };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ctx.WriteLine((await ctx.Services.Manage.StopAsync(ctx.Get(distro), ct: ctx.Cancellation)).Message);
            return ExitCodes.Success;
        });
    }

    private static Command Convert()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to convert." };
        var version = new Argument<int>("version") { Description = "1 or 2." };
        var stop = Stop();
        var noBackup = NoSafetyBackup();
        var command = new Command("convert", "Convert a distro between WSL 1 and WSL 2 (it can take several minutes). A safety backup is taken first.") { distro, version, stop, noBackup };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ManageResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Manage.ConvertAsync(new ConvertRequest
                {
                    Distro = ctx.Get(distro), Version = ctx.Get(version), StopIfRunning = ctx.Get(stop), SafetyBackup = !ctx.Get(noBackup),
                }, progress, ctx.Cancellation);
            return Report(ctx, result);
        });
    }

    private static Command Delete()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to delete." };
        var stop = Stop();
        var noBackup = NoSafetyBackup();
        var yes = new Option<bool>("--yes") { Description = "Really delete it (without this nothing is done)." };
        var force = new Option<bool>("--even-if-managed") { Description = "Delete it even though another app (Docker Desktop, Podman, Rancher Desktop) manages it; that app then breaks until it makes a new one." };
        var command = new Command("delete", "Delete a distro and its disk (wsl --unregister). A safety backup is taken first, and kept: 'wbm distro undelete' brings it back. Earlier backups are never touched.") { distro, stop, noBackup, yes, force };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            if (!ctx.Get(yes))
                throw new UsageException($"Nothing was deleted. This removes {ctx.Get(distro)} and everything in it" +
                                         $"{(ctx.Get(noBackup) ? ", with no safety backup" : ", after a safety backup")}. Add --yes to go ahead.");
            ManageResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Manage.DeleteAsync(new DeleteRequest
                {
                    Distro = ctx.Get(distro), StopIfRunning = ctx.Get(stop), SafetyBackup = !ctx.Get(noBackup), EvenIfToolOwned = ctx.Get(force),
                }, progress, ctx.Cancellation);
            return Report(ctx, result);
        });
    }

    private static Option<bool> Stop() => new("--stop-if-running") { Description = "Stop the distro if it's running (its disk can't be changed while it runs). Only this distro is stopped." };

    private static Option<bool> NoSafetyBackup() => new("--no-safety-backup") { Description = "Skip the safety backup normally taken first." };

    private static Command Default()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to make the default one (what 'wsl' opens)." };
        var command = new Command("default", "Make a distro the default one.") { distro };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var result = await ctx.Services.Manage.SetDefaultAsync(ctx.Get(distro), ctx.Cancellation);
            ctx.WriteLine(result.Message);
            return ExitCodes.Success;
        });
    }

    private static Command DefaultUser()
    {
        var distro = new Argument<string>("distro") { Description = "The distro." };
        var user = new Argument<string>("user") { Description = "The user it should open as (it has to exist in the distro)." };
        var command = new Command("default-user", "Choose the user a distro opens as.") { distro, user };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var result = await ctx.Services.Manage.SetDefaultUserAsync(ctx.Get(distro), ctx.Get(user), ctx.Cancellation);
            ctx.WriteLine(result.Message);
            return ExitCodes.Success;
        });
    }

    private static Command Move()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to move." };
        var folder = new Argument<string>("folder") { Description = "The new, empty folder for its disk (ext4.vhdx)." };
        var stop = Stop();
        var noBackup = NoSafetyBackup();
        var command = new Command("move", "Move a distro's disk to another folder or drive. A safety backup is taken first.") { distro, folder, stop, noBackup };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ManageResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Manage.MoveAsync(new MoveRequest
                {
                    Distro = ctx.Get(distro), Folder = ctx.Get(folder), StopIfRunning = ctx.Get(stop), SafetyBackup = !ctx.Get(noBackup),
                }, progress, ctx.Cancellation);
            return Report(ctx, result);
        });
    }

    private static Command Resize()
    {
        var distro = new Argument<string>("distro") { Description = "The distro whose disk to resize." };
        var size = new Argument<string>("size") { Description = "The size the disk may grow to, such as 40GB, 512GB or 1TB. Making it smaller works only down to what the files need." };
        var stop = Stop();
        var noBackup = NoSafetyBackup();
        var command = new Command("resize", "Change how large a distro's disk may grow. A safety backup is taken first.") { distro, size, stop, noBackup };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ManageResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Manage.ResizeAsync(new ResizeRequest
                {
                    Distro = ctx.Get(distro), Size = ctx.Get(size), StopIfRunning = ctx.Get(stop), SafetyBackup = !ctx.Get(noBackup),
                }, progress, ctx.Cancellation);
            return Report(ctx, result);
        });
    }

    private static Command Compact()
    {
        var distro = new Argument<string>("distro") { Description = "The distro whose disk to compact." };
        var stop = Stop();
        var command = new Command("compact", "Give a distro's unused space back to Windows (shrinks its disk file).") { distro, stop };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ManageResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Manage.CompactAsync(new ManageRequest { Distro = ctx.Get(distro), StopIfRunning = ctx.Get(stop) }, progress, ctx.Cancellation);
            return Report(ctx, result);
        });
    }

    private static int Report(CliContext ctx, ManageResult result)
    {
        ctx.WriteLine(result.Message);
        if (result.SafetyBackup is { } backup)
            ctx.WriteLine($"  Safety backup: {backup.FilePath} (kept; remove it when you're happy)");
        if (result.Warning is { } warning)
            ctx.Warn(warning);
        return ExitCodes.Success;
    }
}
