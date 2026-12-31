using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace Nexus.Host.Discovery;

public interface IBlePresenceAdvertiser : IDisposable
{
    bool IsAdvertising { get; }
    string StatusSummary { get; }
    void Start();
    void Stop();
}

public interface IPublisherHandle : IDisposable
{
    BluetoothLEAdvertisementPublisherStatus Status { get; }
    event Action<BluetoothLEAdvertisementPublisherStatus, BluetoothError>? StatusChanged;
    void Start();
    void Stop();
}

/// <summary>
/// Optional Windows BLE proximity beacon using native WinRT BluetoothLEAdvertisementPublisher.
/// Broadcasts a 13-byte manufacturer-data frame (CompanyId 0xFFFF, "NXUS\x01" + 8-byte SHA-256
/// prefix of hostDeviceId) so paired Android CompanionDeviceService clients can wake discovery.
/// Contains no secrets, keys, IPs, or pairing tokens.
/// </summary>
public sealed class BlePresenceAdvertiser : IBlePresenceAdvertiser
{
    public const ushort CompanyId = 0xFFFF;
    public const int MaxRecoveryDelayMs = 30_000;
    public static readonly byte[] Magic = "NXUS\x01"u8.ToArray();

    private readonly string _hostDeviceId;
    private readonly Action<string>? _log;
    private readonly Func<bool>? _isAdapterSupported;
    private readonly Func<byte[], IPublisherHandle>? _publisherFactory;
    private readonly Func<int, int> _recoveryDelayProvider;
    private readonly object _lock = new();
    private IPublisherHandle? _publisher;
    private CancellationTokenSource? _recoveryCts;
    private long _generation;
    private int _recoveryAttempts;
    private bool _started;
    private bool _disposed;

    public BlePresenceAdvertiser(
        string hostDeviceId,
        Action<string>? log = null,
        Func<bool>? isAdapterSupported = null,
        Func<byte[], IPublisherHandle>? publisherFactory = null,
        Func<int, int>? recoveryDelayProvider = null)
    {
        _hostDeviceId = hostDeviceId;
        _log = log;
        _isAdapterSupported = isAdapterSupported;
        _publisherFactory = publisherFactory;
        _recoveryDelayProvider = recoveryDelayProvider ?? (attempt =>
            Math.Min(1000 * (1 << Math.Min(attempt - 1, 5)), MaxRecoveryDelayMs));
    }

    public bool IsAdvertising { get; private set; }
    public string StatusSummary { get; private set; } = "Stopped";
    public event Action? StatusUpdated;

    public static byte[] BuildManufacturerPayload(string hostDeviceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(hostDeviceId));
        var payload = new byte[13];
        Buffer.BlockCopy(Magic, 0, payload, 0, Magic.Length);
        Buffer.BlockCopy(hash, 0, payload, Magic.Length, 8);
        return payload;
    }

    public void Start()
    {
        long gen;
        CancellationToken token;
        var needsAsyncAdapterCheck = false;
        var notifyStatus = false;
        var scheduleRecovery = false;

        lock (_lock)
        {
            if (_disposed || _publisher is not null) return;
            _started = true;
            _recoveryAttempts = 0;
            gen = ++_generation;
            token = ResetRecoveryCtsLocked();
            if (_isAdapterSupported is null)
            {
                needsAsyncAdapterCheck = true;
            }
            else
            {
                StartWithSupportCheckLocked(gen, out notifyStatus, out scheduleRecovery);
            }
        }

        if (notifyStatus) RaiseStatusUpdatedSafely();
        if (scheduleRecovery) ScheduleRecovery(gen);

        if (needsAsyncAdapterCheck)
        {
            _ = Task.Run(() => ProbeAdapterAndStartAsync(gen, token), token);
        }
    }

    private CancellationToken ResetRecoveryCtsLocked()
    {
        var old = _recoveryCts;
        var cts = new CancellationTokenSource();
        _recoveryCts = cts;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
        return cts.Token;
    }

    private async Task ProbeAdapterAndStartAsync(long gen, CancellationToken token)
    {
        BluetoothAdapter? adapter = null;
        Exception? probeError = null;
        try
        {
            if (token.IsCancellationRequested) return;
            adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            probeError = ex;
        }

        var notifyStatus = false;
        var scheduleRecovery = false;

        lock (_lock)
        {
            if (_disposed || !_started || gen != _generation || _publisher is not null || token.IsCancellationRequested)
            {
                return;
            }

            if (probeError is not null)
            {
                IsAdvertising = false;
                StatusSummary = $"Unavailable ({probeError.Message})";
                _log?.Invoke($"[BLE] Presence beacon unavailable ({probeError.Message}); scheduling bounded recovery while LAN remains active.");
                notifyStatus = true;
                scheduleRecovery = true;
            }
            else if (adapter is null)
            {
                IsAdvertising = false;
                StatusSummary = "Unavailable (no Bluetooth adapter)";
                _log?.Invoke("[BLE] No Bluetooth adapter found; scheduling bounded recovery while LAN remains active.");
                notifyStatus = true;
                scheduleRecovery = true;
            }
            else if (!adapter.IsLowEnergySupported || !adapter.IsPeripheralRoleSupported)
            {
                IsAdvertising = false;
                StatusSummary = "Unsupported (BLE peripheral role unavailable)";
                _log?.Invoke("[BLE] Adapter does not support BLE peripheral advertising; continuing with LAN discovery.");
                notifyStatus = true;
            }
            else
            {
                StartPublisherLocked(gen, out notifyStatus, out scheduleRecovery);
            }
        }

        if (notifyStatus) RaiseStatusUpdatedSafely();
        if (scheduleRecovery) ScheduleRecovery(gen);
    }

    private void StartWithSupportCheckLocked(long gen, out bool notifyStatus, out bool scheduleRecovery)
    {
        notifyStatus = false;
        scheduleRecovery = false;
        if (_disposed || !_started || _publisher is not null) return;

        try
        {
            if (_isAdapterSupported is not null && !_isAdapterSupported())
            {
                IsAdvertising = false;
                StatusSummary = "Unavailable (BLE adapter unavailable)";
                _log?.Invoke("[BLE] Adapter unavailable for BLE peripheral advertising; scheduling bounded recovery while LAN remains active.");
                notifyStatus = true;
                scheduleRecovery = true;
                return;
            }

            StartPublisherLocked(gen, out notifyStatus, out scheduleRecovery);
        }
        catch (Exception ex)
        {
            IsAdvertising = false;
            StatusSummary = $"Unavailable ({ex.Message})";
            _log?.Invoke($"[BLE] Presence beacon unavailable ({ex.Message}); scheduling bounded recovery while LAN remains active.");
            notifyStatus = true;
            scheduleRecovery = true;
        }
    }

    private void StartPublisherLocked(long gen, out bool notifyStatus, out bool scheduleRecovery)
    {
        notifyStatus = false;
        scheduleRecovery = false;
        IPublisherHandle? pub = null;
        try
        {
            var payload = BuildManufacturerPayload(_hostDeviceId);
            pub = _publisherFactory is not null
                ? _publisherFactory(payload)
                : new WinRtPublisherHandle(payload);

            pub.StatusChanged += (status, error) => HandlePublisherStatusChanged(gen, pub, status, error);
            _publisher = pub;
            pub.Start();
            IsAdvertising = pub.Status == BluetoothLEAdvertisementPublisherStatus.Started;
            StatusSummary = IsAdvertising ? "Advertising (NXUS v1)" : $"Starting ({pub.Status})";
            if (IsAdvertising)
            {
                _recoveryAttempts = 0;
                _log?.Invoke("[BLE] Presence beacon started (NXUS v1).");
            }
            notifyStatus = true;
        }
        catch (Exception ex)
        {
            IsAdvertising = false;
            if (ReferenceEquals(_publisher, pub))
            {
                _publisher = null;
            }
            if (pub is not null)
            {
                try { pub.Stop(); } catch { }
                try { pub.Dispose(); } catch { }
            }
            StatusSummary = $"Unavailable ({ex.Message})";
            _log?.Invoke($"[BLE] Presence beacon unavailable ({ex.Message}); scheduling bounded recovery while LAN remains active.");
            notifyStatus = true;
            scheduleRecovery = true;
        }
    }

    private void ScheduleRecovery(long gen)
    {
        int delayMs;
        CancellationToken token;
        lock (_lock)
        {
            if (_disposed || !_started || gen != _generation || _publisher is not null) return;
            _recoveryAttempts++;
            delayMs = Math.Max(10, Math.Min(_recoveryDelayProvider(_recoveryAttempts), MaxRecoveryDelayMs));
            token = ResetRecoveryCtsLocked();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            long nextGen;
            CancellationToken nextToken;
            var needsAsyncAdapterCheck = false;
            var notifyStatus = false;
            var reschedule = false;

            lock (_lock)
            {
                if (_disposed || !_started || gen != _generation || _publisher is not null || token.IsCancellationRequested)
                {
                    return;
                }

                nextGen = ++_generation;
                nextToken = ResetRecoveryCtsLocked();
                if (_isAdapterSupported is null)
                {
                    needsAsyncAdapterCheck = true;
                }
                else
                {
                    StartWithSupportCheckLocked(nextGen, out notifyStatus, out reschedule);
                }
            }

            if (notifyStatus) RaiseStatusUpdatedSafely();
            if (reschedule) ScheduleRecovery(nextGen);
            if (needsAsyncAdapterCheck) await ProbeAdapterAndStartAsync(nextGen, nextToken);
        }, token);
    }

    private void HandlePublisherStatusChanged(
        long gen,
        IPublisherHandle source,
        BluetoothLEAdvertisementPublisherStatus status,
        BluetoothError error)
    {
        var scheduleRecovery = false;
        var notifyStatus = false;
        IPublisherHandle? toDispose = null;

        lock (_lock)
        {
            if (_disposed || gen != _generation || !ReferenceEquals(_publisher, source))
            {
                return;
            }

            IsAdvertising = status == BluetoothLEAdvertisementPublisherStatus.Started;
            StatusSummary = status switch
            {
                BluetoothLEAdvertisementPublisherStatus.Started => "Advertising (NXUS v1)",
                BluetoothLEAdvertisementPublisherStatus.Waiting => "Waiting for Bluetooth radio",
                BluetoothLEAdvertisementPublisherStatus.Aborted => $"Aborted ({error})",
                BluetoothLEAdvertisementPublisherStatus.Stopping => "Stopping",
                BluetoothLEAdvertisementPublisherStatus.Stopped => "Stopped",
                _ => status.ToString()
            };

            if (status == BluetoothLEAdvertisementPublisherStatus.Started)
            {
                _recoveryAttempts = 0;
                _log?.Invoke("[BLE] Presence beacon started (NXUS v1).");
            }
            else if (status == BluetoothLEAdvertisementPublisherStatus.Aborted)
            {
                _publisher = null;
                toDispose = source;
                _log?.Invoke($"[BLE] Advertisement aborted ({error}); LAN discovery remains active.");
                if (_started && !_disposed)
                {
                    scheduleRecovery = true;
                }
            }
            notifyStatus = true;
        }

        if (toDispose is not null)
        {
            try { toDispose.Dispose(); } catch { }
        }
        if (notifyStatus) RaiseStatusUpdatedSafely();
        if (scheduleRecovery) ScheduleRecovery(gen);
    }

    public void Stop()
    {
        IPublisherHandle? pub;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            _started = false;
            _generation++;
            cts = _recoveryCts;
            _recoveryCts = null;
            IsAdvertising = false;
            StatusSummary = "Stopped";
            pub = _publisher;
            _publisher = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        if (pub is not null)
        {
            try { pub.Stop(); } catch { }
            try { pub.Dispose(); } catch { }
        }
        RaiseStatusUpdatedSafely();
    }

    private void RaiseStatusUpdatedSafely()
    {
        var handlers = StatusUpdated;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch (Exception ex) { _log?.Invoke($"[BLE] StatusUpdated listener failed: {ex.Message}"); }
        }
    }

    private sealed class WinRtPublisherHandle : IPublisherHandle
    {
        private readonly BluetoothLEAdvertisementPublisher _inner;

        public WinRtPublisherHandle(byte[] payload)
        {
            var adv = new BluetoothLEAdvertisement();
            adv.ManufacturerData.Add(new BluetoothLEManufacturerData(CompanyId, payload.AsBuffer()));
            _inner = new BluetoothLEAdvertisementPublisher(adv);
            _inner.StatusChanged += (_, args) => StatusChanged?.Invoke(args.Status, args.Error);
        }

        public BluetoothLEAdvertisementPublisherStatus Status => _inner.Status;
        public event Action<BluetoothLEAdvertisementPublisherStatus, BluetoothError>? StatusChanged;
        public void Start() => _inner.Start();
        public void Stop() => _inner.Stop();
        public void Dispose() { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
