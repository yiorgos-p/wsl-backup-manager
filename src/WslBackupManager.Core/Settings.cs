using System.Text.Json;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core;

/// <summary>
/// Everything the app keeps in settings.json: where backups and new distros go, the defaults for backups, clean-up rules, each distro's own
/// options, off-site, encryption, alerts and the update address.
/// </summary>
public sealed record AppSettings
{
    public static string DefaultBackupRoot => Path.Combine(AppPaths.UserProfile, "WSL-Backups");
    public static string DefaultInstallRoot => Path.Combine(AppPaths.UserProfile, "WSL");
    public static IReadOnlyList<string> DefaultExcludePatterns { get; } =
        ["docker-desktop*", "podman-*", "rancher-desktop*"]; // Podman names a machine's distro podman-<machine>

    /// <summary>Where backups are written; each distro gets its own subfolder.</summary>
    public string BackupRoot { get; set; } = DefaultBackupRoot;

    /// <summary>Default parent folder for restored and cloned distros.</summary>
    public string InstallRoot { get; set; } = DefaultInstallRoot;

    public BackupFormat DefaultFormat { get; set; } = BackupFormat.TarGz;

    /// <summary>Wildcard patterns for distros that "back up all" skips (tool-managed VMs).</summary>
    public IReadOnlyList<string> ExcludePatterns { get; set; } = DefaultExcludePatterns;

    public RetentionPolicy Retention { get; set; } = RetentionPolicy.Default;

    public bool VerifyBeforeRestore { get; set; } = true;

    /// <summary>Where updates come from: a web address or a folder. Null uses the feed this copy was built with.</summary>
    public string? UpdateFeed { get; set; }

    /// <summary>Look for an update when the app starts.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>How distros are backed up unless their own options say otherwise.</summary>
    public BackupMethod DefaultMethod { get; set; } = BackupMethod.Export;

    /// <summary>Whether live backups are incremental, and when a new full backup starts, unless a distro's own options say otherwise.</summary>
    public IncrementOptions Increments { get; set; } = new();

    /// <summary>Per-distro options (method, exclusions, commands before and after), by distro name.</summary>
    public Dictionary<string, DistroOptions> Distros { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where each schedule reports its runs, by schedule name.</summary>
    public Dictionary<string, List<Alerts.AlertTarget>> ScheduleAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The options for <paramref name="distro"/>; empty ones when it has none.</summary>
    public DistroOptions OptionsFor(string distro) =>
        Distros.FirstOrDefault(d => string.Equals(d.Key, distro, StringComparison.OrdinalIgnoreCase)).Value ?? new DistroOptions();

    /// <summary>The method <paramref name="distro"/> is backed up with.</summary>
    public BackupMethod MethodFor(string distro) => OptionsFor(distro).Method ?? DefaultMethod;

    /// <summary>The incremental-backup options <paramref name="distro"/> follows: its own, else the general ones.</summary>
    public IncrementOptions IncrementsFor(string distro) => OptionsFor(distro).Increments ?? Increments;

    /// <summary>The alerts of <paramref name="schedule"/>; none when it has none.</summary>
    public IReadOnlyList<Alerts.AlertTarget> AlertsFor(string schedule) =>
        ScheduleAlerts.FirstOrDefault(d => string.Equals(d.Key, schedule, StringComparison.OrdinalIgnoreCase)).Value ?? [];

    /// <summary>
    /// The image whose throwaway container reads and fills volumes for volume backups (it needs <c>tar</c>). It is pulled the first time
    /// if it isn't there; name another one if your organization only allows certain registries.
    /// </summary>
    public string VolumeHelperImage { get; set; } = DefaultVolumeHelperImage;

    /// <summary>
    /// Alpine 3.24.4, pinned by the digest of its multi-platform index (Docker Hub, 2026-11-07): the same bytes every time, whatever
    /// "latest" moves to. Checked with wslc 3.0.3 (pulled and run by this reference).
    /// </summary>
    public const string DefaultVolumeHelperImage = "alpine:3.24.4@sha256:93b41ef40b1677fce8fcc64ff4af09daddfacf5040afde618bc46c1e2d1cc7d4";

    /// <summary>The second copy of the backups: a folder or a share.</summary>
    public Offsite.OffsiteSettings Offsite { get; set; } = new();

    /// <summary>Keep a copy of the settings and schedules in the backup folder (WslBackupManager-config-{PC name}.json, one per PC), refreshed as they change.</summary>
    public bool KeepConfigCopy { get; set; } = true;

    /// <summary>Whether new backups are encrypted, and with which key (kept in Windows' Credential Manager, never here).</summary>
    public EncryptionSettings Encryption { get; set; } = new();

    /// <summary>
    /// v0.14: show the Containers page (WSL's own containers, wslc). Off by default; the app shows it anyway when there are container
    /// backups, so nobody loses sight of theirs. wbm's container commands work either way.
    /// </summary>
    public bool ShowContainers { get; set; }

    /// <summary>
    /// v0.14: show the options most people never need: incremental backups, plain tar and tar.xz, commands before and after a backup,
    /// putting files back into a distro, renaming a distro, scheduled restore tests, schedules that run while signed out. Something already
    /// in use stays shown either way.
    /// </summary>
    public bool Advanced { get; set; }
}

public sealed record EncryptionSettings
{
    /// <summary>Encrypt new backups. Backups made before stay as they are.</summary>
    public bool Enabled { get; set; }

    /// <summary>The id of the key new backups are sealed with (<see cref="Offsite.OffsiteKey.Id"/>).</summary>
    public string? KeyId { get; set; }

    /// <summary>
    /// With a password set: the key sealed with it (a key file's text, <see cref="Backups.BackupKeys"/>). It is written beside the backups
    /// wherever they go, so the password opens them there; kept here too, so it follows a change of backup folder.
    /// </summary>
    public string? SealedKey { get; set; }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/>. A corrupt settings file never stops the app:
/// it is set aside as settings.json.bad and defaults are used.
/// </summary>
public sealed class SettingsStore(string filePath)
{
    private AppSettings? _current;

    public string FilePath { get; } = filePath;

    /// <summary>Set when the last load had to fall back to defaults.</summary>
    public string? LoadWarning { get; private set; }

    /// <summary>The settings file exists but couldn't be read, so what <see cref="Current"/> holds are defaults, not what the user chose.</summary>
    public bool WasUnreadable { get; private set; }

    /// <summary>
    /// The settings as the file holds them. Read again when the file changed since it was last read or written here: the app, wbm and
    /// scheduled runs share it, and a stale copy saved back would undo what another of them changed (encryption turned on, say).
    /// </summary>
    public AppSettings Current => _current is null || ChangedOnDisk() ? Load() : _current;

    private (DateTime Written, long Length)? _seen;

    private (DateTime, long)? Stamp()
    {
        try
        {
            var info = new FileInfo(FilePath);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return _seen;
        }
    }

    private bool ChangedOnDisk() => !Nullable.Equals(Stamp(), _seen);

    /// <summary>
    /// Changes the settings as they are on disk now: read again, changed, written, with other processes held off meanwhile. What every
    /// change of one or two settings should use.
    /// </summary>
    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        using var mutex = new Mutex(false, MutexName);
        var held = false;
        try
        {
            try
            {
                held = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }
            var fresh = Load();
            var changed = change(fresh);
            // Nothing to write: not a save, so not one that an unreadable file refuses either.
            if (ReferenceEquals(changed, fresh) || changed == fresh)
                return fresh;
            Save(changed);
            return _current!;
        }
        finally
        {
            if (held)
                mutex.ReleaseMutex();
        }
    }

    private string MutexName => @"Local\WslBackupManager-settings-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(FilePath).ToUpperInvariant())))[..16];

    public event EventHandler<AppSettings>? Changed;

    public AppSettings Load()
    {
        LoadWarning = null;
        WasUnreadable = false;
        try
        {
            _seen = Stamp();
            if (!File.Exists(FilePath))
                return _current = new AppSettings();
            var loaded = JsonSerializer.Deserialize<AppSettings>(ReadText(), WbmJson.Options);
            return _current = Normalize(loaded ?? new AppSettings());
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            WasUnreadable = true;
            // A file that was only held by something else is read again the next time the settings are asked for; a damaged one when it changes.
            if (ex is IOException or UnauthorizedAccessException)
                _seen = null;
            LoadWarning = $"Settings file couldn't be read ({ex.Message}). Using defaults; the old file was kept as {Path.GetFileName(FilePath)}.bad.";
            try { KeepUnreadableCopy(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return _current = new AppSettings();
        }
    }

    // The file may be held for a moment by whatever else reads it (another copy of the app, an antivirus): that isn't "unreadable".
    private string ReadText()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(FilePath);
            }
            catch (IOException) when (attempt < 5 && File.Exists(FilePath))
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }

    // A copy of the unreadable file, kept so it can be looked at or repaired; an earlier different one is never written over.
    private void KeepUnreadableCopy()
    {
        var bad = FilePath + ".bad";
        if (File.Exists(bad) && !File.ReadAllBytes(bad).AsSpan().SequenceEqual(File.ReadAllBytes(FilePath)))
            bad = $"{FilePath}.{DateTime.Now:yyyyMMdd-HHmmss}.bad";
        File.Copy(FilePath, bad, overwrite: true);
    }

    /// <summary>
    /// Writes the settings. Refused while the file there couldn't be read (v0.16.3): what would be written is the defaults plus one
    /// change, over the backup folder, the encryption and everything else the file may still hold, and a scheduled run would then find a
    /// good file and back up with those defaults. <paramref name="replaceUnreadable"/> is for the user saving the whole of the settings
    /// with the warning in front of them.
    /// </summary>
    public void Save(AppSettings settings, bool replaceUnreadable = false)
    {
        if (WasUnreadable && !replaceUnreadable)
            throw new WbmException($"The settings file ({FilePath}) can't be read, so nothing was saved over it: what it holds would be lost. " +
                                   $"Put it right or move it away (a copy is {Path.GetFileName(FilePath)}.bad), or save the settings anew on the app's Settings page.");
        settings = Normalize(settings);
        // settings.json holds alert tokens in the clear. %APPDATA% is yours alone; a data folder moved elsewhere (--data-dir, WBM_DATA_DIR)
        // took the drive's permissions until v0.14.5. Now the file itself is kept to you, SYSTEM and Administrators, and so is its folder
        // when nothing but the app's files is in it (a drive's root, or a folder shared with other things, is left as it is).
        var folder = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        if (DataFolder.HoldsOnlyAppFiles(folder))
            BackupFolderAccess.KeepPrivate(folder);
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(settings, WbmJson.Options), BackupFolderAccess.PrivateFileSecurity(folder));
        _current = settings;
        _seen = Stamp();
        WasUnreadable = false;
        LoadWarning = null;
        Changed?.Invoke(this, settings);
    }

    // JSON can contain explicit nulls or blanks for any field; repair them instead of crashing later.
    internal static AppSettings Normalize(AppSettings s) => s with
    {
        BackupRoot = string.IsNullOrWhiteSpace(s.BackupRoot) ? AppSettings.DefaultBackupRoot : Path.GetFullPath(s.BackupRoot),
        InstallRoot = string.IsNullOrWhiteSpace(s.InstallRoot) ? AppSettings.DefaultInstallRoot : Path.GetFullPath(s.InstallRoot),
        ExcludePatterns = s.ExcludePatterns ?? AppSettings.DefaultExcludePatterns,
        Retention = s.Retention ?? RetentionPolicy.Default,
        Increments = (s.Increments ?? new IncrementOptions()).Normalized(),
        UpdateFeed = string.IsNullOrWhiteSpace(s.UpdateFeed) ? null : s.UpdateFeed.Trim(),
        // Every saved settings file holds the helper image; one saved before v0.10 holds the old default, which moves with "latest". It
        // becomes the pinned one (a helper someone chose themselves stays as it is).
        VolumeHelperImage = string.IsNullOrWhiteSpace(s.VolumeHelperImage) || string.Equals(s.VolumeHelperImage.Trim(), "alpine:latest", StringComparison.OrdinalIgnoreCase)
            ? AppSettings.DefaultVolumeHelperImage
            : s.VolumeHelperImage.Trim(),
        // Case-insensitive keys (JSON doesn't keep the comparer), and nothing kept for distros or schedules left empty.
        Distros = CaseInsensitive((s.Distros ?? [])
            .Where(d => d.Value is not null)
            .Select(d => KeyValuePair.Create(d.Key, d.Value with { Exclude = (d.Value.Exclude ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(), Increments = d.Value.Increments?.Normalized() }))
            .Where(d => !d.Value.IsEmpty)),
        Offsite = Offsite.OffsiteSettings.Normalized(s.Offsite),
        Encryption = s.Encryption is { KeyId: { } keyId } e && !string.IsNullOrWhiteSpace(keyId)
            ? e with { KeyId = keyId.Trim().ToLowerInvariant(), SealedKey = string.IsNullOrWhiteSpace(e.SealedKey) ? null : e.SealedKey }
            : new EncryptionSettings(), // on without a key can't be: nothing to seal with
        ScheduleAlerts = CaseInsensitive((s.ScheduleAlerts ?? [])
            .Select(a => KeyValuePair.Create(a.Key, (a.Value ?? []).Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Url)).ToList()))
            .Where(a => a.Value.Count > 0)),
    };

    /// <summary>A key written twice in different cases (by hand, say) keeps the last one instead of failing.</summary>
    private static Dictionary<string, T> CaseInsensitive<T>(IEnumerable<KeyValuePair<string, T>> pairs)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
            result[key] = value;
        return result;
    }
}
