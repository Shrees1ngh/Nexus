using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Nexus.Desktop.Services;

/// <summary>
/// Current-user ACL-protected single-instance guard for Nexus.Desktop.
/// Uses a named Mutex for atomic ownership and an EventWaitHandle solely to signal
/// the primary instance to restore its window.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DesktopSingleInstance : IDisposable
{
    private static readonly object InProcessLock = new();
    private static readonly HashSet<string> InProcessHeldNames = new(StringComparer.Ordinal);

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly string _mutexName;
    private readonly CancellationTokenSource _listenCts = new();
    private readonly int _ownerThreadId;
    private Thread? _listenerThread;
    private bool _disposed;

    private DesktopSingleInstance(Mutex mutex, EventWaitHandle activateEvent, string mutexName, int ownerThreadId)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        _mutexName = mutexName;
        _ownerThreadId = ownerThreadId;
    }

    public static string SharePipeName(string scopeKey)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{sid}|{scopeKey.ToUpperInvariant()}"));
        return $"NexusDesktopShare_{Convert.ToHexString(hash)[..24]}_{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
    }

    public void StartShareListener(string scopeKey, Action<ExplorerShare> receive)
    {
        _ = ExplorerShare.ListenAsync(SharePipeName(scopeKey), receive, _listenCts.Token);
    }

    public static bool TryAcquire(
        string scopeKey,
        out DesktopSingleInstance? primaryInstance,
        out bool signaledExisting)
    {
        var user = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{user.Value}|{scopeKey.ToUpperInvariant()}"));
        var suffix = Convert.ToHexString(hash)[..24];
        var mutexName = $"Local\\NexusDesktopSingle_{suffix}";
        var eventName = $"Local\\NexusDesktopActivate_{suffix}";

        var mutexSecurity = new MutexSecurity();
        mutexSecurity.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        var eventSecurity = new EventWaitHandleSecurity();
        eventSecurity.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));

        var activateEvent = EventWaitHandleAcl.Create(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: eventName,
            createdNew: out _,
            eventSecurity: eventSecurity);

        lock (InProcessLock)
        {
            if (InProcessHeldNames.Contains(mutexName))
            {
                signaledExisting = activateEvent.Set();
                activateEvent.Dispose();
                primaryInstance = null;
                return false;
            }
        }

        var mutex = MutexAcl.Create(initiallyOwned: false, name: mutexName, createdNew: out _, mutexSecurity: mutexSecurity);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                signaledExisting = activateEvent.Set();
                activateEvent.Dispose();
                mutex.Dispose();
                primaryInstance = null;
                return false;
            }

            lock (InProcessLock)
            {
                if (!InProcessHeldNames.Add(mutexName))
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    signaledExisting = activateEvent.Set();
                    activateEvent.Dispose();
                    mutex.Dispose();
                    primaryInstance = null;
                    return false;
                }
            }

            signaledExisting = false;
            primaryInstance = new DesktopSingleInstance(mutex, activateEvent, mutexName, Environment.CurrentManagedThreadId);
            return true;
        }
        catch
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            activateEvent.Dispose();
            mutex.Dispose();
            throw;
        }
    }

    public void StartActivationListener(Action onRestoreRequested)
    {
        if (_listenerThread is not null) return;

        _listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activateEvent, _listenCts.Token.WaitHandle };
            while (!_listenCts.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0 && !_listenCts.IsCancellationRequested)
                {
                    try { onRestoreRequested(); } catch { }
                }
                else
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "nexus-desktop-activate-listener"
        };
        _listenerThread.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _listenCts.Cancel(); } catch { }
        try { _activateEvent.Set(); } catch { }
        try { _listenerThread?.Join(TimeSpan.FromSeconds(1)); } catch { }
        _listenCts.Dispose();
        _activateEvent.Dispose();

        // Release named mutex only on the owning thread that acquired it.
        if (Environment.CurrentManagedThreadId == _ownerThreadId)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
        lock (InProcessLock)
        {
            InProcessHeldNames.Remove(_mutexName);
        }
    }
}
