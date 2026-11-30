using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Offsite;

/// <summary>What the second copy looks like right now, for the status line and the Off-site page.</summary>
public sealed record OffsiteStatus(
    bool Enabled,
    string Description,
    int Copies,
    long Bytes,
    DateTimeOffset? Newest,
    int NotCopied,
    IReadOnlyList<string> Problems,
    string? Error)
{
    /// <summary>This PC's copies as found (null when off, or when the destination couldn't be reached).</summary>
    public OffsiteListing? Listing { get; init; }
}

/// <summary>A backup on this PC that the off-site service looks at.</summary>
internal sealed record LocalItem(
    string FilePath, string Kind, string Group, string Source, DateTimeOffset CreatedUtc, bool Pinned, string? Sha256, long Size, JsonNode? Metadata)
{
    public string FileName => Path.GetFileName(FilePath);

    /// <summary>The chain of incremental backups it is in (from its sidecar), and its place in it.</summary>
    public string? ChainId => Metadata?["chain"]?["id"]?.GetValue<string>();
    public int? ChainLevel => Metadata?["chain"]?["level"]?.GetValue<int>();
}

/// <summary>
/// The second copy of the backups. Each backup goes to <c>&lt;location&gt;/&lt;PC&gt;/&lt;group&gt;/&lt;file&gt;</c> (with <c>.wbme</c> added
/// when encrypted) and gets a note (<c>.json</c>) once it has been checked:
/// <list type="number">
/// <item>The file is sent to <c>file.partial</c>. If that is interrupted, the next try continues from where it got to.</item>
/// <item>It is read back and its SHA-256 compared with what was sent (unless that's switched off).</item>
/// <item>Only then is it renamed, and the note written, last, the same way.</item>
/// </list>
/// So whatever has a note is complete and was checked. The copy has its own retention rules.
/// </summary>
public sealed class OffsiteService
{
    private const int MaxDepth = 4;
    private static readonly TimeSpan StalePartialAge = TimeSpan.FromDays(7);

    private readonly Func<AppSettings> _settings;
    private readonly ISecretStore _secrets;
    private readonly Func<OffsiteSettings, IOffsiteStore> _open;
    private readonly ActivityLog? _activity;
    private readonly TimeProvider _time;

    public OffsiteService(Func<AppSettings> settings, ISecretStore secrets, Func<OffsiteSettings, IOffsiteStore>? open = null,
        ActivityLog? activity = null, TimeProvider? time = null)
    {
        _settings = settings;
        _secrets = secrets;
        _open = open ?? (s => new FolderStore(s.Location));
        _activity = activity;
        _time = time ?? TimeProvider.System;
        Keys = new OffsiteKeyring(secrets);
    }

    public OffsiteKeyring Keys { get; }

    public ISecretStore Secrets => _secrets;

    /// <summary>How long to wait before trying a failed transfer again.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    internal int Attempts { get; set; } = 3;

    public OffsiteSettings Settings => _settings().Offsite;

    /// <summary>Off-site copies are switched on and set up.</summary>
    public bool IsReady => Settings is { Enabled: true } s && s.Validate() is null;

    /// <summary>
    /// v0.14: off-site copies are no longer encrypted on their own; a backup goes as it is, encrypted when backup encryption is on.
    /// Settings that still ask for the old encryption, with backup encryption off, would send plain copies where encrypted ones
    /// were asked for: those copy nothing until the choice is made again. Null when copies can go.
    /// </summary>
    /// <summary>Why a backup that isn't encrypted wasn't copied while off-site copies are still to be encrypted (the setting from before v0.14).</summary>
    public const string UnencryptedLeftOut = "not copied: it isn't encrypted (it was made before encryption was turned on), and off-site copies were set to be encrypted. " +
                                             "'wbm offsite set --plain' sends such backups as they are.";

    public string? OldEncryptionProblem => Settings is { Encrypt: true } && !_settings().Encryption.Enabled
        ? "Off-site copies used to be encrypted on their own. Since v0.14 a copy is the backup as it is, encrypted when backup encryption is on, " +
          "and backup encryption is off, so nothing was copied. Turn on encryption (Settings → Encryption, or 'wbm encryption on'), " +
          "or save the off-site settings again (Off-site page, or 'wbm offsite set --plain') to send the backups unencrypted."
        : null;

    public IOffsiteStore Open(OffsiteSettings? settings = null) => _open(settings ?? Settings);

    // ---- testing the destination ----

    /// <summary>Writes, reads back and removes a small file at the destination. Problems come back in the result.</summary>
    public async Task<OffsiteTestResult> TestAsync(OffsiteSettings candidate, CancellationToken cancellationToken = default)
    {
        if (candidate.Validate() is { } invalid)
            return new OffsiteTestResult(false, invalid, []);

        using var store = _open(candidate);
        try
        {
            var folder = candidate.FolderName;
            await store.EnsureDirectoryAsync(folder, cancellationToken);
            var testFile = RemotePath.Combine(folder, $".wbm-write-test-{Guid.NewGuid():N}");
            var content = RandomNumberGenerator.GetBytes(4096);
            await using (var write = await store.OpenWriteAsync(testFile, 0, cancellationToken))
                await write.WriteAsync(content, cancellationToken);
            try
            {
                await using var read = await store.OpenReadAsync(testFile, 0, cancellationToken);
                var back = new byte[content.Length + 1];
                var got = await OffsiteCrypto.ReadFullAsync(read, back, cancellationToken);
                if (got != content.Length || !back.AsSpan(0, got).SequenceEqual(content))
                    return new OffsiteTestResult(false, $"What was written to the {store.Description} didn't read back the same.", []);
            }
            finally
            {
                await store.DeleteAsync(testFile, cancellationToken);
            }
            var machines = await store.ListDirectoriesAsync("", cancellationToken);
            return new OffsiteTestResult(true, $"It works: the {store.Description} can be written to and read from.", machines);
        }
        catch (WbmException ex)
        {
            return new OffsiteTestResult(false, ex.Message, []);
        }
    }

    // ---- what is there ----

    /// <summary>The names of the PC folders at the destination.</summary>
    public async Task<IReadOnlyList<string>> MachinesAsync(CancellationToken cancellationToken = default)
    {
        using var store = _open(RequireReady());
        return (await store.ListDirectoriesAsync("", cancellationToken)).Where(n => !n.StartsWith('.') && RemotePath.IsSafeName(n)).ToList();
    }

    /// <summary>The copies of one PC (this one, by default).</summary>
    public async Task<OffsiteListing> ListAsync(string? machine = null, CancellationToken cancellationToken = default)
    {
        var s = RequireReady();
        using var store = _open(s);
        return await ListAsync(store, machine ?? s.FolderName, cancellationToken);
    }

    /// <summary>
    /// Every copy of one PC at the destination. Its folders are walked (down to <see cref="MaxDepth"/>) and each file sorted: a note with
    /// its backup beside it is a copy; a note in the wrong place, one whose backup is missing, or one that can't be read is a problem; a
    /// <c>.partial</c> file, or a backup without its note, is unfinished, and a <c>.partial</c> older than <see cref="StalePartialAge"/> is
    /// also stale, for clean-up to remove.
    /// </summary>
    internal async Task<OffsiteListing> ListAsync(IOffsiteStore store, string machine, CancellationToken cancellationToken)
    {
        var backups = new List<RemoteBackup>();
        var problems = new List<string>();
        var unfinished = new List<string>();
        var stale = new List<string>();
        await WalkAsync(machine, 0);
        return new OffsiteListing(backups.OrderByDescending(b => b.Manifest.CreatedUtc).ToList(), problems, unfinished) { StalePartials = stale };

        async Task WalkAsync(string directory, int depth)
        {
            var files = await store.ListFilesAsync(directory, cancellationToken);
            var names = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var file in files)
            {
                var path = RemotePath.Combine(directory, file.Name);
                if (file.Name.EndsWith(".partial", StringComparison.Ordinal))
                {
                    unfinished.Add(path);
                    if (_time.GetUtcNow() - file.LastWriteUtc > StalePartialAge)
                        stale.Add(path);
                }
                else if (file.Name.EndsWith(BackupCatalog.MetadataSuffix, StringComparison.Ordinal) && !file.Name.StartsWith('.'))
                {
                    try
                    {
                        var manifest = await ReadManifestAsync(store, path, cancellationToken);
                        var backup = new RemoteBackup(machine, manifest);
                        var missing = names.Contains(manifest.RemoteFileName) ? null : manifest.RemoteFileName;
                        if (!string.Equals(backup.ManifestPath, path, StringComparison.Ordinal))
                            problems.Add($"{path}: the note isn't where its backup belongs.");
                        else if (missing is not null)
                            problems.Add($"{path}: its backup file ({missing}) is missing.");
                        else
                            backups.Add(backup);
                    }
                    catch (Exception ex) when (ex is JsonException or ArgumentException or WbmException and not OffsiteIoException)
                    {
                        problems.Add($"{path}: {ex.Message}");
                    }
                }
                else if ((file.Name.EndsWith(OffsiteManifest.EncryptedSuffix, StringComparison.Ordinal) || BackupFormatExtensions.FromPath(file.Name) is not null)
                         && !names.Contains(file.Name + BackupCatalog.MetadataSuffix))
                {
                    unfinished.Add(path); // data without its note: not finished (or its note was removed)
                }
            }
            if (depth >= MaxDepth)
                return;
            foreach (var sub in await store.ListDirectoriesAsync(directory, cancellationToken))
            {
                if (!RemotePath.IsSafeName(sub))
                {
                    problems.Add($"{RemotePath.Combine(directory, sub)}: a folder name that can't be used here; skipped.");
                    continue;
                }
                await WalkAsync(RemotePath.Combine(directory, sub), depth + 1);
            }
        }
    }

    private static async Task<OffsiteManifest> ReadManifestAsync(IOffsiteStore store, string path, CancellationToken cancellationToken)
    {
        await using var stream = await store.OpenReadAsync(path, 0, cancellationToken);
        var manifest = await JsonSerializer.DeserializeAsync<OffsiteManifest>(stream, WbmJson.Options, cancellationToken)
                       ?? throw new JsonException("The note is empty.");
        if (manifest.Tool != "WslBackupManager" || manifest.SchemaVersion > 1)
            throw new JsonException(manifest.SchemaVersion > 1 ? "The note is from a newer version; update the app." : "That isn't a note from WSL Backup Manager.");
        RemotePath.Check(manifest.Group);
        if (manifest.Encrypted && (manifest.KeyId is not { Length: 16 } keyId || !keyId.All(char.IsAsciiHexDigitLower)))
            throw new JsonException("The note of an encrypted copy has no valid key id.");
        if (manifest.FileName.IndexOfAny(['/', '\\', ':']) >= 0 || manifest.FileName is "" or "." or ".." || BackupFormatExtensions.FromPath(manifest.FileName) is null)
            throw new JsonException($"The note names a file ('{manifest.FileName}') that isn't a backup.");
        // Copies in parts were made over SFTP (before v0.14), which this version doesn't reach.
        if (manifest.Parts is { Count: > 0 })
            throw new JsonException("This copy was sent in parts over SFTP by an older version; this version can't read it.");
        return manifest;
    }

    /// <summary>How the second copy stands, without throwing: a problem reaching it is in <see cref="OffsiteStatus.Error"/>.</summary>
    public async Task<OffsiteStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        var s = Settings;
        if (!s.Enabled || s.Validate() is not null)
            return new OffsiteStatus(false, s.Describe(), 0, 0, null, 0, [], null);
        try
        {
            using var store = _open(s);
            var listing = await ListAsync(store, s.FolderName, cancellationToken);
            var current = PickLive(listing.Backups).Live;
            var local = GatherLocal(s);
            var wanted = Wanted(local, listing.Backups, s.Retention);
            var notCopied = local.Count(item => wanted.Contains((item.Group, item.FileName)) && !(current.TryGetValue((item.Group, item.FileName), out var remote) && IsCurrent(remote, item)));
            return new OffsiteStatus(true, store.Description, listing.Backups.Count, listing.Bytes, listing.Backups.Select(b => (DateTimeOffset?)b.Manifest.CreatedUtc).Max(),
                notCopied, listing.Problems, null) { Listing = listing };
        }
        catch (WbmException ex)
        {
            return new OffsiteStatus(true, s.Describe(), 0, 0, null, 0, [], ex.Message);
        }
    }

    // ---- copying ----

    /// <summary>Copies what isn't there yet (or has changed), then applies the copy's retention rules.</summary>
    /// <summary>
    /// The second copy after a backup: whatever isn't at the destination yet, including backups an earlier run couldn't send. Null when
    /// off-site copies are off or not automatic. One place for the command line, schedules and the app (v0.16.3: the app made no copy
    /// after its own backups, whatever "Copy after every backup" said). A copy that fails is reported, not thrown: the backup stands.
    /// </summary>
    public async Task<OffsiteAfterBackup?> CopyAfterBackupAsync(IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Settings is not { Enabled: true, Auto: true })
            return null;
        try
        {
            var result = await CopyAsync(prune: true, progress, cancellationToken);
            var lines = new List<string> { "Off-site: " + result.Summary };
            lines.AddRange(result.Failed.Select(f => $"Off-site copy of {f.Item} failed: {f.Message}"));
            lines.AddRange(result.PruneFailed.Select(f => $"Off-site clean-up failed ({f.Item}): {f.Message}"));
            return new OffsiteAfterBackup(!result.Succeeded, lines, result);
        }
        catch (WbmException ex)
        {
            return new OffsiteAfterBackup(true, [$"Off-site copy failed: {ex.Message}"], null);
        }
    }

    public async Task<OffsiteSyncResult> CopyAsync(bool prune = true, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var s = RequireReady();
        if (OldEncryptionProblem is { } old)
            throw new WbmException(old);
        using var gate = OffsiteGate.Enter(s);
        var reporter = new ProgressReporter(progress, _time);
        reporter.Stage(OperationStage.Preparing, $"Looking at the {s.Describe()}");
        using var store = _open(s);
        await store.EnsureDirectoryAsync(s.FolderName, cancellationToken);
        var listing = await ListAsync(store, s.FolderName, cancellationToken);
        var (existing, extras) = PickLive(listing.Backups);
        var extrasByKey = extras.ToLookup(b => (b.Manifest.Group, b.Manifest.FileName));

        var copied = new List<string>();
        var failed = new List<OffsiteProblem>();
        int upToDate = 0, refreshed = 0;
        long bytes = 0;
        var local = GatherLocal(s);
        // One plan over this PC's backups and what is already there decides both what to send and what to remove, so what
        // the rules would remove is never sent only to be removed again.
        var wanted = Wanted(local, listing.Backups, s.Retention);
        var leftOut = 0;
        // Newest first; a chain's full backup before its increments, so that what reaches the destination first is what the rest needs.
        // A distro renamed on this PC: its copies move to the new name's folder instead of being sent again.
        var moved = await FollowRenamesAsync(store, s, local, existing, extrasByKey, cancellationToken);
        var chainStart = local.Where(i => i.ChainId is not null).GroupBy(i => (i.Group, i.ChainId)).ToDictionary(g => g.Key, g => g.Min(i => i.CreatedUtc));
        var todo = local.OrderByDescending(i => i.ChainId is null ? i.CreatedUtc : chainStart[(i.Group, i.ChainId)]).ThenBy(i => i.ChainLevel ?? 0).ToList();
        foreach (var item in todo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            existing.TryGetValue((item.Group, item.FileName), out var remote);
            if (!wanted.Contains((item.Group, item.FileName)))
            {
                leftOut++;
                continue;
            }
            if (remote is not null && IsCurrent(remote, item))
            {
                if (!moved.Contains((item.Group, item.FileName)))
                    upToDate++;
                if (remote.Manifest.Pinned != item.Pinned)
                {
                    remote.Manifest.Pinned = item.Pinned;
                    await WriteManifestAsync(store, remote.ManifestPath, remote.Manifest, cancellationToken);
                    refreshed++;
                }
                // What an interrupted replacement left behind (an older note for the same backup).
                foreach (var leftover in extrasByKey[(item.Group, item.FileName)])
                    await RemoveAsync(store, leftover, KeepOf(remote), cancellationToken);
                continue;
            }
            // Copies were asked to be encrypted (before v0.14): a backup made before backup encryption was on isn't sent in the clear.
            if (s.Encrypt && !BackupEncryption.HasSuffix(item.FilePath))
            {
                failed.Add(new OffsiteProblem($"{item.Source}: {item.FileName}", UnencryptedLeftOut));
                continue;
            }
            try
            {
                // A copy about to be written over (same names, changed content) isn't a finished copy any more: its note goes first.
                var newNote = RemotePath.Combine(s.FolderName, item.Group, item.FileName) + BackupCatalog.MetadataSuffix;
                if (remote is not null && remote.ManifestPath == newNote)
                    await store.DeleteAsync(remote.ManifestPath, cancellationToken);
                var made = await UploadWithRetryAsync(store, s, item, reporter, cancellationToken);
                copied.Add($"{item.Source}: {item.FileName}");
                bytes += made.RemoteSize;
                Log("offsite", item.Source, true, $"Copied {item.FileName} to the {store.Description} ({Format.Bytes(made.RemoteSize)}).");
                // An older copy of the same backup (an encrypted one from before v0.14, say) is replaced now that the new one is complete,
                // but never by deleting what was just written: whatever the two have in common stays.
                var keep = KeepOf(new RemoteBackup(s.FolderName, made));
                if (remote is not null)
                    await RemoveAsync(store, remote, keep, cancellationToken);
                foreach (var leftover in extrasByKey[(item.Group, item.FileName)])
                    await RemoveAsync(store, leftover, keep, cancellationToken);
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                failed.Add(new OffsiteProblem($"{item.Source}: {item.FileName}", ex.Message));
                Log("offsite", item.Source, false, $"Couldn't copy {item.FileName} to the {store.Description}: {ex.Message}");
            }
        }

        var pruned = new List<string>();
        var pruneFailed = new List<OffsiteProblem>();
        // A copy that failed may be the newer one an older copy is waiting to be replaced by: don't remove anything then.
        var pruneSkipped = prune && failed.Count > 0;
        if (prune && !pruneSkipped)
        {
            reporter.Stage(OperationStage.Preparing, "Applying the off-site copy's retention rules");
            try
            {
                var after = await ListAsync(store, s.FolderName, cancellationToken);
                foreach (var stalePartial in after.StalePartials)
                    await store.DeleteAsync(stalePartial, cancellationToken);
                await PruneCoreAsync(store, after, GatherLocal(s), s.Retention, pruned, pruneFailed, cancellationToken);
            }
            catch (Exception ex) when (ex is WbmException)
            {
                pruneFailed.Add(new OffsiteProblem("clean-up", ex.Message));
            }
        }
        reporter.Report(new OperationProgress(OperationStage.Done, "Off-site copy done"), force: true);
        return new OffsiteSyncResult(copied, upToDate, refreshed, failed, pruned, pruneFailed, bytes) { LeftOut = leftOut, PruneSkipped = pruneSkipped, Moved = moved.Count };
    }

    private const string RenamingSuffix = ".wbm-renaming";

    /// <summary>
    /// v0.12.1: copies that a renamed distro's backups already have under its old name (the same file name and checksum, in a folder no
    /// backup on this PC belongs to any more) are moved to the new name's folder, notes and all, instead of being sent again. A copy that
    /// can't be moved is left where it is and the backup is sent as usual. Returns the backups whose copies were moved.
    /// </summary>
    private async Task<HashSet<(string Group, string FileName)>> FollowRenamesAsync(IOffsiteStore store, OffsiteSettings s, IReadOnlyList<LocalItem> local,
        Dictionary<(string Group, string FileName), RemoteBackup> existing, ILookup<(string Group, string FileName), RemoteBackup> extrasByKey, CancellationToken ct)
    {
        var moved = new HashSet<(string Group, string FileName)>();
        var groupsHere = local.Select(i => i.Group).ToHashSet(StringComparer.Ordinal);
        var plan = new List<(LocalItem Item, RemoteBackup From)>();
        foreach (var item in local.Where(i => i.Kind == "distro" && i.Sha256 is not null && !existing.ContainsKey((i.Group, i.FileName))))
        {
            var from = existing.Values.FirstOrDefault(r => r.Manifest.Kind == "distro" && r.Manifest.FileName == item.FileName
                && !string.Equals(r.Manifest.Group, item.Group, StringComparison.Ordinal) && !groupsHere.Contains(r.Manifest.Group)
                && string.Equals(r.Manifest.SourceSha256, item.Sha256, StringComparison.OrdinalIgnoreCase)
                && !plan.Any(p => ReferenceEquals(p.From, r)));
            if (from is not null)
                plan.Add((item, from));
        }
        if (plan.Count == 0)
            return moved;

        var oldFolders = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<LocalItem, RemoteBackup>();
        foreach (var (item, from) in plan)
        {
            oldFolders.Add(from.Folder);
            existing.Remove((from.Manifest.Group, from.Manifest.FileName));
            foreach (var leftover in extrasByKey[(from.Manifest.Group, from.Manifest.FileName)])
                await TryAsync(() => RemoveAsync(store, leftover, ct));
            current[item] = from;
        }

        // A change of case only goes through a folder of its own first: a Windows folder keeps its case whatever is moved into it, so the
        // old one has to be empty, and gone, before the new one is made.
        foreach (var item in plan.Where(p => string.Equals(p.From.Manifest.Group, p.Item.Group, StringComparison.OrdinalIgnoreCase)).Select(p => p.Item).ToList())
        {
            if (await TryMoveAsync(item, item.Group + RenamingSuffix))
                oldFolders.Add(current[item].Folder);
            else
                current.Remove(item);
        }
        foreach (var folder in oldFolders.Where(f => !f.EndsWith(RenamingSuffix, StringComparison.Ordinal)))
            await TryAsync(() => store.RemoveDirectoryIfEmptyAsync(folder, ct));

        foreach (var item in current.Keys.ToList())
        {
            if (await TryMoveAsync(item, item.Group))
            {
                existing[(item.Group, item.FileName)] = current[item];
                moved.Add((item.Group, item.FileName));
            }
        }
        foreach (var folder in oldFolders)
            await TryAsync(() => store.RemoveDirectoryIfEmptyAsync(folder, ct));
        if (moved.Count > 0)
            Log("offsite", string.Join(", ", plan.Where(p => moved.Contains((p.Item.Group, p.Item.FileName))).Select(p => p.Item.Source).Distinct()), true,
                $"Moved {moved.Count} {(moved.Count == 1 ? "copy" : "copies")} to the new name of a renamed distro at the {store.Description}, instead of copying them again.");
        return moved;

        async Task<bool> TryMoveAsync(LocalItem item, string group)
        {
            var from = current[item];
            try
            {
                current[item] = await MoveCopyAsync(store, s, from, group, item.Source, ct);
                return true;
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                Log("offsite", item.Source, false, $"Couldn't move the copy of {item.FileName} from {from.Manifest.Group} to {group} at the {store.Description} ({ex.Message}); it is copied again instead.");
                return false;
            }
        }

        static async Task TryAsync(Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                // tidying only: what's left is listed, and dealt with by the next run
            }
        }
    }

    /// <summary>Moves one copy's files to another folder, writes its note there and removes the old one; on a failure, what was moved goes back.</summary>
    private static async Task<RemoteBackup> MoveCopyAsync(IOffsiteStore store, OffsiteSettings s, RemoteBackup from, string group, string source, CancellationToken ct)
    {
        var m = from.Manifest;
        var folder = RemotePath.Combine(s.FolderName, group);
        await store.EnsureDirectoryAsync(folder, ct);
        var moves = from.DataPaths.Select(p => (From: p, To: RemotePath.Combine(folder, RemotePath.NameOf(p)))).ToList();
        foreach (var (_, to) in moves)
        {
            if (await store.StatAsync(to, ct) is not null)
                throw new WbmException($"{to} is there already.");
        }
        var manifest = m with
        {
            Group = group,
            Source = source,
            SealedIn = m.Encrypted && m.CryptoGroup != group ? m.CryptoGroup : null,
            Metadata = m.Metadata is { } plain && FollowName("distro", source, plain.GetRawText()) is { } text ? JsonDocument.Parse(text).RootElement.Clone() : m.Metadata,
        };
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var move in moves)
            {
                await store.MoveAsync(move.From, move.To, ct);
                done.Add(move);
            }
            await WriteManifestAsync(store, RemotePath.Combine(folder, m.RemoteFileName) + BackupCatalog.MetadataSuffix, manifest, ct);
        }
        catch
        {
            foreach (var (back, to) in done)
            {
                try
                {
                    await store.MoveAsync(to, back, CancellationToken.None);
                }
                catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
                {
                    // the old note then lists a missing file, which the listing reports
                }
            }
            throw;
        }
        await store.DeleteAsync(from.ManifestPath, ct);
        return new RemoteBackup(from.Machine, manifest);
    }

    /// <summary>A distro's sidecar as brought back or moved: under the name its copy is now kept under (it was renamed since), else as it was.</summary>
    private static string? FollowName(OffsiteManifest m, string? sidecar) => FollowName(m.Kind, m.Source, sidecar);

    private static string? FollowName(string kind, string source, string? sidecar)
    {
        if (sidecar is null || kind != "distro" || source.Length == 0)
            return sidecar;
        try
        {
            if (JsonNode.Parse(sidecar) is JsonObject note && note["distroName"]?.GetValue<string>() is { } name && name != source)
            {
                note["distroName"] = source;
                return note.ToJsonString(WbmJson.Options);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // not a note we can read: it stays as it was
        }
        return sidecar;
    }

    /// <summary>One live copy of each backup, the newest. The others are what an interrupted replacement left.</summary>
    private static (Dictionary<(string Group, string FileName), RemoteBackup> Live, List<RemoteBackup> Extras) PickLive(IEnumerable<RemoteBackup> all)
    {
        var live = new Dictionary<(string Group, string FileName), RemoteBackup>();
        var extras = new List<RemoteBackup>();
        foreach (var group in all.GroupBy(b => (b.Manifest.Group, b.Manifest.FileName)))
        {
            var ordered = group.OrderByDescending(b => b.Manifest.CopiedUtc).ToList();
            live[group.Key] = ordered[0];
            extras.AddRange(ordered.Skip(1));
        }
        return (live, extras);
    }

    private static HashSet<string> KeepOf(RemoteBackup backup) => [backup.ManifestPath, .. backup.DataPaths];

    private async Task<OffsiteManifest> UploadWithRetryAsync(IOffsiteStore store, OffsiteSettings s, LocalItem item, ProgressReporter reporter, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await UploadAsync(store, s, item, reporter, ct);
            }
            catch (OffsiteIoException) when (attempt < Attempts)
            {
                reporter.Stage(OperationStage.Uploading, $"Trying {item.FileName} again ({attempt + 1} of {Attempts})");
                if (RetryDelay > TimeSpan.Zero)
                    await Task.Delay(RetryDelay, ct);
            }
        }
    }

    private async Task<OffsiteManifest> UploadAsync(IOffsiteStore store, OffsiteSettings s, LocalItem item, ProgressReporter reporter, CancellationToken ct)
    {
        var folder = RemotePath.Combine(s.FolderName, item.Group);
        var dataPath = RemotePath.Combine(folder, item.FileName);
        await store.EnsureDirectoryAsync(folder, ct);

        var plainLength = new FileInfo(item.FilePath).Length;
        var expected = plainLength;
        var sourceSha = item.Sha256;
        if (sourceSha is null)
        {
            reporter.Stage(OperationStage.Hashing, $"Computing the checksum of {item.FileName}");
            sourceSha = await Hashing.Sha256Async(item.FilePath, n => reporter.Report(new OperationProgress(OperationStage.Hashing, $"Computing the checksum of {item.FileName}", n, plainLength)), ct);
        }

        var label = $"Copying {item.FileName} off-site";
        reporter.Report(new OperationProgress(OperationStage.Uploading, label, 0, expected), force: true);
        var remoteSha = await UploadSingleAsync(store, s, item, dataPath, sourceSha, expected, label, reporter, ct);

        var manifest = new OffsiteManifest
        {
            ToolVersion = WbmInfo.Version,
            Kind = item.Kind,
            Group = item.Group,
            FileName = item.FileName,
            Source = item.Source,
            CreatedUtc = item.CreatedUtc,
            Pinned = item.Pinned,
            ChainId = item.ChainId,
            ChainLevel = item.ChainLevel,
            SourceSha256 = sourceSha,
            SourceSize = plainLength,
            RemoteSha256 = remoteSha,
            RemoteSize = expected,
            CopiedUtc = _time.GetUtcNow(),
            CopiedFrom = Environment.MachineName,
        };
        if (item.Metadata is not null)
            manifest.Metadata = JsonDocument.Parse(item.Metadata.ToJsonString()).RootElement.Clone();
        await WriteManifestAsync(store, dataPath + BackupCatalog.MetadataSuffix, manifest, ct);
        return manifest;
    }

    /// <summary>Sends the backup to <paramref name="sink"/>. Returns its SHA-256 as read.</summary>
    private static async Task<string> ProduceAsync(LocalItem item, Stream sink, CancellationToken ct)
    {
        await using var local = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        using var reading = new HashingReadStream(local);
        await reading.CopyToAsync(sink, 1 << 20, ct);
        return reading.FinishHash();
    }

    /// <summary>One file, continued where an interrupted upload stopped: the same bytes are made again and the ones already there skipped.</summary>
    private async Task<string> UploadSingleAsync(IOffsiteStore store, OffsiteSettings s, LocalItem item, string dataPath, string sourceSha,
        long expected, string label, ProgressReporter reporter, CancellationToken ct)
    {
        var partialPath = dataPath + ".partial";
        var already = await store.StatAsync(partialPath, ct);
        var offset = already is { Length: > 0 } && already.Length <= expected ? already.Length : 0;
        if (offset > 0)
            reporter.Report(new OperationProgress(OperationStage.Uploading, $"{label} (continuing from {Format.Bytes(offset)})", offset, expected), force: true);

        string remoteSha;
        string actualSourceSha;
        long total;
        await using (var remote = await store.OpenWriteAsync(partialPath, offset, ct))
        {
            var sink = new ResumeSink(remote, offset, done => reporter.Report(new OperationProgress(OperationStage.Uploading, label, done, expected)));
            actualSourceSha = await ProduceAsync(item, sink, ct);
            await remote.FlushAsync(ct);
            remoteSha = sink.FinishHash();
            total = sink.Total;
        }
        if (total != expected)
        {
            await store.DeleteAsync(partialPath, ct);
            throw new WbmException($"{item.FileName} changed while it was being copied (it is {total} bytes now, was {expected}).");
        }
        if (!string.Equals(actualSourceSha, sourceSha, StringComparison.OrdinalIgnoreCase))
        {
            await store.DeleteAsync(partialPath, ct);
            throw new WbmException($"{item.FileName} doesn't match its own checksum, so it was not copied. It may be damaged: verify it on the Backups page.");
        }

        if (await store.StatAsync(partialPath, ct) is not { } sent || sent.Length != expected)
        {
            var have = (await store.StatAsync(partialPath, ct))?.Length ?? 0;
            await store.DeleteAsync(partialPath, ct);
            throw new OffsiteIoException($"The {store.Description} has {have} of the {expected} bytes of {item.FileName}.");
        }
        if (s.VerifyReadBack)
        {
            var readLabel = $"Checking the copy of {item.FileName}";
            reporter.Report(new OperationProgress(OperationStage.Verifying, readLabel, 0, expected), force: true);
            var readSha = await HashRemoteAsync(store, partialPath, n => reporter.Report(new OperationProgress(OperationStage.Verifying, readLabel, n, expected)), ct);
            if (!string.Equals(readSha, remoteSha, StringComparison.Ordinal))
            {
                await store.DeleteAsync(partialPath, ct); // start again from nothing: some of it was damaged on the way
                throw new OffsiteIoException($"The copy of {item.FileName} didn't read back the same as what was sent.");
            }
        }
        await store.MoveAsync(partialPath, dataPath, ct);
        return remoteSha;
    }

    private static async Task<string> HashRemoteAsync(IOffsiteStore store, string path, Action<long>? progress, CancellationToken ct)
    {
        await using var back = await store.OpenReadAsync(path, 0, ct);
        return await HashStreamAsync(back, progress, ct);
    }

    /// <summary>What an encrypted copy is bound to (its group and name), so it can't be passed off as another.</summary>
    private static byte[] ContextOf(string group, string fileName) => System.Text.Encoding.UTF8.GetBytes($"copy|{group}/{fileName}");

    private static byte[] MetadataContextOf(string group, string fileName) => System.Text.Encoding.UTF8.GetBytes($"note|{group}/{fileName}");

    private async Task<string> UnsealAsync(string sealedText, string group, string fileName, CancellationToken ct)
    {
        using var output = new MemoryStream();
        await OffsiteCrypto.DecryptAsync(new MemoryStream(Convert.FromBase64String(sealedText)), output, Keys.Find, null, ct, MetadataContextOf(group, fileName));
        return System.Text.Encoding.UTF8.GetString(output.ToArray());
    }

    private static async Task WriteManifestAsync(IOffsiteStore store, string manifestPath, OffsiteManifest manifest, CancellationToken ct)
    {
        var partial = manifestPath + ".partial";
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, WbmJson.Options));
        await using (var write = await store.OpenWriteAsync(partial, 0, ct))
        {
            await write.WriteAsync(bytes, ct);
            await write.FlushAsync(ct);
        }
        await store.MoveAsync(partial, manifestPath, ct);
    }

    /// <summary>
    /// The copy has the same content. One encrypted on its own before v0.14 counts too: it is the same backup, still readable with
    /// its key, so it isn't sent again.
    /// </summary>
    private static bool IsCurrent(RemoteBackup remote, LocalItem item)
    {
        var m = remote.Manifest;
        return item.Sha256 is not null && m.SourceSha256 is not null
            ? string.Equals(item.Sha256, m.SourceSha256, StringComparison.OrdinalIgnoreCase)
            : m.SourceSize == item.Size;
    }

    private List<LocalItem> GatherLocal(OffsiteSettings s)
    {
        var root = _settings().BackupRoot;
        var items = new List<LocalItem>();
        // Safety backups stay on this PC, except the one taken before a distro was deleted: after the delete it is the only copy of that distro
        // there is, so it goes off-site like any backup (and can be brought back from there).
        var now = _time.GetUtcNow();
        foreach (var entry in new BackupCatalog(root).Scan().Where(e => e.Kind != BackupKind.Safety || Wsl.DeletedDistros.IsPreDelete(e)))
        {
            // Just renamed into place by a backup still writing its note (another process): taken next time, with its note, rather than
            // copied without its checksum or chain.
            if (entry.Metadata is null && entry.MetadataError is null && now - entry.LastWriteUtc < TimeSpan.FromMinutes(5))
                continue;
            items.Add(new LocalItem(entry.FilePath, "distro", FileOps.SanitizeFileName(entry.DistroName), entry.DistroName, entry.CreatedUtc,
                entry.Pinned, entry.Metadata?.Sha256, entry.SizeBytes, ReadSidecar(entry.MetadataPath)));
        }
        if (s.IncludeContainers)
        {
            foreach (var entry in new ContainerCatalog(root).Scan())
            {
                var group = $"{ContainerCatalog.FolderName}/{ContainerCatalog.SubfolderFor(entry.Kind)}/{Path.GetFileName(Path.GetDirectoryName(entry.FilePath))}";
                items.Add(new LocalItem(entry.FilePath, entry.Kind switch { ContainerBackupKind.Image => "image", ContainerBackupKind.Volume => "volume", _ => "container" }, group, entry.Source, entry.CreatedUtc,
                    entry.Pinned, entry.Metadata?.Sha256, entry.SizeBytes, ReadSidecar(entry.MetadataPath)));
            }
        }
        return items;
    }

    private static JsonNode? ReadSidecar(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- retention ----

    /// <summary>What the copy's own retention rules would remove.</summary>
    public async Task<IReadOnlyList<RetentionDecision<RemoteBackup>>> PlanPruneAsync(RetentionPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        var s = RequireReady();
        using var store = _open(s);
        var listing = await ListAsync(store, s.FolderName, cancellationToken);
        return PlanPrune(listing, GatherLocal(s), policy ?? s.Retention);
    }

    /// <summary>
    /// Keeps what the rules keep over this PC's backups and the copies together (so a copy of something newer on this PC counts, and
    /// a backup deleted here but still there counts too), and says what of the copies would go.
    /// </summary>
    private IReadOnlyList<RetentionDecision<RemoteBackup>> PlanPrune(OffsiteListing listing, IReadOnlyList<LocalItem> local, RetentionPolicy policy)
    {
        // What goes is decided among what is there (v0.16.3): a backup on this PC that was never copied (copies turned off for a while,
        // or failing) doesn't take a place from a copy, or a clean-up run on its own would remove copies for backups that aren't there.
        var there = listing.Backups.Select(b => (b.Manifest.Group, b.Manifest.FileName)).ToHashSet();
        var decisions = Plan(local.Where(l => there.Contains((l.Group, l.FileName))).ToList(), listing.Backups, policy);
        var result = listing.Backups.Select(b => decisions.TryGetValue((b.Manifest.Group, b.Manifest.FileName), out var d)
                ? new RetentionDecision<RemoteBackup>(b, d.Keep, d.Reasons)
                : new RetentionDecision<RemoteBackup>(b, true, ["not planned"]))
            .OrderBy(d => d.Entry.Manifest.Group, StringComparer.Ordinal).ThenByDescending(d => d.Entry.Manifest.CreatedUtc)
            .ToList();
        // The plan counts backups on this PC that may not be there yet (a copy that failed, say). Never let that remove the last copy
        // there is of something: of each group's copies, the newest stays.
        foreach (var group in result.GroupBy(d => d.Entry.Manifest.Group, StringComparer.Ordinal))
        {
            if (group.Any(d => d.Keep))
                continue;
            // (A chain's increments are no use without its full backup, so the whole chain of the newest copy stays.)
            var newest = group.First();
            foreach (var member in group.Where(d => d == newest || newest.Entry.Manifest.ChainId is not null && d.Entry.Manifest.ChainId == newest.Entry.Manifest.ChainId).ToList())
                result[result.IndexOf(member)] = member with { Keep = true, Reasons = ["the newest copy there"] };
        }
        return result;
    }

    private HashSet<(string Group, string FileName)> Wanted(IReadOnlyList<LocalItem> local, IReadOnlyList<RemoteBackup> remote, RetentionPolicy policy) =>
        Plan(local, remote, policy).Where(d => d.Value.Keep).Select(d => d.Key).ToHashSet();

    private Dictionary<(string Group, string FileName), (bool Keep, IReadOnlyList<string> Reasons)> Plan(
        IReadOnlyList<LocalItem> local, IReadOnlyList<RemoteBackup> remote, RetentionPolicy policy)
    {
        var all = new Dictionary<(string Group, string FileName), (DateTimeOffset Created, bool Pinned, string? Chain)>();
        foreach (var r in remote)
            all[(r.Manifest.Group, r.Manifest.FileName)] = (r.Manifest.CreatedUtc, r.Manifest.Pinned, r.Manifest.ChainId);
        foreach (var l in local)
        {
            // This PC's pin is the truth. A copy's date and chain are its own (v0.14.5): a note changed on this PC since doesn't move the
            // copy that is there to the back of the line.
            var key = (l.Group, l.FileName);
            all[key] = all.TryGetValue(key, out var there) ? there with { Pinned = l.Pinned } : (l.CreatedUtc, l.Pinned, l.ChainId);
        }
        // A backup dated more than a day ahead is kept and not counted (v0.14.5): notes planted with such dates would take every
        // "keep the last N" place, and the real copies would be the ones removed.
        var tooLate = _time.GetUtcNow().AddDays(1);
        var result = new Dictionary<(string Group, string FileName), (bool Keep, IReadOnlyList<string> Reasons)>();
        foreach (var group in all.GroupBy(e => e.Key.Group, StringComparer.Ordinal))
        {
            // A chain of incremental backups is kept or removed whole, and counts once, from the date of its first (full) backup.
            var units = group.GroupBy(e => e.Value.Chain is { } id ? "chain:" + id : "file:" + e.Key.FileName, StringComparer.Ordinal).Select(g => g.ToList()).ToList();
            foreach (var future in units.Where(u => u.Max(e => e.Value.Created) > tooLate).ToList())
            {
                foreach (var member in future)
                    result[member.Key] = (true, ["dated in the future (its note may have been changed): kept, not counted"]);
                units.Remove(future);
            }
            // The chain that the next increment goes on from is never removed (as on this PC).
            var active = units.Where(u => u[0].Value.Chain is not null).OrderByDescending(u => u.Max(e => e.Value.Created)).FirstOrDefault();
            foreach (var d in RetentionPlanner.Plan(units, u => u.Min(e => e.Value.Created), u => u.Any(e => e.Value.Pinned), policy))
            {
                var keep = d.Keep || ReferenceEquals(d.Entry, active);
                foreach (var member in d.Entry)
                    result[member.Key] = (keep, d.Keep ? d.Reasons : ReferenceEquals(d.Entry, active) ? ["the chain still being added to"] : d.Reasons);
            }
        }
        return result;
    }

    /// <summary>Removes what the copy's retention rules don't keep.</summary>
    public async Task<(IReadOnlyList<string> Removed, IReadOnlyList<OffsiteProblem> Failed)> PruneAsync(RetentionPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        var s = RequireReady();
        using var gate = OffsiteGate.Enter(s);
        using var store = _open(s);
        var listing = await ListAsync(store, s.FolderName, cancellationToken);
        var removed = new List<string>();
        var failed = new List<OffsiteProblem>();
        await PruneCoreAsync(store, listing, GatherLocal(s), policy ?? s.Retention, removed, failed, cancellationToken);
        return (removed, failed);
    }

    private async Task PruneCoreAsync(IOffsiteStore store, OffsiteListing listing, IReadOnlyList<LocalItem> local, RetentionPolicy policy, List<string> removed, List<OffsiteProblem> failed, CancellationToken ct)
    {
        foreach (var decision in PlanPrune(listing, local, policy).Where(d => !d.Keep))
        {
            try
            {
                await RemoveAsync(store, decision.Entry, ct);
                removed.Add($"{decision.Entry.Manifest.Source}: {decision.Entry.Manifest.FileName}");
                Log("offsite-prune", decision.Entry.Manifest.Source, true, $"Removed {decision.Entry.Manifest.RemoteFileName} from the {store.Description}.");
            }
            catch (Exception ex) when (ex is WbmException)
            {
                failed.Add(new OffsiteProblem($"{decision.Entry.Manifest.Source}: {decision.Entry.Manifest.FileName}", ex.Message));
                Log("offsite-prune", decision.Entry.Manifest.Source, false, ex.Message);
            }
        }
    }

    /// <summary>Removes one copy: its note first (so it stops being listed), then its file.</summary>
    private static async Task RemoveAsync(IOffsiteStore store, RemoteBackup backup, CancellationToken ct) => await RemoveAsync(store, backup, null, ct);

    /// <summary>Removes the note and files of a copy, except any in <paramref name="keep"/> (what a replacement just wrote under the same names).</summary>
    private static async Task RemoveAsync(IOffsiteStore store, RemoteBackup backup, HashSet<string>? keep, CancellationToken ct)
    {
        if (keep?.Contains(backup.ManifestPath) != true)
            await store.DeleteAsync(backup.ManifestPath, ct);
        foreach (var path in backup.DataPaths.Where(p => keep?.Contains(p) != true))
            await store.DeleteAsync(path, ct);
    }

    // ---- bringing a copy back ----

    /// <summary>
    /// Downloads a copy to the backup folder (or <paramref name="destinationRoot"/>), decrypts it, and checks it against
    /// the checksums in its note; it is then an ordinary local backup, which can be verified and restored. Returns where
    /// it is, and whether it was already there.
    /// </summary>
    public async Task<(string Path, bool AlreadyThere)> FetchAsync(RemoteBackup backup, string? destinationRoot = null,
        IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // An increment is no use without the backups before it in its chain: they come too, the full backup first.
        if (backup.Manifest is { ChainId: { } chainId, ChainLevel: > 0 } increment)
        {
            var listing = await ListAsync(backup.Machine, cancellationToken);
            foreach (var earlier in listing.Backups
                         .Where(b => b.Manifest.ChainId == chainId && b.Manifest.Group == increment.Group && b.Manifest.ChainLevel < increment.ChainLevel)
                         .OrderBy(b => b.Manifest.ChainLevel))
                await FetchOneAsync(earlier, destinationRoot, progress, cancellationToken);
        }
        return await FetchOneAsync(backup, destinationRoot, progress, cancellationToken);
    }

    private async Task<(string Path, bool AlreadyThere)> FetchOneAsync(RemoteBackup backup, string? destinationRoot,
        IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var s = RequireReady();
        var m = backup.Manifest;
        var root = Path.GetFullPath(destinationRoot ?? _settings().BackupRoot);
        var target = Path.GetFullPath(Path.Combine(root, RemotePath.Check(m.Group).Replace('/', Path.DirectorySeparatorChar), m.FileName));
        if (!target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new WbmException($"The copy names a place outside the backup folder ({m.Group}/{m.FileName}); it was not downloaded.");
        var reporter = new ProgressReporter(progress, _time);

        if (File.Exists(target))
        {
            var here = await Hashing.Sha256Async(target, null, cancellationToken);
            if (!string.Equals(here, m.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new WbmException($"A different file called {m.FileName} is already in {Path.GetDirectoryName(target)}. Move it away first.");
            // There already, its note missing (an earlier fetch stopped between the two): the note is written now, or an increment
            // couldn't be restored.
            if (!File.Exists(target + BackupCatalog.MetadataSuffix)
                && FollowName(m, m.SealedMetadata is { } sealedNote ? await UnsealAsync(sealedNote, m.CryptoGroup, m.FileName, cancellationToken) : m.Metadata?.GetRawText()) is { } note)
                AtomicFile.WriteAllText(target + BackupCatalog.MetadataSuffix, note);
            return (target, true);
        }

        // No point downloading what can't be opened: say so before it starts.
        if (m.Encrypted && (m.KeyId is null || Keys.Find(m.KeyId) is null))
            throw new WbmException($"This copy was encrypted with key {m.KeyId}, which isn't on this PC. Import the key file (wbm offsite key import) and try again.");

        using var store = _open(s);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var download = target + ".download" + BackupCatalog.PartialSuffix;
        var plain = target + BackupCatalog.PartialSuffix;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await DownloadAsync(store, backup, download, reporter, cancellationToken);
                    break;
                }
                catch (OffsiteIoException) when (attempt < Attempts)
                {
                    if (RetryDelay > TimeSpan.Zero)
                        await Task.Delay(RetryDelay, cancellationToken);
                }
            }

            if (m.RemoteSha256 is not null)
            {
                reporter.Stage(OperationStage.Verifying, $"Checking {m.FileName}");
                var got = await Hashing.Sha256Async(download, n => reporter.Report(new OperationProgress(OperationStage.Verifying, $"Checking {m.FileName}", n, m.RemoteSize)), cancellationToken);
                if (!string.Equals(got, m.RemoteSha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(download);
                    throw new WbmException($"The download of {m.FileName} doesn't match the checksum in its note; it was discarded. Try again.");
                }
            }

            if (m.Encrypted)
            {
                reporter.Report(new OperationProgress(OperationStage.Decrypting, $"Decrypting {m.FileName}", 0, m.SourceSize), force: true);
                await using (var encrypted = new FileStream(download, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true))
                await using (var output = new FileStream(plain, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
                    await OffsiteCrypto.DecryptAsync(encrypted, output, Keys.Find,
                        done => reporter.Report(new OperationProgress(OperationStage.Decrypting, $"Decrypting {m.FileName}", done, m.SourceSize)), cancellationToken,
                        ContextOf(m.CryptoGroup, m.FileName));
                File.Delete(download);
            }
            else
            {
                File.Move(download, plain, overwrite: true);
            }

            if (m.SourceSha256 is not null)
            {
                reporter.Stage(OperationStage.Verifying, $"Checking {m.FileName}");
                var got = await Hashing.Sha256Async(plain, n => reporter.Report(new OperationProgress(OperationStage.Verifying, $"Checking {m.FileName}", n, m.SourceSize)), cancellationToken);
                if (!string.Equals(got, m.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new WbmException($"{m.FileName} doesn't match its original checksum after being brought back; it was discarded.");
            }

            // The note first: a backup moved into place whose note then can't be opened would be one without its checksum or chain.
            var sidecar = FollowName(m, m.SealedMetadata is { } sealedText ? await UnsealAsync(sealedText, m.CryptoGroup, m.FileName, cancellationToken) : m.Metadata?.GetRawText());
            File.Move(plain, target);
            if (sidecar is not null)
                AtomicFile.WriteAllText(target + BackupCatalog.MetadataSuffix, sidecar);
            Log("offsite-fetch", m.Source, true, $"Brought back {m.FileName} from the {store.Description}.");
            reporter.Report(new OperationProgress(OperationStage.Done, $"Brought back {m.FileName}"), force: true);
            return (target, false);
        }
        catch (OperationCanceledException)
        {
            // The decrypted copy never stays behind; a cut-off download is kept to carry on from.
            FileOps.TryDelete(plain);
            throw;
        }
        catch (Exception ex)
        {
            FileOps.TryDelete(plain);
            // A download that was cut off is kept to carry on from; one that arrived and is no good is not.
            if (ex is not OffsiteIoException)
                FileOps.TryDelete(download);
            if (ex is WbmException)
                Log("offsite-fetch", m.Source, false, ex.Message);
            throw;
        }
    }

    private static async Task DownloadAsync(IOffsiteStore store, RemoteBackup backup, string localPartial, ProgressReporter reporter, CancellationToken ct)
    {
        var m = backup.Manifest;
        var label = $"Downloading {m.FileName}";
        var remote = await store.StatAsync(backup.DataPath, ct) ?? throw new WbmException($"{backup.DataPath} is no longer at the destination.");
        if (m.RemoteSize > 0 && remote.Length != m.RemoteSize)
            throw new WbmException($"{backup.DataPath} is {remote.Length} bytes, but its note says {m.RemoteSize}; it is damaged or being replaced.");
        var have = File.Exists(localPartial) ? new FileInfo(localPartial).Length : 0;
        var offset = have is > 0 && have < remote.Length ? have : 0;
        await using var local = new FileStream(localPartial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1 << 20, true);
        local.SetLength(offset);
        local.Seek(offset, SeekOrigin.Begin);
        await using var read = await store.OpenReadAsync(backup.DataPath, offset, ct);
        reporter.Report(new OperationProgress(OperationStage.Downloading, offset > 0 ? $"{label} (continuing from {Format.Bytes(offset)})" : label, offset, remote.Length), force: true);
        var buffer = new byte[1 << 20];
        var done = offset;
        int n;
        while ((n = await read.ReadAsync(buffer, ct)) > 0)
        {
            await local.WriteAsync(buffer.AsMemory(0, n), ct);
            done += n;
            reporter.Report(new OperationProgress(OperationStage.Downloading, label, done, remote.Length));
        }
        if (done != remote.Length)
            throw new OffsiteIoException($"Only {done} of {remote.Length} bytes of {m.FileName} came through.");
    }

    // ---- helpers ----

    private OffsiteSettings RequireReady()
    {
        var s = Settings;
        if (!s.Enabled)
            throw new WbmException("Off-site copies are switched off. Set them up first (Off-site page, or 'wbm offsite set').");
        return s.Validate() is { } problem ? throw new WbmException(problem) : s;
    }

    private void Log(string operation, string target, bool success, string message) =>
        _activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, success, message));

    internal static async Task<string> HashStreamAsync(Stream stream, Action<long>? progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            total += n;
            progress?.Invoke(total);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}

public sealed record RetentionDecision<T>(T Entry, bool Keep, IReadOnlyList<string> Reasons);

/// <summary>Counts and hashes everything written, but only passes on what comes after the first <c>skip</c> bytes.</summary>
internal sealed class ResumeSink(Stream inner, long skip, Action<long> progress) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long Total { get; private set; }

    public string FinishHash() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _hash.AppendData(buffer.Span);
        var start = Total;
        Total += buffer.Length;
        if (Total > skip)
            await inner.WriteAsync(buffer[(int)Math.Max(0, skip - start)..], cancellationToken);
        progress(Total);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => Total; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Passes reads through and hashes what was read.</summary>
internal sealed class HashingReadStream(Stream inner) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public string FinishHash() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken);
        _hash.AppendData(buffer.Span[..n]);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        _hash.AppendData(buffer, offset, n);
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush()
    {
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// One copy to a destination at a time for this user: a second would write the same files. It is an exclusive lock file
/// (not a Mutex, which belongs to a thread and so can't be held across <c>await</c>); Windows lets go of it if the
/// process dies.
/// </summary>
internal sealed class OffsiteGate : IDisposable
{
    private readonly FileStream _lock;

    private OffsiteGate(FileStream file) => _lock = file;

    public static OffsiteGate Enter(OffsiteSettings s)
    {
        var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{s.Kind}|{s.Location}|{s.FolderName}".ToLowerInvariant())))[..16];
        var path = Path.Combine(Path.GetTempPath(), $"WslBackupManager-offsite-{id}.lock");
        try
        {
            return new OffsiteGate(new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose));
        }
        catch (IOException)
        {
            throw new WbmException("Another off-site copy to the same place is running. Wait for it to finish.");
        }
    }

    public void Dispose() => _lock.Dispose();
}
