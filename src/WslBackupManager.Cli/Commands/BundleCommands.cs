using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Portable;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm bundle': everything on this PC in one file, and setting up a new PC from it.</summary>
internal static class BundleCommands
{
    public static Command Create() => new("bundle", "Move to a new PC: make a bundle of the settings, schedules, off-site key and a list of what to bring back, and set the new PC up from it.")
    {
        Make(), Show(), Import(),
    };

    private static Option<bool> PassphraseStdin() => new("--passphrase-stdin") { Description = "Read the passphrase from standard input instead of asking." };

    private static Command Make()
    {
        var file = new Argument<string>("file") { Description = $"Where to write the bundle ({PcBundle.FileExtension})." };
        var stdin = PassphraseStdin();
        var noSecrets = new Option<bool>("--no-secrets") { Description = "Leave the encryption keys and alert tokens out; then no passphrase is needed." };
        var command = new Command("create",
            "Write a bundle. The settings and schedules are in it as they are; the encryption keys and alert tokens are sealed with a passphrase. The backups are not in it: they come from the backup folder or the off-site copies.")
        {
            file, stdin, noSecrets,
        };
        return command.Handle(async ctx =>
        {
            var settings = ctx.LoadSettings();
            var path = Path.GetFullPath(ctx.Get(file));
            if (File.Exists(path))
                throw new WbmException($"{path} already exists; choose another name.");
            string? passphrase = null;
            if (!ctx.Get(noSecrets) && !PcBundleFile.CollectSecrets(settings, ctx.Services.Offsite.Secrets).IsEmpty)
                passphrase = ctx.Get(stdin) ? OffsiteCommands.ReadLineFromStandardInput("passphrase") : OffsiteCommands.AskTwice(ctx, "the bundle");

            var (bundle, notes) = await ctx.Services.Bundles.CreateAsync(await ctx.Schedules.ListAsync(ctx.Cancellation), passphrase, ctx.Cancellation);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            PcBundleFile.Write(path, bundle);
            ctx.WriteLine($"Wrote {path}: {Text.Plural(bundle.Items.Count, "item")} to bring back, {Text.Plural(bundle.Config.Schedules.Count, "schedule")}{(bundle.HasSecrets ? ", and sealed secrets" : "")}.");
            foreach (var note in notes)
                ctx.Warn(note);
            ctx.WriteLine("On the new PC: copy this file there, make the backups reachable (the backup folder, or the off-site destination), and run 'wbm bundle import'.");
            return notes.Count == 0 ? ExitCodes.Success : ExitCodes.Partial;
        });
    }

    private static Command Show()
    {
        var file = new Argument<string>("file") { Description = "A bundle, or the settings copy kept with the backups (WslBackupManager-config-<PC>.json)." };
        var stdin = PassphraseStdin();
        var json = CliOptions.Json();
        var command = new Command("show", "List what is in a bundle, and where each backup would come from on this PC. Nothing is changed.") { file, stdin, json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var bundle = PcBundleFile.Read(Path.GetFullPath(ctx.Get(file)));
            var plan = await ctx.Services.Bundles.PlanAsync(bundle, null, ctx.Cancellation);
            string? secretsText = null;
            if (bundle.Sealed is not null && ctx.Get(stdin))
            {
                var opened = PcBundleFile.Unseal(bundle, OffsiteCommands.ReadLineFromStandardInput("passphrase"));
                secretsText = $"opened: {(opened.OffsiteKey is not null ? "the off-site key, " : "")}alerts for {Text.Plural(opened.Alerts.Count, "schedule")}";
            }
            if (ctx.Get(json))
            {
                ctx.WriteJson(new
                {
                    bundle.PcName, bundle.CreatedUtc, bundle.ToolVersion, bundle.OffsiteMachine,
                    Settings = new { bundle.Config.Settings.BackupRoot, bundle.Config.Settings.InstallRoot, Offsite = bundle.Config.Settings.Offsite.Enabled },
                    Schedules = bundle.Config.Schedules.Select(s => s.Name),
                    HasSecrets = bundle.HasSecrets,
                    Items = plan.Select(p => new { p.Item.Kind, p.Item.Name, p.Item.IsDefault, p.Item.BackupFile, Source = p.Source.ToString(), p.Detail }),
                });
                return ExitCodes.Success;
            }
            ctx.WriteLine($"From {bundle.PcName}, made {Text.LocalTime(bundle.CreatedUtc)} by version {bundle.ToolVersion}.");
            ctx.WriteLine($"Settings: backups in {bundle.Config.Settings.BackupRoot}, distros installed in {bundle.Config.Settings.InstallRoot}{(bundle.Config.Settings.Offsite.Enabled ? ", off-site copies on" : "")}.");
            ctx.WriteLine($"Schedules: {(bundle.Config.Schedules.Count == 0 ? "none" : string.Join(", ", bundle.Config.Schedules.Select(s => s.Name)))}.");
            ctx.WriteLine(bundle.HasSecrets ? $"Secrets: sealed with a passphrase{(secretsText is null ? " (add --passphrase-stdin to check it)" : $"; {secretsText}")}." : "Secrets: none in the bundle.");
            ctx.WriteLine();
            var table = new TextTable("ITEM", "NEWEST BACKUP", "HERE").AlignRight();
            foreach (var p in plan)
                table.Add($"{p.Item.Kind} {p.Item.Name}{(p.Item.IsDefault ? " (default)" : "")}", p.Item.BackupFile ?? "none",
                    p.Source switch { BundleSource.Local => "backup folder", BundleSource.Offsite => "off-site", BundleSource.OffsiteAfterSetup => "off-site (after setup)", BundleSource.AlreadyHere => "already here", _ => "not found" });
            table.Write(ctx.Out);
            return ExitCodes.Success;
        });
    }

    private static Command Import()
    {
        var file = new Argument<string>("file") { Description = "A bundle, or the settings copy kept with the backups (WslBackupManager-config-<PC>.json)." };
        var stdin = PassphraseStdin();
        var backupRoot = new Option<string?>("--backup-root") { Description = "Where this PC keeps backups, if not where the old PC did.", HelpName = "dir" };
        var installRoot = new Option<string?>("--install-root") { Description = "Where restored distros are installed, if not where the old PC did.", HelpName = "dir" };
        var noSettings = new Option<bool>("--no-settings") { Description = "Keep this PC's settings." };
        var noSchedules = new Option<bool>("--no-schedules") { Description = "Don't set up the schedules." };
        var noWslConfig = new Option<bool>("--no-wslconfig") { Description = "Don't bring the old PC's .wslconfig (WSL's own settings). One this PC has is never written over anyway." };
        var noSecrets = new Option<bool>("--no-secrets") { Description = "Don't put the encryption keys and alert tokens back (no passphrase needed)." };
        var restoreAll = new Option<bool>("--restore-all") { Description = "Bring back everything in the bundle that has a backup the new PC can reach, except what it already has." };
        var restore = new Option<string[]>("--restore") { Description = "Bring back this one (its name, or kind:name such as volume:data). Repeat for more.", HelpName = "name", Arity = ArgumentArity.ZeroOrMore };
        var yes = new Option<bool>("--yes") { Description = "Go ahead; without it only the plan is shown." };
        var allowHostAccess = new Option<bool>("--allow-host-access")
        {
            Description = "Containers and images brought back: go ahead when one would get this PC's folders, its network or root, or images under other names than its backup's. Without it such a one is left out (and said).",
        };
        var trust = new Option<bool>("--trust") { Description = "Accept what the bundle would change that is worth a look (they are listed first): commands run as root inside a distro, an update address, an off-site destination, alert addresses, a backup folder other than this PC's, encryption turned off, or a .wslconfig written for WSL. Without it, a bundle that does any of these is refused." };
        var command = new Command("import",
            "Set this PC up from a bundle: the settings (replacing this PC's), the schedules, the secrets, and with --restore-all or --restore the distros, containers, images and volumes, from the backup folder or the off-site copies. The off-site copies are then made under this PC's own name.")
        {
            file, stdin, backupRoot, installRoot, noSettings, noSchedules, noWslConfig, noSecrets, restoreAll, restore, yes, trust, allowHostAccess,
        };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var bundle = PcBundleFile.Read(Path.GetFullPath(ctx.Get(file)));
            string? passphrase = null;
            if (bundle.HasSecrets && !ctx.Get(noSecrets))
                passphrase = ctx.Get(stdin) ? OffsiteCommands.ReadLineFromStandardInput("passphrase") : OffsiteCommands.RequireSecret(ctx, "Passphrase of the bundle: ");

            var root = ctx.Get(backupRoot) is { } r ? Path.GetFullPath(r) : ctx.Get(noSettings) ? null : bundle.Config.Settings.BackupRoot;
            var plan = await ctx.Services.Bundles.PlanAsync(bundle, root, ctx.Cancellation);
            var wanted = ctx.Get(restoreAll)
                ? plan.Where(p => p.CanRestore).Select(p => p.Item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : ChooseItems(plan, ctx.Get(restore) ?? []);

            ctx.WriteLine($"This sets this PC up like {bundle.PcName} was on {Text.LocalTime(bundle.CreatedUtc)}:");
            if (!ctx.Get(noSettings))
                ctx.WriteLine("  - replace the settings with the bundle's");
            if (bundle.HasSecrets && !ctx.Get(noSecrets))
                ctx.WriteLine("  - put the encryption keys and alert tokens back");
            if (!ctx.Get(noSchedules) && bundle.Config.Schedules.Count > 0)
                ctx.WriteLine($"  - set up {Text.Plural(bundle.Config.Schedules.Count, "schedule")}: {string.Join(", ", bundle.Config.Schedules.Select(s => s.Name))}");
            foreach (var p in plan.Where(p => wanted.Contains(p.Item.Key)))
                ctx.WriteLine($"  - bring back {p.Item.Kind} {p.Item.Name}: {p.Detail}");
            foreach (var p in plan.Where(p => !p.CanRestore && wanted.Contains(p.Item.Key)))
                ctx.Warn($"{p.Item.Kind} {p.Item.Name} can't be brought back: {p.Detail}");
            var risks = ctx.Services.Bundles.ImportRisks(bundle, new BundleApplyOptions { Settings = !ctx.Get(noSettings), Secrets = !ctx.Get(noSecrets), Passphrase = passphrase, BackupRoot = ctx.Get(backupRoot), InstallRoot = ctx.Get(installRoot) });
            if (risks.Count > 0)
            {
                ctx.WriteLine("The bundle's settings set things that run on this PC or send data elsewhere:");
                ctx.WriteLine(ImportReview.Describe(risks));
            }
            if (!ctx.Get(yes))
                throw new UsageException("Nothing was changed. Add --yes to go ahead.");
            if (risks.Count > 0 && !ctx.Get(trust))
                throw new UsageException("Nothing was changed. If you made this bundle or trust whoever did, add --trust; or leave the settings out with --no-settings.");

            BundleApplyResult result;
            using (var progress = ctx.StartProgress())
            {
                result = await ctx.Services.Bundles.ApplyAsync(bundle, new BundleApplyOptions
                {
                    Settings = !ctx.Get(noSettings),
                    Schedules = !ctx.Get(noSchedules),
            WslConfig = !ctx.Get(noWslConfig),
                    Secrets = !ctx.Get(noSecrets),
                    Passphrase = passphrase,
                    BackupRoot = ctx.Get(backupRoot),
                    InstallRoot = ctx.Get(installRoot),
                    Restore = wanted,
                    DataDirectory = AppPaths.DataDirectoryOverride,
                    AcceptImportRisks = ctx.Get(trust),
                    AllowContainerHostAccess = ctx.Get(allowHostAccess),
                }, ctx.Schedules, progress, ctx.Cancellation);
            }
            foreach (var step in result.Steps)
                ctx.WriteLine(step);
            foreach (var item in result.Restored)
                ctx.WriteLine($"{(item.Success ? "OK    " : "FAILED")} {item.Item.Kind} {item.Item.Name}: {item.Message}");
            foreach (var problem in result.Problems)
                ctx.Error(problem);
            await ctx.RefreshConfigCopyAsync();
            return result.Succeeded ? ExitCodes.Success : result.Restored.Any(i => i.Success) || result.Steps.Count > 0 ? ExitCodes.Partial : ExitCodes.Failure;
        });
    }

    private static HashSet<string> ChooseItems(IReadOnlyList<BundlePlanItem> plan, string[] names)
    {
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var matches = plan.Where(p => string.Equals(p.Item.Key, name, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Item.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                throw new UsageException($"'{name}' isn't in the bundle. 'wbm bundle show' lists what is.");
            if (matches.Count > 1)
                throw new UsageException($"'{name}' is in the bundle as {string.Join(" and ", matches.Select(m => m.Item.Key))}; say which (for example {matches[0].Item.Key}).");
            chosen.Add(matches[0].Item.Key);
        }
        return chosen;
    }
}
