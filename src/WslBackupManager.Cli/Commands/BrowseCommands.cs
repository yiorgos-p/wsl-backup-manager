using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm browse', 'wbm extract', 'wbm put-back': look inside a backup and take single files or folders out of it.</summary>
internal static class BrowseCommands
{
    public static Command Browse()
    {
        var file = new Argument<string>("backup-file") { Description = "The backup: a path, or a file name as 'wbm backups' lists it. tar and tar.gz backups only." };
        var path = new Argument<string?>("path") { Arity = ArgumentArity.ZeroOrOne, Description = "A folder inside the backup (default: its top)." };
        var find = new Option<string?>("--find") { Description = "List everything whose path contains this text instead.", HelpName = "text" };
        var json = CliOptions.Json();
        var command = new Command("browse", "List what is inside a backup, folder by folder. The first look reads the whole archive; it's remembered after that.")
        {
            file, path, find, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var backup = ctx.ResolveBackup(ctx.Get(file));
            BackupIndex index;
            using (var progress = ctx.StartProgress())
                index = await ctx.Services.Browser.OpenAsync(backup, progress, ctx.Cancellation);

            IReadOnlyList<BrowseEntry> entries;
            string heading;
            if (ctx.Get(find) is { Length: > 0 } text)
            {
                entries = index.Search(text);
                heading = $"{entries.Count} match{(entries.Count == 1 ? "" : "es")} for '{text}' in {backup.FileName}{(entries.Count == 500 ? " (the first 500)" : "")}";
            }
            else
            {
                var folder = ctx.Get(path) ?? "";
                if (BackupIndex.NormalizeFolder(folder).Length > 0 && index.Find(folder) is not { IsDirectory: true })
                    throw new UsageException($"'{folder}' isn't a folder in this backup.");
                entries = index.Children(folder);
                heading = $"/{BackupIndex.NormalizeFolder(folder)} in {backup.FileName}";
            }

            if (ctx.Get(json))
            {
                ctx.WriteJson(entries.Select(e => new { Path = e.DisplayPath, Kind = e.Kind.ToString(), e.Size, Modified = e.Modified, Mode = e.ModeText, e.Uid, e.Gid, e.LinkTarget }));
                return ExitCodes.Success;
            }
            ctx.WriteLine(heading);
            var table = new TextTable("PATH", "SIZE", "MODIFIED", "MODE").AlignRight(1);
            foreach (var e in entries)
                table.Add(e.DisplayPath + (e.IsDirectory ? "/" : e.Kind == BrowseKind.Link ? " -> " + e.LinkTarget : ""),
                    e.Kind == BrowseKind.File ? Format.Bytes(e.Size) : "", e.Modified == default ? "" : e.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), e.ModeText);
            table.Write(ctx.Out);
            if (index.UnsafeEntries > 0)
                ctx.Warn($"{Format.Plural(index.UnsafeEntries, "entry", "entries")} in this backup have names that can't be used (they climb out of their folder, or are pieces of sparse files); they are never listed or taken out.");
            return ExitCodes.Success;
        });
    }

    public static Command Extract()
    {
        var file = new Argument<string>("backup-file") { Description = "The backup: a path, or a file name as 'wbm backups' lists it." };
        var paths = new Argument<string[]>("path") { Arity = ArgumentArity.OneOrMore, Description = "What to take out: files or folders inside the backup (a folder brings everything under it)." };
        var to = new Option<string>("--to") { Description = "The folder on this PC to put them in.", HelpName = "dir", Required = true };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that are already in the folder. Otherwise they are left alone." };
        var json = CliOptions.Json();
        var command = new Command("extract", "Take single files or folders out of a backup into a folder on this PC. Links and devices can't be files on Windows and are skipped.")
        {
            file, paths, to, overwrite, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var backup = ctx.ResolveBackup(ctx.Get(file));
            ExtractResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Browser.ExtractAsync(new ExtractRequest
                {
                    Backup = backup, Paths = ctx.Get(paths)!, Destination = Path.GetFullPath(ctx.Get(to)), Overwrite = ctx.Get(overwrite),
                }, progress, ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(result);
                return ExitCodes.Success;
            }
            ctx.WriteLine(result.Summary);
            foreach (var line in result.Existing.Take(20))
                ctx.WriteLine($"  already there: {line}");
            foreach (var line in result.Skipped.Take(20))
                ctx.WriteLine($"  skipped: {line}");
            foreach (var line in result.Renamed.Take(20))
                ctx.WriteLine($"  renamed: {line}");
            return ExitCodes.Success;
        });
    }

    public static Command PutBack()
    {
        var file = new Argument<string>("backup-file") { Description = "The backup: a path, or a file name as 'wbm backups' lists it." };
        var paths = new Argument<string[]>("path") { Arity = ArgumentArity.OneOrMore, Description = "What to put back: files or folders inside the backup (a folder brings everything under it)." };
        var into = new Option<string>("--into") { Description = "The distro to put them back into, at the same paths.", HelpName = "distro", Required = true };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that exist now with the backup's version. Otherwise only what is missing comes back." };
        var json = CliOptions.Json();
        var command = new Command("put-back", "Put single files or folders from a backup back into a distro, at their old paths, with their owners and permissions. The distro keeps running; nothing it has now is replaced unless you say --overwrite.")
        {
            file, paths, into, overwrite, json,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var backup = ctx.ResolveBackup(ctx.Get(file));
            PutBackResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Browser.PutBackAsync(new PutBackRequest
                {
                    Backup = backup, Paths = ctx.Get(paths)!, Distro = ctx.Get(into), Overwrite = ctx.Get(overwrite),
                }, progress, ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(result);
                return ExitCodes.Success;
            }
            ctx.WriteLine(result.Summary);
            foreach (var line in result.Existing.Take(20))
                ctx.WriteLine($"  already there: {line}");
            foreach (var line in result.Skipped.Take(20))
                ctx.WriteLine($"  skipped: {line}");
            return ExitCodes.Success;
        });
    }
}
