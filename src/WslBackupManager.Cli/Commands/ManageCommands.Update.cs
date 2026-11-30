using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm distro update': a distro's packages, with its own package manager, after a safety backup (v0.16).</summary>
internal static partial class ManageCommands
{
    private static Command Update()
    {
        var distros = new Argument<string[]>("distro") { Arity = ArgumentArity.ZeroOrMore, Description = "The distros to update (or --all)." };
        var all = new Option<bool>("--all") { Description = "Every distro that can be updated here (not another app's, not one whose setup isn't finished)." };
        var stop = new Option<bool>("--stop-if-running") { Description = "Stop a running distro for its safety backup (an export). Only that distro is stopped." };
        var noBackup = NoSafetyBackup();
        var json = CliOptions.Json();
        var command = new Command("update", "Update a distro's packages with its own package manager (apt, dnf, zypper, pacman, apk). A safety backup is taken first; afterwards the distro has to start, and if it doesn't, its safety backup can put it back ('wbm replace').")
        {
            distros, all, stop, noBackup, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var named = ctx.Get(distros) ?? [];
            if (ctx.Get(all) == named.Length > 0)
                throw new UsageException("Name the distros to update, or give --all (not both).");
            var updates = ctx.Services.Updates;
            List<string> targets;
            List<(string Name, string Why)> skipped = [];
            if (ctx.Get(all))
            {
                // "All" means all that WSL has (v0.16.5, as 'wbm backup --all' since v0.16.1): if the app sees fewer, it stops rather
                // than update some and call it all.
                if (await ctx.Services.Distros.UnseenByTheAppAsync(ctx.Cancellation) is { } unseen)
                    throw new WbmException(unseen + " Nothing was updated.");
                targets = [];
                foreach (var d in ctx.Services.Registry.GetAll().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (updates.Check(d.Name) is { } why)
                        skipped.Add((d.Name, why));
                    else
                        targets.Add(d.Name);
                }
            }
            else
            {
                targets = [.. named];
                foreach (var name in targets)
                {
                    if (updates.Check(name) is { } why)
                        throw new UsageException(why);
                }
            }

            var results = new List<UpdateResult>();
            var failed = new List<(string Name, string Why)>();
            var asJson = ctx.Get(json);
            // Each one is said as it finishes, so a Ctrl+C or a failure later never hides an earlier one's way back.
            void Say(UpdateResult r)
            {
                if (asJson)
                    return;
                ctx.WriteLine(r.Message);
                if (!r.Updated || !r.Starts)
                    ctx.WriteLine("  " + r.Output.Replace("\n", "\n  ", StringComparison.Ordinal));
                if (r.CanPutBack)
                    ctx.WriteLine($"  Put it back as it was: wbm replace \"{r.SafetyBackup!.FilePath}\" --distro {r.Distro} --yes");
            }
            var cancelled = false;
            foreach (var name in targets)
            {
                try
                {
                    UpdateResult result;
                    using (var progress = ctx.StartProgress())
                        result = await updates.UpdateAsync(new UpdateRequest { Distro = name, SafetyBackup = !ctx.Get(noBackup), StopIfRunning = ctx.Get(stop) }, progress, ctx.Cancellation);
                    results.Add(result);
                    Say(result);
                    if (result.Cancelled)
                    {
                        cancelled = true;
                        break;
                    }
                }
                catch (OperationCanceledException) when (results.Count > 0)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (targets.Count > 1 && ex is not OperationCanceledException)
                {
                    failed.Add((name, ex.Message)); // the others still go ahead
                    if (!asJson)
                        ctx.WriteLine($"{name}: {ex.Message}");
                }
            }

            if (asJson)
            {
                ctx.WriteJson(new
                {
                    Updated = results.Select(r => new { r.Distro, r.Manager, r.Updated, r.Starts, r.Message, SafetyBackup = r.SafetyBackup?.FilePath }),
                    Failed = failed.Select(f => new { Distro = f.Name, Message = f.Why }),
                    Skipped = skipped.Select(s => new { Distro = s.Name, Message = s.Why }),
                });
            }
            else
            {
                foreach (var (name, why) in skipped)
                    ctx.WriteLine($"Skipped {name}: {why}");
                if (cancelled)
                    ctx.WriteLine("Cancelled: the distros after it weren't updated.");
            }
            if (cancelled)
                return ExitCodes.Failure;
            var bad = results.Count(r => !r.Succeeded) + failed.Count;
            return bad == 0 ? ExitCodes.Success : bad == targets.Count ? ExitCodes.Failure : ExitCodes.Partial;
        });
    }
}
