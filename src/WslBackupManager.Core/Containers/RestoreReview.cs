using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WslBackupManager.Core.Containers;

/// <summary>
/// A container or image restore that would give the restored thing more than its own files (v0.14.5): folders of this PC, the PC's
/// network, root inside the container, or other images' names. Those come from the backup's note or archive, which anyone who can write the
/// backup folder can change, so they are said and need a yes (in the app a question, for wbm <c>--allow-host-access</c>).
/// </summary>
public sealed class ContainerRestoreNeedsYesException(IReadOnlyList<string> items)
    : WbmException("Restoring this backup would give it:" + string.Concat(items.Select(i => "\n  - " + i)) +
                   "\nThis comes from the backup's note or archive, which anyone who can write the backup folder could have changed. " +
                   "Nothing was changed. If it is what you expect, restore it from Containers in the app (it asks), or with 'wbm containers restore --allow-host-access'.")
{
    public IReadOnlyList<string> Items { get; } = items;
}

public static partial class RestoreReview
{
    /// <summary>What a container made from these settings could reach beyond itself, in words; empty when nothing.</summary>
    public static IReadOnlyList<string> HostAccessOf(ContainerSpec spec)
    {
        var items = new List<string>();
        foreach (var volume in spec.Volumes)
        {
            // "name:/dest" is a wslc volume (the container's own data); anything else is a folder of this PC.
            var source = SourceOf(volume);
            if (!VolumeName().IsMatch(source))
                items.Add($"this PC's folder {source} (mounted as {volume})");
        }
        if (string.Equals(spec.Network, "host", StringComparison.OrdinalIgnoreCase))
            items.Add("this PC's network (--network host: no network isolation)");
        if (spec.User is { Length: > 0 } user && (user == "0" || user.StartsWith("0:", StringComparison.Ordinal)
            || user.Equals("root", StringComparison.Ordinal) || user.StartsWith("root:", StringComparison.Ordinal)))
            items.Add($"root inside the container (--user {user})");
        return items;
    }

    /// <summary>
    /// The names an image archive (from <c>docker/wslc save</c>) gives the images in it: every <c>manifest.json</c>'s RepoTags and every OCI
    /// <c>index.json</c>'s image names, all of them, so neither a second copy of a file nor the other file of the two can bring a name
    /// unseen. Null when it has neither, or one that can't be read (what loading it would name can't be told).
    /// </summary>
    public static IReadOnlyList<string>? TagsOf(string archive)
    {
        try
        {
            using var file = File.OpenRead(archive);
            var gz = file.ReadByte() == 0x1f && file.ReadByte() == 0x8b;
            file.Position = 0;
            using var input = gz ? (Stream)new GZipStream(file, CompressionMode.Decompress) : file;
            using var tar = new TarReader(input);
            var names = new List<string>();
            var found = false;
            while (tar.GetNextEntry() is { } entry)
            {
                // Every spelling a loader that cleans paths would take for the same file (v0.16.1): ././manifest.json, x/../manifest.json.
                var name = CleanName(entry.Name);
                if (name is not ("manifest.json" or "index.json"))
                    continue;
                if (entry.DataStream is null || entry.Length > 16 << 20)
                    return null;
                using var json = JsonDocument.Parse(entry.DataStream);
                if (name == "manifest.json" ? !ReadManifest(json.RootElement, names) : !ReadIndex(json.RootElement, names))
                    return null;
                found = true;
            }
            return found ? names : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or FormatException or UnauthorizedAccessException
                                       or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>A tar entry's name as a path from the archive's top: no leading slash, no "." parts, ".." taken back.</summary>
    internal static string CleanName(string entryName)
    {
        var parts = new List<string>();
        foreach (var part in entryName.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }

    // [{"RepoTags": ["alpine:latest"], ...}]
    private static bool ReadManifest(JsonElement root, List<string> names)
    {
        if (root.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var image in root.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object)
                return false;
            if (!image.TryGetProperty("RepoTags", out var tags) || tags.ValueKind == JsonValueKind.Null)
                continue;
            if (tags.ValueKind != JsonValueKind.Array || !AddStrings(tags.EnumerateArray(), names))
                return false;
        }
        return true;
    }

    // {"manifests": [{"annotations": {"io.containerd.image.name": "docker.io/library/alpine:latest", "org.opencontainers.image.ref.name": "latest"}}]}
    private static bool ReadIndex(JsonElement root, List<string> names)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (!root.TryGetProperty("manifests", out var manifests))
            return true;
        if (manifests.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var manifest in manifests.EnumerateArray())
        {
            if (manifest.ValueKind != JsonValueKind.Object)
                return false;
            if (!manifest.TryGetProperty("annotations", out var annotations))
                continue;
            if (annotations.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var key in new[] { "io.containerd.image.name", "org.opencontainers.image.ref.name" })
            {
                if (!annotations.TryGetProperty(key, out var value))
                    continue;
                if (value.ValueKind != JsonValueKind.String)
                    return false;
                var text = value.GetString()!;
                // ref.name is often only a tag ("latest"), which names nothing on its own; a full name ("x/y:tag") is taken as one.
                if (key == "io.containerd.image.name" || text.Contains('/') || text.Contains(':'))
                    names.Add(text);
            }
        }
        return true;
    }

    private static bool AddStrings(IEnumerable<JsonElement> values, List<string> names)
    {
        foreach (var value in values)
        {
            if (value.ValueKind != JsonValueKind.String)
                return false;
            if (value.GetString() is { Length: > 0 } text)
                names.Add(text);
        }
        return true;
    }

    /// <summary>The names in the archive that aren't the backup's own image ("alpine" and "docker.io/library/alpine:latest" are the same).</summary>
    public static IReadOnlyList<string> OtherNames(IReadOnlyList<string> tags, string source) =>
        tags.Where(t => !string.Equals(Normal(t), Normal(source), StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string Normal(string reference)
    {
        var r = reference.Trim();
        foreach (var registry in new[] { "index.docker.io/", "docker.io/" })
        {
            if (r.StartsWith(registry, StringComparison.OrdinalIgnoreCase))
            {
                r = r[registry.Length..];
                break;
            }
        }
        if (r.StartsWith("library/", StringComparison.OrdinalIgnoreCase))
            r = r["library/".Length..];
        return ContainerBackupService.WithDefaultTag(r);
    }

    // "source:/dest" or "source:/dest:ro". A Windows folder ("C:\data") has a ':' of its own, so the destination is found from the end.
    private static string SourceOf(string volume)
    {
        var spec = volume.EndsWith(":ro", StringComparison.Ordinal) || volume.EndsWith(":rw", StringComparison.Ordinal) ? volume[..^3] : volume;
        var cut = spec.LastIndexOf(":/", StringComparison.Ordinal);
        return cut > 0 ? spec[..cut] : spec;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$")]
    private static partial Regex VolumeName();
}
