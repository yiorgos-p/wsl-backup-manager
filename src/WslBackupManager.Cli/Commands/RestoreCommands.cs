using System.CommandLine;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

internal static class RestoreCommands
{
    private const string BackupFileDescription = "The backup: a path, or a file name as 'wbm backups' lists it.";

    public static Command Restore()
    {
        var file = new Argument<string>("backup-file") { Description = BackupFileDescription };
        var name = new Option<string>("--name") { Description = "Name for the new distro.", Required = true, HelpName = "new-name" };
        var location = new Option<string?>("--location") { Description = @"Folder for the new distro's disk. Default: <installRoot>\<new-name>.", HelpName = "dir" };
        var noVerify = new Option<bool>("--no-verify") { Description = "Don't check the backup's checksum first (overrides the verifyBeforeRestore setting)." };
        var json = CliOptions.Json();
        var command = new Command("restore", "Restore a backup as a new distro, leaving existing distros alone.") { file, name, location, noVerify, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var entry = ctx.ResolveBackup(ctx.Get(file));
            RestoreOutcome outcome;
            using (var progress = ctx.StartProgress())
            {
                outcome = await ctx.Services.Restore.RestoreAsNewWithNoteAsync(new RestoreRequest
                {
                    Backup = entry,
                    DistroName = ctx.Get(name),
                    InstallDirectory = ctx.Get(location) is { } dir ? Path.GetFullPath(dir) : null,
                    VerifyFirst = ctx.Get(noVerify) ? false : null,
                }, progress, ctx.Cancellation);
            }
            var distro = outcome.Distro;

            if (ctx.Get(json))
            {
                ctx.WriteJson(new { distro.Name, distro.BasePath, distro.Version, distro.DefaultUid, Backup = entry.FilePath, outcome.Note });
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Restored {entry.FileName} as {distro.Name}.");
            ctx.WriteLine($"  Location: {distro.BasePath}");
            if (outcome.Note is { } note)
                ctx.WriteLine($"  Note: {note}");
            return ExitCodes.Success;
        });
    }

    public static Command Replace()
    {
        var file = new Argument<string>("backup-file") { Description = BackupFileDescription };
        var distro = new Option<string>("--distro") { Description = "The existing distro whose contents the backup replaces.", Required = true, HelpName = "name" };
        var noSnapshot = new Option<bool>("--no-safety-snapshot")
        {
            Description = "Don't back up the distro first. Faster, but if the restore fails the distro is lost.",
        };
        var noVerify = new Option<bool>("--no-verify") { Description = "Don't check the backup's checksum first." };
        var yes = new Option<bool>("--yes") { Description = "Don't ask for confirmation. Required when not run from an interactive console." };
        var command = new Command("replace", "Replace an existing distro's contents with a backup (safety snapshot first).")
        {
            file, distro, noSnapshot, noVerify, yes,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var entry = ctx.ResolveBackup(ctx.Get(file));
            var target = ctx.Services.Registry.Get(ctx.Get(distro));
            var snapshot = !ctx.Get(noSnapshot);

            if (!ctx.Get(yes))
            {
                if (!ctx.CanPrompt)
                    throw new UsageException($"Replacing '{target.Name}' erases its current contents, so it needs confirmation. Add --yes when running non-interactively.");
                ctx.Info($"This stops '{target.Name}', erases everything in it and puts the contents of {entry.FileName} ({Text.LocalTime(entry.CreatedUtc)}) in its place.");
                ctx.Info(snapshot
                    ? "A safety snapshot is taken first, and put back automatically if the restore fails."
                    : "No safety snapshot will be taken: if the restore fails, the distro is lost.");
                var answer = ctx.Prompt($"Type the distro name ({target.Name}) to continue: ");
                ctx.Cancellation.ThrowIfCancellationRequested();
                // Windows PowerShell puts a byte-order mark in front of text piped to a program.
                if (!string.Equals(answer?.Trim().TrimStart((char)0xFEFF), target.Name, StringComparison.Ordinal))
                {
                    ctx.Error("The name didn't match, so nothing was changed.");
                    return ExitCodes.Failure;
                }
            }

            ReplaceResult result;
            using (var progress = ctx.StartProgress())
            {
                result = await ctx.Services.Restore.ReplaceAsync(new ReplaceRequest
                {
                    Backup = entry,
                    TargetDistro = target.Name,
                    SafetySnapshot = snapshot,
                    VerifyFirst = ctx.Get(noVerify) ? false : null,
                }, progress, ctx.Cancellation);
            }
            ctx.WriteLine($"Replaced {result.Distro.Name} with {entry.FileName}.");
            ctx.WriteLine($"  Location: {result.Distro.BasePath}");
            if (result.SafetySnapshot is { } safety)
                ctx.WriteLine($"  Safety snapshot of the previous state: {safety.FilePath}");
            if (result.Warning is { } warning)
                ctx.Warn(warning);
            return ExitCodes.Success;
        });
    }

    public static Command Clone()
    {
        var source = new Argument<string>("distro") { Description = "The distro to copy." };
        var newName = new Argument<string>("new-name") { Description = "Name for the copy." };
        var location = new Option<string?>("--location") { Description = @"Folder for the copy's disk. Default: <installRoot>\<new-name>.", HelpName = "dir" };
        var stop = new Option<bool>("--stop-if-running") { Description = "Stop the source distro if it's running (copying needs it stopped)." };
        var json = CliOptions.Json();
        var command = new Command("clone", "Copy a distro to a new one under another name.") { source, newName, location, stop, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            DistroRegistration clone;
            using (var progress = ctx.StartProgress())
            {
                clone = await ctx.Services.Clone.CloneAsync(new CloneRequest
                {
                    SourceDistro = ctx.Get(source),
                    NewName = ctx.Get(newName),
                    InstallDirectory = ctx.Get(location) is { } dir ? Path.GetFullPath(dir) : null,
                    WhenRunning = ctx.Get(stop) ? RunningDistroPolicy.Stop : RunningDistroPolicy.Fail,
                }, progress, ctx.Cancellation);
            }

            if (ctx.Get(json))
            {
                ctx.WriteJson(new { clone.Name, clone.BasePath, clone.Version, clone.DefaultUid, Source = ctx.Get(source) });
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Cloned {ctx.Get(source)} as {clone.Name}.");
            ctx.WriteLine($"  Location: {clone.BasePath}");
            return ExitCodes.Success;
        });
    }
}
