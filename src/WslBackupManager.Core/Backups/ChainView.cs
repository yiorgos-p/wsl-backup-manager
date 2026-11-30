namespace WslBackupManager.Core.Backups;

/// <summary>
/// GNU tar's list of the names in a folder, as an incremental backup keeps it ("dumpdir"): records of a control character and a name, each
/// ending in a NUL, the whole list ending in an extra NUL. <c>Y</c> is a name that is in this archive, <c>N</c> one that is there but
/// unchanged, <c>D</c> a folder; <c>R</c> and <c>T</c> are the old and new name of a folder that was renamed; <c>X</c> sets up a swap.
/// A name that isn't in the list isn't in the folder any more.
/// </summary>
internal static class DumpDirs
{
    public readonly record struct Record(char Control, string Name);

    public static List<Record> Parse(string text)
    {
        var records = new List<Record>();
        foreach (var token in text.Split('\0'))
        {
            if (token.Length > 0)
                records.Add(new Record(token[0], token[1..]));
        }
        return records;
    }

    /// <summary>The names the folder holds, according to its list.</summary>
    public static HashSet<string> Names(string text) =>
        Parse(text).Where(r => r.Control is not ('R' or 'T' or 'X')).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The renames in a series of lists, as (old path, new path), in the order written: GNU tar's extraction does them in that order, each
    /// with a plain rename, which fails if the new name is taken (measured: "Cannot rename ./a to ./b: Directory not empty"). Names of folders
    /// inside folders that move are the ones they have after the moves before them. Null with a reason when they are not renames this app
    /// follows: a swap or a ring of folders, which tar writes with a temporary name (an empty name in a record, or an X record), and which
    /// GNU tar itself can't unpack here (it fails creating the temporary folder).
    /// </summary>
    public static string? Renames(IEnumerable<string> lists, out List<(string Old, string New)> pairs)
    {
        pairs = [];
        string? pendingOld = null;
        foreach (var list in lists)
        {
            foreach (var record in Parse(list))
            {
                switch (record.Control)
                {
                    case 'X':
                        return "folders are swapped around";
                    case 'R':
                        if (pendingOld is not null)
                            return "a rename is cut short";
                        pendingOld = record.Name;
                        break;
                    case 'T':
                        if (pendingOld is null)
                            return "a rename is cut short";
                        if (pendingOld.Length == 0 || record.Name.Length == 0)
                            return "folders are swapped around";
                        var pair = (BackupIndex.NormalizeFolder(pendingOld), BackupIndex.NormalizeFolder(record.Name));
                        pendingOld = null;
                        if (pair.Item1.Length == 0 || pair.Item2.Length == 0)
                            return "the top folder is renamed";
                        // Names that climb out or say nothing are never a folder the backup holds (v0.14.2).
                        if (pair.Item1.Split('/').Concat(pair.Item2.Split('/')).Any(part => part is "" or "." or ".." || part.Contains('\0')))
                            return "a folder is renamed to or from a name that isn't one";
                        pairs.Add(pair);
                        break;
                }
            }
        }
        return pendingOld is not null ? "a rename is cut short" : null;
    }
}

/// <summary>What a chain of backups holds as of one of them: the full backup's list, changed by each increment in turn.</summary>
internal static class ChainView
{
    /// <summary>
    /// The lists of what each backup holds (the full backup first, then each increment in order), as one: what restoring up to the last one
    /// would leave. An entry remembers which backup it is read from.
    /// </summary>
    public static BackupIndex Merge(IReadOnlyList<BackupIndex> indexes, IReadOnlyList<BackupEntry> members)
    {
        if (indexes.Count != members.Count || indexes.Count == 0)
            throw new ArgumentException("There must be one list for each backup.");
        var state = new Dictionary<string, BrowseEntry>(StringComparer.Ordinal);
        foreach (var entry in indexes[0].Stored)
            state[entry.Path] = entry with { Member = 0, DumpDir = null };

        for (var i = 1; i < indexes.Count; i++)
        {
            var increment = indexes[i];
            var ordered = increment.Stored.OrderBy(e => e.Ordinal).ToList();
            var lists = new List<(string Dir, string List)>();
            if (increment.RootDumpDir is not null)
                lists.Add(("", increment.RootDumpDir));
            lists.AddRange(ordered.Where(e => e.DumpDir is not null).Select(e => (e.Path, e.DumpDir!)));

            if (DumpDirs.Renames(lists.Select(l => l.List), out var renames) is { } why)
                throw new WbmException($"{members[i].FileName} holds a change this app can't follow ({why}). Restore it as a new distro to look inside.");
            if (ApplyRenames(state, renames) is { } stuck)
                throw new WbmException($"{members[i].FileName} holds a change this app can't follow ({stuck}). Restore it as a new distro to look inside.");

            Purge(state, lists);
            foreach (var entry in ordered)
            {
                if (state.TryGetValue(entry.Path, out var existing) && existing.Kind == BrowseKind.Directory && entry.Kind != BrowseKind.Directory)
                    RemoveBelow(state, entry.Path);
                state[entry.Path] = entry with { Member = i, ArchivePath = null, DumpDir = null };
            }
        }
        return new BackupIndex(state.Values, indexes.Sum(x => x.ArchiveEntries), indexes.Sum(x => x.UnsafeEntries), null, members);
    }

    /// <summary>Does the increment hold any rename (or anything else that goes with one)?</summary>
    public static bool HasRenames(BackupIndex increment) =>
        (increment.RootDumpDir is not null && DumpDirs.Parse(increment.RootDumpDir).Any(r => r.Control is 'R' or 'T' or 'X'))
        || increment.Stored.Any(e => e.DumpDir is not null && DumpDirs.Parse(e.DumpDir).Any(r => r.Control is 'R' or 'T' or 'X'));

    /// <summary>
    /// Why an increment can't be trusted to restore, or null. Renames are where GNU tar's increments go wrong (a folder moved onto a name that
    /// a file had fails to unpack), so an increment may only hold renames of folders that were there to names that weren't, or that are
    /// themselves moved away in the same increment (swaps and rings of folders).
    /// </summary>
    public static string? UnsafeRename(BackupIndex previousState, BackupIndex increment)
    {
        var lists = new List<string>();
        if (increment.RootDumpDir is not null)
            lists.Add(increment.RootDumpDir);
        lists.AddRange(increment.Stored.OrderBy(e => e.Ordinal).Where(e => e.DumpDir is not null).Select(e => e.DumpDir!));
        if (DumpDirs.Renames(lists, out var renames) is { } why)
            return $"it holds renames tar can't unpack reliably ({why})";
        var state = previousState.Stored.ToDictionary(e => e.Path, e => e, StringComparer.Ordinal);
        return ApplyRenames(state, renames) is { } stuck ? $"{stuck}" : null;

    }

    /// <summary>
    /// Does the renames to the tree one after the other, as GNU tar's extraction does: each takes a folder that is there to a name nothing
    /// has. Null when all were done; otherwise why it got stuck, which is what tar's extraction would be stuck on too.
    /// </summary>
    internal static string? ApplyRenames(Dictionary<string, BrowseEntry> state, List<(string Old, string New)> renames)
    {
        foreach (var (from, to) in renames)
        {
            if (!IsFolder(state, from))
                return $"a folder it says was renamed (/{from}) wasn't there";
            if (Exists(state, to))
                return $"a folder was moved onto a name that something else keeps (/{to})";
            Move(state, from, to);
        }
        return null;
    }

    private static bool IsFolder(Dictionary<string, BrowseEntry> state, string path) =>
        state.TryGetValue(path, out var e) ? e.Kind == BrowseKind.Directory : state.Keys.Any(k => k.StartsWith(path + "/", StringComparison.Ordinal));

    private static bool Exists(Dictionary<string, BrowseEntry> state, string path) =>
        state.ContainsKey(path) || state.Keys.Any(k => k.StartsWith(path + "/", StringComparison.Ordinal));

    private static void Move(Dictionary<string, BrowseEntry> state, string from, string to)
    {
        foreach (var key in state.Keys.Where(k => k == from || k.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
        {
            var entry = state[key];
            state.Remove(key);
            var moved = to + key[from.Length..];
            state[moved] = entry with { Path = moved, ArchivePath = entry.ArchivePath ?? entry.Path };
        }
    }

    // Each folder with a list keeps only the names in it; whatever else was in it goes, with everything below.
    private static void Purge(Dictionary<string, BrowseEntry> state, List<(string Dir, string List)> lists)
    {
        var keep = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (dir, list) in lists)
            keep[dir] = DumpDirs.Names(list);
        var gone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in state.Keys)
        {
            var slash = key.LastIndexOf('/');
            var parent = slash >= 0 ? key[..slash] : "";
            if (keep.TryGetValue(parent, out var names) && !names.Contains(key[(slash + 1)..]))
                gone.Add(key);
        }
        if (gone.Count == 0)
            return;
        foreach (var key in state.Keys.ToList())
        {
            for (var p = key; p.Length > 0; p = p.LastIndexOf('/') is var i and >= 0 ? p[..i] : "")
            {
                if (gone.Contains(p))
                {
                    state.Remove(key);
                    break;
                }
            }
        }
    }

    private static void RemoveBelow(Dictionary<string, BrowseEntry> state, string folder)
    {
        foreach (var key in state.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.Ordinal)).ToList())
            state.Remove(key);
    }
}
