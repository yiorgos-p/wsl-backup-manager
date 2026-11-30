using WslBackupManager.Core.Alerts;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Offsite;
using WslBackupManager.Core.Scheduling;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Portable;

/// <summary>Where the newest backup of an item can be had from on this PC.</summary>
public enum BundleSource
{
    /// <summary>It is in the backup folder.</summary>
    Local,

    /// <summary>It is at the off-site destination and would be downloaded first.</summary>
    Offsite,

    /// <summary>This PC has no off-site destination yet; the bundle's will be looked at once its settings are applied.</summary>
    OffsiteAfterSetup,

    /// <summary>Nowhere: it had no backup, or the folder and the destination don't have it.</summary>
    Missing,

    /// <summary>This PC already has one by that name.</summary>
    AlreadyHere,
}

public sealed record BundlePlanItem(BundleItem Item, BundleSource Source, string Detail)
{
    public bool CanRestore => Source is BundleSource.Local or BundleSource.Offsite or BundleSource.OffsiteAfterSetup;
}

public sealed record BundleApplyOptions
{
    /// <summary>Replace this PC's settings with the bundle's.</summary>
    public bool Settings { get; init; } = true;

    public bool Schedules { get; init; } = true;

    /// <summary>Put the encryption keys and the alert tokens back (needs the passphrase).</summary>
    public bool Secrets { get; init; } = true;

    public string? Passphrase { get; init; }

    /// <summary>Where this PC keeps backups, when it isn't where the old PC did.</summary>
    public string? BackupRoot { get; init; }

    public string? InstallRoot { get; init; }

    /// <summary>The items (by <see cref="BundleItem.Key"/>) to bring back; none by default.</summary>
    public IReadOnlySet<string> Restore { get; init; } = new HashSet<string>();

    /// <summary>The <c>--data-dir</c> the schedules should use on this PC, or null for its usual data folder.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Bring the old PC's .wslconfig (WSL's own settings). One this PC has already is never written over.</summary>
    public bool WslConfig { get; init; } = true;

    /// <summary>
    /// The person has seen what the bundle's settings would make this PC do (commands run as root inside a distro, an update address, a
    /// place backups are copied to, where alerts go: <see cref="ImportReview"/>) and said yes. Without it, a bundle that sets any is refused.
    /// </summary>
    public bool AcceptImportRisks { get; init; }

    /// <summary>
    /// Containers and images brought back: yes in advance to what their restore would give beyond their own files (this PC's folders, its
    /// network, root, other images' names; <see cref="ContainerRestoreRequest.AllowHostAccess"/>). wbm's <c>--allow-host-access</c>.
    /// </summary>
    public bool AllowContainerHostAccess { get; init; }

    /// <summary>Asked for each container or image whose restore would give that, with its name and the list (the app's question).</summary>
    public Func<string, IReadOnlyList<string>, bool>? ConfirmContainerHostAccess { get; init; }
}

public sealed record BundleItemResult(BundleItem Item, bool Success, string Message);

/// <param name="Steps">What was done to the settings, secrets and schedules, in words.</param>
public sealed record BundleApplyResult(IReadOnlyList<string> Steps, IReadOnlyList<BundleItemResult> Restored, IReadOnlyList<string> Problems)
{
    public bool Succeeded => Problems.Count == 0 && Restored.All(r => r.Success);
}

/// <summary>Makes the one-file bundle that sets up a new PC like this one, and applies one on the new PC.</summary>
public sealed class BundleService(
    IDistroRegistry registry,
    DistroService distros,
    DistroManageService manage,
    RestoreService restore,
    ContainerBackupService containers,
    IWslcClient wslc,
    OffsiteService offsite,
    SettingsStore settings,
    ISecretStore secrets,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Where WSL's own settings file is (<c>%UserProfile%\.wslconfig</c>). Set only for the real system: tests and demo mode never read or
    /// write the real one.
    /// </summary>
    public string? WslConfigPath { get; set; }

    private const int MaximumWslConfigBytes = 64 * 1024;

    // ---- making a bundle ----

    /// <param name="passphrase">Seals the keys and tokens in the bundle. Without one they are left out, and the result says which.</param>
    public async Task<(PcBundle Bundle, IReadOnlyList<string> Notes)> CreateAsync(IEnumerable<ScheduledBackup> schedules, string? passphrase, CancellationToken ct = default)
    {
        var current = settings.Current;
        var notes = new List<string>();
        var items = await InventoryAsync(current, notes, ct);

        var collected = PcBundleFile.CollectSecrets(current, secrets);
        var sealing = !collected.IsEmpty && !string.IsNullOrEmpty(passphrase);
        if (!collected.IsEmpty && !sealing)
        {
            notes.Add("No passphrase was given, so the encryption keys and alert tokens are NOT in the bundle." +
                      (collected.OffsiteKey is not null ? " Without the key, encrypted off-site copies can't be read on the new PC unless you export the key file ('wbm offsite key export')." : "") +
                      (current.Encryption.KeyId is not null ? " Encrypted backups will need the recovery key (or the password) on the new PC." : ""));
        }
        else if (collected.OffsiteKey is not null && current.Offsite.KeyId is not null)
        {
            notes.Add($"Only the key in use ({current.Offsite.KeyId}) is in the bundle. Copies made earlier under another key need that key's file ('wbm offsite key export').");
        }

        var config = ConfigBackup.Create(ConfigBackup.WithoutTokens(current), schedules, _time.GetUtcNow());
        if (sealing)
        {
            // The alert addresses can be secrets themselves (a webhook or topic address often is): they go in the sealed part.
            config = config with
            {
                Settings = config.Settings with
                {
                    ScheduleAlerts = new Dictionary<string, List<AlertTarget>>(
                        config.Settings.ScheduleAlerts.Select(a => KeyValuePair.Create(a.Key, a.Value.Select(t => t with { Url = PcBundleFile.SealedUrl }).ToList())),
                        StringComparer.OrdinalIgnoreCase),
                },
            };
        }
        var plain = new PcBundle
        {
            ToolVersion = WbmInfo.Version,
            CreatedUtc = _time.GetUtcNow(),
            PcName = Environment.MachineName,
            OffsiteMachine = current.Offsite.Enabled ? current.Offsite.FolderName : null,
            Config = config,
            Items = items,
            WslConfig = ReadWslConfig(notes),
        };
        var bundle = sealing ? plain with { Sealed = PcBundleFile.Seal(collected, passphrase!, PcBundleFile.Context(plain)) } : plain;
        foreach (var item in items.Where(i => i.BackupFile is null))
            notes.Add($"{item.Kind} {item.Name} has no backup, so it can't come along. Back it up first.");
        Log("bundle-create", Environment.MachineName, true, $"Made a bundle with {Format.Plural(items.Count, "item")}, {bundle.Config.Schedules.Count} schedule(s){(sealing ? " and sealed secrets" : "")}.");
        return (bundle, notes);
    }

    private async Task<IReadOnlyList<BundleItem>> InventoryAsync(AppSettings current, List<string> notes, CancellationToken ct)
    {
        var items = new List<BundleItem>();
        var catalog = new BackupCatalog(current.BackupRoot);
        var newestDistro = catalog.Scan().Where(e => e.Kind != BackupKind.Safety)
            .GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.CreatedUtc)!, StringComparer.OrdinalIgnoreCase);
        foreach (var distro in DistroService.SelectForBatch(await distros.ListAsync(ct), current.ExcludePatterns))
        {
            var backup = newestDistro.GetValueOrDefault(distro.Name);
            items.Add(new BundleItem
            {
                Kind = "distro", Name = distro.Name, IsDefault = distro.IsDefault,
                BackupFile = backup?.FileName, BackupCreatedUtc = backup?.CreatedUtc, BackupSizeBytes = backup?.SizeBytes ?? 0, BackupSha256 = backup?.Metadata?.Sha256,
            });
        }

        var containerCatalog = new ContainerCatalog(current.BackupRoot).Scan();
        IReadOnlyList<(ContainerBackupKind Kind, string Name)> live;
        try
        {
            live = containers.IsAvailable
                ? (await wslc.ListContainersAsync(ct)).Select(c => (ContainerBackupKind.Container, c.Name))
                    .Concat((await wslc.ListImagesAsync(ct)).Select(i => (ContainerBackupKind.Image, i.Reference)))
                    .Concat((await wslc.ListVolumesAsync(ct)).Select(v => (ContainerBackupKind.Volume, v.Name))).ToList()
                : [];
        }
        catch (Exception ex) when (ex is WbmException or NotSupportedException)
        {
            notes.Add($"Containers couldn't be listed ({ex.Message}); the ones with backups are taken from the backup folder.");
            live = [];
        }
        // What exists now; with no wslc to ask, whatever has a backup.
        var wanted = live.Count > 0 ? live : containerCatalog.Select(e => (e.Kind, e.Source)).Distinct().ToList();
        foreach (var (kind, name) in wanted.OrderBy(w => w.Kind).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            // The base images the containers came from are not worth bringing; an image only comes if it has a backup of its own.
            var backup = containerCatalog.Where(e => e.Kind == kind && string.Equals(e.Source, name, StringComparison.OrdinalIgnoreCase)).MaxBy(e => e.CreatedUtc);
            if (kind == ContainerBackupKind.Image && backup is null)
                continue;
            items.Add(new BundleItem
            {
                Kind = KindName(kind), Name = name,
                BackupFile = backup?.FileName, BackupCreatedUtc = backup?.CreatedUtc, BackupSizeBytes = backup?.SizeBytes ?? 0, BackupSha256 = backup?.Metadata?.Sha256,
            });
        }
        return items;
    }

    // ---- what a bundle would do here ----

    /// <summary>For each item, where its backup is from this PC's point of view. The off-site destination is asked only when something is missing locally.</summary>
    public async Task<IReadOnlyList<BundlePlanItem>> PlanAsync(PcBundle bundle, string? backupRoot = null, CancellationToken ct = default)
    {
        var root = backupRoot ?? settings.Current.BackupRoot;
        var local = new BackupCatalog(root).Scan().Where(e => e.Kind != BackupKind.Safety).ToList();
        var localContainers = new ContainerCatalog(root).Scan();
        var existing = await ExistingAsync(ct);
        IReadOnlyList<RemoteBackup>? remote = null;
        string? remoteProblem = null;

        var plan = new List<BundlePlanItem>();
        foreach (var item in bundle.Items)
        {
            if (existing.Contains(item.Key))
            {
                plan.Add(new BundlePlanItem(item, BundleSource.AlreadyHere, "This PC already has one by that name."));
                continue;
            }
            var haveLocal = item.Kind == "distro"
                ? local.Where(e => string.Equals(e.DistroName, item.Name, StringComparison.OrdinalIgnoreCase)).MaxBy(e => e.CreatedUtc)?.FileName
                : localContainers.Where(e => KindName(e.Kind) == item.Kind && string.Equals(e.Source, item.Name, StringComparison.OrdinalIgnoreCase)).MaxBy(e => e.CreatedUtc)?.FileName;
            if (haveLocal is not null)
            {
                plan.Add(new BundlePlanItem(item, BundleSource.Local, $"From {haveLocal} in the backup folder."));
                continue;
            }
            if (remote is null && remoteProblem is null)
            {
                try
                {
                    remote = offsite.Settings.Enabled ? (await offsite.ListAsync(bundle.OffsiteMachine, ct)).Backups : [];
                }
                catch (Exception ex) when (ex is WbmException or IOException)
                {
                    remoteProblem = ex.Message;
                }
            }
            var haveRemote = remote?.Where(b => b.Manifest.Kind == item.Kind && string.Equals(b.Manifest.Source, item.Name, StringComparison.OrdinalIgnoreCase))
                .MaxBy(b => b.Manifest.CreatedUtc);
            // This PC has no off-site destination yet, the bundle's has: once its settings are applied it can be looked at.
            if (haveRemote is null && remote is { Count: 0 } && !offsite.Settings.Enabled && bundle.Config.Settings.Offsite.Enabled)
            {
                plan.Add(new BundlePlanItem(item, BundleSource.OffsiteAfterSetup, "Not in the backup folder. The off-site destination in the bundle is looked at once its settings are applied."));
                continue;
            }
            plan.Add(haveRemote is not null
                ? new BundlePlanItem(item, BundleSource.Offsite, $"Download {haveRemote.Manifest.FileName} from the off-site copies first.")
                : new BundlePlanItem(item, BundleSource.Missing, remoteProblem is not null
                    ? $"Not in the backup folder, and the off-site destination couldn't be read: {remoteProblem}"
                    : item.BackupFile is null ? "It had no backup." : "Not in the backup folder or at the off-site destination."));
        }
        return plan;
    }

    private async Task<HashSet<string>> ExistingAsync(CancellationToken ct)
    {
        var keys = (await distros.ListAsync(ct)).Select(d => $"distro:{d.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (containers.IsAvailable)
        {
            try
            {
                foreach (var c in await wslc.ListContainersAsync(ct))
                    keys.Add($"container:{c.Name}");
                foreach (var i in await wslc.ListImagesAsync(ct))
                    keys.Add($"image:{i.Reference}");
                foreach (var v in await wslc.ListVolumesAsync(ct))
                    keys.Add($"volume:{v.Name}");
            }
            catch (Exception ex) when (ex is WbmException or NotSupportedException)
            {
            }
        }
        return keys;
    }

    // ---- doing it ----

    public async Task<BundleApplyResult> ApplyAsync(PcBundle bundle, BundleApplyOptions options, ScheduleService? schedules,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var steps = new List<string>();
        var problems = new List<string>();
        var reporter = new ProgressReporter(progress, _time);

        BundleSecrets? opened = null;
        if (options.Secrets && bundle.Sealed is { } sealedSecrets)
        {
            if (string.IsNullOrEmpty(options.Passphrase))
                throw new WbmException("This bundle holds secrets (encryption keys or alert tokens). Give its passphrase, or leave the secrets out.");
            opened = PcBundleFile.Unseal(bundle, options.Passphrase);
        }

        // 1. Settings (with the tokens back in, and this PC's own name for the off-site copies).
        var applied = settings.Current;
        if (!options.AcceptImportRisks && RisksOf(bundle, options, opened) is { Count: > 0 } risks)
            throw new ImportNeedsConfirmationException(risks);
        if (options.Settings)
        {
            applied = SettingsFor(bundle, options, opened);
            settings.Save(applied, replaceUnreadable: true);
            steps.Add("Settings replaced with the bundle's.");
            if (!Directory.Exists(Path.GetPathRoot(applied.BackupRoot) ?? applied.BackupRoot))
                problems.Add($"The backup folder {applied.BackupRoot} is on a drive this PC doesn't have. Give another with --backup-root.");
        }
        else if (options.BackupRoot is { } overriddenRoot || options.InstallRoot is not null)
        {
            applied = applied with { BackupRoot = options.BackupRoot ?? applied.BackupRoot, InstallRoot = options.InstallRoot ?? applied.InstallRoot };
            settings.Save(applied);
        }

        // 2. Secrets.
        if (opened is not null)
            steps.AddRange(PutSecretsBack(opened, options.Settings));
        else if (bundle.HasSecrets && options.Secrets is false)
            steps.Add("The secrets were left out as asked.");

        // 3. Schedules.
        if (options.Schedules && bundle.Config.Schedules.Count > 0)
        {
            if (schedules is null)
            {
                problems.Add("Schedules couldn't be set up here (Task Scheduler isn't available).");
            }
            else
            {
                var (created, skipped, failed) = await ConfigBackup.RestoreSchedulesAsync(bundle.Config, schedules, replace: false, options.DataDirectory, ct);
                steps.Add($"Schedules: {created.Count} created{(skipped.Count > 0 ? $", {skipped.Count} already here" : "")}{(failed.Count > 0 ? $", {failed.Count} failed" : "")}.");
                problems.AddRange(failed.Select(f => $"Schedule {f}"));
            }
        }

        // 4. WSL's own settings: brought when this PC has none; kept beside it when it has its own.
        if (options.WslConfig && bundle.WslConfig is { Length: > 0 } wslConfig && WslConfigPath is { } wslConfigPath)
            steps.Add(ApplyWslConfig(wslConfig, wslConfigPath, bundle.PcName));

        // 5. Bringing things back.
        var restored = new List<BundleItemResult>();
        if (options.Restore.Count > 0)
        {
            if (!Directory.Exists(Path.GetPathRoot(applied.InstallRoot) ?? applied.InstallRoot))
                problems.Add($"The install folder {applied.InstallRoot} is on a drive this PC doesn't have, so distros can't be restored there. Give another with --install-root.");
            var plan = await PlanAsync(bundle, applied.BackupRoot, ct);
            var chosen = plan.Where(p => options.Restore.Contains(p.Item.Key)).OrderBy(p => Order(p.Item.Kind)).ToList();
            var number = 0;
            foreach (var entry in chosen)
            {
                ct.ThrowIfCancellationRequested();
                number++;
                var prefix = $"({number} of {chosen.Count}) ";
                restored.Add(await RestoreOneAsync(bundle, entry, applied, options, prefix, progress, reporter, ct));
            }
            foreach (var missing in options.Restore.Except(plan.Select(p => p.Item.Key)))
                problems.Add($"'{missing}' isn't in the bundle.");
        }

        var result = new BundleApplyResult(steps, restored, problems);
        Log("bundle-apply", bundle.PcName, result.Succeeded, string.Join(" ", steps) + (restored.Count > 0 ? $" Brought back {restored.Count(r => r.Success)} of {restored.Count}." : ""));
        return result;
    }

    /// <summary>What the bundle's settings would make this PC do that is worth a look before saying yes (see <see cref="ImportReview"/>); none when settings aren't taken.</summary>
    public IReadOnlyList<string> ImportRisks(PcBundle bundle, BundleApplyOptions options)
    {
        BundleSecrets? opened = null;
        try
        {
            if (options.Secrets && bundle.Sealed is not null && !string.IsNullOrEmpty(options.Passphrase))
                opened = PcBundleFile.Unseal(bundle, options.Passphrase);
        }
        catch (WbmException)
        {
            // A wrong passphrase is reported when the bundle is applied; what is visible without the secrets is still worth showing.
        }
        return RisksOf(bundle, options, opened);
    }

    /// <summary>
    /// <see cref="ImportReview.Risks"/> for the settings, and what only the import itself knows (v0.14.1): the backup folder the bundle
    /// names (one given with the import is the user's own choice), and WSL's own settings written to this PC's profile.
    /// </summary>
    private List<string> RisksOf(PcBundle bundle, BundleApplyOptions options, BundleSecrets? opened)
    {
        var risks = new List<string>();
        if (options.Settings)
        {
            var applied = SettingsFor(bundle, options, opened);
            risks.AddRange(ImportReview.Risks(settings.Current, applied));
            if (string.IsNullOrWhiteSpace(options.BackupRoot) && !ImportReview.SamePath(applied.BackupRoot, settings.Current.BackupRoot))
                risks.Add($"Backups would go to {applied.BackupRoot} (now {settings.Current.BackupRoot})");
        }
        if (options.WslConfig && bundle.WslConfig is { Length: > 0 } wslConfig && WslConfigPath is { } path && !File.Exists(path))
            risks.Add($"WSL's own settings would be written to {path}: {ImportReview.Summarize(wslConfig)}");
        // v0.14.2: schedules that run with more than the user's normal rights, or with nobody there, are said too.
        if (options.Schedules)
            foreach (var schedule in bundle.Config.Schedules.Where(s => s.Elevated || s.RunWhenLoggedOff))
                risks.Add($"The schedule {schedule.Name} would run {(schedule.Elevated ? "with highest privileges" : "")}{(schedule.Elevated && schedule.RunWhenLoggedOff ? " and " : "")}{(schedule.RunWhenLoggedOff ? "while you're signed out" : "")}");
        return risks;
    }

    private AppSettings SettingsFor(PcBundle bundle, BundleApplyOptions options, BundleSecrets? opened)
    {
        var fromBundle = bundle.Config.Settings;
        // The alert addresses and tokens, back where they were. An address that is still the sealed stand-in (the secrets were left out) can't work, so it goes.
        var alerts = new Dictionary<string, List<AlertTarget>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (schedule, targets) in fromBundle.ScheduleAlerts ?? [])
        {
            var kept = opened?.Alerts.GetValueOrDefault(schedule);
            alerts[schedule] = (targets ?? [])
                .Select((t, i) => kept is not null && i < kept.Count && kept[i] is { } secret
                    ? t with { Url = secret.Url ?? t.Url, Token = secret.Token }
                    : t)
                .Where(t => t is not null && t.Url != PcBundleFile.SealedUrl && !string.IsNullOrWhiteSpace(t.Url))
                .ToList();
        }
        return fromBundle with
        {
            BackupRoot = string.IsNullOrWhiteSpace(options.BackupRoot) ? fromBundle.BackupRoot : Path.GetFullPath(options.BackupRoot),
            InstallRoot = string.IsNullOrWhiteSpace(options.InstallRoot) ? fromBundle.InstallRoot : Path.GetFullPath(options.InstallRoot),
            ScheduleAlerts = alerts,
            // Copies made here go under this PC's own name, not the old PC's.
            Offsite = fromBundle.Offsite with { Name = "" },
        };
    }

    private string? ReadWslConfig(List<string> notes)
    {
        if (WslConfigPath is not { } path || !File.Exists(path))
            return null;
        try
        {
            if (new FileInfo(path).Length > MaximumWslConfigBytes)
            {
                notes.Add($"{path} is too big to be WSL's settings, so it isn't in the bundle.");
                return null;
            }
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"WSL's settings ({path}) couldn't be read, so they aren't in the bundle: {ex.Message}");
            return null;
        }
    }

    private static string ApplyWslConfig(string text, string path, string fromPc)
    {
        var normalized = text.ReplaceLineEndings();
        try
        {
            if (!File.Exists(path))
            {
                AtomicFile.WriteAllText(path, normalized);
                return $"WSL's settings (.wslconfig) are the old PC's now. They apply once WSL restarts (wsl --shutdown, or a restart of Windows).";
            }
            if (File.ReadAllText(path).ReplaceLineEndings() == normalized)
                return "WSL's settings (.wslconfig) are already the same as the old PC's.";
            var beside = path + ".from-" + FileOps.SanitizeFileName(string.IsNullOrWhiteSpace(fromPc) ? "old-pc" : fromPc);
            AtomicFile.WriteAllText(beside, normalized);
            return $"This PC has WSL settings of its own (.wslconfig), so they were kept; the old PC's are in {beside} to compare.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"WSL's settings (.wslconfig) couldn't be written: {ex.Message}";
        }
    }

    private IEnumerable<string> PutSecretsBack(BundleSecrets opened, bool settingsApplied)
    {
        if (opened.OffsiteKey is { } keyText && opened.OffsiteKeyId is { } keyId)
        {
            var bytes = Convert.FromBase64String(keyText);
            if (bytes.Length != OffsiteKey.Size || new OffsiteKey(bytes).Id != keyId)
                throw new WbmException("The off-site key in the bundle is damaged, so nothing was put back.");
            secrets.Set(OffsiteKeyring.SecretName(keyId), bytes);
            yield return $"Off-site key {keyId} is on this PC.";
        }
        if (opened.BackupKey is { } backupKeyText && opened.BackupKeyId is { } backupKeyId)
        {
            var bytes = Convert.FromBase64String(backupKeyText);
            if (bytes.Length != OffsiteKey.Size || new OffsiteKey(bytes).Id != backupKeyId)
                throw new WbmException("The backup encryption key in the bundle is damaged, so nothing was put back.");
            secrets.Set(OffsiteKeyring.SecretName(backupKeyId), bytes);
            yield return $"The backup encryption key ({backupKeyId}) is on this PC: the encrypted backups open here.";
        }
        if (settingsApplied && opened.Alerts.Count > 0)
            yield return $"Alert addresses and tokens for {Format.Plural(opened.Alerts.Count, "schedule")} are back.";
    }

    private async Task<BundleItemResult> RestoreOneAsync(PcBundle bundle, BundlePlanItem entry, AppSettings applied, BundleApplyOptions options, string prefix,
        IProgress<OperationProgress>? progress, ProgressReporter reporter, CancellationToken ct)
    {
        var item = entry.Item;
        try
        {
            if (!entry.CanRestore)
                return new BundleItemResult(item, false, entry.Source == BundleSource.AlreadyHere ? "Already here; left alone." : entry.Detail);
            if (entry.Source == BundleSource.OffsiteAfterSetup)
                return new BundleItemResult(item, false, "The off-site destination isn't set up on this PC, and the bundle's settings weren't applied; apply them, or set up off-site copies, and try again.");
            reporter.Stage(OperationStage.Preparing, $"{prefix}{item.Kind} {item.Name}");
            var message = item.Kind == "distro"
                ? await RestoreDistroAsync(bundle, item, entry, applied, progress, ct)
                : await RestoreContainerItemAsync(bundle, item, entry, applied, options, progress, ct);
            return new BundleItemResult(item, true, message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One item going wrong, in any way, never ends the run half way: the settings are already replaced.
            return new BundleItemResult(item, false, ex is WbmException or IOException or UnauthorizedAccessException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<string> RestoreDistroAsync(PcBundle bundle, BundleItem item, BundlePlanItem entry, AppSettings applied, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        BackupEntry backup;
        if (entry.Source == BundleSource.Offsite)
        {
            var remote = await FindRemoteAsync(bundle, item, ct);
            var (path, _) = await offsite.FetchAsync(remote, applied.BackupRoot, progress, ct);
            backup = BackupCatalog.Load(path);
        }
        else
        {
            backup = new BackupCatalog(applied.BackupRoot).Scan().Where(e => e.Kind != BackupKind.Safety && string.Equals(e.DistroName, item.Name, StringComparison.OrdinalIgnoreCase))
                .MaxBy(e => e.CreatedUtc) ?? throw new WbmException($"The backup of {item.Name} isn't in {applied.BackupRoot} any more.");
        }
        await restore.RestoreAsNewAsync(new RestoreRequest { Backup = backup, DistroName = item.Name, VerifyFirst = true }, progress, ct);
        var note = "";
        if (item.IsDefault && registry.GetDefaultId() is null)
        {
            await manage.SetDefaultAsync(item.Name, ct);
            note = " It is the default distro, as before.";
        }
        return $"Restored from {backup.FileName}.{note}";
    }

    private async Task<string> RestoreContainerItemAsync(PcBundle bundle, BundleItem item, BundlePlanItem entry, AppSettings applied, BundleApplyOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        ContainerBackupEntry backup;
        if (entry.Source == BundleSource.Offsite)
        {
            var remote = await FindRemoteAsync(bundle, item, ct);
            var (path, _) = await offsite.FetchAsync(remote, applied.BackupRoot, progress, ct);
            backup = ContainerCatalog.Load(path);
        }
        else
        {
            backup = new ContainerCatalog(applied.BackupRoot).Scan()
                .Where(e => KindName(e.Kind) == item.Kind && string.Equals(e.Source, item.Name, StringComparison.OrdinalIgnoreCase)).MaxBy(e => e.CreatedUtc)
                ?? throw new WbmException($"The backup of {item.Name} isn't in {applied.BackupRoot} any more.");
        }
        var result = await containers.RestoreAsync(new ContainerRestoreRequest
        {
            Backup = backup,
            VerifyFirst = true,
            // The container comes back as itself, created but not started.
            RecreateAs = backup.CanRecreateContainer ? backup.Source : null,
            VolumeName = backup.Kind == ContainerBackupKind.Volume ? backup.Source : null,
            AllowHostAccess = options.AllowContainerHostAccess,
            ConfirmHostAccess = options.ConfirmContainerHostAccess is { } ask ? items => ask($"{item.Kind} {item.Name}", items) : null,
        }, progress, ct);
        return result.Message;
    }

    private async Task<RemoteBackup> FindRemoteAsync(PcBundle bundle, BundleItem item, CancellationToken ct) =>
        (await offsite.ListAsync(bundle.OffsiteMachine, ct)).Backups
            .Where(b => b.Manifest.Kind == item.Kind && string.Equals(b.Manifest.Source, item.Name, StringComparison.OrdinalIgnoreCase))
            .MaxBy(b => b.Manifest.CreatedUtc)
        ?? throw new WbmException($"The off-site copy of {item.Name} has gone.");

    /// <summary>Distros first, then images and volumes, containers last: a container needs what it mounts to be there.</summary>
    private static int Order(string kind) => kind switch { "distro" => 0, "image" => 1, "volume" => 2, _ => 3 };

    private static string KindName(ContainerBackupKind kind) => kind switch { ContainerBackupKind.Image => "image", ContainerBackupKind.Volume => "volume", _ => "container" };

    private void Log(string operation, string target, bool success, string message) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, success, message));
}
