using System.CommandLine;
using System.Globalization;
using WslBackupManager.Core;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.Cli.Commands;

internal static class OffsiteCommands
{
    public static Command Create()
    {
        var command = new Command("offsite", "A second copy of the backups in a folder, on a share or a NAS: set it up, copy, list, bring copies back.")
        {
            Status(), Set(), Test(), Sync(), List(), Fetch(), Prune(), Key(),
        };
        return command;
    }

    /// <summary>
    /// After a backup run: copies what isn't at the destination yet, when off-site copies are on and automatic. A failure
    /// never undoes the local backup, but it is reported (and makes a scheduled run count as partly failed, so its alerts fire).
    /// </summary>
    public static async Task<OffsiteAfterBackup?> AfterBackupAsync(CliContext ctx, bool skip, bool quiet)
    {
        if (skip)
            return null;
        ctx.LoadSettings();
        OffsiteAfterBackup? outcome;
        using (var progress = ctx.StartProgress())
            outcome = await ctx.Services.Offsite.CopyAfterBackupAsync(progress, ctx.Cancellation);
        foreach (var line in outcome?.Lines ?? [])
        {
            if (outcome!.Result is null)
                ctx.Info(line);
            else if (!quiet)
                ctx.WriteLine(line);
        }
        return outcome;
    }

    // ---- status ----

    private static Command Status()
    {
        var json = CliOptions.Json();
        var command = new Command("status", "Show where the second copy goes, and how it stands.") { json };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings().Offsite;
            var status = await ctx.Services.Offsite.StatusAsync(ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(new { Settings = settings, Status = status });
                return status.Error is null ? ExitCodes.Success : ExitCodes.Failure;
            }
            ctx.WriteLine($"Off-site copies: {(settings.Enabled ? "on" : "off")}{(settings.Enabled && !settings.Auto ? " (not automatic: run 'wbm offsite sync')" : "")}");
            if (string.IsNullOrWhiteSpace(settings.Location) && settings.Kind == OffsiteKind.Folder)
            {
                ctx.WriteLine("Not set up. Use 'wbm offsite set --folder PATH' (a drive, or a share such as \\\\nas\\backups).");
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Where:        {settings.Describe()}");
            if (settings.Validate() is { } invalid)
                ctx.Warn(invalid);
            ctx.WriteLine($"This PC's folder: {settings.FolderName}");
            ctx.WriteLine($"Encryption:   {(ctx.LoadSettings().Encryption.Enabled ? "the backups are encrypted, so their copies are" : "off (copies are the backups as they are; turn on encryption to encrypt both)")}");
            if (settings.Encrypt && ctx.LoadSettings().Encryption.Enabled)
                ctx.WriteLine("              Backups made before encryption was turned on aren't copied (off-site encryption was on before v0.14); --plain sends them too.");
            if (ctx.Services.Offsite.OldEncryptionProblem is { } old)
                ctx.Warn(old);
            ctx.WriteLine($"Containers:   {(settings.IncludeContainers ? "included" : "not copied")}");
            ctx.WriteLine($"Checking:     {(settings.VerifyReadBack ? "each copy is read back and its checksum compared" : "size only")}");
            ctx.WriteLine($"Keeps:        last {settings.Retention.KeepLast}, daily {settings.Retention.KeepDaily}, weekly {settings.Retention.KeepWeekly}, monthly {settings.Retention.KeepMonthly}");
            if (!settings.Enabled)
                return ExitCodes.Success;
            if (status.Error is not null)
            {
                ctx.WriteLine($"Reaching it:  failed: {status.Error}");
                return ExitCodes.Failure;
            }
            ctx.WriteLine($"Copies:       {status.Copies} ({Format.Bytes(status.Bytes)}){(status.Newest is { } newest ? $", newest from {newest.ToLocalTime():yyyy-MM-dd HH:mm}" : "")}");
            ctx.WriteLine($"Not copied yet: {status.NotCopied}");
            foreach (var problem in status.Problems)
                ctx.Warn(problem);
            return ExitCodes.Success;
        });
    }

    // ---- set ----

    private static Command Set()
    {
        var folder = new Option<string?>("--folder") { Description = "Copy to this folder: a disk, a mapped drive, or a share (\\\\nas\\backups).", HelpName = "path" };
        var name = new Option<string?>("--name") { Description = "The folder this PC's copies are in (default: this PC's name). Use an old PC's name to reach its copies.", HelpName = "name" };
        var auto = new Option<bool?>("--auto") { Description = "true: copy after every backup. false: only when you run 'wbm offsite sync'.", HelpName = "true|false" };
        var containers = new Option<bool?>("--containers") { Description = "Also copy container and image backups (default true).", HelpName = "true|false" };
        var readBack = new Option<bool?>("--verify-read-back") { Description = "Read each copy back and compare its checksum (default true).", HelpName = "true|false" };
        var plain = new Option<bool>("--plain") { Description = "Copies were encrypted on their own before v0.14: send the backups as they are from now on (encrypted only if backup encryption is on)." };
        var on = new Option<bool>("--on") { Description = "Switch off-site copies on." };
        var off = new Option<bool>("--off") { Description = "Switch off-site copies off (the settings are kept)." };
        var keepLast = CliOptions.NonNegative("--keep-last", "The copy keeps the newest n backups of each distro, container or image.");
        var keepDaily = CliOptions.NonNegative("--keep-daily", "...and the newest of each of the last n days.");
        var keepWeekly = CliOptions.NonNegative("--keep-weekly", "...and the newest of each of the last n weeks.");
        var keepMonthly = CliOptions.NonNegative("--keep-monthly", "...and the newest of each of the last n months.");
        var command = new Command("set", "Set where the second copy goes, and how. Only what you give changes.")
        {
            folder, name, auto, containers, readBack, plain, on, off,
            keepLast, keepDaily, keepWeekly, keepMonthly,
        };
        return command.Handle(ctx =>
        {
            if (ctx.Get(on) && ctx.Get(off))
                throw new UsageException("Use --on or --off, not both.");
            var settings = ctx.LoadSettings();
            var s = settings.Offsite with { };
            var destinationGiven = false;
            if (ctx.Get(folder) is { } f)
            {
                s.Kind = OffsiteKind.Folder;
                s.Location = f.Trim();
                destinationGiven = true;
            }
            if (ctx.Get(name) is { } pc)
                s.Name = pc.Trim();
            if (ctx.Get(auto) is { } a)
                s.Auto = a;
            if (ctx.Get(containers) is { } c)
                s.IncludeContainers = c;
            if (ctx.Get(readBack) is { } rb)
                s.VerifyReadBack = rb;
            if (ctx.Get(plain))
                s.Encrypt = false;
            if (ctx.Get(keepLast) is not null || ctx.Get(keepDaily) is not null || ctx.Get(keepWeekly) is not null || ctx.Get(keepMonthly) is not null)
            {
                s.Retention = s.Retention with
                {
                    KeepLast = ctx.Get(keepLast) ?? s.Retention.KeepLast,
                    KeepDaily = ctx.Get(keepDaily) ?? s.Retention.KeepDaily,
                    KeepWeekly = ctx.Get(keepWeekly) ?? s.Retention.KeepWeekly,
                    KeepMonthly = ctx.Get(keepMonthly) ?? s.Retention.KeepMonthly,
                };
            }
            if (ctx.Get(off))
                s.Enabled = false;
            else if (ctx.Get(on) || destinationGiven)
                s.Enabled = true;

            if (s.Enabled && s.Validate() is { } problem)
                throw new UsageException(problem);
            ctx.Services.Settings.Save(settings with { Offsite = s });
            ctx.WriteLine(s.Enabled ? $"Off-site copies are on: {s.Describe()}, in the folder {s.FolderName}." : "Off-site copies are off.");
            if (ctx.Services.Offsite.OldEncryptionProblem is { } old)
                ctx.Warn(old);
            return ExitCodes.Success;
        });
    }

    // ---- test ----

    private static Command Test()
    {
        var command = new Command("test", "Check the destination: write a small file, read it back, remove it.");
        return command.Handle(async ctx =>
        {
            var result = await ctx.Services.Offsite.TestAsync(ctx.LoadSettings().Offsite, ctx.Cancellation);
            ctx.WriteLine(result.Ok ? result.Message : "That didn't work: " + result.Message);
            if (result.Ok && result.Machines.Count > 0)
                ctx.WriteLine($"PC folders there: {string.Join(", ", result.Machines)}");
            return result.Ok ? ExitCodes.Success : ExitCodes.Failure;
        });
    }
    // ---- sync ----

    private static Command Sync()
    {
        var noPrune = new Option<bool>("--no-prune") { Description = "Don't apply the copy's retention rules afterwards." };
        var json = CliOptions.Json();
        var command = new Command("sync", "Copy what isn't at the destination yet, then apply the copy's retention rules.") { noPrune, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            OffsiteSyncResult result;
            using (var progress = ctx.StartProgress())
                result = await ctx.Services.Offsite.CopyAsync(!ctx.Get(noPrune), progress, ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(result);
            }
            else
            {
                ctx.WriteLine(result.Summary);
                foreach (var failed in result.Failed)
                    ctx.Error($"  {failed.Item}: {failed.Message}");
                foreach (var failed in result.PruneFailed)
                    ctx.Error($"  clean-up {failed.Item}: {failed.Message}");
            }
            // Some copies failed (3 if others went, 1 if nothing did); only the clean-up failing is partial too.
            return result.Succeeded ? ExitCodes.Success : result.Failed.Count == 0 || result.Copied.Count > 0 || result.UpToDate > 0 ? ExitCodes.Partial : ExitCodes.Failure;
        });
    }

    // ---- list ----

    private static Command List()
    {
        var pc = new Option<string?>("--pc") { Description = "Another PC's folder (default: this PC's).", HelpName = "name" };
        var pcs = new Option<bool>("--pcs") { Description = "List the PC folders at the destination instead." };
        var json = CliOptions.Json();
        var command = new Command("list", "List the copies at the destination.") { pc, pcs, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            if (ctx.Get(pcs))
            {
                var machines = await ctx.Services.Offsite.MachinesAsync(ctx.Cancellation);
                if (ctx.Get(json))
                    ctx.WriteJson(machines);
                else
                    machines.ToList().ForEach(ctx.WriteLine);
                return ExitCodes.Success;
            }
            var listing = await ctx.Services.Offsite.ListAsync(ctx.Get(pc), ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    Backups = listing.Backups.Select(b => new
                    {
                        b.Machine, b.Manifest.Kind, b.Manifest.Source, b.Manifest.FileName, b.Manifest.CreatedUtc, b.Manifest.Pinned,
                        b.Manifest.Encrypted, Size = b.Manifest.RemoteSize, b.Manifest.SourceSha256,
                    }),
                    listing.Problems,
                    listing.Unfinished,
                });
                return ExitCodes.Success;
            }
            var table = new TextTable("SOURCE", "KIND", "CREATED", "SIZE", "", "FILE");
            foreach (var b in listing.Backups)
                table.Add(b.Manifest.Source, b.Manifest.Kind, b.Manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    Format.Bytes(b.Manifest.RemoteSize), (b.Manifest.Encrypted ? "enc " : "") + (b.Manifest.Pinned ? "pin" : ""), b.Manifest.FileName);
            table.Write(ctx.Out);
            ctx.WriteLine($"{listing.Backups.Count} copies, {Format.Bytes(listing.Bytes)}.");
            foreach (var problem in listing.Problems)
                ctx.Warn(problem);
            if (listing.Unfinished.Count > 0)
                ctx.WriteLine($"{listing.Unfinished.Count} unfinished upload(s) are there; the next copy continues or clears them.");
            return ExitCodes.Success;
        });
    }

    // ---- fetch ----

    private static Command Fetch()
    {
        var what = new Argument<string[]>("what")
        {
            Arity = ArgumentArity.ZeroOrMore,
            Description = "A copy's file name, or a distro/container/image name for its newest copy.",
        };
        var all = new Option<bool>("--all") { Description = "Bring back every copy (for a new PC)." };
        var pc = new Option<string?>("--pc") { Description = "Another PC's folder (default: this PC's).", HelpName = "name" };
        var to = new Option<string?>("--to") { Description = "Where to put them (default: the backup folder, so they show up as backups).", HelpName = "dir" };
        var command = new Command("fetch", "Bring copies back from the destination as ordinary backups: downloaded, decrypted, checked against their checksums.") { what, all, pc, to };
        return command.Handle(async ctx =>
        {
            var wanted = ctx.Get(what) ?? [];
            if (ctx.Get(all) == wanted.Length > 0)
                throw new UsageException(wanted.Length > 0 ? "Name the copies or use --all, not both." : "Name the copies to bring back, or use --all.");
            ctx.LoadSettings();
            var listing = await ctx.Services.Offsite.ListAsync(ctx.Get(pc), ctx.Cancellation);
            var chosen = new List<RemoteBackup>();
            if (ctx.Get(all))
            {
                chosen.AddRange(listing.Backups);
            }
            else
            {
                foreach (var word in wanted)
                {
                    var byFile = listing.Backups.Where(b => string.Equals(b.Manifest.FileName, word, StringComparison.OrdinalIgnoreCase)).ToList();
                    var bySource = listing.Backups.Where(b => string.Equals(b.Manifest.Source, word, StringComparison.OrdinalIgnoreCase)).OrderByDescending(b => b.Manifest.CreatedUtc).Take(1).ToList();
                    var found = byFile.Count > 0 ? byFile : bySource;
                    if (found.Count == 0)
                        throw new WbmException($"There's no copy called '{word}'. 'wbm offsite list' shows what is there.");
                    chosen.AddRange(found);
                }
            }
            var failed = 0;
            foreach (var backup in chosen.DistinctBy(b => b.DataPath))
            {
                ctx.Cancellation.ThrowIfCancellationRequested();
                try
                {
                    (string Path, bool AlreadyThere) fetched;
                    using (var progress = ctx.StartProgress())
                        fetched = await ctx.Services.Offsite.FetchAsync(backup, ctx.Get(to) is { } dir ? Path.GetFullPath(dir) : null, progress, ctx.Cancellation);
                    ctx.WriteLine(fetched.AlreadyThere ? $"{backup.Manifest.FileName} is already here: {fetched.Path}" : $"Brought back {backup.Manifest.FileName}: {fetched.Path}");
                }
                catch (Exception ex) when (ex is WbmException)
                {
                    failed++;
                    ctx.Error($"{backup.Manifest.FileName}: {ex.Message}");
                }
            }
            return failed == 0 ? ExitCodes.Success : failed == chosen.Count ? ExitCodes.Failure : ExitCodes.Partial;
        });
    }

    // ---- prune ----

    private static Command Prune()
    {
        var keepLast = CliOptions.NonNegative("--keep-last", "Keep the newest n (default: the off-site setting).");
        var keepDaily = CliOptions.NonNegative("--keep-daily", "...and the newest of each of the last n days.");
        var keepWeekly = CliOptions.NonNegative("--keep-weekly", "...and the newest of each of the last n weeks.");
        var keepMonthly = CliOptions.NonNegative("--keep-monthly", "...and the newest of each of the last n months.");
        var apply = new Option<bool>("--apply") { Description = "Delete the copies. Without it, only show what would go." };
        var command = new Command("prune", "Remove copies the off-site retention rules don't keep (pinned ones and each source's newest always stay).") { keepLast, keepDaily, keepWeekly, keepMonthly, apply };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings().Offsite;
            var policy = settings.Retention with
            {
                KeepLast = ctx.Get(keepLast) ?? settings.Retention.KeepLast,
                KeepDaily = ctx.Get(keepDaily) ?? settings.Retention.KeepDaily,
                KeepWeekly = ctx.Get(keepWeekly) ?? settings.Retention.KeepWeekly,
                KeepMonthly = ctx.Get(keepMonthly) ?? settings.Retention.KeepMonthly,
            };
            var plan = await ctx.Services.Offsite.PlanPruneAsync(policy, ctx.Cancellation);
            var table = new TextTable("", "SOURCE", "CREATED", "SIZE", "WHY");
            foreach (var d in plan)
                table.Add(d.Keep ? "keep" : "REMOVE", d.Entry.Manifest.Source, d.Entry.Manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    Format.Bytes(d.Entry.Manifest.RemoteSize), string.Join(", ", d.Reasons));
            table.Write(ctx.Out);
            var doomed = plan.Count(d => !d.Keep);
            if (!ctx.Get(apply))
            {
                ctx.WriteLine(doomed == 0 ? "Nothing to remove." : $"{doomed} would be removed. Add --apply to do it.");
                return ExitCodes.Success;
            }
            var (removed, failed) = await ctx.Services.Offsite.PruneAsync(policy, ctx.Cancellation);
            ctx.WriteLine($"Removed {removed.Count} off-site cop{(removed.Count == 1 ? "y" : "ies")}.");
            foreach (var f in failed)
                ctx.Error($"  {f.Item}: {f.Message}");
            return failed.Count == 0 ? ExitCodes.Success : ExitCodes.Partial;
        });
    }

    // ---- key ----

    private static Command Key()
    {
        var command = new Command("key", "The key of copies encrypted before v0.14 (copies are now the backups as they are): show it, save it to a key file, restore it from one.") { KeyShow(), KeyExport(), KeyImport() };
        return command;
    }

    private static Command KeyShow()
    {
        var command = new Command("show", "Show the key copies made before v0.14 were encrypted with, and whether this PC has it.");
        return command.Handle(ctx =>
        {
            var s = ctx.LoadSettings().Offsite;
            if (s.KeyId is null)
            {
                ctx.WriteLine("No key: copies were never encrypted on their own.");
                return ExitCodes.Success;
            }
            var has = ctx.Services.Offsite.Keys.Find(s.KeyId) is not null;
            ctx.WriteLine($"Key {s.KeyId}: {(has ? "in Windows' Credential Manager on this PC" : "NOT on this PC. Import it: wbm offsite key import <file>")}.");
            return has ? ExitCodes.Success : ExitCodes.Failure;
        });
    }

    private static Command KeyExport()
    {
        var file = new Argument<string>("file") { Description = "Where to write the key file." };
        var id = new Option<string?>("--id") { Description = "Which key (default: the one off-site copies were encrypted with).", HelpName = "id" };
        var stdin = new Option<bool>("--passphrase-stdin") { Description = "Read the passphrase from standard input instead of asking." };
        var command = new Command("export", "Write the key to a file protected by a passphrase. Keep that file and the passphrase somewhere safe, apart from the backups.") { file, id, stdin };
        return command.Handle(ctx =>
        {
            var s = ctx.LoadSettings().Offsite;
            var keyId = ctx.Get(id) ?? s.KeyId ?? throw new WbmException("There is no key yet.");
            var key = ctx.Services.Offsite.Keys.Find(keyId) ?? throw new WbmException($"Key {keyId} isn't on this PC.");
            var target = Path.GetFullPath(ctx.Get(file));
            if (File.Exists(target))
                throw new WbmException($"{target} already exists; choose another name.");
            var passphrase = ctx.Get(stdin) ? ReadLineFromStandardInput("passphrase") : AskTwice(ctx);
            File.WriteAllText(target, OffsiteKeyring.Export(key, passphrase));
            ctx.WriteLine($"Key {key.Id} written to {target}. Without the passphrase it is useless; without the file (or the key on this PC) the encrypted copies can't be opened.");
            return ExitCodes.Success;
        });
    }

    private static Command KeyImport()
    {
        var file = new Argument<string>("file") { Description = "The key file." };
        var stdin = new Option<bool>("--passphrase-stdin") { Description = "Read the passphrase from standard input instead of asking." };
        var command = new Command("import", "Read a key file and keep its key in Windows' Credential Manager (on a new PC, to open copies encrypted before v0.14).") { file, stdin };
        return command.Handle(ctx =>
        {
            var settings = ctx.LoadSettings();
            var path = Path.GetFullPath(ctx.Get(file));
            if (!File.Exists(path))
                throw new WbmException($"{path} isn't there.");
            var passphrase = ctx.Get(stdin) ? ReadLineFromStandardInput("passphrase") : RequireSecret(ctx, "Passphrase of the key file: ");
            var key = ctx.Services.Offsite.Keys.Import(File.ReadAllText(path), passphrase);
            ctx.WriteLine($"Key {key.Id} is now kept in Windows' Credential Manager on this PC.");
            if (settings.Offsite.KeyId is null)
                ctx.Services.Settings.Save(settings with { Offsite = settings.Offsite with { KeyId = key.Id } });
            return ExitCodes.Success;
        });
    }

    // ---- secrets from the console ----

    internal static string AskTwice(CliContext ctx, string what = "the key file")
    {
        var first = RequireSecret(ctx, $"Passphrase for {what} (at least {OffsiteKeyring.MinimumPassphraseLength} characters): ");
        OffsiteKeyring.CheckPassphrase(first);
        return RequireSecret(ctx, "Again: ") == first ? first : throw new WbmException("The two passphrases differ; nothing was written.");
    }

    /// <param name="stdinOption">The command's own option for reading it from standard input, named in the message when there is no console.</param>
    internal static string RequireSecret(CliContext ctx, string prompt, string stdinOption = "--passphrase-stdin")
    {
        if (!ctx.CanPrompt)
            throw new UsageException($"There is no console to ask on. Use {stdinOption} and pipe it in (one line).");
        return ctx.PromptSecret(prompt);
    }

    internal static string ReadLineFromStandardInput(string what)
    {
        var line = Console.In.ReadLine();
        return string.IsNullOrEmpty(line) ? throw new UsageException($"Nothing was read from standard input; pipe the {what} in (one line).") : line.TrimEnd('\r', '\n');
    }

}
