using System.CommandLine;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>v0.13: 'wbm distro diagnose' and 'wbm distro fix', for a distro that won't start.</summary>
internal static partial class ManageCommands
{
    private static Command Diagnose()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to look at." };
        var json = CliOptions.Json();
        var command = new Command("diagnose", "Say why a distro doesn't start (or starts badly), and what can be done. Nothing is changed: it is started to see, and stopped again " +
                                              "if it was stopped. Exit code 1 when something is wrong.") { distro, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var d = await ctx.Services.Rescue.DiagnoseAsync(ctx.Get(distro), ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    distro = d.Distro,
                    problem = d.Problem.ToString(),
                    healthy = d.IsHealthy,
                    starts = d.Starts,
                    rootGetsIn = d.RootGetsIn,
                    wslMessage = d.WslMessage,
                    summary = d.Summary,
                    findings = d.Findings.Select(f => new { level = f.Level.ToString(), title = f.Title, detail = f.Detail }),
                    fixes = d.Fixes.Select(f => new { id = f.Id, title = f.Title, detail = f.Detail, path = f.Path, recommended = f.Recommended, copiesFirst = f.ChangesTheDistro }),
                    newestBackup = d.NewestBackup?.FilePath,
                });
                return d.IsHealthy ? ExitCodes.Success : ExitCodes.Failure;
            }
            ctx.WriteLine(d.Summary);
            ctx.WriteLine();
            foreach (var f in d.Findings)
            {
                var mark = f.Level switch
                {
                    FindingLevel.Good => "ok  ",
                    FindingLevel.Note => "    ",
                    FindingLevel.Warning => "!   ",
                    _ => "X   ",
                };
                ctx.WriteLine(mark + f.Title);
                if (f.Detail is { Length: > 0 } detail)
                    ctx.WriteLine("    " + detail);
            }
            if (d.Fixes.Count > 0)
            {
                ctx.WriteLine();
                ctx.WriteLine("What can be done" + (d.Fixes.Any(f => f.Recommended) ? " (the first is the one to try):" : ":"));
                var name = Quote(d.Distro);
                foreach (var f in d.Fixes)
                {
                    ctx.WriteLine($"* {f.Title}{(f.ChangesTheDistro ? " (a copy of the disk is made first)" : "")}");
                    ctx.WriteLine("    " + f.Detail);
                    ctx.WriteLine("    " + f.Kind switch
                    {
                        RescueFixKind.RestoreBackup => $"wbm restore {Quote(d.NewestBackup?.FilePath ?? "<backup>")} --name <new-name>   (in its place: wbm replace ... --distro {name})",
                        RescueFixKind.RootTerminal => $"wsl -d {name} -u root --exec {string.Join(' ', d.RootShell ?? ["/bin/sh"])}",
                        RescueFixKind.PointAtDisk => $"wbm distro fix {name} {f.Id} --disk {Quote(f.Path ?? "<file.vhdx>")}",
                        RescueFixKind.PutBackFile => $"wbm distro fix {name} {f.Id} --path {f.Path}",
                        _ => $"wbm distro fix {name} {f.Id}",
                    });
                }
            }
            return d.IsHealthy ? ExitCodes.Success : ExitCodes.Failure;
        });
    }

    private static Command Fix()
    {
        var distro = new Argument<string>("distro") { Description = "The distro to fix." };
        var fixes = Enum.GetValues<RescueFixKind>().Where(k => new RescueFix(k, "", "").IsAutomatic).Select(RescueFix.IdOf).ToList();
        var fix = new Argument<string>("fix") { Description = $"What to do, as 'wbm distro diagnose' names it: {string.Join(", ", fixes)}." };
        var disk = new Option<string?>("--disk") { Description = "point-at-disk: the distro's disk file (a .vhdx) where it is now." };
        var path = new Option<string?>("--path") { Description = "put-back: the file to put back from the newest backup, as a path in the distro (/bin/sh)." };
        var noCopy = new Option<bool>("--no-copy") { Description = "Don't copy the disk into your backups first, as a fix that writes into the distro otherwise does (the way back if the fix goes wrong)." };
        var command = new Command("fix", "Fix what 'wbm distro diagnose' found. A fix that writes into the distro or its disk copies the disk first; afterwards the distro is " +
                                         "started to see whether it works.") { distro, fix, disk, path, noCopy };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var kind = RescueFix.Parse(ctx.Get(fix)) is { } k && new RescueFix(k, "", "").IsAutomatic
                ? k
                : throw new UsageException($"'{ctx.Get(fix)}' isn't a fix. One of: {string.Join(", ", fixes)}.");
            if (kind == RescueFixKind.PointAtDisk && ctx.Get(disk) is null)
                throw new UsageException("point-at-disk needs --disk <file.vhdx>.");
            if (kind == RescueFixKind.PutBackFile && ctx.Get(path) is null)
                throw new UsageException("put-back needs --path </path/in/the/distro>.");
            RescueResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Rescue.FixAsync(new RescueRequest
                {
                    Distro = ctx.Get(distro),
                    Fix = kind,
                    Path = kind == RescueFixKind.PointAtDisk ? ctx.Get(disk) : ctx.Get(path),
                    SafetyCopy = !ctx.Get(noCopy),
                }, progress, ctx.Cancellation);
            ctx.WriteLine(result.Message);
            if (result.SafetyCopy is { } copy)
                ctx.WriteLine($"  Copy of the disk from before: {copy.FilePath} (kept; remove it when you're happy)");
            if (result.Warning is { } warning)
                ctx.Warn(warning);
            return result.StartsNow == false ? ExitCodes.Failure : ExitCodes.Success;
        });
    }

    private static string Quote(string text) => text.Contains(' ', StringComparison.Ordinal) ? $"\"{text}\"" : text;
}
