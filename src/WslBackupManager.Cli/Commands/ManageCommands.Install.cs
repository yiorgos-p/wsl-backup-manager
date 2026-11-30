using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm distro online|install': getting distros in.</summary>
internal static partial class ManageCommands
{
    private static Command Online()
    {
        var json = CliOptions.Json();
        var command = new Command("online", "List the distros WSL can install (wsl --list --online).") { json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var distros = await ctx.Services.Install.ListOnlineAsync(ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(distros);
                return ExitCodes.Success;
            }
            var table = new TextTable("NAME", "WHAT IT IS");
            foreach (var d in distros)
                table.Add(d.Name, d.FriendlyName);
            table.Write(ctx.Out);
            ctx.WriteLine("Install one with: wbm distro install <NAME> [--name NEW-NAME] [--location FOLDER]");
            return ExitCodes.Success;
        });
    }

    private static Command Install()
    {
        var distro = new Argument<string?>("distro") { Arity = ArgumentArity.ZeroOrOne, Description = "A name from 'wbm distro online' (or use --from-file)." };
        var fromFile = new Option<string?>("--from-file") { Description = "Install from a .wsl package or a root file system archive (.tar, .tar.gz, .tar.xz) instead." };
        var name = new Option<string?>("--name") { Description = "The new distro's name (default: the name in the list; needed with --from-file)." };
        var location = new Option<string?>("--location") { Description = "The folder for its disk (default: the install folder in Settings, then the name). It must be empty or new." };
        var version = new Option<int?>("--version") { Description = "1 or 2 (default: WSL's version for new distros)." };
        var diskSize = new Option<string?>("--disk-size") { Description = "The most its disk may grow to, such as 40GB (default: WSL's)." };
        var fixedDisk = new Option<bool>("--fixed-disk") { Description = "Make the disk that size from the start (with --disk-size)." };
        var schedule = new Option<string?>("--schedule") { Description = "Add it to this distro backup schedule once it is installed (one for every distro backs it up already)." };
        var json = CliOptions.Json();
        var command = new Command("install", "Install a distro from WSL's online list or from a file. It isn't opened: open it once in a terminal to finish its setup (most distros ask you to create a user).")
        {
            distro, fromFile, name, location, version, diskSize, fixedDisk, schedule, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var listed = ctx.Get(distro);
            var file = ctx.Get(fromFile);
            if (string.IsNullOrWhiteSpace(listed) == string.IsNullOrWhiteSpace(file))
                throw new UsageException("Name a distro from 'wbm distro online', or give --from-file (not both).");
            var newName = ctx.Get(name) ?? listed ?? throw new UsageException("Give the new distro a name with --name.");
            string? friendly = null;
            if (!string.IsNullOrWhiteSpace(listed))
            {
                var offered = await ctx.Services.Install.ListOnlineAsync(ctx.Cancellation);
                var match = offered.FirstOrDefault(d => string.Equals(d.Name, listed, StringComparison.OrdinalIgnoreCase))
                    ?? throw new UsageException($"WSL doesn't offer a distro called '{listed}'. See 'wbm distro online'.");
                listed = match.Name;
                friendly = match.FriendlyName;
                newName = ctx.Get(name) ?? match.Name;
            }
            var request = new InstallRequest
            {
                Distro = listed, FriendlyName = friendly, FromFile = file, Name = newName, Location = ctx.Get(location),
                Version = ctx.Get(version), DiskSize = ctx.Get(diskSize), FixedSizeDisk = ctx.Get(fixedDisk),
            };
            if (ctx.Services.Install.Check(request) is { } problem)
                throw new UsageException(problem);
            // The schedule is looked at before anything is downloaded, so a mistyped name stops here.
            var join = ctx.Get(schedule);
            if (join is not null)
            {
                var found = await ctx.Schedules.FindAsync(join, ctx.Cancellation) ?? throw new UsageException($"There's no schedule named {join}. See 'wbm schedule list'.");
                if (found.Schedule is null)
                    throw new UsageException($"The schedule {found.Name} can't be read by this app{(found.Problem is { } why ? $": {why}" : ".")}");
                if (found.Schedule.Target != ScheduleTarget.Distros)
                    throw new UsageException($"The schedule {found.Name} doesn't back up distros.");
                if (!found.Enabled || !found.Schedule.Enabled)
                    throw new UsageException($"The schedule {found.Name} is turned off, so it wouldn't back the new distro up. Turn it on first ('wbm schedule enable {found.Name}').");
                if (found.Problem is { } broken)
                    throw new UsageException($"The schedule {found.Name} won't run as it is: {broken}");
                join = found.Name;
            }
            InstallResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Install.InstallAsync(request, progress, ctx.Cancellation);
            // Installed now: Ctrl+C doesn't apply to what follows.
            string? joinProblem = null;
            if (join is not null)
            {
                try
                {
                    await ScheduleCoverage.AddAsync(ctx.Schedules, join, result.Distro.Name, CancellationToken.None);
                }
                catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
                {
                    joinProblem = $"It couldn't be added to the schedule {join}: {ex.Message}";
                }
            }
            var covered = await SchedulesCoveringAsync(ctx, result.Distro.Name);
            if (ctx.Get(json))
            {
                ctx.WriteJson(new { result.Distro.Name, result.Distro.BasePath, result.Distro.Version, Os = result.Distro.OsDescription, result.Distro.SetupPending, CoveredBySchedules = covered, ScheduleProblem = joinProblem });
                return ExitCodes.Success;
            }
            ctx.WriteLine(result.Message);
            if (joinProblem is not null)
                ctx.WriteLine(joinProblem);
            ctx.WriteLine(covered.Count > 0
                ? $"Backed up by the schedule{(covered.Count == 1 ? "" : "s")} {string.Join(", ", covered)}."
                : $"No schedule backs it up yet: 'wbm backup {result.Distro.Name}' now, or 'wbm schedule add' (a schedule without --distro covers every distro).");
            return ExitCodes.Success;
        });
    }

    /// <summary>The enabled schedules that back up <paramref name="distro"/>: those naming it, and those for every distro.</summary>
    internal static async Task<IReadOnlyList<string>> SchedulesCoveringAsync(CliContext ctx, string distro)
    {
        try
        {
            var schedules = await ctx.Schedules.ListAsync(CancellationToken.None);
            return ScheduleCoverage.Covering(schedules, distro, ctx.Services.Settings.Current.ExcludePatterns);
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            return []; // Task Scheduler not available: the advice to back up stands
        }
    }
}
