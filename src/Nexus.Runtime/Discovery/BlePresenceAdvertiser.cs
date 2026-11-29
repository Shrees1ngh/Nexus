using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth.Advertisement;

namespace Nexus.Host.Discovery;

/// <summary>
/// Optional Windows BLE proximity beacon using native WinRT BluetoothLEAdvertisementPublisher.
/// Broadcasts a 13-byte manufacturer-data frame (CompanyId 0xFFFF, "NXUS\x01" + 8-byte SHA-256
/// prefix of hostDeviceId) so paired Android CompanionDeviceService clients can wake discovery.
/// Contains no secrets, keys, IPs, or pairing tokens.
/// </summary>
public sealed class BlePresenceAdvertiser : IDisposable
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
                var adv = new BluetoothLEAdvertisement();
                var mfgData = new BluetoothLEManufacturerData(
                    CompanyId,
                    BuildManufacturerPayload(_hostDeviceId).AsBuffer());
                adv.ManufacturerData.Add(mfgData);

                var pub = new BluetoothLEAdvertisementPublisher(adv);
                pub.StatusChanged += (_, args) =>
                {
                    IsAdvertising = args.Status == BluetoothLEAdvertisementPublisherStatus.Started;
                    if (args.Status == BluetoothLEAdvertisementPublisherStatus.Aborted)
                    {
                        _log?.Invoke($"[BLE] Advertisement aborted ({args.Error}); LAN discovery remains active.");
                    }
                };
                pub.Start();
                _publisher = pub;
                IsAdvertising = true;
                _log?.Invoke("[BLE] Presence beacon started (NXUS v1).");
            }
            catch (Exception ex)
            {
                IsAdvertising = false;
                _publisher = null;
                _log?.Invoke($"[BLE] Presence beacon unavailable ({ex.Message}); continuing with LAN discovery.");
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            IsAdvertising = false;
            var pub = _publisher;
            _publisher = null;
            if (pub is not null)
            {
                try { pub.Stop(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
