using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm distro-options': how one distro is backed up. The same as the app's Backup settings dialog.</summary>
internal static class DistroOptionsCommand
{
    public static Command Create()
    {
        var name = new Argument<string>("distro") { Description = "The distro." };
        var method = new Option<string?>("--method") { Description = "export (wsl --export), live (tar inside it, while it runs) or default (the defaultMethod setting).", HelpName = "method" };
        method.AcceptOnlyFromAmong("export", "live", "default");
        var increments = new Option<string?>("--increments") { Description = "on, off, or default (the increments setting): make this distro's live backups incremental. " + IncrementHelp.Incremental, HelpName = "on|off|default" };
        increments.AcceptOnlyFromAmong("on", "off", "default");
        var newFull = new Option<string?>("--new-full") { Description = "When a new full backup starts: backups:N, days:N, monthly or never. This distro then has its own incremental options (use --increments default to follow the Settings again). " + IncrementHelp.NewFull, HelpName = "rule" };
        var exclude = new Option<string[]>("--exclude")
        {
            Description = "Leave this path or wildcard out of live backups, as inside the distro (e.g. /home/*/.cache). Repeat for more.",
            HelpName = "path",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var include = new Option<string[]>("--include") { Description = "Stop leaving this one out.", HelpName = "path", Arity = ArgumentArity.ZeroOrMore };
        var pre = new Option<string?>("--pre") { Description = "A shell command run inside the distro, as root, before each backup; if it fails, the backup doesn't happen. Empty removes it.", HelpName = "command" };
        var post = new Option<string?>("--post") { Description = "A shell command run inside the distro, as root, after each backup, whether it worked or not. Empty removes it.", HelpName = "command" };
        var timeout = new Option<int?>("--timeout") { Description = "How long each command may run, in seconds (default 600).", HelpName = "seconds" };
        var suggest = new Option<bool>("--suggest") { Description = "Measure the usual space-wasters inside the distro (caches, downloaded packages...) to choose exclusions from. Starts the distro." };
        var reset = new Option<bool>("--reset") { Description = "Remove all of this distro's options." };
        var json = CliOptions.Json();
        var command = new Command("distro-options", "Show or change how a distro is backed up: export or live, exclusions, and commands run inside it before and after.")
        {
            name, method, increments, newFull, exclude, include, pre, post, timeout, suggest, reset, json,
        };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings();
            var distro = ctx.Services.Registry.Find(ctx.Get(name))?.Name ?? ctx.Get(name);
            var options = settings.OptionsFor(distro);
            var changed = false;
            if (ctx.Get(reset))
            {
                options = new DistroOptions();
                changed = true;
            }
            if (ctx.Get(method) is { } m)
            {
                options = options with { Method = m == "default" ? null : m == "live" ? BackupMethod.Live : BackupMethod.Export };
                changed = true;
            }
            if (ctx.Get(increments) is { } inc)
            {
                options = inc == "default" ? options with { Increments = null } : options with { Increments = (options.Increments ?? settings.Increments) with { Enabled = inc == "on" } };
                changed = true;
            }
            if (ctx.Get(newFull) is { } rule)
            {
                var basis = options.Increments ?? settings.Increments;
                options = options with { Increments = IncrementOptions.ParseRule(basis, rule, out var ruleError) ?? throw new UsageException(ruleError!) };
                changed = true;
            }
            var adds = (ctx.Get(exclude) ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            var removes = (ctx.Get(include) ?? []).Select(p => p.Trim()).ToHashSet(StringComparer.Ordinal);
            if (adds.Count > 0 || removes.Count > 0)
            {
                options = options with { Exclude = options.Exclude.Where(p => !removes.Contains(p)).Concat(adds).Distinct(StringComparer.Ordinal).ToList() };
                changed = true;
            }
            if (ctx.Get(pre) is { } preCommand)
            {
                options = options with { PreCommand = string.IsNullOrWhiteSpace(preCommand) ? null : preCommand };
                changed = true;
            }
            if (ctx.Get(post) is { } postCommand)
            {
                options = options with { PostCommand = string.IsNullOrWhiteSpace(postCommand) ? null : postCommand };
                changed = true;
            }
            if (ctx.Get(timeout) is { } seconds)
            {
                options = options with { CommandTimeoutSeconds = seconds };
                changed = true;
            }
            if (changed)
            {
                if (options.Validate() is { } error)
                    throw new UsageException(error);
                if (ctx.Services.Registry.Find(distro) is null)
                    ctx.Warn($"There's no distro named '{distro}' right now; the options are kept for when there is.");
                var distros = new Dictionary<string, DistroOptions>(settings.Distros, StringComparer.OrdinalIgnoreCase);
                distros.Remove(distro);
                if (!options.IsEmpty)
                    distros[distro] = options;
                ctx.Services.Settings.Save(settings with { Distros = distros });
                await ctx.RefreshConfigCopyAsync();
            }

            var effective = options.Method ?? settings.DefaultMethod;
            if (ctx.Get(json) && !ctx.Get(suggest))
            {
                ctx.WriteJson(new { Distro = distro, Method = effective, MethodFromDefault = options.Method is null, options.Exclude, options.PreCommand, options.PostCommand, options.CommandTimeoutSeconds, Increments = settings.IncrementsFor(distro), IncrementsFromDefault = options.Increments is null });
                return ExitCodes.Success;
            }
            if (!ctx.Get(json))
            {
                ctx.WriteLine($"{distro}{(changed ? " (saved)" : "")}");
                ctx.WriteLine($"  Method:   {(effective == BackupMethod.Live ? "live (tar inside it, while it runs)" : "export (wsl --export; stops it if running)")}{(options.Method is null ? ", the default" : "")}");
                ctx.WriteLine($"  Increments: {settings.IncrementsFor(distro).Describe()}{(options.Increments is null ? ", the default" : "")}{(effective == BackupMethod.Export && settings.IncrementsFor(distro).Enabled ? " (live backups only: export backups are always full)" : "")}");
                ctx.WriteLine($"  Exclude:  {(options.Exclude.Count == 0 ? "nothing" : string.Join(", ", options.Exclude))}{(options.Exclude.Count > 0 && effective == BackupMethod.Export ? " (live backups only)" : "")}");
                ctx.WriteLine($"  Before:   {options.PreCommand ?? "nothing"}");
                ctx.WriteLine($"  After:    {options.PostCommand ?? "nothing"}");
                ctx.WriteLine($"  Time limit for each: {Format.Duration(TimeSpan.FromSeconds(options.CommandTimeoutSeconds))}");
            }

            if (ctx.Get(suggest))
            {
                var found = await ExclusionSuggestions.MeasureAsync(ctx.Services.Wsl, distro, ctx.Cancellation);
                if (ctx.Get(json))
                {
                    ctx.WriteJson(found.Select(f => new { f.Pattern, f.Why, f.Bytes, Excluded = options.Exclude.Contains(f.Pattern) }));
                    return ExitCodes.Success;
                }
                ctx.WriteLine();
                if (found.Count == 0)
                {
                    ctx.WriteLine("None of the usual space-wasters are there.");
                    return ExitCodes.Success;
                }
                var table = new TextTable("SIZE", "PATH", "WHAT", "EXCLUDED").AlignRight(0);
                foreach (var f in found)
                    table.Add(Format.Bytes(f.Bytes), f.Pattern, f.Why, options.Exclude.Contains(f.Pattern) ? "yes" : "");
                table.Write(ctx.Out);
                ctx.WriteLine();
                ctx.WriteLine($"Leave one out with: wbm distro-options \"{distro}\" --exclude <path>");
            }
            return ExitCodes.Success;
        });
    }
}
