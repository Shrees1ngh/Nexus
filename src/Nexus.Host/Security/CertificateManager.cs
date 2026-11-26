using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Nexus.Core.Security;

namespace Nexus.Host.Security;

/// <summary>
/// Generates, DPAPI-protects, and atomically persists the host's ECDSA P-256 TLS certificate.
/// Fails closed if existing certificate material is corrupted, expired, or fails decryption.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CertificateManager
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("Nexus.Host.TlsCert.v1");
    private static readonly object ProcessLock = new();

    public static string GetDefaultDataDir() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus");

    public static string GetCertificateFilePath(string dataDir) =>
        Path.Combine(dataDir, "host-cert.dpapi");

    public static X509Certificate2 LoadOrCreateCertificate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var certPath = GetCertificateFilePath(dataDir);
        var mutexName = BuildMutexName(certPath);

        lock (ProcessLock)
        {
            using var mutex = new Mutex(initiallyOwned: false, name: mutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(15));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new TimeoutException("Timed out waiting for certificate initialization lock.");
                }

                if (File.Exists(certPath))
                {
                    return LoadExistingCertificateFailClosed(certPath);
                }

                return CreateAndPersistCertificate(certPath);
            }
            finally
            {
                if (acquired)
                {
                    mutex.ReleaseMutex();
                }
            }
        }
    }

    public static string ComputeSha256Fingerprint(X509Certificate2 cert) =>
        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    private static X509Certificate2 LoadExistingCertificateFailClosed(string certPath)
    {
        byte[] encrypted;
        try
        {
            encrypted = File.ReadAllBytes(certPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to read host certificate file '{certPath}'.", ex);
        }

        if (encrypted.Length == 0)
        {
            throw new InvalidOperationException("Host certificate file is empty (fail-closed).");
        }

        byte[] pfxBytes;
        try
        {
            pfxBytes = ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("Failed to decrypt DPAPI-protected host certificate (fail-closed).", ex);
        }

        X509Certificate2 cert;
        try
        {
            cert = X509CertificateLoader.LoadPkcs12(
                pfxBytes,
                password: null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Stored host certificate PKCS#12 payload is corrupted (fail-closed).", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }

        if (!cert.HasPrivateKey)
        {
            cert.Dispose();
            throw new InvalidOperationException("Loaded host certificate has no private key (fail-closed).");
        }

        if (!PinnedCertificateValidator.IsValidServerProfile(cert, DateTimeOffset.UtcNow, out var reason))
        {
            cert.Dispose();
            throw new InvalidOperationException($"Loaded host certificate failed profile/validity check: {reason}");
        }

        return cert;
    }

    private static X509Certificate2 CreateAndPersistCertificate(string certPath)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=Nexus Host",
            ecdsa,
            HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature,
                critical: true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid(PinnedCertificateValidator.ServerAuthEkuOid) },
                critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("nexus.local");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        var now = DateTimeOffset.UtcNow;
        using var ephemeralCert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));

        var pfxBytes = ephemeralCert.Export(X509ContentType.Pkcs12);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(pfxBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }

        var tempPath = $"{certPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, protectedBytes);
            ApplyUserOnlyPermissions(tempPath);
            File.Move(tempPath, certPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
            throw;
        }

        return LoadExistingCertificateFailClosed(certPath);
    }

    private static void ApplyUserOnlyPermissions(string filePath)
    {
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is null)
        {
            return;
        }

        var fileInfo = new FileInfo(filePath);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(security);
    }

    private static string BuildMutexName(string certPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(certPath.ToUpperInvariant()));
        return $"Local\\NexusHostCertInit_{Convert.ToHexString(hash)[..16]}";
    }
}
