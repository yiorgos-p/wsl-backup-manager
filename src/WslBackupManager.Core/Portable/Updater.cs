using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace WslBackupManager.Core.Portable;

/// <summary>
/// What an update folder offers: <c>wbm-update.json</c>, written by release.ps1 next to the exe it describes.
/// </summary>
public sealed record UpdateManifest
{
    public const string FileName = "wbm-update.json";

    public required string Version { get; init; }

    /// <summary>The exe's file name in the same folder, e.g. <c>WslBackupManager-0.4.1.exe</c>.</summary>
    public required string File { get; init; }

    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public DateTimeOffset? Published { get; init; }

    /// <summary>The publisher's signature over version, file, SHA-256 and size (base64, see <see cref="UpdateSignature"/>).</summary>
    public string? Signature { get; init; }

    /// <summary>Which key signed it (<see cref="UpdateSignature.KeyIdOf"/>).</summary>
    public string? KeyId { get; init; }
}

/// <summary>A newer version found in the update folder.</summary>
public sealed record AvailableUpdate(string Version, long SizeBytes, UpdateManifest Manifest);

/// <summary>Semantic versions as release.ps1 writes them: 1.2.3, or 1.2.3-tag.4 (lower than 1.2.3).</summary>
public static class SemanticVersion
{
    public static int Compare(string a, string b)
    {
        var (coreA, preA) = Split(a);
        var (coreB, preB) = Split(b);
        for (var i = 0; i < 3; i++)
        {
            var c = coreA[i].CompareTo(coreB[i]);
            if (c != 0)
                return c;
        }
        // A release is newer than any of its pre-releases.
        if (preA.Length == 0 || preB.Length == 0)
            return preB.Length.CompareTo(preA.Length);
        for (var i = 0; i < Math.Min(preA.Length, preB.Length); i++)
        {
            var numA = int.TryParse(preA[i], NumberStyles.None, CultureInfo.InvariantCulture, out var na);
            var numB = int.TryParse(preB[i], NumberStyles.None, CultureInfo.InvariantCulture, out var nb);
            var c = numA && numB ? na.CompareTo(nb)
                : numA ? -1
                : numB ? 1
                : string.CompareOrdinal(preA[i], preB[i]);
            if (c != 0)
                return Math.Sign(c);
        }
        return preA.Length.CompareTo(preB.Length);
    }

    private static (int[] Core, string[] Pre) Split(string version)
    {
        var text = version.Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = text.IndexOf('-');
        var core = (dash < 0 ? text : text[..dash]).Split('.');
        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (i < core.Length && !int.TryParse(core[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                throw new FormatException($"'{version}' isn't a version number.");
        }
        return (numbers, dash < 0 ? [] : text[(dash + 1)..].Split('.'));
    }
}

/// <summary>
/// Updates the portable exe in place: read the update folder's manifest (and check the publisher signed it), download the new exe next to
/// this one, check its size and SHA-256, then swap. Windows lets a running exe be renamed, so the window (and any scheduled backup still
/// running) carries on with the old one until it exits; the old file is deleted at the next start.
/// </summary>
/// <param name="trustedKeys">The public keys a manifest must be signed with; null for <see cref="UpdateSignature.TrustedKeys"/>.</param>
public sealed class Updater(string appExe, string feed, HttpClient? http = null, IReadOnlyList<string>? trustedKeys = null)
{
    public string AppExe { get; } = Path.GetFullPath(appExe);
    public string Feed { get; } = feed.Trim();
    private readonly IReadOnlyList<string> _trustedKeys = trustedKeys ?? UpdateSignature.TrustedKeys;

    public string DownloadPath => AppExe + ".download";
    public string OldPath => AppExe + ".old";

    public static string? FeedFor(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.UpdateFeed) ? WbmInfo.BuiltInUpdateFeed : settings.UpdateFeed.Trim();

    private bool IsWeb => Feed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || Feed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private string Locate(string file) => IsWeb ? Feed.TrimEnd('/') + "/" + Uri.EscapeDataString(file) : Path.Combine(Feed, file);

    /// <summary>The newer version in the update folder, or null if <paramref name="currentVersion"/> is the latest.</summary>
    public async Task<AvailableUpdate?> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        UpdateManifest manifest;
        try
        {
            var json = await ReadManifestTextAsync(Locate(UpdateManifest.FileName), cancellationToken);
            manifest = JsonSerializer.Deserialize<UpdateManifest>(json, WbmJson.Options)
                ?? throw new JsonException("it's empty");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or TaskCanceledException
                                       or UriFormatException or ArgumentException or NotSupportedException
                                       && !cancellationToken.IsCancellationRequested)
        {
            throw new WbmException($"Couldn't read {Locate(UpdateManifest.FileName)}: {ex.Message}", ex);
        }
        // JSON can say null for anything: a manifest without these is refused, not a crash at start.
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.File) || manifest.Sha256 is not { Length: 64 }
            || manifest.File!.IndexOfAny(['/', '\\', ':']) >= 0 || manifest.File.Any(char.IsControl) || manifest.File.Trim('.').Length == 0)
            throw new WbmException($"{UpdateManifest.FileName} in {Feed} doesn't look right (file '{manifest?.File}').");
        // The checksum only proves the download is what the manifest names; the signature proves the publisher named it.
        if (UpdateSignature.Problem(manifest, _trustedKeys) is { } unsigned)
            throw new WbmException($"{UpdateManifest.FileName} in {Feed} wasn't used: {unsigned}. The app only installs updates its publisher signed.");
        try
        {
            // A signed pre-release (0.12.0-beta.1) is never offered to a stable copy: the channel isn't signed, so an old pre-release's manifest,
            // put back in the folder, would otherwise pass for the newer version.
            if (manifest.Version.Contains('-', StringComparison.Ordinal) && !currentVersion.Contains('-', StringComparison.Ordinal))
                return null;
            return SemanticVersion.Compare(manifest.Version, currentVersion) > 0 ? new AvailableUpdate(manifest.Version, manifest.Size, manifest) : null;
        }
        catch (FormatException ex)
        {
            throw new WbmException($"{UpdateManifest.FileName} in {Feed}: {ex.Message}", ex);
        }
    }

    /// <summary>Throws when the folder holding the exe can't be written to (say, Program Files), so it can't update itself there.</summary>
    public void RequireWritableFolder()
    {
        var probe = Path.Combine(Path.GetDirectoryName(AppExe)!, $".wbm-write-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WbmException($"The folder {Path.GetDirectoryName(AppExe)} can't be written to, so the app can't update itself there. Move it to a folder of yours, or replace it by hand.", ex);
        }
    }

    /// <summary>Downloads the new exe next to the current one and checks its size and SHA-256.</summary>
    public async Task DownloadAsync(AvailableUpdate update, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        RequireWritableFolder();
        var source = Locate(update.Manifest.File);
        try
        {
            await using (var target = File.Create(DownloadPath))
            {
                await using var input = IsWeb
                    ? await Http().GetStreamAsync(source, cancellationToken)
                    : File.OpenRead(source);
                var buffer = new byte[1 << 20];
                long copied = 0;
                var lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    copied += read;
                    // Not a byte past what the signed manifest says (v0.14.2): a feed can't fill the disk before the check.
                    if (update.SizeBytes > 0 && copied > update.SizeBytes)
                        throw new WbmException($"The download of version {update.Version} is bigger than its {update.SizeBytes:N0} bytes, so it was stopped. Try again.");
                    var p = update.SizeBytes > 0 ? (int)Math.Min(100, copied * 100 / update.SizeBytes) : -1;
                    if (p != lastPercent && p >= 0)
                        percent?.Report(lastPercent = p);
                }
            }
            var info = new FileInfo(DownloadPath);
            if (update.SizeBytes > 0 && info.Length != update.SizeBytes)
                throw new WbmException($"The download of version {update.Version} is {info.Length:N0} bytes, not {update.SizeBytes:N0}. Try again.");
            string sha256;
            await using (var check = File.OpenRead(DownloadPath))
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancellationToken));
            if (!string.Equals(sha256, update.Manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new WbmException($"The download of version {update.Version} doesn't match its checksum, so it wasn't used. Try again.");
        }
        catch (Exception ex)
        {
            TryDelete(DownloadPath);
            if (ex is WbmException or OperationCanceledException)
                throw;
            if (ex is HttpRequestException or IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
                throw new WbmException($"Couldn't download {source}: {ex.Message}", ex);
            throw;
        }
    }

    /// <summary>
    /// Puts the downloaded exe in place of the current one, which stays as .old (it may be running). In one step where the disk can
    /// (v0.16.4): the current exe gets .old as a second name, and the new one is renamed over the first, so a kill or a power cut finds
    /// the old exe or the new one, never none. Where it can't (no hard links: FAT, some shares), the current one is renamed to .old and
    /// the new one put in its place; if that fails, it's put back.
    /// </summary>
    public void Swap()
    {
        if (!File.Exists(DownloadPath))
            throw new WbmException("There's no downloaded update to install.");
        TryDelete(OldPath);
        if (File.Exists(OldPath))
            throw new WbmException($"{OldPath} is still in use from the last update. Close every window of the app and try again.");
        try
        {
            if (!CreateHardLinkW(OldPath, AppExe, IntPtr.Zero))
                throw new IOException($"A second name for the current exe couldn't be made (Windows error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");
            File.Move(DownloadPath, AppExe, overwrite: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDelete(OldPath);
            if (File.Exists(OldPath) || !File.Exists(AppExe))
                throw new WbmException($"The update couldn't be put in place: {ex.Message}", ex);
        }
        File.Move(AppExe, OldPath);
        try
        {
            File.Move(DownloadPath, AppExe);
        }
        catch
        {
            File.Move(OldPath, AppExe);
            throw;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);

    /// <summary>At startup: removes what the last update left (the old exe, once nothing runs it; a broken download).</summary>
    public static void CleanUp(string appExe)
    {
        TryDelete(appExe + ".old");
        TryDelete(appExe + ".download");
    }

    private HttpClient Http() => http ?? SharedHttp.Value;

    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = TimeSpan.FromMinutes(10) });

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use; it goes next time.
        }
    }

    /// <summary>The manifest's text, read up to 64 KiB (it is a few hundred bytes): a feed can't make the app read without end (v0.14.2).</summary>
    private async Task<string> ReadManifestTextAsync(string location, CancellationToken cancellationToken)
    {
        const int Max = 64 * 1024;
        await using var stream = IsWeb ? await Http().GetStreamAsync(location, cancellationToken) : File.OpenRead(location);
        var buffer = new byte[Max + 1];
        var total = 0;
        int read;
        while (total <= Max && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
            total += read;
        if (total > Max)
            throw new JsonException($"it is over {Max / 1024} KiB");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }
}
