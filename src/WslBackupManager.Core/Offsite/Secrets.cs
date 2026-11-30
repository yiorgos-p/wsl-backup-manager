using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WslBackupManager.Core.Offsite;

/// <summary>Somewhere secrets (the encryption keys) are kept, apart from the settings file.</summary>
public interface ISecretStore
{
    byte[]? Get(string name);

    void Set(string name, byte[] secret);

    /// <summary>Returns false when there was nothing by that name.</summary>
    bool Delete(string name);
}

public static class SecretStoreExtensions
{
    /// <summary>Text secrets are kept as UTF-16, as Windows' own tools (cmdkey) do, so they show up properly there.</summary>
    public static string? GetText(this ISecretStore store, string name) => store.Get(name) is { } bytes ? Encoding.Unicode.GetString(bytes) : null;

    public static void SetText(this ISecretStore store, string name, string secret) => store.Set(name, Encoding.Unicode.GetBytes(secret));
}

/// <summary>For tests and demo mode: nothing leaves the process.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _secrets = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Names => _secrets.Keys;

    public byte[]? Get(string name) => _secrets.TryGetValue(name, out var secret) ? (byte[])secret.Clone() : null;

    public void Set(string name, byte[] secret) => _secrets[name] = (byte[])secret.Clone();

    public bool Delete(string name) => _secrets.Remove(name);
}

/// <summary>
/// What a run that can't find a secret adds when it may be a task running while the user is signed out. Such a task (S4U, "run
/// whether the user is signed in or not") runs in session 0. Measured on Windows 10 19045: while the user is signed in it reads the
/// Credential Manager; with nobody signed in, every secret reads as missing ("Element not found"), as if it had never been saved.
/// </summary>
public static class SignedOutRuns
{
    public static string Hint() => Hint(InServiceSession());

    public static string Hint(bool inServiceSession) => inServiceSession
        ? " This run is a task that can run while you're signed out: then Windows doesn't let it read the Credential Manager, so the secret looks missing. " +
          "If you were signed out, set the schedule to run only while you're signed in."
        : "";

    private static bool InServiceSession()
    {
        try
        {
            return System.Diagnostics.Process.GetCurrentProcess().SessionId == 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// Windows Credential Manager: generic credentials, kept per user and protected by Windows (DPAPI), so they are only
/// readable when this user is signed in. A task that runs while the user is signed out reads every secret as missing (see <see cref="SignedOutRuns"/>).
/// </summary>
public sealed class WindowsCredentialStore : ISecretStore
{
    private const uint TypeGeneric = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxBlob = 5 * 512;

    public byte[]? Get(string name)
    {
        if (!CredRead(name, TypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw new WbmException($"Windows' Credential Manager couldn't be read: {new Win32Exception(error).Message}");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var blob = new byte[credential.CredentialBlobSize];
            if (blob.Length > 0)
                Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            return blob;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Set(string name, byte[] secret)
    {
        if (secret.Length > MaxBlob)
            throw new WbmException($"That secret is too long for Windows' Credential Manager ({MaxBlob} bytes at most).");
        var blob = Marshal.AllocHGlobal(Math.Max(secret.Length, 1));
        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            var credential = new Credential
            {
                Type = TypeGeneric,
                TargetName = name,
                CredentialBlobSize = (uint)secret.Length,
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = "WslBackupManager",
                Comment = "WSL Backup Manager",
            };
            if (!CredWrite(ref credential, 0))
                throw new WbmException($"Windows' Credential Manager refused the secret: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
        }
    }

    public bool Delete(string name)
    {
        if (CredDelete(name, TypeGeneric, 0))
            return true;
        var error = Marshal.GetLastWin32Error();
        return error == ErrorNotFound ? false : throw new WbmException($"Windows' Credential Manager couldn't delete it: {new Win32Exception(error).Message}");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint reserved, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);
}

/// <summary>A key file: the key, sealed with a passphrase (PBKDF2-SHA256, then AES-256-GCM).</summary>
public sealed record KeyFile
{
    public string Tool { get; init; } = "WslBackupManager";
    public string Type { get; init; } = "offsite-key";
    public int Version { get; init; } = 1;
    public required string KeyId { get; init; }
    public string Kdf { get; init; } = "pbkdf2-sha256";
    public int Iterations { get; init; }
    public required string Salt { get; init; }
    public required string Nonce { get; init; }
    public required string Ciphertext { get; init; }
    public required string Tag { get; init; }

    /// <summary>For whoever opens the file: what it is (not read back).</summary>
    public string? Note { get; init; }
}

/// <summary>
/// The off-site keys. A key is random and lives in the secret store (Windows' Credential Manager) as
/// <c>WslBackupManager:offsite-key:&lt;id&gt;</c>. Losing it means losing the encrypted copies, so it can be written to a
/// key file protected by a passphrase, and read back from one.
/// </summary>
public sealed class OffsiteKeyring(ISecretStore store)
{
    public const int MinimumPassphraseLength = 10;
    public const int Iterations = 600_000; // OWASP's figure for PBKDF2-HMAC-SHA256

    public static string SecretName(string keyId) => $"WslBackupManager:offsite-key:{keyId}";

    /// <summary>Makes a new random key and keeps it.</summary>
    public OffsiteKey Create()
    {
        var key = OffsiteKey.Generate();
        store.Set(SecretName(key.Id), key.ToArray());
        return key;
    }

    public OffsiteKey? Find(string keyId)
    {
        if (store.Get(SecretName(keyId)) is not { Length: OffsiteKey.Size } bytes)
            return null;
        var key = new OffsiteKey(bytes);
        return key.Id == keyId ? key : null;
    }

    public bool Remove(string keyId) => store.Delete(SecretName(keyId));

    /// <summary>The key sealed with <paramref name="passphrase"/>, as the text of a key file.</summary>
    public static string Export(OffsiteKey key, string passphrase, string type = "offsite-key", string? note = null)
    {
        if (type == "offsite-key")
            CheckPassphrase(passphrase);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var wrapKey = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var sealedKey = new byte[OffsiteKey.Size];
        var tag = new byte[OffsiteCrypto.TagSize];
        using (var aes = new AesGcm(wrapKey, OffsiteCrypto.TagSize))
            aes.Encrypt(nonce, key.Bytes, sealedKey, tag, Encoding.ASCII.GetBytes("WBME key file v1:" + key.Id));
        var file = new KeyFile
        {
            KeyId = key.Id,
            Iterations = Iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(sealedKey),
            Tag = Convert.ToBase64String(tag),
            Type = type,
            Note = note,
        };
        return JsonSerializer.Serialize(file, WbmJson.Options);
    }

    /// <summary>Reads a key file. Throws <see cref="WbmException"/> if it isn't one or the passphrase is wrong.</summary>
    public static OffsiteKey Read(string text, string passphrase)
    {
        KeyFile? file;
        try
        {
            file = JsonSerializer.Deserialize<KeyFile>(text, WbmJson.Options);
        }
        catch (JsonException)
        {
            file = null;
        }
        if (file is not { Type: "offsite-key" or "backup-key", Tool: "WslBackupManager" })
            throw new WbmException("That isn't a key file from WSL Backup Manager.");
        // A crafted file with a huge count would make opening it take for ever.
        if (file.Version != 1 || file.Kdf != "pbkdf2-sha256" || file.Iterations < 100_000 || file.Iterations > 10_000_000)
            throw new WbmException("That key file is from a version this one doesn't know (or has odd settings).");
        try
        {
            var wrapKey = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), Convert.FromBase64String(file.Salt), file.Iterations, HashAlgorithmName.SHA256, 32);
            var plain = new byte[OffsiteKey.Size];
            using var aes = new AesGcm(wrapKey, OffsiteCrypto.TagSize);
            aes.Decrypt(Convert.FromBase64String(file.Nonce), Convert.FromBase64String(file.Ciphertext), Convert.FromBase64String(file.Tag), plain,
                Encoding.ASCII.GetBytes("WBME key file v1:" + file.KeyId));
            var key = new OffsiteKey(plain);
            return key.Id == file.KeyId ? key : throw new WbmException("The key file doesn't match its own key id; it is damaged.");
        }
        catch (CryptographicException)
        {
            throw new WbmException("The passphrase is wrong, or the key file is damaged.");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new WbmException("The key file is damaged.");
        }
    }

    /// <summary>Reads a key file and keeps its key.</summary>
    public OffsiteKey Import(string text, string passphrase)
    {
        var key = Read(text, passphrase);
        store.Set(SecretName(key.Id), key.ToArray());
        return key;
    }

    public static void CheckPassphrase(string passphrase)
    {
        if (passphrase.Length < MinimumPassphraseLength)
            throw new WbmException($"Use a passphrase of at least {MinimumPassphraseLength} characters: it is all that protects the key file.");
    }
}
