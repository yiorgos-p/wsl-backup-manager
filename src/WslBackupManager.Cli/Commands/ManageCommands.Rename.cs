using System.CommandLine;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>v0.12: 'wbm distro rename' and 'wbm distro wsl-conf'.</summary>
internal static partial class ManageCommands
{
    private static Command Rename()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to rename." };
        var name = new Argument<string>("new-name") { Description = "Its new name (letters, digits, '.', '_' and '-')." };
        var stop = new Option<bool>("--stop-if-running") { Description = "Stop the distro if it's running (it is renamed while stopped). Only this distro is stopped." };
        var command = new Command("rename", "Give a distro another name. Its files stay as they are; its backups, options, schedules, Start-menu shortcut and Windows Terminal profile follow the new name.")
        {
            distro, name, stop,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var result = await ctx.Services.Rename.RenameAsync(new RenameRequest
            {
                Distro = ctx.Get(distro), NewName = ctx.Get(name), StopIfRunning = ctx.Get(stop),
            }, ctx.Schedules, ctx.Cancellation);
            ctx.WriteLine(result.Message);
            if (result.Warning is { } warning)
                ctx.Warn(warning);
            return ExitCodes.Success;
        });
    }

    private static Command WslConf()
    {
        var distro = new Argument<string>("distro") { Description = "The distro." };
        var set = new Option<string[]>("--set")
        {
            Description = "Set a setting: section.key=value, such as boot.systemd=true or network.hostname=work. Repeat for more.",
            HelpName = "setting=value", Arity = ArgumentArity.ZeroOrMore,
        };
        var unset = new Option<string[]>("--unset") { Description = "Remove a setting (WSL's default applies again), such as user.default. Repeat for more.", HelpName = "setting", Arity = ArgumentArity.ZeroOrMore };
        var restart = new Option<bool>("--restart") { Description = "Stop the distro after the change, so its next start uses it (everything running in it ends)." };
        var file = new Option<bool>("--file") { Description = "Show the whole file." };
        var known = string.Join(", ", Core.Wsl.WslConf.Fields.Select(f => f.Id));
        var command = new Command("wsl-conf",
            $"Show or change a distro's /etc/wsl.conf (it applies from the distro's next start). The old file is kept beside it. Settings: {known}. Others in the file are left as they are.")
        {
            distro, set, unset, restart, file,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ctx.Get(set) ?? [])
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                    throw new UsageException($"'{pair}' isn't setting=value (such as boot.systemd=true).");
                values[pair[..eq].Trim()] = pair[(eq + 1)..];
            }
            foreach (var id in ctx.Get(unset) ?? [])
                values[id.Trim()] = null;

            if (values.Count > 0)
            {
                var result = await ctx.Services.WslConf.ChangeAsync(new WslConfChange(ctx.Get(distro), values) { Restart = ctx.Get(restart) }, ctx.Cancellation);
                ctx.WriteLine(result.Message);
                return ExitCodes.Success;
            }
            if (ctx.Get(restart))
                throw new UsageException("--restart goes with --set or --unset.");

            var conf = await ctx.Services.WslConf.ReadAsync(ctx.Get(distro), ctx.Cancellation);
            if (ctx.Get(file))
            {
                ctx.WriteLine(conf.Text.Length == 0 ? $"{ctx.Get(distro)} has no /etc/wsl.conf." : conf.Text.TrimEnd('\n'));
                return ExitCodes.Success;
            }
            var width = Core.Wsl.WslConf.Fields.Max(f => f.Id.Length);
            foreach (var field in Core.Wsl.WslConf.Fields)
            {
                var value = conf.Get(field);
                ctx.WriteLine($"{field.Id.PadRight(width)}  {value ?? (field.WslDefault is { } d ? $"({d}, WSL's default)" : "(not set)")}");
            }
            return ExitCodes.Success;
        });
    }
}
