using System.Security.Cryptography;

namespace FeeSyncer.Shared;

/// <summary>
/// Verifies a detached ECDSA P-256 / SHA-256 signature (ASN.1 DER, as produced by
/// <c>openssl dgst -sha256 -sign</c>) over the exact bytes of the manifest, against a list of
/// pinned public keys (current plus next, to allow key rotation).
/// Fails closed: with no usable pinned keys nothing verifies.
/// </summary>
public sealed class ManifestSignatureVerifier
{
    private readonly byte[][] _publicKeys;

    /// <param name="publicKeysSpki">Pinned public keys as DER SubjectPublicKeyInfo bytes.</param>
    public ManifestSignatureVerifier(IEnumerable<byte[]> publicKeysSpki)
    {
        _publicKeys = publicKeysSpki.Select(key => (byte[])key.Clone()).ToArray();
    }

    public int KeyCount => _publicKeys.Length;

    public static ManifestSignatureVerifier FromBase64(IEnumerable<string> base64Keys) =>
        new(base64Keys.Select(Convert.FromBase64String));

    /// <summary>The verifier used by shipped binaries. Keys are added when the signing key exists.</summary>
    public static ManifestSignatureVerifier Production { get; } = FromBase64(UpdateSigningKeys.PinnedPublicKeys);

    public bool Verify(ReadOnlySpan<byte> manifestBytes, ReadOnlySpan<byte> signature)
    {
        if (signature.IsEmpty || manifestBytes.IsEmpty)
            return false;

        foreach (var key in _publicKeys)
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(key, out _);
                if (ecdsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                    return true;
            }
            catch (CryptographicException)
            {
                // Malformed key or signature for this key: try the next pinned key.
            }
            catch (ArgumentException)
            {
            }
        }

        return false;
    }
}

/// <summary>
/// Pinned manifest-signing public keys (base64 SubjectPublicKeyInfo). Public keys only; the
/// private key never lives in this repository. Empty until the signing key is generated, which
/// keeps <see cref="ManifestSignatureVerifier.Production"/> failing closed.
/// </summary>
public static class UpdateSigningKeys
{
    public static IReadOnlyList<string> PinnedPublicKeys { get; } = [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE5MxjwhwXhJDTuBzxIq36BLQG3EO69wSK0DYBPcAoOCqZTM2sJbILSDEfqknKxWeeQFMSNn4tZpsz98R4BRDhRw=="
        ];
}
