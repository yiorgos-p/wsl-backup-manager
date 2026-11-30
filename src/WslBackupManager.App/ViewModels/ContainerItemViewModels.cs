using System.Globalization;
using System.Text.RegularExpressions;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.App.ViewModels;

/// <summary>Segoe Fluent Icons used for containers and images across the app.</summary>
public static class ContainerGlyphs
{
    /// <summary>A cube; the Backups page already uses the box (E7B8).</summary>
    public const string Container = "";
    public const string Image = "";

    public const string Volume = "";

    public static string For(ContainerBackupKind kind) => kind switch { ContainerBackupKind.Image => Image, ContainerBackupKind.Volume => Volume, _ => Container };
}

/// <summary>One container in the Containers list.</summary>
public sealed class ContainerItemViewModel(ContainerInfo info)
{
    public ContainerInfo Info { get; } = info;

    public string Name => Info.Name;
    public string Image => Info.Image;
    public bool IsRunning => Info.IsRunning;

    /// <summary>wslc's (Docker's) states, in the words the Distros page uses.</summary>
    public string StateText => Info.State.ToLowerInvariant() switch
    {
        "running" => "Running",
        "exited" => "Stopped",
        "created" => "Created",
        "" => "Unknown",
        var other => char.ToUpper(other[0], CultureInfo.CurrentCulture) + other[1..],
    };

    /// <summary>"Up 2 hours", "Exited (0) 2 hours ago"...</summary>
    public string StatusText => Info.Status.Length > 0 ? Info.Status : StateText;

    /// <summary>What the container itself wrote: wslc reports "18B (virtual 8.43MB)", the second part being with its image.</summary>
    public string SizeText => WslcSize.Written(Info.Size);

    public string Detail => SizeText.Length == 0 ? Image : $"{Image} · {SizeText}";

    public string DetailToolTip => Info.Size.Length == 0
        ? $"Image: {Image}"
        : $"Image: {Image}\nSize: {WslcSize.Describe(Info.Size)}";
}

/// <summary>One volume in the Volumes list.</summary>
public sealed class VolumeItemViewModel(VolumeInfo info, string? lastBackup)
{
    public VolumeInfo Info { get; } = info;
    public string Name => Info.Name;
    public string Detail => lastBackup is null ? "never backed up" : $"last backup {lastBackup}";
    public string ToolTip => $"{Info.Name}\nDriver: {(Info.Driver.Length == 0 ? "unknown" : Info.Driver)}";
}

/// <summary>One image in the Images list.</summary>
public sealed class ImageItemViewModel(ImageInfo info, int containers)
{
    public ImageInfo Info { get; } = info;

    public string Reference => Info.Reference;
    public bool IsUntagged => Info.Reference == Info.Id;
    public string DisplayName => !IsUntagged ? Info.Reference
        : Info.RepositoryName is { } repository ? $"{repository} (no tag) {ShortId}"
        : $"<untagged> {ShortId}";
    public string ShortId => Info.Id.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase) is { Length: > 12 } id ? id[..12] : Info.Id;
    public int Containers { get; } = containers;
    public string SizeText => WslcSize.Tidy(Info.Size);

    public string UsageText => Containers switch
    {
        0 => "not used by any container",
        1 => "used by 1 container",
        _ => $"used by {Containers} containers",
    };

    public string Detail => SizeText.Length == 0 ? UsageText : $"{SizeText} · {UsageText}";
    public string ToolTip => $"{Info.Reference}\nID {ShortId}" + (Info.CreatedAt.Length > 0 ? $"\nCreated {Info.CreatedAt}" : "");

    /// <summary>
    /// How many of <paramref name="containers"/> run <paramref name="image"/>. wslc's own count isn't reliable (Docker
    /// prints "N/A" unless asked), so it's worked out from the containers' image names, the way wslc resolves them.
    /// </summary>
    public static int CountUsers(ImageInfo image, IEnumerable<ContainerInfo> containers) =>
        Math.Max(image.Containers, containers.Count(c => Uses(c.Image, image)));

    private static bool Uses(string containerImage, ImageInfo image)
    {
        if (containerImage.Length == 0)
            return false;
        // "alpine" means "alpine:latest"; an untagged image shows up as (a prefix of) its id.
        var withTag = containerImage.Contains(':') || containerImage.Contains('@') ? containerImage : containerImage + ":latest";
        var bareId = image.Id.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase);
        var bareRef = containerImage.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase);
        return string.Equals(image.Reference, containerImage, StringComparison.OrdinalIgnoreCase)
            || string.Equals(image.Reference, withTag, StringComparison.OrdinalIgnoreCase)
            || (bareRef.Length >= 4 && bareId.StartsWith(bareRef, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>One row in the Container backups grid.</summary>
public sealed class ContainerBackupItemViewModel(ContainerBackupEntry entry, ActivityRecord? lastVerify, DateTimeOffset now)
{
    public ContainerBackupEntry Entry { get; } = entry;

    public ContainerBackupKind Kind => Entry.Kind;
    public bool IsImage => Entry.Kind == ContainerBackupKind.Image;
    public bool IsVolume => Entry.Kind == ContainerBackupKind.Volume;
    public string KindText => Entry.Kind switch { ContainerBackupKind.Image => "Image", ContainerBackupKind.Volume => "Volume", _ => "Container" };
    public string KindGlyph => ContainerGlyphs.For(Entry.Kind);
    public string Source => Entry.Source;

    public string? SourceToolTip => Entry.Metadata?.BaseImage is { Length: > 0 } image ? $"{Source}, created from {image}" : null;

    public string FileName => Entry.FileName;
    public string FilePath => Entry.FilePath;
    public DateTimeOffset CreatedUtc => Entry.CreatedUtc;
    public string CreatedText => Humanize.LocalTime(Entry.CreatedUtc);
    public string CreatedAgo => Humanize.Ago(Entry.CreatedUtc, now);
    public long SizeBytes => Entry.SizeBytes;
    public string SizeText => Humanize.Bytes(Entry.SizeBytes);
    public string? Notes => Entry.Notes;
    public bool Pinned => Entry.Pinned;
    public bool CanRecreateContainer => Entry.CanRecreateContainer;
    public bool IsEncrypted => Entry.IsEncrypted;

    public string? EncryptionTip => IsEncrypted
        ? $"Encrypted (AES-256){(Entry.Metadata?.EncryptionKeyId is { } id ? $" with key {id}" : "")}. It opens with the recovery key, on any PC."
        : null;

    public bool HasMetadataError => Entry.MetadataError is not null;
    public bool HasNoMetadata => Entry.Metadata is null && Entry.MetadataError is null;

    public string? MetadataProblem => Entry.MetadataError is { } error
        ? $"{error} The backup file itself may be fine; details like the checksum and the container's settings are unavailable."
        : HasNoMetadata ? "No metadata file: the name was taken from the folder, there's no checksum to verify against, and no saved settings to recreate a container from." : null;

    /// <summary>null = never verified, true = passed, false = failed. The backup's metadata is the record; history adds the summary text.</summary>
    public bool? VerifyOk => Entry.Metadata?.LastVerifyOk ?? lastVerify?.Success;

    private DateTimeOffset? VerifiedUtc => Entry.Metadata?.LastVerifiedUtc ?? lastVerify?.TimestampUtc;

    public string VerifyText => VerifiedUtc is { } when && VerifyOk is { } ok
        ? $"{(ok ? "Passed" : "Failed")} {Humanize.Ago(when, now)}"
        : "Not verified";

    public string? VerifyToolTip => VerifiedUtc is { } when
        ? $"{Humanize.LocalTime(when)}{(lastVerify is { } record && record.TimestampUtc == when ? ": " + record.Message : "")}"
        : null;
}

/// <summary>wslc prints Docker-style sizes ("438MB", "18B (virtual 8.43MB)"); these read them in the app's style.</summary>
public static partial class WslcSize
{
    /// <summary>"438MB" → "438 MB". Anything unrecognised is returned as it is.</summary>
    public static string Tidy(string size)
    {
        var match = Amount().Match(size.Trim());
        return match.Success ? $"{match.Groups[1].Value} {match.Groups[2].Value}" : size.Trim();
    }

    /// <summary>"18B (virtual 8.43MB)" → "18 B".</summary>
    public static string Written(string size)
    {
        var match = WithVirtual().Match(size.Trim());
        return Tidy(match.Success ? match.Groups[1].Value : size);
    }

    /// <summary>"18B (virtual 8.43MB)" → "18 B (8.43 MB with its image)".</summary>
    public static string Describe(string size)
    {
        var match = WithVirtual().Match(size.Trim());
        return match.Success
            ? $"{Tidy(match.Groups[1].Value)} ({Tidy(match.Groups[2].Value)} with its image)"
            : Tidy(size);
    }

    [GeneratedRegex(@"^([\d.,]+)\s*([kKMGTP]?i?B)$")]
    private static partial Regex Amount();

    [GeneratedRegex(@"^(.+?)\s*\(virtual\s+(.+)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex WithVirtual();
}
