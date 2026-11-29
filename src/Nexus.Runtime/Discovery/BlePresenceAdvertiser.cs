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
        lock (_lock)
        {
            if (_disposed || _publisher is not null) return;
            _started = true;
            _recoveryAttempts = 0;
            StartLocked();
        }
    }

    private CancellationTokenSource? _recoveryCts;

    private void StartLocked()
    {
        if (_disposed || !_started || _publisher is not null) return;
        var gen = ++_generation;
        IPublisherHandle? pub = null;
        try
        {
            if (_isAdapterSupported is not null)
            {
                if (!_isAdapterSupported())
                {
                    IsAdvertising = false;
                    StatusSummary = "Unavailable (BLE adapter unavailable)";
                    _log?.Invoke("[BLE] Adapter unavailable for BLE peripheral advertising; scheduling bounded recovery while LAN remains active.");
                    StatusUpdated?.Invoke();
                    ScheduleRecoveryLocked(gen);
                    return;
                }
            }
            else
            {
                var adapter = BluetoothAdapter.GetDefaultAsync().AsTask().GetAwaiter().GetResult();
                if (adapter is null)
                {
                    IsAdvertising = false;
                    StatusSummary = "Unavailable (no Bluetooth adapter)";
                    _log?.Invoke("[BLE] No Bluetooth adapter found; scheduling bounded recovery while LAN remains active.");
                    StatusUpdated?.Invoke();
                    ScheduleRecoveryLocked(gen);
                    return;
                }
                if (!adapter.IsLowEnergySupported || !adapter.IsPeripheralRoleSupported)
                {
                    IsAdvertising = false;
                    StatusSummary = "Unsupported (BLE peripheral role unavailable)";
                    _log?.Invoke("[BLE] Adapter does not support BLE peripheral advertising; continuing with LAN discovery.");
                    StatusUpdated?.Invoke();
                    return;
                }
            }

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
            StatusUpdated?.Invoke();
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
            StatusUpdated?.Invoke();
            ScheduleRecoveryLocked(gen);
        }
    }

    private void ScheduleRecoveryLocked(long gen)
    {
        if (_disposed || !_started || gen != _generation || _publisher is not null) return;
        _recoveryAttempts++;
        var attempt = _recoveryAttempts;
        var delayMs = Math.Max(10, _recoveryDelayProvider(attempt));
        try { _recoveryCts?.Cancel(); } catch { }
        try { _recoveryCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _recoveryCts = cts;
        var token = cts.Token;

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
            lock (_lock)
            {
                if (_disposed || !_started || gen != _generation || _publisher is not null || token.IsCancellationRequested)
                {
                    return;
                }
                StartLocked();
            }
        }, token);
    }

    private void HandlePublisherStatusChanged(
        long gen,
        IPublisherHandle source,
        BluetoothLEAdvertisementPublisherStatus status,
        BluetoothError error)
    {
        var scheduleRecovery = false;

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
                try { source.Dispose(); } catch { }
                _log?.Invoke($"[BLE] Advertisement aborted ({error}); LAN discovery remains active.");
                if (_started && !_disposed)
                {
                    scheduleRecovery = true;
                }
            }
            StatusUpdated?.Invoke();
            if (scheduleRecovery)
            {
                ScheduleRecoveryLocked(gen);
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _started = false;
            _generation++;
            try { _recoveryCts?.Cancel(); } catch { }
            try { _recoveryCts?.Dispose(); } catch { }
            _recoveryCts = null;
            IsAdvertising = false;
            StatusSummary = "Stopped";
            var pub = _publisher;
            _publisher = null;
            if (pub is not null)
            {
                try { pub.Stop(); } catch { }
                try { pub.Dispose(); } catch { }
            }
            StatusUpdated?.Invoke();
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
