using System.Globalization;
using System.Text.Json;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Attention;

public enum AttentionKind
{
    /// <summary>A distro with no backup at all, or none in the last week.</summary>
    NotBackedUp,

    /// <summary>The distro's release gets no security updates any more.</summary>
    SupportEnded,

    /// <summary>It stops getting them within 90 days.</summary>
    SupportEndsSoon,

    /// <summary>Its disk file is much bigger than what is in it (compacting gives the space back).</summary>
    DiskMuchBigger,

    /// <summary>The backups are on the same drive as the distros, and there is no off-site copy.</summary>
    BackupsOnSameDrive,

    /// <summary>Other accounts on this PC can read the backup folder.</summary>
    BackupFolderReadable,

    /// <summary>The backup folder is on a drive without permissions (FAT, exFAT), and the backups aren't encrypted.</summary>
    BackupFolderUnprotected,

    /// <summary>Encryption is on, but its key isn't on this PC: backups fail until it is unlocked.</summary>
    EncryptionLocked,

    /// <summary>
    /// A schedule runs while you're signed out, when Windows doesn't hand out secrets, and its runs need one: encrypted backups fail,
    /// (off-site copies need no secret of their own since v0.14).
    /// </summary>
    EncryptedScheduleSignedOut,

    /// <summary>A WSL 2 distro's disk file isn't where WSL looks for it (moved by hand, or on a drive that's gone): it can't start.</summary>
    DiskMissing,

    /// <summary>A replace was cut short (a crash, a restart) after the distro was taken out: it is gone, and its safety snapshot can bring it back.</summary>
    ReplaceCutShort,
}

/// <param name="Distro">The distro it is about; null for something about all of them (the backup folder).</param>
public sealed record AttentionItem(AttentionKind Kind, string? Distro, string Title, string Detail)
{
    /// <summary>Most urgent first: what makes backups fail or leaves them open, then what puts a distro at risk.</summary>
    public int Rank => Kind switch
    {
        AttentionKind.EncryptionLocked or AttentionKind.EncryptedScheduleSignedOut or AttentionKind.DiskMissing or AttentionKind.ReplaceCutShort => 0,
        AttentionKind.NotBackedUp => 1,
        AttentionKind.BackupFolderReadable or AttentionKind.BackupFolderUnprotected => 2,
        AttentionKind.SupportEnded => 3,
        AttentionKind.BackupsOnSameDrive => 4,
        AttentionKind.SupportEndsSoon => 5,
        _ => 6,
    };
}

/// <summary>What was last seen inside a distro while it ran: its release, and how much its files take.</summary>
public sealed record DistroFacts
{
    public string? OsId { get; init; }
    public string? OsVersion { get; init; }
    public string? OsName { get; init; }
    public long? UsedBytes { get; init; }
    public DateTimeOffset SeenUtc { get; init; }
}

/// <summary>
/// Needs attention (v0.11): what is worth doing about the distros and their backups, worked out from what the app knows. Inside a distro
/// it only ever looks while the distro is already running (its release and how full its disk is, remembered for when it isn't): a check
/// never starts one.
/// </summary>
public sealed class AttentionService(IWslClient wsl, IDistroRegistry registry, Func<AppSettings> settings, BackupKeys keys, string factsFile, TimeProvider? time = null)
{
    public static readonly TimeSpan RecentBackup = TimeSpan.FromDays(7);
    public static readonly TimeSpan SoonEnough = TimeSpan.FromDays(90);

    /// <summary>A disk this much bigger than its files, and by at least <see cref="WastedAtLeast"/>, is worth compacting.</summary>
    public const double BiggerBy = 2.0;
    public const long WastedAtLeast = 10L << 30;

    public const string FactsScript = """
        . /etc/os-release 2>/dev/null
        echo "id=$ID"
        echo "version=$VERSION_ID"
        echo "name=$PRETTY_NAME"
        echo "used=$(df -Pk / 2>/dev/null | awk 'NR==2 {print $3}')"
        """;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The names of the schedules set to run while you're signed out; set by whoever can ask Task Scheduler (the app, wbm).</summary>
    public Func<CancellationToken, Task<IReadOnlyList<string>>>? SignedOutSchedules { get; set; }

    public async Task<IReadOnlyList<AttentionItem>> CheckAsync(CancellationToken ct = default)
    {
        var current = settings();
        var facts = await RefreshFactsAsync(ct);
        var items = new List<AttentionItem>();
        var now = _time.GetUtcNow();
        var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        var catalog = new BackupCatalog(current.BackupRoot);
        var backups = catalog.Scan();
        var distros = registry.GetAll().Where(d => d.IsReady && ToolOwnedDistros.OwnerOf(d.Name) is null).ToList();

        if (keys.Status() is { Locked: true } locked)
            items.Add(new AttentionItem(AttentionKind.EncryptionLocked, null, "Backups can't be made: the encryption key isn't on this PC",
                $"Encryption is on (key {locked.KeyId}), and a backup is never written unencrypted. Unlock it with the recovery key or the password."));
        if (current.Encryption.Enabled && SignedOutSchedules is { } signedOut)
        {
            IReadOnlyList<string> names;
            try
            {
                names = await signedOut(ct);
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                names = [];
            }
            if (names.Count > 0)
            {
                var runs = names.Count == 1 ? $"The schedule {names[0]} runs" : $"{names.Count} schedules run";
                items.Add(new AttentionItem(AttentionKind.EncryptedScheduleSignedOut, null, $"{runs} while you're signed out, and backups are encrypted",
                    "Signed out, Windows doesn't hand the app the key from Credential Manager, so those backups fail (they are never written unencrypted). " +
                    "Set the schedule to run only while you're signed in, or turn encryption off."));
            }
        }

        foreach (var distro in distros.Where(d => d.VhdPath is { } vhd && !File.Exists(vhd)))
            items.Add(new AttentionItem(AttentionKind.DiskMissing, distro.Name, $"{distro.Name} can't start: its disk file isn't there",
                $"WSL looks for it at {distro.VhdPath}. If it is on a drive that can be unplugged, plug it back in; otherwise Diagnose shows the ways back."));

        // A replace cut short (v0.14.1): the distro was taken out, and nothing put back. Its snapshot carries the marker the replace left.
        foreach (var snapshot in DeletedDistros.CutShortReplaces(backups, registry))
            items.Add(new AttentionItem(AttentionKind.ReplaceCutShort, snapshot.DistroName, $"{snapshot.DistroName} is gone: replacing it was cut short",
                $"The PC restarted or the app was closed while {snapshot.DistroName} was being replaced, or the replace failed and so did putting it back. " +
                $"Bring it back as it was just before, from its safety snapshot " +
                $"({snapshot.FileName}): Recently deleted, below, or 'wbm distro undelete {snapshot.DistroName}'. What WSL may have left half imported is taken out first."));

        foreach (var distro in distros.Where(d => !Wildcard.MatchesAny(d.Name, current.ExcludePatterns)))
        {
            var newest = backups.Where(e => e.Kind != BackupKind.Safety && string.Equals(e.DistroName, distro.Name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.CreatedUtc).FirstOrDefault();
            if (newest is null)
                items.Add(new AttentionItem(AttentionKind.NotBackedUp, distro.Name, $"{distro.Name} has never been backed up", "Back it up, or add it to a schedule."));
            else if (now - newest.CreatedUtc > RecentBackup)
                items.Add(new AttentionItem(AttentionKind.NotBackedUp, distro.Name, $"{distro.Name} hasn't been backed up for {Days(now - newest.CreatedUtc)}",
                    $"Its newest backup is from {newest.CreatedUtc.ToLocalTime():d MMM yyyy}."));
        }

        foreach (var distro in distros)
        {
            var seen = facts.GetValueOrDefault(distro.Id.ToString());
            // What was seen inside comes first: WSL's own record (distros installed from its list) stays as installed, even after an upgrade
            // to the next release inside.
            var (id, version) = seen is { OsId.Length: > 0, OsVersion.Length: > 0 } ? (seen.OsId, seen.OsVersion) : (distro.Flavor, distro.OsVersion);
            if (SupportCalendar.Find(id, version) is { } release)
            {
                var name = $"{SupportCalendar.ProductName(release.Product)} {release.Release}";
                var extended = release.Extended is { } x && x > today ? $" Paid extended support goes on until {Date(x)}." : "";
                if (release.Ends < today)
                    items.Add(new AttentionItem(AttentionKind.SupportEnded, distro.Name, $"{distro.Name} runs {name}, out of support since {Date(release.Ends)}",
                        $"It gets no security updates any more.{extended} Move to a newer release (after a backup), or install a newer one and move your work over."));
                else if (release.Ends.ToDateTime(TimeOnly.MinValue) - today.ToDateTime(TimeOnly.MinValue) <= SoonEnough)
                    items.Add(new AttentionItem(AttentionKind.SupportEndsSoon, distro.Name, $"{distro.Name} runs {name}, which goes out of support on {Date(release.Ends)}",
                        $"After that it gets no security updates.{extended}"));
            }

            if (distro.Version >= 2 && seen?.UsedBytes is { } used && distro.VhdPath is { } vhd && FileOps.TryGetLength(vhd) is { } diskBytes
                && diskBytes >= used * BiggerBy && diskBytes - used >= WastedAtLeast)
                items.Add(new AttentionItem(AttentionKind.DiskMuchBigger, distro.Name,
                    $"{distro.Name}'s disk file takes {Format.Bytes(diskBytes)} for {Format.Bytes(used)} of files",
                    $"WSL doesn't give space back by itself. Compacting it (Manage) would free about {Format.Bytes(diskBytes - used)}."));
        }

        var rootDrive = DriveOf(current.BackupRoot);
        var sameDrive = distros.Where(d => rootDrive is not null && string.Equals(DriveOf(d.BasePath), rootDrive, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameDrive.Count > 0 && !current.Offsite.Enabled)
            items.Add(new AttentionItem(AttentionKind.BackupsOnSameDrive, null,
                $"Your backups are on the same drive ({rootDrive}) as {(sameDrive.Count == 1 ? sameDrive[0].Name : $"{sameDrive.Count} distros")}",
                "If that drive fails, the distros and their backups go together. Choose a backup folder on another drive, or turn on off-site copies."));

        var access = BackupFolderAccess.Inspect(current.BackupRoot);
        if (access is { Known: true, IsPrivate: false })
            items.Add(new AttentionItem(AttentionKind.BackupFolderReadable, null, "Other accounts on this PC can read your backups",
                $"{string.Join(", ", access.Others)} can open {current.BackupRoot}, and with it every file of your distros. Keep it to you: only you, SYSTEM and Administrators."));
        else if (access.NoPermissionsAtAll && !current.Encryption.Enabled)
            items.Add(new AttentionItem(AttentionKind.BackupFolderUnprotected, null, "Your backups are on a drive anyone can read",
                $"{access.Why} Turn on encryption, so a lost or borrowed drive gives nothing away."));

        return items.OrderBy(i => i.Rank).ThenBy(i => i.Distro, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Keeps the backup folder to you (Needs attention's Fix).</summary>
    public void KeepBackupFolderPrivate() => BackupFolderAccess.LockDown(settings().BackupRoot);

    /// <summary>Looks inside the distros that are running now; keeps what it saw. Returns everything known, by registration id.</summary>
    public async Task<Dictionary<string, DistroFacts>> RefreshFactsAsync(CancellationToken ct = default)
    {
        var known = ReadFacts();
        IReadOnlySet<string> running;
        try
        {
            running = await wsl.GetRunningAsync(ct);
        }
        catch (WbmException)
        {
            return known;
        }
        var changed = false;
        // All at once, each briefly: a distro that doesn't answer doesn't hold the others up.
        // The list was read just now, once for all (not a wsl.exe per distro): a distro that stopped in that moment and is asked anyway is
        // started for a few seconds at most (the time limit), and stops again on its own.
        var looked = await Task.WhenAll(registry.GetAll()
            .Where(d => running.Contains(d.Name) && d.IsReady && ToolOwnedDistros.OwnerOf(d.Name) is null)
            .Select(async distro =>
            {
                try
                {
                    var result = await wsl.RunInDistroAsync(distro.Name, FactsScript, TimeSpan.FromSeconds(10), ct);
                    return (distro.Id, result.ExitCode == 0 ? Parse(result.StandardOutput, _time.GetUtcNow()) : (DistroFacts?)null);
                }
                catch (WbmException)
                {
                    return (distro.Id, null); // it stopped meanwhile, or doesn't answer: what was known stays
                }
            }));
        foreach (var (id, facts) in looked)
        {
            if (facts is null)
                continue;
            known[id.ToString()] = facts;
            changed = true;
        }
        // Forget the distros that are gone.
        var ids = registry.GetAll().Select(d => d.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in known.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            known.Remove(gone);
            changed = true;
        }
        if (changed)
            WriteFacts(known);
        return known;
    }

    internal static DistroFacts Parse(string output, DateTimeOffset seen)
    {
        string? Value(string key) => output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim('"') is { Length: > 0 } v ? v : null;
        return new DistroFacts
        {
            OsId = Value("id"),
            OsVersion = Value("version"),
            OsName = Value("name"),
            UsedBytes = long.TryParse(Value("used"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null,
            SeenUtc = seen,
        };
    }

    private Dictionary<string, DistroFacts> ReadFacts()
    {
        try
        {
            if (File.Exists(factsFile))
                return JsonSerializer.Deserialize<Dictionary<string, DistroFacts>>(File.ReadAllText(factsFile), WbmJson.Options) is { } read
                    ? new Dictionary<string, DistroFacts>(read, StringComparer.OrdinalIgnoreCase)
                    : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private void WriteFacts(Dictionary<string, DistroFacts> facts)
    {
        try
        {
            AtomicFile.WriteAllText(factsFile, JsonSerializer.Serialize(facts, WbmJson.Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a memory of what was seen: next time it is looked at again.
        }
    }

    private static string? DriveOf(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : root.TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string Days(TimeSpan span) => span.TotalDays >= 2 ? $"{(int)span.TotalDays} days" : "a day";

    private static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
}
