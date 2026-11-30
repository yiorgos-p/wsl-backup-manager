using System.CommandLine;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

internal static class RestoreTestCommand
{
    public static Command Create()
    {
        var distros = new Argument<string[]>("distro") { Arity = ArgumentArity.ZeroOrMore, Description = "Distros whose newest backup to test." };
        var all = new Option<bool>("--all") { Description = "Test every distro that has a backup (except those matching the excludePatterns setting)." };
        var offsite = new Option<bool>("--offsite") { Description = "Test the off-site copy instead of the one on this PC: it is downloaded, decrypted and checked, then restored." };
        var scheduled = new Option<bool>("--scheduled") { Description = "Scheduled tasks pass this." };
        var schedule = CliOptions.Schedule();
        var json = CliOptions.Json();
        var command = new Command("restore-test",
            "Prove that backups can be restored: the newest backup of each distro is imported into a throwaway distro (wbm-restoretest-<time>), " +
            "which must start and answer a command, and is then removed. Nothing of yours is touched. Needs room for a copy of each distro.")
        {
            distros, all, offsite, scheduled, schedule, json,
        };
        return command.Handle(async ctx =>
        {
            var named = (ctx.Get(distros) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ctx.Get(all) == named.Length > 0)
                throw new UsageException(named.Length > 0 ? "Name distros or use --all, not both." : "Name the distros to test, or use --all.");
            ctx.LoadSettings();
            return await ctx.ReportedRunAsync(ctx.Get(schedule), async () =>
            {
                IReadOnlyList<RestoreTestResult> results;
                using (var progress = ctx.StartProgress())
                    results = await ctx.Services.RestoreTests.RunAsync(new RestoreTestRequest { Distros = named, FromOffsite = ctx.Get(offsite) }, progress, ctx.Cancellation);

                if (ctx.Get(json))
                {
                    ctx.WriteJson(results);
                }
                else
                {
                    foreach (var r in results)
                        ctx.WriteLine($"{(r.Success ? "OK    " : "FAILED")} {r.Distro}: {r.Message} ({Core.Format.Duration(r.Duration)})");
                    if (results.Count == 0)
                        ctx.WriteLine("There was nothing to test: no distro has a backup.");
                }
                var failed = results.Count(r => !r.Success);
                var lines = results.Count == 0
                    ? new List<string> { "There was nothing to test: no distro has a backup." }
                    : [$"{results.Count - failed} of {results.Count} restore tests passed.", .. results.Select(r => $"{(r.Success ? "OK" : "FAILED")} {r.Distro}: {r.Message}")];
                var code = results.Count == 0 ? ExitCodes.Failure : ExitCodes.ForBatch(results.Count - failed, failed, 0);
                return new RunOutcome(code, failed == 0 && results.Count > 0, lines);
            });
        });
    }
}
