using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.App.ViewModels;

/// <summary>One row in the Backups grid.</summary>
public sealed class BackupItemViewModel(BackupEntry entry, DateTimeOffset now)
{
    public BackupEntry Entry { get; } = entry;

    public string Distro => Entry.DistroName;
    public string FileName => Entry.FileName;
    public string FilePath => Entry.FilePath;
    public DateTimeOffset CreatedUtc => Entry.CreatedUtc;
    public string CreatedText => Humanize.LocalTime(Entry.CreatedUtc);
    public string CreatedAgo => Humanize.Ago(Entry.CreatedUtc, now);

    public string KindText => Entry.Kind switch
    {
        BackupKind.Scheduled => "Scheduled",
        BackupKind.Safety => "Safety",
        _ => "Manual",
    };

    public bool IsSafety => Entry.Kind == BackupKind.Safety;

    /// <summary>"Full" for the backup a chain starts with, "Increment 3" for the ones after it, empty for a backup that stands alone.</summary>
    public string ChainText => Entry.Chain is { } chain ? (chain.Level == 0 ? "Full (chain start)" : $"Increment {chain.Level}") : "";

    public string ChainTip => Entry.Chain is null
        ? "A backup on its own: it can be restored by itself."
        : Entry.IsIncrement
            ? $"Holds only what changed since the backup before it ({Entry.Chain.Parent}). Restoring it uses the full backup of its chain and every increment up to this one."
            : "The full backup a chain starts with. Increments made after it hold what changed since.";
    /// <summary>As the file extension reads (vhdx rather than WSL's "vhd" option name).</summary>
    public string FormatText => Entry.Format switch
    {
        BackupFormat.Vhd => "vhdx",
        { } format => format.WslFormatName(),
        null => "?",
    };
    public bool IsEncrypted => Entry.IsEncrypted;

    public string? EncryptionTip => IsEncrypted
        ? $"Encrypted (AES-256){(Entry.Metadata?.EncryptionKeyId is { } id ? $" with key {id}" : "")}. It opens with the recovery key, on any PC."
        : null;

    public long SizeBytes => Entry.SizeBytes;
    public string SizeText => Humanize.Bytes(Entry.SizeBytes);
    public string? Notes => Entry.Notes;
    public bool Pinned => Entry.Pinned;

    public bool HasMetadataError => Entry.MetadataError is not null;

    /// <summary>A hand-copied file with no sidecar: no checksum, distro guessed from the file name.</summary>
    public bool HasNoMetadata => Entry.Metadata is null && Entry.MetadataError is null;

    public string? MetadataProblem => Entry.MetadataError is { } error
        ? $"{error} The backup file itself may be fine; details like the checksum are unavailable."
        : HasNoMetadata ? "No metadata file: the distro name was guessed from the file name and there's no checksum to verify against." : null;

    /// <summary>null = never verified, true = passed, false = failed.</summary>
    public bool? VerifyOk => Entry.Metadata?.LastVerifyOk;

    public string VerifyText => Entry.Metadata?.LastVerifiedUtc is { } when
        ? $"{(VerifyOk == true ? "Passed" : "Failed")} {Humanize.Ago(when, now)}"
        : "Not verified";
}
