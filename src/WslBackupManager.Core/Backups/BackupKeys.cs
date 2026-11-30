using System.Text.RegularExpressions;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.Core.Backups;

/// <summary>Where encryption stands: on or off, its key, whether the key is on this PC, whether a password unlocks it too.</summary>
public sealed record EncryptionStatus(bool Enabled, string? KeyId, bool KeyIsHere, bool HasPassword)
{
    /// <summary>On, but the key isn't on this PC: backups would fail rather than be written unencrypted.</summary>
    public bool Locked => Enabled && !KeyIsHere;
}

/// <summary>
/// The backup encryption key. There is one master key: 32 random bytes, kept in Windows' Credential Manager (with the off-site keys,
/// and the same one as off-site when off-site encryption already has one), and shown to the person once as a
/// <see cref="RecoveryKey"/> to keep somewhere safe. Nobody can open the encrypted backups without it.
/// <para>
/// A password is optional: the key, sealed with it (PBKDF2-SHA256, 600,000 rounds, then AES-256-GCM), is written beside the backups as
/// <c>WslBackupManager-key-&lt;id&gt;.json</c> (one per key, never written over by another key's), so on a new PC the password unlocks the
/// backups as the recovery key does. Anyone holding the
/// backup drive can try passwords against that file, which is why a password has to be long.
/// </para>
/// </summary>
public sealed partial class BackupKeys(ISecretStore secrets, SettingsStore settings, ActivityLog? activity = null, TimeProvider? time = null) : IBackupKeySource
{
    public const string PasswordFilePrefix = "WslBackupManager-key";
    public const int MinimumPasswordLength = 12;

    private readonly OffsiteKeyring _keyring = new(secrets);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public OffsiteKey? Find(string keyId) => _keyring.Find(keyId);

    public EncryptionStatus Status()
    {
        var current = settings.Current.Encryption;
        var keyHere = current.KeyId is { } id && Find(id) is not null;
        return new EncryptionStatus(current.Enabled, current.KeyId, keyHere, current.SealedKey is not null);
    }

    /// <summary>The password file of key <paramref name="keyId"/> in <paramref name="folder"/>.</summary>
    public static string PasswordFilePath(string folder, string keyId) => Path.Combine(folder, $"{PasswordFilePrefix}-{keyId}.json");

    /// <summary>
    /// The key encryption would be turned on with: the one already chosen if it's here, else off-site's (one key to keep, not two),
    /// else a new one. Nothing is stored until <see cref="TurnOn"/>.
    /// </summary>
    public OffsiteKey ProposeKey()
    {
        if (settings.Current.Encryption.KeyId is { } chosen && Find(chosen) is { } existing)
            return existing;
        if (settings.Current.Offsite is { KeyId: { } offsiteId } && Find(offsiteId) is { } offsite)
            return offsite;
        return OffsiteKey.Generate();
    }

    /// <summary>Whether <paramref name="key"/> is off-site's too (so the person is told it's the same one).</summary>
    public bool IsOffsiteKey(OffsiteKey key) => settings.Current.Offsite is { KeyId: { } id } && id == key.Id;

    /// <summary>
    /// Turns encryption on with <paramref name="key"/>. <paramref name="typedLastGroup"/> is the last group of the recovery key as typed
    /// back by the person: proof they have it written down, since without it the backups are lost with this PC.
    /// </summary>
    public void TurnOn(OffsiteKey key, string typedLastGroup, string? password = null)
    {
        // On, with its key missing: a new key now would leave the backups made so far behind. The old key comes back first.
        if (Status() is { Locked: true, KeyId: { } lockedId } && lockedId != key.Id)
            throw new WbmException($"Encryption is on with key {lockedId}, which isn't on this PC. Unlock it first (with its recovery key or password): the backups made with it need it.");
        if (!RecoveryKey.TryParse(RecoveryKey.Format(key)[..^5] + typedLastGroup, out var typed, out _) || typed!.Id != key.Id)
            throw new WbmException("That isn't the last group of the recovery key. Look at the key you saved and type its last 5 characters.");
        if (password is not null)
            CheckPassword(password);
        secrets.Set(OffsiteKeyring.SecretName(key.Id), key.ToArray());
        var current = settings.Current.Encryption;
        // The same key again keeps its password; a new key starts without one.
        var sealedKey = password is not null ? Seal(key, password) : current.KeyId == key.Id ? current.SealedKey : null;
        settings.Update(s => s with { Encryption = new EncryptionSettings { Enabled = true, KeyId = key.Id, SealedKey = sealedKey } });
        if (sealedKey is not null)
            WritePasswordFile(settings.Current.BackupRoot);
        Log("encryption-on", true, $"New backups are encrypted (key {key.Id}{(password is null ? "" : ", a password unlocks it too")}).");
    }

    /// <summary>New backups aren't encrypted any more. The key stays: the encrypted backups still need it.</summary>
    public void TurnOff()
    {
        settings.Update(s => s with { Encryption = s.Encryption with { Enabled = false } });
        Log("encryption-off", true, "New backups aren't encrypted. Backups encrypted before still need the key.");
    }

    /// <summary>
    /// The key new backups are sealed with, or null when encryption is off. When it is on but the key isn't on this PC, this throws:
    /// a backup is never quietly written unencrypted.
    /// </summary>
    public OffsiteKey? KeyForNewBackups()
    {
        var current = settings.Current.Encryption;
        if (!current.Enabled || current.KeyId is not { } id)
            return null;
        return Find(id) ?? throw BackupKeyMissingException.ForNewBackups(id, SignedOutRuns.Hint());
    }

    /// <summary>The recovery key, for showing again. With a password set, it has to be given.</summary>
    public string ShowRecoveryKey(string? password)
    {
        var id = settings.Current.Encryption.KeyId ?? throw new WbmException("Encryption has never been turned on, so there is no key.");
        var key = Find(id) ?? throw new BackupKeyMissingException(id, null);
        if (settings.Current.Encryption.SealedKey is { } sealedKey)
        {
            if (string.IsNullOrEmpty(password))
                throw new WbmException("Enter the password to see the recovery key.");
            if (Open(sealedKey, password).Id != key.Id)
                throw new WbmException("The password is for another key.");
        }
        Log("encryption-show-key", true, $"The recovery key (key {key.Id}) was shown.");
        return RecoveryKey.Format(key);
    }

    /// <summary>Sets, changes or (with null) removes the password. With one set already, it has to be given.</summary>
    public void SetPassword(string? newPassword, string? currentPassword)
    {
        var id = settings.Current.Encryption.KeyId ?? throw new WbmException("Turn encryption on first.");
        var key = Find(id) ?? throw new BackupKeyMissingException(id, null);
        var current = settings.Current.Encryption;
        if (current.SealedKey is { } sealedKey)
        {
            if (string.IsNullOrEmpty(currentPassword))
                throw new WbmException("Enter the current password.");
            Open(sealedKey, currentPassword);
        }
        if (newPassword is null)
        {
            settings.Update(s => s with { Encryption = s.Encryption with { SealedKey = null } });
            FileOps.TryDelete(PasswordFilePath(settings.Current.BackupRoot, key.Id));
            Log("encryption-password", true, "The password was removed: only the recovery key unlocks the backups now (a copy of the password file kept elsewhere, on a USB drive say, still opens with the old password).");
            return;
        }
        CheckPassword(newPassword);
        var sealedNew = Seal(key, newPassword);
        settings.Update(s => s with { Encryption = s.Encryption with { SealedKey = sealedNew } });
        WritePasswordFile(settings.Current.BackupRoot);
        Log("encryption-password", true, "The password was set.");
    }

    /// <summary>
    /// Brings the key onto this PC from the recovery key (typed, pasted, or the text of the saved key file) or the password (with the
    /// password file in the backup folder, or in <paramref name="folder"/>). Encryption itself is left as it is.
    /// </summary>
    public OffsiteKey Unlock(string keyOrPassword, string? folder = null)
    {
        OffsiteKey key;
        if (FindRecoveryKey(keyOrPassword) is { } text)
        {
            if (!RecoveryKey.TryParse(text, out var parsed, out var problem))
                throw new WbmException(problem!);
            key = parsed!;
        }
        else
        {
            // Every password file beside the backups (one per key), and the one these settings keep.
            var candidates = new[] { folder, settings.Current.BackupRoot }
                .Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
                .SelectMany(f => SafeFiles(f!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(ReadText)
                .Where(t => t is not null)
                .Append(settings.Current.Encryption.SealedKey)
                .OfType<string>()
                .Distinct()
                .ToList();
            if (candidates.Count == 0)
                throw new WbmException(RecoveryKey.LooksLikeOne(keyOrPassword)
                    ? "That doesn't read as a whole recovery key (WBMK1- and 11 groups of 5)."
                    : $"There is no password file ({PasswordFilePrefix}-….json) in the backup folder, so only the recovery key can unlock the backups.");
            OffsiteKey? opened = null;
            WbmException? last = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    opened = Open(candidate, keyOrPassword);
                    break;
                }
                catch (WbmException ex)
                {
                    last = ex;
                }
            }
            key = opened ?? throw last!;
        }
        secrets.Set(OffsiteKeyring.SecretName(key.Id), key.ToArray());
        var current = settings.Current.Encryption;
        try
        {
            if (current.KeyId is null)
                settings.Update(s => s.Encryption.KeyId is null ? s with { Encryption = s.Encryption with { KeyId = key.Id } } : s);
        }
        catch (WbmException) when (settings.WasUnreadable)
        {
            // The key is on this PC, which is what restoring needs; settings that can't be read are said on their own.
        }
        Log("encryption-unlock", true, $"Key {key.Id} is on this PC now.");
        return key;
    }

    /// <summary>
    /// Writes the password file beside backups (in the backup folder, a new one after a change of folder, a USB drive), so the password
    /// opens them there too. Done with every encrypted backup; nothing when no password is set.
    /// </summary>
    public void WritePasswordFile(string folder)
    {
        if (settings.Current.Encryption is not { KeyId: { } id, SealedKey: { } sealedKey })
            return;
        try
        {
            var target = PasswordFilePath(folder, id);
            if (File.Exists(target) && File.ReadAllText(target) == sealedKey)
                return;
            Directory.CreateDirectory(folder);
            AtomicFile.WriteAllText(target, sealedKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The recovery key still opens them.
        }
    }

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try
        {
            return Directory.GetFiles(folder, PasswordFilePrefix + "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? ReadText(string file)
    {
        try
        {
            return new FileInfo(file).Length < 64 * 1024 ? File.ReadAllText(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What the saved key file holds: the key and what to know about it.</summary>
    public static string KeyFileText(OffsiteKey key, string pcName, DateTimeOffset when) =>
        $"""
        WSL Backup Manager - backup encryption recovery key
        ===================================================

        {RecoveryKey.Format(key)}

        Key id: {key.Id}
        Made on: {pcName}, {when:yyyy-MM-dd}

        This key is the only way to open your encrypted backups.
        If you lose it, nobody can open them: not you, not the app, not its author.

        Keep this file somewhere other than the PC and the backup drive:
        a password manager, a USB stick in a drawer, or printed on paper.
        Don't keep it next to the backups: anyone with both can read them.

        To unlock the backups on another PC: Settings > Encryption > Unlock,
        or: wbm encryption unlock
        """.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);

    /// <summary>The recovery key in some text (a pasted key, or a whole key file), or null when there isn't one.</summary>
    public static string? FindRecoveryKey(string text)
    {
        var match = RecoveryKeyPattern().Match(text);
        if (match.Success)
            return match.Value;
        // A key typed without its prefix (55 characters, in groups or not) and nothing else.
        var bare = text.Trim();
        return bare.Length > 0 && !bare.Any(char.IsWhiteSpace) && RecoveryKey.LooksLikeOne(bare) ? bare : null;
    }

    private static void CheckPassword(string password)
    {
        if (password.Length < MinimumPasswordLength)
            throw new WbmException($"Use a password of at least {MinimumPasswordLength} characters. Anyone with the backup drive can try passwords against it, " +
                                   "so a short one would be guessed.");
    }

    private static string Seal(OffsiteKey key, string password) =>
        OffsiteKeyring.Export(key, password, "backup-key",
            "The backup encryption key, locked with your password: on another PC, the password unlocks the encrypted backups in this folder. " +
            "The recovery key unlocks them too. Deleting this file only stops the password from working.");

    private static OffsiteKey Open(string sealedKey, string password)
    {
        try
        {
            return OffsiteKeyring.Read(sealedKey, password);
        }
        catch (WbmException ex) when (ex.Message.StartsWith("The passphrase is wrong", StringComparison.Ordinal))
        {
            throw new WbmException("The password is wrong.");
        }
    }

    private void Log(string operation, bool success, string message) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, "backups", success, message));

    [GeneratedRegex(@"WBMK1(?:[\s-]*[0-9A-Za-z]){55}", RegexOptions.IgnoreCase)]
    private static partial Regex RecoveryKeyPattern();
}
