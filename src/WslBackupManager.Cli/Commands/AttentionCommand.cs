using System.CommandLine;
using WslBackupManager.Core.Attention;

namespace WslBackupManager.Cli.Commands;

/// <summary><c>wbm attention</c>: what is worth doing about the distros and their backups.</summary>
internal static class AttentionCommand
{
    public static Command Create()
    {
        var json = CliOptions.Json();
        var fixFolder = new Option<bool>("--keep-folder-private") { Description = "Keep the backup folder to you (you, SYSTEM and Administrators only), when others can read it." };
        var command = new Command("attention", "What needs attention: distros not backed up lately, releases out of support, disks to compact, backups others can read, and more. Exit code 1 when something does.")
        {
            json, fixFolder,
        };
        return command.Handle(async ctx =>
        {
            var attention = ctx.Services.Attention;
            attention.SignedOutSchedules = async ct => (await ctx.Schedules.ListAsync(ct)).Where(s => s.Schedule?.RunWhenLoggedOff == true).Select(s => s.Name).ToList();
            if (ctx.Get(fixFolder))
            {
                attention.KeepBackupFolderPrivate();
                ctx.Info($"The backup folder ({ctx.LoadSettings().BackupRoot}) is kept to you now.");
            }
            var items = await attention.CheckAsync(ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(items.Select(i => new { kind = i.Kind.ToString(), distro = i.Distro, title = i.Title, detail = i.Detail }));
                return items.Count == 0 ? ExitCodes.Success : ExitCodes.Failure;
            }
            if (items.Count == 0)
            {
                ctx.WriteLine("Nothing needs attention.");
                return ExitCodes.Success;
            }
            foreach (var item in items)
            {
                ctx.WriteLine("* " + item.Title);
                ctx.WriteLine("  " + item.Detail);
                var hint = item.Kind switch
                {
                    AttentionKind.NotBackedUp => $"  wbm backup {Quote(item.Distro!)}",
                    AttentionKind.DiskMuchBigger => $"  wbm distro compact {Quote(item.Distro!)}",
                    AttentionKind.BackupFolderReadable => "  wbm attention --keep-folder-private",
                    AttentionKind.BackupFolderUnprotected => "  wbm encryption on",
                    AttentionKind.EncryptionLocked => "  wbm encryption unlock",
                    AttentionKind.DiskMissing => $"  wbm distro diagnose {Quote(item.Distro!)}",
                    _ => null,
                };
                if (hint is not null)
                    ctx.WriteLine(hint);
            }
            return ExitCodes.Failure;
        });
    }

    private static string Quote(string name) => name.Contains(' ', StringComparison.Ordinal) ? $"\"{name}\"" : name;
}
