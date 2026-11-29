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

/// <summary>
/// Optional Windows BLE proximity beacon using native WinRT BluetoothLEAdvertisementPublisher.
/// Broadcasts a 13-byte manufacturer-data frame (CompanyId 0xFFFF, "NXUS\x01" + 8-byte SHA-256
/// prefix of hostDeviceId) so paired Android CompanionDeviceService clients can wake discovery.
/// Contains no secrets, keys, IPs, or pairing tokens.
/// </summary>
public sealed class BlePresenceAdvertiser : IBlePresenceAdvertiser
{
    public const ushort CompanyId = 0xFFFF;
    public static readonly byte[] Magic = "NXUS\x01"u8.ToArray();

    private readonly string _hostDeviceId;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private BluetoothLEAdvertisementPublisher? _publisher;
    private bool _disposed;

    public BlePresenceAdvertiser(string hostDeviceId, Action<string>? log = null)
    {
        _hostDeviceId = hostDeviceId;
        _log = log;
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
            try
            {
                var adapter = BluetoothAdapter.GetDefaultAsync().AsTask().GetAwaiter().GetResult();
                if (adapter is null)
                {
                    IsAdvertising = false;
                    StatusSummary = "Unavailable (no Bluetooth adapter)";
                    _log?.Invoke("[BLE] No Bluetooth adapter found; continuing with LAN discovery.");
                    StatusUpdated?.Invoke();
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

                var adv = new BluetoothLEAdvertisement();
                var mfgData = new BluetoothLEManufacturerData(
                    CompanyId,
                    BuildManufacturerPayload(_hostDeviceId).AsBuffer());
                adv.ManufacturerData.Add(mfgData);

                var pub = new BluetoothLEAdvertisementPublisher(adv);
                pub.StatusChanged += (_, args) =>
                {
                    IsAdvertising = args.Status == BluetoothLEAdvertisementPublisherStatus.Started;
                    StatusSummary = args.Status switch
                    {
                        BluetoothLEAdvertisementPublisherStatus.Started => "Advertising (NXUS v1)",
                        BluetoothLEAdvertisementPublisherStatus.Waiting => "Waiting for Bluetooth radio",
                        BluetoothLEAdvertisementPublisherStatus.Aborted => $"Aborted ({args.Error})",
                        BluetoothLEAdvertisementPublisherStatus.Stopping => "Stopping",
                        BluetoothLEAdvertisementPublisherStatus.Stopped => "Stopped",
                        _ => args.Status.ToString()
                    };
                    if (args.Status == BluetoothLEAdvertisementPublisherStatus.Aborted)
                    {
                        _log?.Invoke($"[BLE] Advertisement aborted ({args.Error}); LAN discovery remains active.");
                    }
                    StatusUpdated?.Invoke();
                };
                pub.Start();
                _publisher = pub;
                IsAdvertising = pub.Status == BluetoothLEAdvertisementPublisherStatus.Started;
                StatusSummary = IsAdvertising ? "Advertising (NXUS v1)" : $"Starting ({pub.Status})";
                _log?.Invoke("[BLE] Presence beacon started (NXUS v1).");
                StatusUpdated?.Invoke();
            }
            catch (Exception ex)
            {
                IsAdvertising = false;
                _publisher = null;
                StatusSummary = $"Unavailable ({ex.Message})";
                _log?.Invoke($"[BLE] Presence beacon unavailable ({ex.Message}); continuing with LAN discovery.");
                StatusUpdated?.Invoke();
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            IsAdvertising = false;
            StatusSummary = "Stopped";
            var pub = _publisher;
            _publisher = null;
            if (pub is not null)
            {
                try { pub.Stop(); } catch { }
            }
            StatusUpdated?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
