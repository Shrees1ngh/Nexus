using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Nexus.Core.Security;

namespace Nexus.Host.Security;

/// <summary>
/// Persists the Windows host's ECDSA P-256 Device Identity Key independently of the TLS certificate,
/// sealed with Windows DPAPI (CurrentUser) and user-only file ACLs.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostIdentityManager : IDisposable
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("Nexus.Host.DeviceIdentity.v1");
    private static readonly object ProcessLock = new();

    private HostIdentityManager(ECDsa privateKey, byte[] spkiBytes)
    {
        PrivateKey = privateKey;
        PublicKeySpkiBytes = spkiBytes;
        PublicKeySpkiBase64 = Convert.ToBase64String(spkiBytes);
        DeviceId = DeviceIdentity.DeriveDeviceId(spkiBytes);
    }

    public ECDsa PrivateKey { get; }
    public byte[] PublicKeySpkiBytes { get; }
    public string PublicKeySpkiBase64 { get; }
    public string DeviceId { get; }

    public static string GetIdentityFilePath(string dataDir) =>
        Path.Combine(dataDir, "host-identity.dpapi");

    public static HostIdentityManager LoadOrCreate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var identityPath = GetIdentityFilePath(dataDir);
        var mutexName = BuildMutexName(identityPath);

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
                    throw new TimeoutException("Timed out waiting for host identity initialization lock.");
                }

                if (File.Exists(identityPath))
                {
                    return LoadExistingFailClosed(identityPath);
                }

                return CreateAndPersist(identityPath);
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

    private static string BuildMutexName(string identityPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityPath.ToUpperInvariant()));
        return $"Local\\NexusHostIdentityInit_{Convert.ToHexString(hash)[..16]}";
    }

    private static HostIdentityManager LoadExistingFailClosed(string identityPath)
    {
        var encrypted = File.ReadAllBytes(identityPath);
        if (encrypted.Length == 0)
        {
            throw new InvalidOperationException("Host identity file is empty (fail-closed).");
        }

        byte[] pkcs8Bytes;
        try
        {
            pkcs8Bytes = ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("Failed to decrypt DPAPI-protected host identity key (fail-closed).", ex);
        }

        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportPkcs8PrivateKey(pkcs8Bytes, out var bytesRead);
            if (bytesRead != pkcs8Bytes.Length)
            {
                throw new InvalidOperationException("Corrupted PKCS#8 host identity key.");
            }

            var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
            if (ecdsa.KeySize != 256 || !string.Equals(parameters.Curve.Oid?.Value, DeviceIdentity.NistP256CurveOid, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Host identity key must be ECDSA NIST P-256.");
            }

            var spki = ecdsa.ExportSubjectPublicKeyInfo();
            return new HostIdentityManager(ecdsa, spki);
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8Bytes);
        }
    }

    private static HostIdentityManager CreateAndPersist(string identityPath)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8Bytes = ecdsa.ExportPkcs8PrivateKey();
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(pkcs8Bytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8Bytes);
        }

        var tempPath = $"{identityPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, protectedBytes);
            ApplyUserOnlyPermissions(tempPath);
            File.Move(tempPath, identityPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
            throw;
        }

        return LoadExistingFailClosed(identityPath);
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

    public void Dispose() => PrivateKey.Dispose();
}
