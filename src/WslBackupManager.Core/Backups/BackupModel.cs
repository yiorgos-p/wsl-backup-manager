namespace WslBackupManager.Core.Backups;

public enum BackupFormat
{
    Tar,
    TarGz,
    TarXz,
    /// <summary>A copy of the WSL 2 disk image. Fastest to create and restore, but the largest.</summary>
    Vhd,
}

public enum BackupKind
{
    Manual,
    Scheduled,
    /// <summary>Taken automatically before a restore replaced the distro.</summary>
    Safety,
}

public enum RunningDistroPolicy
{
    /// <summary>Refuse to back up a running distro (exporting shuts it down).</summary>
    Fail,
    /// <summary>Terminate it first, then export.</summary>
    Stop,
    /// <summary>Leave it alone and report it as skipped.</summary>
    Skip,
}

public static class BackupFormatExtensions
{
    public static IReadOnlyList<BackupFormat> All { get; } = Enum.GetValues<BackupFormat>();

    public static string FileExtension(this BackupFormat format) => format switch
    {
        BackupFormat.Tar => ".tar",
        BackupFormat.TarGz => ".tar.gz",
        BackupFormat.TarXz => ".tar.xz",
        BackupFormat.Vhd => ".vhdx",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>The value for <c>wsl --export --format</c>.</summary>
    public static string WslFormatName(this BackupFormat format) => format switch
    {
        BackupFormat.Tar => "tar",
        BackupFormat.TarGz => "tar.gz",
        BackupFormat.TarXz => "tar.xz",
        BackupFormat.Vhd => "vhd",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static string DisplayName(this BackupFormat format) => format switch
    {
        BackupFormat.Tar => "tar (uncompressed)",
        BackupFormat.TarGz => "tar.gz (compressed)",
        BackupFormat.TarXz => "tar.xz (smallest, slowest)",
        BackupFormat.Vhd => "VHDX disk image (fastest)",
        _ => format.ToString(),
    };

    public static bool TryParse(string? text, out BackupFormat format)
    {
        switch (text?.Trim().TrimStart('.').ToLowerInvariant())
        {
            case "tar":
                format = BackupFormat.Tar;
                return true;
            case "tar.gz" or "targz" or "tgz" or "gz" or "gzip":
                format = BackupFormat.TarGz;
                return true;
            case "tar.xz" or "tarxz" or "txz" or "xz":
                format = BackupFormat.TarXz;
                return true;
            case "vhd" or "vhdx":
                format = BackupFormat.Vhd;
                return true;
            default:
                format = default;
                return false;
        }
    }

    /// <summary>Recognizes a backup file by extension; null for anything else (including *.partial work files and sidecars).</summary>
    public static BackupFormat? FromPath(string path)
    {
        // An encrypted backup is named as the plain one plus ".wbme".
        var name = BackupEncryption.WithoutSuffix(Path.GetFileName(path)).ToLowerInvariant();
        // Unfinished work files: x.tar.gz.<id>.partial, or x.vhdx.<id>.partial.vhdx (VHD exports need the extension).
        if (BackupCatalog.IsWorkFile(name))
            return null;
        if (name.EndsWith(".tar.gz") || name.EndsWith(".tgz"))
            return BackupFormat.TarGz;
        if (name.EndsWith(".tar.xz") || name.EndsWith(".txz"))
            return BackupFormat.TarXz;
        if (name.EndsWith(".tar"))
            return BackupFormat.Tar;
        if (name.EndsWith(".vhdx") || name.EndsWith(".vhd"))
            return BackupFormat.Vhd;
        return null;
    }
}

/// <summary>Sidecar JSON written next to every backup (<c>backup-file.json</c>).</summary>
public sealed record BackupMetadata
{
    public int SchemaVersion { get; set; } = 1;
    public string Tool { get; set; } = "WslBackupManager";
    public string? ToolVersion { get; set; }
    public required string DistroName { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public BackupFormat Format { get; set; }
    public BackupKind Kind { get; set; }
    public int WslVersion { get; set; }
    public int? DefaultUid { get; set; }
    public string? Flavor { get; set; }
    public string? OsVersion { get; set; }
    public string? SourceBasePath { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? Notes { get; set; }
    public bool Pinned { get; set; }
    public DateTimeOffset? LastVerifiedUtc { get; set; }
    public bool? LastVerifyOk { get; set; }

    /// <summary>How it was made; null in backups from before v0.5, which were all exports.</summary>
    public BackupMethod? Method { get; set; }

    /// <summary>What a live backup left out, as the distro's exclusions said at the time.</summary>
    public IReadOnlyList<string>? Excluded { get; set; }

    /// <summary>Where this backup sits in a chain of incremental backups (v0.8); null for a standalone full backup.</summary>
    public ChainInfo? Chain { get; set; }

    /// <summary>The key it is encrypted with (v0.11); null for a backup that isn't encrypted. <see cref="Sha256"/> and <see cref="SizeBytes"/> are of the file as stored.</summary>
    public string? EncryptionKeyId { get; set; }

    /// <summary>The registration id of the distro it was made from (v0.12): its own, whatever the distro is called later.</summary>
    public Guid? DistroId { get; set; }
}

/// <summary>
/// A chain is one full backup (level 0) and the increments after it. Each increment holds what changed since the backup before it,
/// so restoring one means its full backup plus every increment up to it.
/// </summary>
public sealed record ChainInfo
{
    /// <summary>Short id shared by all the backups of the chain; also the name of its snapshot file.</summary>
    public required string Id { get; set; }

    /// <summary>
    /// An id the app could have made (letters, digits, '-' and '_'): it becomes part of a file name beside the backups, so one read from a
    /// note that names a folder or a drive is refused (v0.14.2).
    /// </summary>
    public static bool IsSafeId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>0 for the full backup, 1 for the first increment, and so on.</summary>
    public int Level { get; set; }

    /// <summary>File name of the backup this one follows (an increment only).</summary>
    public string? Parent { get; set; }

    /// <summary>The parent's checksum when this was made: a parent that has changed since is not the one this follows.</summary>
    public string? ParentSha256 { get; set; }

    /// <summary>The registration id of the distro the chain was made from; a restored or re-imported distro has another.</summary>
    public Guid? DistroId { get; set; }

    /// <summary>What the distro's exclusions were; a change starts a new chain.</summary>
    public string? ExclusionsHash { get; set; }

    /// <summary>Checksum of the snapshot file as it was after this backup: the next increment may only continue from that exact state.</summary>
    public string? SnarSha256 { get; set; }
}

public sealed partial record BackupEntry
{
    public required string FilePath { get; init; }
    public BackupMetadata? Metadata { get; init; }

    /// <summary>Set when a sidecar exists but couldn't be read; the backup itself may still be fine.</summary>
    public string? MetadataError { get; init; }

    public long SizeBytes { get; init; }
    public DateTimeOffset LastWriteUtc { get; init; }

    public string FileName => Path.GetFileName(FilePath);
    public string MetadataPath => BackupCatalog.MetadataPathFor(FilePath);
    public BackupFormat? Format => Metadata?.Format ?? BackupFormatExtensions.FromPath(FilePath);
    public string DistroName => Metadata?.DistroName ?? BackupCatalog.InferDistroName(FilePath);
    // A sidecar without createdUtc would otherwise date the backup to year 1 and make it the first one pruned.
    public DateTimeOffset CreatedUtc => Metadata is { CreatedUtc: var created } && created != default ? created : LastWriteUtc;
    public bool Pinned => Metadata?.Pinned ?? false;
    public ChainInfo? Chain => Metadata?.Chain;
    public bool IsIncrement => Chain is { Level: > 0 };

    /// <summary>Named as an increment (<c>_inc</c>) but with no chain information: its note is missing or damaged, and by itself it is not a whole distro.</summary>
    public bool NamedLikeAnIncrementWithoutChain =>
        Chain is null && System.Text.RegularExpressions.Regex.IsMatch(FileName, @"_inc(_\d+)?\.(tar|tar\.gz|tgz)(\.wbme)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Encrypted: said by its note, or by its name when the note is missing.</summary>
    public bool IsEncrypted => Metadata?.EncryptionKeyId is not null || BackupEncryption.HasSuffix(FilePath);

    /// <summary>
    /// Its note says; without one (missing or unreadable), a safety backup is still told by its name (<c>_pre-delete</c>, <c>_pre-restore</c>...),
    /// so clean-up never takes it for an ordinary one (v0.14.1).
    /// </summary>
    public BackupKind Kind => Metadata?.Kind ?? (SafetyName().IsMatch(FileName) ? BackupKind.Safety : BackupKind.Manual);

    [System.Text.RegularExpressions.GeneratedRegex(@"_\d{8}-\d{6}_pre-(delete|restore|move|resize|convert|rescue)(_\d+)?\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SafetyName();
    public string? Notes => Metadata?.Notes;
}
