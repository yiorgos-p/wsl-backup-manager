using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.Core.Portable;

/// <summary>One thing to bring to the new PC: a distro, container, image or volume, with its newest backup as the old PC saw it.</summary>
public sealed record BundleItem
{
    /// <summary>"distro", "container", "image" or "volume".</summary>
    public required string Kind { get; init; }

    public required string Name { get; init; }

    /// <summary>The newest backup's file name; null if it had none, so it can't come along.</summary>
    public string? BackupFile { get; init; }

    public DateTimeOffset? BackupCreatedUtc { get; init; }
    public long BackupSizeBytes { get; init; }
    public string? BackupSha256 { get; init; }

    /// <summary>The default distro (what <c>wsl</c> opens).</summary>
    public bool IsDefault { get; init; }

    public string Key => $"{Kind}:{Name}";
}

/// <summary>Passphrase-sealed secrets: AES-256-GCM under a key from PBKDF2-HMAC-SHA256.</summary>
public sealed record SealedSecrets
{
    public int Iterations { get; init; }
    public required string Salt { get; init; }
    public required string Nonce { get; init; }
    public required string Ciphertext { get; init; }
    public required string Tag { get; init; }
}

/// <summary>An alert target's address and token, which can be secrets themselves (a webhook or topic address often is).</summary>
public sealed record AlertSecret(string? Url, string? Token);

/// <summary>What is sealed: the encryption keys (the backups', and the off-site key of copies encrypted before v0.14) and the alert addresses and tokens, none of which belong in a plain file.</summary>
public sealed record BundleSecrets
{
    public string? OffsiteKeyId { get; init; }
    public string? OffsiteKey { get; init; }

    /// <summary>The backup encryption key (v0.11), when it isn't the off-site key already in the bundle.</summary>
    public string? BackupKeyId { get; init; }
    public string? BackupKey { get; init; }

    /// <summary>By schedule name, in the order of that schedule's alerts.</summary>
    public Dictionary<string, List<AlertSecret>> Alerts { get; init; } = [];

    public bool IsEmpty => OffsiteKey is null && BackupKey is null && Alerts.Count == 0;
}

/// <summary>
/// Everything needed to set a new PC up like this one in a single file: the settings and schedules, the secrets (sealed with a
/// passphrase), and a list of what to bring back. The backups themselves are not in it; they come from the backup folder or the
/// off-site copies.
/// </summary>
public sealed record PcBundle
{
    public const string FileExtension = ".wbmbundle";

    public int SchemaVersion { get; init; } = 1;
    public string Tool { get; init; } = "WslBackupManager";
    public string? ToolVersion { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string PcName { get; init; } = "";

    /// <summary>The folder name this PC's off-site copies are under at the destination, so the new PC can find them.</summary>
    public string? OffsiteMachine { get; init; }

    public required ConfigExport Config { get; init; }
    public IReadOnlyList<BundleItem> Items { get; init; } = [];
    public SealedSecrets? Sealed { get; init; }

    /// <summary>The old PC's <c>%UserProfile%\.wslconfig</c> (WSL's own settings: memory, processors, networking), or null when it had none.</summary>
    public string? WslConfig { get; init; }

    public bool HasSecrets => Sealed is not null;

    /// <summary>
    /// What the sealed part was bound to, worked out from the file as it was read (<see cref="PcBundleFile.ContextOf(string)"/>); null for
    /// a bundle that wasn't read from a file.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? FileContext { get; init; }
}

/// <summary>
/// Reading and writing a PC bundle (.wbmbundle): its plain part, and its secrets sealed with a passphrase and bound to that plain part, so
/// neither can be changed without it showing.
/// </summary>
public static class PcBundleFile
{
    public const int MinimumPassphraseLength = OffsiteKeyring.MinimumPassphraseLength;

    /// <summary>Stands in the plain part for an alert address that is in the sealed part.</summary>
    public const string SealedUrl = "(sealed in the bundle)";

    private const long MaximumFileBytes = 16L << 20;
    private const string Aad = "WBM bundle v2:";

    public static void Write(string file, PcBundle bundle) =>
        AtomicFile.WriteAllText(file, JsonSerializer.Serialize(bundle, WbmJson.Options));

    public static PcBundle Read(string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaximumFileBytes)
                throw new JsonException("it is far too large to be a bundle");
            var text = File.ReadAllText(file);
            bool isSettingsCopy;
            using (var document = JsonDocument.Parse(text))
                isSettingsCopy = document.RootElement.ValueKind == JsonValueKind.Object && !document.RootElement.TryGetProperty("config", out _)
                                 && document.RootElement.TryGetProperty("settings", out _);
            PcBundle? bundle;
            if (isSettingsCopy)
            {
                // The settings copy kept with the backups (or a file exported before v0.14): settings and schedules, nothing to bring back.
                var export = JsonSerializer.Deserialize<ConfigExport>(text, WbmJson.Options);
                if (export is { SchemaVersion: > 1 })
                    throw new JsonException($"it's from a newer version ({export.ToolVersion}); update this app first");
                // The PC is in the copy's name (WslBackupManager-config-<PC>.json); its off-site copies are under the folder its settings name.
                var stem = Path.GetFileNameWithoutExtension(file);
                var pc = stem.StartsWith("WslBackupManager-config-", StringComparison.OrdinalIgnoreCase) ? stem["WslBackupManager-config-".Length..] : "";
                bundle = export is { Tool: "WslBackupManager", Settings: not null }
                    ? new PcBundle
                    {
                        ToolVersion = export.ToolVersion, CreatedUtc = export.ExportedUtc, Config = export, PcName = pc,
                        OffsiteMachine = string.IsNullOrWhiteSpace(export.Settings.Offsite?.Name) ? (pc.Length > 0 ? pc : null) : export.Settings.Offsite.Name.Trim(),
                    }
                    : null;
            }
            else
            {
                bundle = JsonSerializer.Deserialize<PcBundle>(text, WbmJson.Options);
                if (bundle is { Sealed: not null })
                    bundle = bundle with { FileContext = ContextOf(text) };
            }
            if (bundle is null || bundle.Tool != "WslBackupManager" || bundle.Config?.Settings is null)
                throw new JsonException("it isn't a WSL Backup Manager bundle or settings copy");
            if (bundle.SchemaVersion > 1)
                throw new JsonException($"it's from a newer version ({bundle.ToolVersion}); update this app first");
            return Checked(bundle);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new WbmException($"{Path.GetFileName(file)} can't be read: {ex.Message}", ex);
        }
    }

    /// <summary>JSON can say null for anything; what the rest of the code relies on is made sure of here, so a hand-edited bundle gives a message and not a crash.</summary>
    private static PcBundle Checked(PcBundle bundle)
    {
        if (bundle.Items is null || bundle.Config.Schedules is null)
            throw new JsonException("its list of items or schedules is missing");
        if (bundle.Config.Schedules.Any(s => s is null))
            throw new JsonException("one of its schedules is empty");
        foreach (var item in bundle.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || item.Kind is not ("distro" or "container" or "image" or "volume"))
                throw new JsonException("one of its items is not a distro, container, image or volume with a name");
        }
        if (bundle.Sealed is { } sealedSecrets
            && (string.IsNullOrEmpty(sealedSecrets.Salt) || string.IsNullOrEmpty(sealedSecrets.Nonce) || string.IsNullOrEmpty(sealedSecrets.Ciphertext) || string.IsNullOrEmpty(sealedSecrets.Tag)))
            throw new JsonException("its sealed part is incomplete");
        return bundle with
        {
            Config = bundle.Config with { Settings = SettingsStore.Normalize(bundle.Config.Settings) },
            PcName = bundle.PcName ?? "",
        };
    }

    /// <summary>
    /// What the sealed part is bound to: the rest of the bundle. Someone who edits the plain part (the off-site folder, the backup folder,
    /// the helper image) would otherwise get the right passphrase to hand the secrets to their own server.
    /// </summary>
    public static byte[] Context(PcBundle bundle) =>
        [.. Encoding.ASCII.GetBytes(Aad), .. SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(bundle with { Sealed = null }, WbmJson.Compact))];

    /// <summary>
    /// <see cref="Context(PcBundle)"/> as the bundle that wrote <paramref name="json"/> worked it out: its own JSON, compact, with
    /// "sealed" null where it stands. Taken from the file rather than from this version's idea of a bundle, so a bundle made by another
    /// version, with settings this one doesn't have or has dropped, still opens (v0.14.1; until then the right passphrase was "wrong"
    /// for any bundle made before a settings change). Any change to the file itself still fails, as it should.
    /// </summary>
    public static byte[] ContextOf(string json) =>
        [.. Encoding.ASCII.GetBytes(Aad), .. SHA256.HashData(CompactWithoutSealed(Encoding.UTF8.GetBytes(json)))];

    /// <summary>
    /// The file's JSON without its whitespace, every name and value byte for byte as written (so as the serializer wrote it compact: a
    /// rewrite through a JSON writer would escape some characters differently), with the top-level "sealed" as null and "hasSecrets" as
    /// false: what the bundle said of itself before it was sealed.
    /// </summary>
    internal static byte[] CompactWithoutSealed(byte[] utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        using var output = new MemoryStream(utf8.Length);
        // For each open object or array: whether something is in it yet (a comma goes before the next).
        var written = new Stack<bool>();
        var afterName = false;
        void Separate()
        {
            // A value right after its name takes no comma; anything else that isn't first in its object or array does.
            if (afterName)
            {
                afterName = false;
                return;
            }
            if (written.Count > 0)
            {
                if (written.Pop())
                    output.WriteByte((byte)',');
                written.Push(true);
            }
        }
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    Separate();
                    output.WriteByte(reader.TokenType == JsonTokenType.StartObject ? (byte)'{' : (byte)'[');
                    written.Push(false);
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    written.Pop();
                    output.WriteByte(reader.TokenType == JsonTokenType.EndObject ? (byte)'}' : (byte)']');
                    break;
                case JsonTokenType.PropertyName:
                    Separate();
                    output.WriteByte((byte)'"');
                    output.Write(reader.ValueSpan);
                    output.Write("\":"u8);
                    // As the bundle was when it was sealed: no sealed part yet, so "hasSecrets" (written from it) was false.
                    if (reader.CurrentDepth == 1 && (reader.ValueTextEquals("sealed"u8) || reader.ValueTextEquals("hasSecrets"u8)))
                    {
                        var sealedPart = reader.ValueTextEquals("sealed"u8);
                        reader.Read();
                        reader.Skip();
                        output.Write(sealedPart ? "null"u8 : "false"u8);
                    }
                    else
                    {
                        afterName = true;
                    }
                    break;
                case JsonTokenType.String:
                    Separate();
                    output.WriteByte((byte)'"');
                    output.Write(reader.ValueSpan);
                    output.WriteByte((byte)'"');
                    break;
                default:
                    // Numbers, true, false and null: their text as it stands.
                    Separate();
                    output.Write(reader.ValueSpan);
                    break;
            }
        }
        return output.ToArray();
    }

    public static SealedSecrets Seal(BundleSecrets secrets, string passphrase, byte[] context)
    {
        OffsiteKeyring.CheckPassphrase(passphrase);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets, WbmJson.Compact);
        var cipher = new byte[plain.Length];
        var tag = new byte[OffsiteCrypto.TagSize];
        using (var aes = new AesGcm(Derive(passphrase, salt, OffsiteKeyring.Iterations), OffsiteCrypto.TagSize))
            aes.Encrypt(nonce, plain, cipher, tag, context);
        return new SealedSecrets
        {
            Iterations = OffsiteKeyring.Iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(cipher),
            Tag = Convert.ToBase64String(tag),
        };
    }

    /// <summary>Opens a bundle's sealed part. A wrong passphrase, a damaged file and a bundle whose plain part was changed look the same, and are said so.</summary>
    public static BundleSecrets Unseal(PcBundle bundle, string passphrase)
    {
        var sealedSecrets = bundle.Sealed ?? throw new WbmException("This bundle has no secrets in it.");
        try
        {
            if (sealedSecrets.Iterations is < 100_000 or > 2_000_000)
                throw new WbmException("The bundle's protection has odd settings, so it wasn't opened.");
            var salt = Convert.FromBase64String(sealedSecrets.Salt);
            var nonce = Convert.FromBase64String(sealedSecrets.Nonce);
            var cipher = Convert.FromBase64String(sealedSecrets.Ciphertext);
            var tag = Convert.FromBase64String(sealedSecrets.Tag);
            if (nonce.Length != 12 || tag.Length != OffsiteCrypto.TagSize || salt.Length < 8)
                throw new FormatException();
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(Derive(passphrase, salt, sealedSecrets.Iterations), OffsiteCrypto.TagSize))
            {
                // The context the file itself gives first; this version's own way of writing the bundle second (one made in memory).
                try
                {
                    aes.Decrypt(nonce, cipher, tag, plain, bundle.FileContext ?? Context(bundle));
                }
                catch (CryptographicException) when (bundle.FileContext is not null)
                {
                    aes.Decrypt(nonce, cipher, tag, plain, Context(bundle));
                }
            }
            return JsonSerializer.Deserialize<BundleSecrets>(plain, WbmJson.Compact) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            throw new WbmException("The passphrase is wrong, or the bundle is damaged or was changed.", ex);
        }
    }

    private static byte[] Derive(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);

    public static BundleSecrets CollectSecrets(AppSettings settings, ISecretStore store)
    {
        string? keyId = null, key = null;
        if (settings.Offsite is { KeyId: { } id } && new OffsiteKeyring(store).Find(id) is { } found)
            (keyId, key) = (id, Convert.ToBase64String(found.ToArray()));
        var alerts = new Dictionary<string, List<AlertSecret>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (schedule, targets) in settings.ScheduleAlerts)
        {
            if (targets.Count > 0)
                alerts[schedule] = targets.Select(t => new AlertSecret(t.Url, t.Token)).ToList();
        }
        string? backupKeyId = null, backupKey = null;
        if (settings.Encryption.KeyId is { } encryptionId && encryptionId != keyId && new OffsiteKeyring(store).Find(encryptionId) is { } backupFound)
            (backupKeyId, backupKey) = (encryptionId, Convert.ToBase64String(backupFound.ToArray()));
        return new BundleSecrets
        {
            OffsiteKeyId = keyId,
            OffsiteKey = key,
            BackupKeyId = backupKeyId,
            BackupKey = backupKey,
            Alerts = alerts,
        };
    }
}
