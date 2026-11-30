namespace WslBackupManager.Core.Backups;

/// <summary>
/// One restorable unit: a full backup and the increments that follow it, or a backup that stands alone (a chain of one).
/// </summary>
/// <param name="Id">The chain id, or null for a backup that is not part of a chain.</param>
/// <param name="Members">Ordered by level; a standalone backup is the only member.</param>
public sealed record BackupChain(string? Id, IReadOnlyList<BackupEntry> Members)
{
    /// <summary>The level-0 backup; null when it is gone (the increments left are then not restorable).</summary>
    public BackupEntry? Full => Members.FirstOrDefault(m => m.Chain is null or { Level: 0 });

    /// <summary>The newest member.</summary>
    public BackupEntry Tip => Members[^1];

    public bool IsChain => Id is not null;
    public bool Pinned => Members.Any(m => m.Pinned);
    public bool IsSafety => Members.Any(m => m.Kind == BackupKind.Safety);
    public bool FailedCheck => Members.Any(m => m.Metadata?.LastVerifyOk == false);

    /// <summary>When the chain began: its full's date (or the oldest member's, if the full is gone).</summary>
    public DateTimeOffset CreatedUtc => (Full ?? Members[0]).CreatedUtc;

    public long SizeBytes => Members.Sum(m => m.SizeBytes);

    /// <summary>Why the chain can't be restored as far as its newest member, or null when every link is there and matches.</summary>
    public string? Problem => BackupChains.Check(Members, Members.Count - 1);
}

/// <summary>What it takes to restore one backup of a chain: the backups to apply, in order.</summary>
/// <param name="Members">The full backup first, then each increment up to the chosen one. Empty when <paramref name="Problem"/> is set.</param>
public sealed record ChainResolution(IReadOnlyList<BackupEntry> Members, string? Problem)
{
    public bool Ok => Problem is null;
}

/// <summary>
/// Incremental backups grouped into chains (a full backup and the increments made on it), and what is wrong with a chain: a missing or
/// changed link, a break in the order.
/// </summary>
public static class BackupChains
{
    /// <summary>Groups one distro's backups into chains, newest first. Backups without chain information (and safety snapshots) are chains of one.</summary>
    public static IReadOnlyList<BackupChain> Group(IEnumerable<BackupEntry> backups)
    {
        var chains = new List<BackupChain>();
        var byId = new Dictionary<string, List<BackupEntry>>(StringComparer.Ordinal);
        foreach (var entry in backups)
        {
            if (entry.Chain is { } info && entry.Kind != BackupKind.Safety)
            {
                if (!byId.TryGetValue(info.Id, out var list))
                    byId[info.Id] = list = [];
                list.Add(entry);
            }
            else
            {
                chains.Add(new BackupChain(null, [entry]));
            }
        }
        foreach (var (id, members) in byId)
            chains.Add(new BackupChain(id, members.OrderBy(m => m.Chain!.Level).ThenBy(m => m.CreatedUtc).ToList()));
        return chains.OrderByDescending(c => c.CreatedUtc).ToList();
    }

    /// <summary>The chain a backup belongs to, among all of its distro's backups.</summary>
    public static BackupChain ChainOf(BackupEntry entry, IEnumerable<BackupEntry> sameDistro) =>
        Group(sameDistro).FirstOrDefault(c => c.Members.Any(m => SamePath(m, entry))) ?? new BackupChain(entry.Chain?.Id, [entry]);

    /// <summary>
    /// What restoring <paramref name="target"/> takes. The members are found beside it (in its folder) by chain id and level; every link must
    /// be there and be the one its follower was made to follow.
    /// </summary>
    public static ChainResolution Resolve(BackupEntry target, IEnumerable<BackupEntry> candidates)
    {
        if (target.Chain is not { } info || info.Level == 0)
            return new ChainResolution([target], null);
        var folder = Path.GetDirectoryName(target.FilePath);
        var before = candidates
            .Where(c => c.Kind != BackupKind.Safety && c.Chain is { } ci && ci.Id == info.Id && ci.Level < info.Level
                        && string.Equals(Path.GetDirectoryName(c.FilePath), folder, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Chain!.Level)
            .Select(g => g.OrderBy(c => c.CreatedUtc).First())
            .OrderBy(c => c.Chain!.Level)
            .ToList();
        // The target itself is always the last link.
        List<BackupEntry> members = [.. before, target];
        return Check(members, members.Count - 1) is { } problem ? new ChainResolution([], problem) : new ChainResolution(members, null);
    }

    /// <summary>Null when <paramref name="members"/> up to <paramref name="last"/> are a full backup and consecutive increments that each follow the one before.</summary>
    internal static string? Check(IReadOnlyList<BackupEntry> members, int last)
    {
        if (members.Count == 0)
            return "There is nothing in this chain.";
        if (members[0].Chain is { Level: > 0 })
            return "The full backup this chain starts from is missing.";
        for (var i = 1; i <= last && i < members.Count; i++)
        {
            var info = members[i].Chain!;
            if (info.Level != i)
                return $"An increment is missing before '{members[i].FileName}' (it is number {info.Level} in its chain, but the one before it is number {i - 1}).";
            if (!string.Equals(info.Parent, members[i - 1].FileName, StringComparison.OrdinalIgnoreCase))
                return $"'{members[i].FileName}' follows '{info.Parent}', which is not the backup before it in the chain.";
            var parentSha = members[i - 1].Metadata?.Sha256;
            if (info.ParentSha256 is { Length: > 0 } expected && parentSha is { Length: > 0 } actual && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                return $"'{members[i - 1].FileName}' is not the file '{members[i].FileName}' was made to follow (its checksum is different).";
        }
        return null;
    }

    /// <summary>A new chain id.</summary>
    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    private static bool SamePath(BackupEntry a, BackupEntry b) => string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase);
}
