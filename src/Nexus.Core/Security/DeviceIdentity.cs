using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Core.Security;

/// <summary>
/// Shared ECDSA P-256 identity, deviceId derivation, and canonical transcript signing/verification
/// compatible with Android Keystore (SPKI public keys and RFC 3279 ASN.1 DER signatures).
/// </summary>
public static class DeviceIdentity
{
    public const string NistP256CurveOid = "1.2.840.10045.3.1.7";

    public static string DeriveDeviceId(ReadOnlySpan<byte> spkiBytes)
    {
        if (spkiBytes.IsEmpty)
        {
            throw new ArgumentException("SPKI public key bytes cannot be empty.", nameof(spkiBytes));
        }

        var hash = SHA256.HashData(spkiBytes);
        return $"nexus-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}";
    }

    public static bool VerifyDeviceIdMatchesPublicKey(string? deviceId, string? spkiBase64, out byte[] spkiBytes)
    {
        spkiBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(spkiBase64))
        {
            return false;
        }

        try
        {
            spkiBytes = Convert.FromBase64String(spkiBase64.Trim());
            using var ecdsa = ImportP256PublicKey(spkiBytes);
            var derived = DeriveDeviceId(spkiBytes);
            return string.Equals(deviceId, derived, StringComparison.Ordinal);
        }
        catch
        {
            spkiBytes = Array.Empty<byte>();
            return false;
        }
    }

    public static ECDsa ImportP256PublicKey(ReadOnlySpan<byte> spkiBytes)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(spkiBytes, out var bytesRead);
            if (bytesRead != spkiBytes.Length)
            {
                throw new CryptographicException("Trailing bytes in SPKI public key.");
            }

            var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
            if (ecdsa.KeySize != 256 || !string.Equals(parameters.Curve.Oid?.Value, NistP256CurveOid, StringComparison.Ordinal))
            {
                throw new CryptographicException("Public key must be ECDSA NIST P-256 (secp256r1).");
            }

            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    public static string SignDerBase64(ECDsa privateKey, byte[] transcript)
    {
        var sig = privateKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(sig);
    }

    public static bool VerifyDerBase64(ReadOnlySpan<byte> spkiBytes, byte[] transcript, string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        try
        {
            var sigBytes = Convert.FromBase64String(signatureBase64.Trim());
            using var ecdsa = ImportP256PublicKey(spkiBytes);
            return ecdsa.VerifyData(transcript, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public static byte[] ComputePairingProofHmac(
        ReadOnlySpan<byte> secretBytes,
        string pairingId,
        string joinerDeviceId,
        string hostDeviceId,
        string joinerPublicKeySpkiBase64)
    {
        var transcript = BuildTranscript(
            "nexus-pair-v1",
            pairingId,
            joinerDeviceId,
            hostDeviceId,
            joinerPublicKeySpkiBase64);
        return HMACSHA256.HashData(secretBytes, transcript);
    }

    public static byte[] BuildPairingCommitTranscript(
        string pairingId,
        string nonceBase64,
        string hostDeviceId,
        string joinerDeviceId,
        string tlsCertSha256) =>
        BuildTranscript(
            "nexus-pair-commit-v1",
            pairingId,
            nonceBase64,
            hostDeviceId,
            joinerDeviceId,
            tlsCertSha256.Trim().ToUpperInvariant());

    public static byte[] BuildPairingAckTranscript(
        string pairingId,
        string hostDeviceId,
        string joinerDeviceId,
        string tlsCertSha256) =>
        BuildTranscript(
            "nexus-pair-ack-v1",
            pairingId,
            hostDeviceId,
            joinerDeviceId,
            tlsCertSha256.Trim().ToUpperInvariant());

    public static string NormalizeUtcTimestamp(string timestampIso)
    {
        if (!DateTimeOffset.TryParse(
                timestampIso,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            throw new ArgumentException("Invalid ISO-8601 timestamp.", nameof(timestampIso));
        }

        return parsed.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    public static byte[] BuildAuthResponseTranscript(
        string sessionId,
        string nonceBase64,
        string serverDeviceId,
        string clientDeviceId,
        string tlsCertSha256,
        string expiresAtUtc,
        string timestampUtc) =>
        BuildTranscript(
            "nexus-auth-v1",
            sessionId,
            nonceBase64,
            serverDeviceId,
            clientDeviceId,
            tlsCertSha256.Trim().ToUpperInvariant(),
            NormalizeUtcTimestamp(expiresAtUtc),
            NormalizeUtcTimestamp(timestampUtc));

    public static byte[] BuildTranscript(params string[] fields)
    {
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field) || field.Contains('\0'))
            {
                throw new ArgumentException("Transcript fields must be non-empty and cannot contain null bytes.");
            }
        }

        return Encoding.UTF8.GetBytes(string.Join('\0', fields));
    }
}
