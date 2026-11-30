using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Wsl;

/// <summary>A distro that was deleted after a safety backup: it can be brought back from that backup.</summary>
public sealed record DeletedDistro(string Name, BackupEntry Backup)
{
    /// <summary>Not deleted: a replace of it was cut short, and this is the safety snapshot taken just before (v0.14.1).</summary>
    public bool ReplaceCutShort => !DeletedDistros.IsPreDelete(Backup);

    /// <summary>When the safety backup was taken, which was just before the distro was deleted.</summary>
    public DateTimeOffset DeletedUtc => Backup.CreatedUtc;

    /// <summary>The folder its disk was in.</summary>
    public string? Folder => Backup.Metadata?.SourceBasePath;

    public int WslVersion => Backup.Metadata?.WslVersion is > 0 and var version ? version : 2;

    public string? OsDescription => OsNames.Describe(Backup.Metadata?.Flavor, Backup.Metadata?.OsVersion);
}

/// <summary>
/// "Recently deleted": every distro deleted with a safety backup first and not there now, with a way to bring it back. The list is the safety
/// backups themselves, so it needs no bookkeeping of its own, and a distro stays on it until its backup is removed (the clean-up rules never
/// remove safety backups; the person does, from here or the Backups page).
/// </summary>
/// <param name="wsl">To take out what WSL left half imported when a replace was cut short; without it, that is left to the person.</param>
public sealed partial class DeletedDistros(IDistroRegistry registry, Func<AppSettings> settings, RestoreService restore, ActivityLog? activity = null, TimeProvider? time = null,
    IWslClient? wsl = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The tag in the name of the safety backup Delete takes.</summary>
    public const string Tag = "pre-delete";

    /// <summary>
    /// A backup taken just before its distro was deleted: a safety backup named <c>&lt;distro&gt;_&lt;time&gt;_pre-delete</c> (with <c>_2</c>…
    /// when two came in the same second). The tag has to be where the tag goes, so a distro called <c>x_pre-deletion</c> isn't taken for one.
    /// </summary>
    public static bool IsPreDelete(BackupEntry entry) => entry.Kind == BackupKind.Safety && PreDeleteName().IsMatch(entry.FileName);

    [GeneratedRegex(@"_\d{8}-\d{6}_pre-delete(_\d+)?\.(vhdx|vhd|tar|tar\.gz|tgz|tar\.xz|txz)(\.wbme)?\z", RegexOptions.IgnoreCase)]
    private static partial Regex PreDeleteName();

    /// <summary>How long after its safety backup a delete may come and still be the delete that backup was taken for.</summary>
    private static readonly TimeSpan SameDeletion = TimeSpan.FromHours(1);

    /// <summary>
    /// Deleted distros, newest first: the newest pre-delete backup of each name that isn't a distro now, provided it was taken for the last
    /// delete of that name. When the history shows a later delete (the distro was brought back, or made again, and then deleted without a
    /// safety backup), that backup is from another time, and offering it as "the distro as it was when deleted" would be untrue.
    /// </summary>
    public IReadOnlyList<DeletedDistro> List()
    {
        var deletes = (activity?.ReadRecent(5000) ?? [])
            .Where(r => r.Operation == "delete" && r.Success)
            .GroupBy(r => r.Target, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(r => r.TimestampUtc), StringComparer.OrdinalIgnoreCase);
        var scanned = new BackupCatalog(settings().BackupRoot).Scan();
        var deleted = scanned
            .Where(IsPreDelete)
            .GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
            .Where(g => registry.Find(g.Key) is null)
            .Select(g => new DeletedDistro(g.First().DistroName, g.OrderByDescending(e => e.CreatedUtc).First()))
            .Where(d => !deletes.TryGetValue(d.Name, out var lastDelete) || lastDelete - d.Backup.CreatedUtc <= SameDeletion);
        var cutShort = CutShortReplaces(scanned, registry).Select(e => new DeletedDistro(e.DistroName, e));
        return deleted.Concat(cutShort)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(d => d.DeletedUtc).First())
            .OrderByDescending(d => d.DeletedUtc)
            .ToList();
    }

    /// <summary>
    /// Replaces cut short (v0.14.1), the newest snapshot of each distro: its marker is on, nothing of that distro's is going (a replace, or
    /// bringing it back, holds its marker), and the distro isn't there, or is only what WSL left half imported in the folder that replace
    /// imported into. The markers of a distro that is there and ready are taken away: that replace ended after all (WSL finished the import
    /// itself), or the distro was made again.
    /// </summary>
    public static IReadOnlyList<BackupEntry> CutShortReplaces(IEnumerable<BackupEntry> scanned, IDistroRegistry registry)
    {
        var cutShort = new List<BackupEntry>();
        foreach (var group in scanned.Where(e => e.Kind == BackupKind.Safety).GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase))
        {
            var markers = group.Select(e => (Entry: e, Marker: ReplaceMarker.Find(e))).Where(m => m.Marker is not null).ToList();
            if (markers.Count == 0 || markers.Any(m => m.Marker!.Held))
                continue;
            var there = registry.Find(group.Key);
            if (there is { IsReady: true })
            {
                foreach (var (entry, _) in markers)
                    ReplaceMarker.Take(entry);
                continue;
            }
            var newest = markers.MaxBy(m => m.Entry.CreatedUtc);
            if (there is null || IsHalfImportOf(there, newest.Marker!))
                cutShort.Add(newest.Entry);
        }
        return cutShort;
    }

    /// <summary>
    /// What WSL left half imported when that replace was cut short: installing (measured on WSL 3.0.3: for a while, or for good), in the
    /// folder the replace imported into, or put it back into. Never a distro that is converting or being removed, nor one imported elsewhere.
    /// </summary>
    public static bool IsHalfImportOf(DistroRegistration distro, ReplaceMarker.Found marker)
    {
        if (distro.State != DistroRegistration.StateInstalling || marker.Folder is not { Length: > 0 } folder || distro.BasePath is not { Length: > 0 } basePath)
            return false;
        try
        {
            var there = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
            var replaced = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            return string.Equals(there, replaced, StringComparison.OrdinalIgnoreCase)
                   || there.StartsWith(replaced + ".rollback-", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public DeletedDistro? Find(string name) =>
        List().FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where it goes back to: its old folder if that is free (gone, or empty) and wasn't a Store package's, else <c>InstallRoot\name</c>.
    /// </summary>
    public string DefaultFolder(DeletedDistro deleted)
    {
        // A local folder only (v0.14.2): the note is plain text, and a share named there would be reached (and the distro put there).
        if (deleted.Folder is { Length: > 0 } old && Path.IsPathFullyQualified(old) && !old.StartsWith(@"\\", StringComparison.Ordinal)
            && !old.Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(old)
            && (!Directory.Exists(old) || !Directory.EnumerateFileSystemEntries(old).Any()))
            return old;
        return Path.Combine(settings().InstallRoot, deleted.Name);
    }

    /// <summary>
    /// Restores its newest pre-delete backup as a distro of the same name (as it was: its default user too), in <paramref name="folder"/> or
    /// <see cref="DefaultFolder"/>. The backup stays where it is.
    /// </summary>
    public async Task<DistroRegistration> BringBackAsync(string name, string? folder = null, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var deleted = Find(name);
        var marker = deleted is { ReplaceCutShort: true } ? ReplaceMarker.Find(deleted.Backup) : null;
        // Held while it is brought back, as the replace held it: nothing else offers it meanwhile (v0.14.1).
        using var hold = marker is null ? null : ReplaceMarker.Hold(deleted!.Backup);
        if (registry.Find(name) is { } there)
        {
            // What WSL left half imported when a replace of it was cut short goes first: installing, in the folder that replace imported
            // into, it never held more than part of the backup being imported (v0.14.1).
            if (marker is { Held: false } && IsHalfImportOf(there, marker) && wsl is not null)
                await wsl.UnregisterAsync(there.Name, ct);
            else
                throw new WbmException($"{there.Name} is there: it isn't deleted.");
        }
        if (deleted is null)
            throw new WbmException($"There's no safety backup of a deleted distro named {name}.");
        // WSL took the name, but a restore keeps to the app's stricter rules (64 characters, no '.' at the end).
        if (DistroNames.Validate(deleted.Name) is { } problem)
            throw new WbmException($"{deleted.Name} can't be brought back under that name ({problem}). Restore its safety backup ({deleted.Backup.FileName}) from the Backups page under another name.");
        var target = string.IsNullOrWhiteSpace(folder) ? DefaultFolder(deleted) : folder.Trim();
        try
        {
            var restored = await restore.RestoreAsNewAsync(new RestoreRequest { Backup = deleted.Backup, DistroName = deleted.Name, InstallDirectory = target }, progress, ct);
            ReplaceMarker.Take(deleted.Backup);
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "undelete", deleted.Name, true, $"Brought {deleted.Name} back from {deleted.Backup.FileName} into {restored.BasePath}."));
            return restored;
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "undelete", deleted.Name, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    /// <summary>Why <see cref="Forget"/> would refuse: a distro of that name is there (or what WSL left half imported of it). Null when it wouldn't.</summary>
    public string? CantForget(string name) => registry.Find(name) is not { } there ? null
        : there.State == DistroRegistration.StateInstalling
            ? $"{name} is there, half imported by WSL: bring it back first (which takes that out), or take it out yourself with 'wsl --unregister {name}'."
            : $"{name} is there: it isn't deleted.";

    /// <summary>
    /// What <see cref="Forget"/> removes: every pre-delete backup of that name on this PC (earlier deletions' too), and the snapshot of a
    /// replace of it that was cut short.
    /// </summary>
    public IReadOnlyList<BackupEntry> ForgetPlan(string name)
    {
        if (registry.Find(name) is not null)
            return [];
        var scanned = new BackupCatalog(settings().BackupRoot).ScanDistro(name);
        var cutShort = CutShortReplaces(scanned, registry);
        return scanned.Where(e => IsPreDelete(e) || cutShort.Contains(e)).ToList();
    }

    /// <summary>
    /// Removes the pre-delete backups of <paramref name="name"/> on this PC for good (all of them, pinned ones too: <see cref="ForgetPlan"/>),
    /// so it leaves the list. Copies already sent off-site stay there. Returns how many files went.
    /// </summary>
    public int Forget(string name)
    {
        if (CantForget(name) is { } why)
            throw new WbmException(why);
        var backups = ForgetPlan(name);
        if (backups.Count == 0)
            throw new WbmException($"There's no safety backup of a deleted distro named {name}.");
        foreach (var backup in backups)
        {
            BackupCatalog.Delete(backup);
            ReplaceMarker.Take(backup);
        }
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), "forget-deleted", name, true, $"Removed {backups.Count} safety backup(s) of the deleted {name} for good."));
        return backups.Count;
    }
}
