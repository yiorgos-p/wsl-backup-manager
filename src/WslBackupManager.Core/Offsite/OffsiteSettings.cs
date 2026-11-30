using System.Text.Json.Serialization;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Offsite;

public enum OffsiteKind
{
    /// <summary>A folder: on a disk, a mapped drive, or a share (<c>\\nas\backups</c>). Windows does the SMB.</summary>
    Folder,

    /// <summary>An SFTP server: removed in v0.14. Still read from old settings, so they load and say what to do.</summary>
    Sftp,
}

/// <summary>Where the second copy of the backups goes, and how.</summary>
public sealed record OffsiteSettings
{
    /// <summary>Copies are made (and the other settings here are used) only when this is on.</summary>
    public bool Enabled { get; set; }

    public OffsiteKind Kind { get; set; }

    /// <summary>The folder or share the copies go to.</summary>
    public string Location { get; set; } = "";

    /// <summary>
    /// The folder under <see cref="Location"/> that this PC's copies go in. Empty: this PC's name. Setting it to another
    /// PC's name is how a new PC reaches the copies of an old one.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Before v0.14 copies could be encrypted on their own. Now a copy is the backup as it is (encrypted when backup encryption is on);
    /// this stays only so that settings which asked for it aren't quietly sent in the clear (see <see cref="OffsiteService.OldEncryptionProblem"/>).
    /// Saving the off-site settings again clears it.
    /// </summary>
    public bool Encrypt { get; set; }

    /// <summary>The key copies made before v0.14 were encrypted with, if they were: still needed to bring them back (a bundle carries it).</summary>
    public string? KeyId { get; set; }

    /// <summary>Copy new backups after each backup made by the app or by a scheduled run.</summary>
    public bool Auto { get; set; } = true;

    /// <summary>Also copy container and image backups.</summary>
    public bool IncludeContainers { get; set; } = true;

    /// <summary>After an upload, read the copy back and check its checksum (slower, but it is the only way to know it is good).</summary>
    public bool VerifyReadBack { get; set; } = true;

    /// <summary>What the second copy keeps, on its own and independent of the local rules.</summary>
    public RetentionPolicy Retention { get; set; } = RetentionPolicy.Default;

    /// <summary>The folder this PC's copies are in.</summary>
    [JsonIgnore]
    public string FolderName => FileOps.SanitizeFileName(string.IsNullOrWhiteSpace(Name) ? Environment.MachineName : Name.Trim());

    /// <summary>Settings from a file that may have nulls or odd values (hand-edited, imported): repaired, never throwing.</summary>
    public static OffsiteSettings Normalized(OffsiteSettings? s)
    {
        s ??= new OffsiteSettings();
        return s with
        {
            Location = (s.Location ?? "").Trim(),
            Name = (s.Name ?? "").Trim(),
            KeyId = string.IsNullOrWhiteSpace(s.KeyId) ? null : s.KeyId.Trim().ToLowerInvariant(),
            Retention = s.Retention ?? RetentionPolicy.Default,
        };
    }

    /// <summary>Returns a user-facing error, or null when these can be used.</summary>
    public string? Validate()
    {
        if (Kind == OffsiteKind.Sftp)
            return "Copies to an SFTP server were removed in v0.14. Choose a folder or a share (\\\\nas\\backups) instead.";
        if (string.IsNullOrWhiteSpace(Location))
            return "Choose the folder the copies go to.";
        if (!Path.IsPathFullyQualified(Location.Trim()))
            return $"'{Location}' isn't a full path. Use a drive (D:\\Backups) or a share (\\\\nas\\backups).";
        if (Name.Contains("..", StringComparison.Ordinal) || Name.IndexOfAny(['/', '\\']) >= 0)
            return "The name of this PC's folder can't contain slashes or '..'.";
        return null;
    }

    /// <summary>"folder D:\Offsite"; for messages.</summary>
    public string Describe() => Kind == OffsiteKind.Folder ? $"folder {Location}" : "SFTP server (no longer supported)";
}
