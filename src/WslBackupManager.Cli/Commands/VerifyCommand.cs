using System.CommandLine;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

internal static class VerifyCommand
{
    public static Command Create()
    {
        var file = new Argument<string?>("backup-file") { Arity = ArgumentArity.ZeroOrOne, Description = "The backup: a path, or a file name as 'wbm backups' lists it." };
        var all = new Option<bool>("--all") { Description = "Verify every backup in the backup folder." };
        var distro = new Option<string?>("--distro") { Description = "With --all: only this distro's backups.", HelpName = "name" };
        var deep = new Option<bool>("--deep") { Description = "Also read the whole archive (tar and tar.gz). Slower, but catches damage in backups without a checksum." };
        var json = CliOptions.Json();
        var command = new Command("verify", "Check backups against their recorded SHA-256 checksum, and optionally read them through.")
        {
            file, all, distro, deep, json,
        };
        return command.Handle(async ctx =>
        {
            var single = ctx.Get(file);
            if (ctx.Get(all) == single is not null)
                throw new UsageException(single is null ? "Name a backup file, or use --all." : "Give a backup file or --all, not both.");
            if (ctx.Get(distro) is not null && !ctx.Get(all))
                throw new UsageException("--distro only applies with --all.");

            ctx.LoadSettings();
            IReadOnlyList<BackupEntry> entries = single is not null
                ? [ctx.ResolveBackup(single)]
                : ctx.Get(distro) is { } name ? ctx.Services.Catalog.ScanDistro(name) : ctx.Services.Catalog.Scan();
            if (entries.Count == 0)
            {
                if (ctx.Get(json))
                    ctx.WriteJson(Array.Empty<object>());
                else
                    ctx.WriteLine($"No backups to verify in {ctx.Services.Catalog.Root}.");
                return ExitCodes.Success;
            }

            var results = new List<VerifyJson>();
            for (var i = 0; i < entries.Count; i++)
            {
                ctx.Cancellation.ThrowIfCancellationRequested();
                var entry = entries[i];
                if (entries.Count > 1)
                    ctx.Info($"[{i + 1}/{entries.Count}] {entry.FileName}");
                VerifyResult result;
                using (var progress = ctx.StartProgress())
                    result = await ctx.Services.Verifier.VerifyAsync(entry, ctx.Get(deep), progress, ctx.Cancellation);
                results.Add(new VerifyJson(entry.FilePath, entry.DistroName, result.Ok, result.Summary, result.ChecksumMatches, result.EntryCount, result.OsName));
                if (!ctx.Get(json))
                    ctx.WriteLine(entries.Count == 1
                        ? $"{(result.NotChecked ? "NOT CHECKED" : result.Ok ? "OK" : "FAILED")}: {entry.FileName}: {result.Summary}"
                        : $"{(result.NotChecked ? "NOT CHECKED" : result.Ok ? "OK    " : "FAILED")}  {entry.FileName}  {result.Summary}");
            }

            var failed = results.Count(r => !r.Ok);
            if (ctx.Get(json))
                ctx.WriteJson(results);
            else if (entries.Count > 1)
                ctx.WriteLine($"{results.Count - failed} OK, {failed} failed.");
            return ExitCodes.ForBatch(results.Count - failed, failed, 0);
        });
    }

    private sealed record VerifyJson(string File, string Distro, bool Ok, string Summary, bool? ChecksumMatches, long? EntryCount, string? OsName);
}
