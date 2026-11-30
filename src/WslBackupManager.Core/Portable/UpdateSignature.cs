using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WslBackupManager.Core.Portable;

/// <summary>
/// The signature in <c>wbm-update.json</c>: ECDSA P-256 (SHA-256) over the fields that decide what gets installed (version, file name, its
/// SHA-256 and size), made by release.ps1 with a key that is kept only on the publisher's PC. The app carries the public key and takes no
/// update whose manifest it can't verify, so whoever can change the update folder (a web server, a share, someone on the network when it is
/// plain http) still can't make the app replace itself with something else.
/// </summary>
public static class UpdateSignature
{
    /// <summary>
    /// The publisher's public key (SubjectPublicKeyInfo, base64). Its private half is on the release PC only, protected by Windows for the
    /// publisher's account (see docs/releasing.md).
    /// </summary>
    public const string PublisherKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEvdSTLdhrtlksEx+bzSPvhGOMRpvRHA6+LRr1vX7CYE1cT0uEq+Hv7wR1YfwOuFh8hnE6OaBJWCCVpPnr8szgiQ==";

    /// <summary>
    /// The keys this build trusts: the one it was built with (release.ps1 passes it; the packaging test builds with a throwaway key of its own),
    /// otherwise the publisher's.
    /// </summary>
    public static IReadOnlyList<string> TrustedKeys => WbmInfo.BuiltInUpdatePublicKey is { } built ? [built] : [PublisherKey];

    /// <summary>The exact bytes that are signed.</summary>
    public static byte[] Payload(UpdateManifest manifest) =>
        Encoding.UTF8.GetBytes(string.Join('\n',
            "wbm-update/1",
            manifest.Version.Trim(),
            manifest.File,
            manifest.Sha256.ToLowerInvariant(),
            manifest.Size.ToString(CultureInfo.InvariantCulture)));

    /// <summary>A short name for a key, so a manifest can say which key signed it.</summary>
    public static string KeyIdOf(string publicKeyBase64) =>
        Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(publicKeyBase64)))[..16];

    public static string PublicKeyOf(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    public static UpdateManifest Sign(UpdateManifest manifest, ECDsa key)
    {
        var signature = key.SignData(Payload(manifest), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return manifest with { Signature = Convert.ToBase64String(signature), KeyId = KeyIdOf(PublicKeyOf(key)) };
    }

    /// <summary>Null when one of <paramref name="trustedKeys"/> signed the manifest; otherwise what is wrong with it, in words.</summary>
    public static string? Problem(UpdateManifest manifest, IEnumerable<string> trustedKeys)
    {
        if (string.IsNullOrWhiteSpace(manifest.Signature))
            return "it isn't signed";
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(manifest.Signature);
        }
        catch (FormatException)
        {
            return "its signature can't be read";
        }
        var payload = Payload(manifest);
        foreach (var keyText in trustedKeys)
        {
            using var key = ECDsa.Create();
            try
            {
                key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(keyText), out _);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                continue;
            }
            if (key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return null;
        }
        return "its signature isn't the publisher's";
    }
}
