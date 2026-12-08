using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Nexus.Host.Security;

/// <summary>
/// Cross-process ownership guard scoped to the current Windows user and Nexus data directory.
/// Prevents Nexus.Host CLI and Nexus.Desktop from concurrently managing the same identity,
/// SQLite database, and pairing sessions.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RuntimeOwnershipGuard : IDisposable
{
    private static readonly object InProcessLock = new();
    private static readonly HashSet<string> InProcessHeldNames = new(StringComparer.Ordinal);

    private readonly Mutex _mutex;
    private readonly string _mutexName;
    private bool _disposed;

    private RuntimeOwnershipGuard(Mutex mutex, string mutexName, string dataDir)
    {
        _mutex = mutex;
        _mutexName = mutexName;
        DataDir = dataDir;
    }

    public string DataDir { get; }

    public static bool TryAcquire(
        string dataDir,
        out RuntimeOwnershipGuard? guard,
        out string? errorMessage)
    {
        var fullPath = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(fullPath);

        var userSid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userSid}|{fullPath.ToUpperInvariant()}"));
        var mutexName = $"Local\\NexusHostRuntime_{Convert.ToHexString(hash)[..24]}";

        lock (InProcessLock)
        {
            if (InProcessHeldNames.Contains(mutexName))
            {
                guard = null;
                errorMessage = $"Another Nexus host instance (CLI or Desktop) is already running for '{fullPath}'. Stop the other instance before starting.";
                return false;
            }
        }

        var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // Previous owner terminated unexpectedly; safely claim ownership.
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                guard = null;
                errorMessage = $"Another Nexus host instance (CLI or Desktop) is already running for '{fullPath}'. Stop the other instance before starting.";
                return false;
            }

            lock (InProcessLock)
            {
                if (!InProcessHeldNames.Add(mutexName))
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    mutex.Dispose();
                    guard = null;
                    errorMessage = $"Another Nexus host instance (CLI or Desktop) is already running for '{fullPath}'. Stop the other instance before starting.";
                    return false;
                }
            }

            guard = new RuntimeOwnershipGuard(mutex, mutexName, fullPath);
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            mutex.Dispose();
            guard = null;
            errorMessage = $"Failed to acquire Nexus runtime ownership lock: {ex.Message}";
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (InProcessLock)
        {
            InProcessHeldNames.Remove(_mutexName);
        }
        try { _mutex.ReleaseMutex(); } catch { }
        try { _mutex.Dispose(); } catch { }
    }
}
