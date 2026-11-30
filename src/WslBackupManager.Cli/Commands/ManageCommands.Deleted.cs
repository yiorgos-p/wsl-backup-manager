using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm distro deleted|undelete|forget': bringing deleted distros back.</summary>
internal static partial class ManageCommands
{
    private static Command Deleted()
    {
        var json = CliOptions.Json();
        var command = new Command("deleted", "List deleted distros that can be brought back (a safety backup was taken before they were deleted).") { json };
        return command.Handle(ctx =>
        {
            ctx.LoadSettings();
            var deleted = ctx.Services.Deleted.List();
            if (ctx.Get(json))
            {
                ctx.WriteJson(deleted.Select(d => new { d.Name, d.DeletedUtc, d.ReplaceCutShort, d.Folder, d.WslVersion, Os = d.OsDescription, Backup = d.Backup.FilePath, d.Backup.SizeBytes }));
                return Task.FromResult(ExitCodes.Success);
            }
            if (deleted.Count == 0)
            {
                ctx.WriteLine("Nothing deleted can be brought back.");
                return Task.FromResult(ExitCodes.Success);
            }
            var table = new TextTable("NAME", "DELETED", "WAS", "SAFETY BACKUP").AlignRight(3);
            foreach (var d in deleted)
                table.Add(d.Name + (d.ReplaceCutShort ? " (replace cut short)" : ""), Text.LocalTime(d.DeletedUtc), d.OsDescription ?? $"WSL {d.WslVersion}", Format.Bytes(d.Backup.SizeBytes));
            table.Write(ctx.Out);
            ctx.WriteLine("Bring one back with: wbm distro undelete <NAME>. The safety backups stay until you remove them (wbm distro forget <NAME>).");
            return Task.FromResult(ExitCodes.Success);
        });
    }

    private static Command Undelete()
    {
        var distro = new Argument<string>("distro") { Description = "The deleted distro to bring back." };
        var location = new Option<string?>("--location") { Description = "The folder for it (default: where it was, if that is free; else the install folder in Settings)." };
        var command = new Command("undelete", "Bring a deleted distro back from the safety backup taken before it was deleted (under the same name, with its user).") { distro, location };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            DistroRegistration restored;
            using (var progress = ctx.StartProgress())
                restored = await ctx.Services.Deleted.BringBackAsync(ctx.Get(distro), ctx.Get(location), progress, ctx.Cancellation);
            ctx.WriteLine($"{restored.Name} is back, in {restored.BasePath}. Its safety backup is kept.");
            return ExitCodes.Success;
        });
    }

    private static Command Forget()
    {
        var distro = new Argument<string>("distro") { Description = "The deleted distro whose safety backups to remove." };
        var yes = new Option<bool>("--yes") { Description = "Really remove them (without this nothing is done)." };
        var command = new Command("forget", "Remove the safety backups of a deleted distro for good: it can't be brought back afterwards.") { distro, yes };
        return command.Handle(ctx =>
        {
            ctx.LoadSettings();
            var found = ctx.Services.Deleted.Find(ctx.Get(distro)) ?? throw new UsageException($"There's no deleted distro named {ctx.Get(distro)} to forget.");
            if (ctx.Services.Deleted.CantForget(found.Name) is { } why)
                throw new WbmException(why);
            var plan = ctx.Services.Deleted.ForgetPlan(found.Name);
            if (!ctx.Get(yes))
            {
                foreach (var backup in plan)
                    ctx.WriteLine($"  {backup.FileName} ({Format.Bytes(backup.SizeBytes)}{(backup.Pinned ? ", pinned" : "")})");
                throw new UsageException($"Nothing was removed. This removes {found.Name}'s safety backups on this PC for good (listed above); copies already sent off-site stay there. Add --yes to go ahead.");
            }
            var count = ctx.Services.Deleted.Forget(found.Name);
            ctx.WriteLine($"Removed {Text.Plural(count, "safety backup")} of {found.Name}. It can't be brought back now.");
            return Task.FromResult(ExitCodes.Success);
        });
    }
}
