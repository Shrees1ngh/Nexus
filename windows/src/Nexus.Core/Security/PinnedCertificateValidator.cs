using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Nexus.Core.Security;

/// <summary>
/// Validates server certificates using an explicit exact SHA-256 leaf-pinning trust model
/// and strict ECDSA P-256 server-authentication profile checks.
/// </summary>
public static class PinnedCertificateValidator
{
    public const string ServerAuthEkuOid = "1.3.6.1.5.5.7.3.1";
    public const string NistP256CurveOid = "1.2.840.10045.3.1.7";

    /// <summary>
    /// Validates a server certificate against an expected SHA-256 hex fingerprint and profile.
    /// Never tolerates missing pins, missing certificates, expired/not-yet-valid certificates,
    /// or non-conforming certificate profiles.
    /// </summary>
    public static bool Validate(
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors,
        string? expectedSha256Hex,
        DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            return false;
        }

        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(expectedSha256Hex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        if (expectedHash.Length != 32)
        {
            return false;
        }

        if (certificate is null || (sslPolicyErrors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }

        var ownsCert = certificate is not X509Certificate2;
        var cert2 = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        try
        {
            if (!IsValidServerProfile(cert2, utcNow ?? DateTimeOffset.UtcNow, out _))
            {
                return false;
            }

            var actualHash = cert2.GetCertHash(HashAlgorithmName.SHA256);
            return actualHash.Length == expectedHash.Length
                && CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        finally
        {
            if (ownsCert)
            {
                cert2.Dispose();
            }
        }
    }

    /// <summary>
    /// Verifies validity window, ECDSA P-256 key, non-CA basic constraints,
    /// DigitalSignature key usage, and Server Authentication EKU.
    /// </summary>
    public static bool IsValidServerProfile(
        X509Certificate2 cert,
        DateTimeOffset utcNow,
        out string? failureReason)
    {
        var nowLocal = utcNow.UtcDateTime;
        if (nowLocal < cert.NotBefore.ToUniversalTime())
        {
            failureReason = "Certificate is not yet valid.";
            return false;
        }

        if (nowLocal > cert.NotAfter.ToUniversalTime())
        {
            failureReason = "Certificate has expired.";
            return false;
        }

        using var ecdsa = cert.GetECDsaPublicKey();
        if (ecdsa is null || ecdsa.KeySize != 256)
        {
            failureReason = "Certificate must use a 256-bit ECDSA public key.";
            return false;
        }

        var ecParams = ecdsa.ExportParameters(includePrivateParameters: false);
        var curveOid = ecParams.Curve.Oid?.Value;
        if (!string.Equals(curveOid, NistP256CurveOid, StringComparison.Ordinal))
        {
            failureReason = $"Certificate must use NIST P-256 ({NistP256CurveOid}).";
            return false;
        }

        var basicConstraints = cert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        if (basicConstraints is null || basicConstraints.CertificateAuthority)
        {
            failureReason = "Certificate must include non-CA BasicConstraints.";
            return false;
        }

        var keyUsage = cert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage is null || (keyUsage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
        {
            failureReason = "Certificate must include DigitalSignature KeyUsage.";
            return false;
        }

        var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        var hasServerAuth = eku is not null && eku.EnhancedKeyUsages
            .Cast<Oid>()
            .Any(oid => string.Equals(oid.Value, ServerAuthEkuOid, StringComparison.Ordinal));

        if (!hasServerAuth)
        {
            failureReason = $"Certificate must include Server Authentication EKU ({ServerAuthEkuOid}).";
            return false;
        }

        failureReason = null;
        return true;
    }
}
