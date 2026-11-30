using System.Text.Json;
using System.Text.Json.Serialization;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Offsite;

/// <summary>One part of a copy sent in parts over SFTP before v0.14: such copies are no longer read, only recognised and listed as a problem.</summary>
public sealed record OffsitePart
{
    public required string Name { get; set; }
    public long Size { get; set; }
    public required string Sha256 { get; set; }
}

/// <summary>
/// The note kept next to each off-site copy (<c>file.json</c>). It is written last, after the copy has been checked, so a
/// copy without one isn't finished. It has what is needed to list, prune and bring the copy back.
/// </summary>
public sealed record OffsiteManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Tool { get; set; } = "WslBackupManager";
    public string? ToolVersion { get; set; }

    /// <summary>"distro", "container", "image" or "volume".</summary>
    public string Kind { get; set; } = "distro";

    /// <summary>The folder the copy is in, under this PC's folder: a distro's name, or <c>wslc/containers/web</c>.</summary>
    public required string Group { get; set; }

    /// <summary>The backup's name on the PC it came from, e.g. <c>Ubuntu_20261104-101010.tar.gz</c>.</summary>
    public required string FileName { get; set; }

    /// <summary>The distro, container or image it is a backup of.</summary>
    public string Source { get; set; } = "";

    public DateTimeOffset CreatedUtc { get; set; }
    public bool Pinned { get; set; }

    /// <summary>SHA-256 and size of the backup as it is on the PC (before any encryption).</summary>
    public string? SourceSha256 { get; set; }
    public long SourceSize { get; set; }

    public bool Encrypted { get; set; }
    public string? KeyId { get; set; }

    /// <summary>SHA-256 and size of the file as it is stored here (encrypted, if it is).</summary>
    public string? RemoteSha256 { get; set; }
    public long RemoteSize { get; set; }

    /// <summary>The chain of incremental backups this backup is in, and its place in it (0 is the full backup). Kept apart from the sidecar, which is sealed when the copy is encrypted.</summary>
    public string? ChainId { get; set; }
    public int? ChainLevel { get; set; }

    public DateTimeOffset CopiedUtc { get; set; }
    public string? CopiedFrom { get; set; }

    /// <summary>The backup's own sidecar, as it was (without notes and paths when the copy is encrypted).</summary>
    public JsonElement? Metadata { get; set; }

    /// <summary>
    /// Null: the copy is the one file <see cref="RemoteFileName"/>. Set only on copies sent in parts over SFTP before v0.14
    /// (<c>file.p00001</c>…), which this version doesn't read; joining the parts (<c>copy /b</c>, <c>cat</c>) gives the file.
    /// </summary>
    public List<OffsitePart>? Parts { get; set; }

    /// <summary>For an encrypted copy, the same sidecar sealed with the key (base64 of a WBME stream): notes and a container's settings stay private.</summary>
    public string? SealedMetadata { get; set; }

    /// <summary>
    /// v0.12.1: the group an encrypted copy was made in, when it has moved since (its distro was renamed). Its data and sealed note
    /// stay bound to that group; null when it hasn't moved.
    /// </summary>
    public string? SealedIn { get; set; }

    /// <summary>The group the encryption of this copy is bound to.</summary>
    [JsonIgnore]
    public string CryptoGroup => SealedIn ?? Group;

    [JsonIgnore]
    public string RemoteFileName => LogicalName(FileName, Encrypted ? KeyId : null);

    /// <summary>
    /// The name of a copy's data: the backup's name, or for an encrypted copy that name with the key's id and <c>.wbme</c>. The key
    /// is in the name so that a copy re-encrypted under another key sits beside the old one until it is complete, never on top of it.
    /// </summary>
    public static string LogicalName(string fileName, string? keyId) => keyId is null ? fileName : $"{fileName}.{keyId}{EncryptedSuffix}";

    public const string EncryptedSuffix = ".wbme";
}

/// <summary>A copy found at the destination.</summary>
public sealed record RemoteBackup(string Machine, OffsiteManifest Manifest)
{
    /// <summary>Folder of the copy, from the root of the destination.</summary>
    public string Folder => RemotePath.Combine(Machine, Manifest.Group);

    public string DataPath => RemotePath.Combine(Folder, Manifest.RemoteFileName);

    /// <summary>Every file the copy is made of: the one file, or its parts.</summary>
    public IReadOnlyList<string> DataPaths => Manifest.Parts is { Count: > 0 } parts
        ? parts.Select(p => RemotePath.Combine(Folder, p.Name)).ToList()
        : [DataPath];

    public string ManifestPath => DataPath + BackupCatalog.MetadataSuffix;

    public string Description => $"{Manifest.Source} {Manifest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
}

/// <summary>What was found at the destination.</summary>
public sealed record OffsiteListing(
    IReadOnlyList<RemoteBackup> Backups,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Unfinished)
{
    /// <summary>Unfinished uploads that nothing has touched for a week; they are cleared on the next copy.</summary>
    public IReadOnlyList<string> StalePartials { get; init; } = [];

    public long Bytes => Backups.Sum(b => b.Manifest.RemoteSize);
}

public sealed record OffsiteProblem(string Item, string Message);

/// <summary>What the copy after a backup did, for the run's report: its lines, and whether something of it failed.</summary>
public sealed record OffsiteAfterBackup(bool Problem, IReadOnlyList<string> Lines, OffsiteSyncResult? Result);

public sealed record OffsiteSyncResult(
    IReadOnlyList<string> Copied,
    int UpToDate,
    int Refreshed,
    IReadOnlyList<OffsiteProblem> Failed,
    IReadOnlyList<string> Pruned,
    IReadOnlyList<OffsiteProblem> PruneFailed,
    long BytesCopied)
{
    /// <summary>Copies moved to a renamed distro's new name instead of being sent again (v0.12.1).</summary>
    public int Moved { get; init; }

    /// <summary>Backups the off-site retention rules don't want (so they weren't sent).</summary>
    public int LeftOut { get; init; }

    public bool Succeeded => Failed.Count == 0 && PruneFailed.Count == 0;

    /// <summary>A copy failed, so the clean-up wasn't done: what it would remove might be all there is of something.</summary>
    public bool PruneSkipped { get; init; }

    public string Summary =>
        $"{Copied.Count} copied off-site ({Format.Bytes(BytesCopied)}), {UpToDate} already there" +
        (Refreshed > 0 ? $", {Refreshed} updated" : "") +
        (Moved > 0 ? $", {Moved} moved to a renamed distro's new name" : "") +
        (LeftOut > 0 ? $", {LeftOut} older ones left out by the off-site clean-up rules" : "") +
        (PruneSkipped ? ", clean-up skipped because a copy failed" : "") +
        (Pruned.Count > 0 ? $", {Pruned.Count} old ones removed" : "") +
        (Failed.Count > 0 ? $", {Failed.Count} failed" : "") +
        (PruneFailed.Count > 0 ? $", {PruneFailed.Count} couldn't be removed" : "") + ".";
}

public sealed record OffsiteTestResult(bool Ok, string Message, IReadOnlyList<string> Machines);
