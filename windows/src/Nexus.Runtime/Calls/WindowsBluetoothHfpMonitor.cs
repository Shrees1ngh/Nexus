using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;

namespace Nexus.Runtime.Calls;

public sealed record BluetoothHfpDeviceInfo(
    string DeviceId,
    string Name,
    string AddressHex,
    Guid? ContainerId,
    bool IsConnected,
    bool SupportsHfpAudioGateway,
    bool SupportsHfpHandsFree);

/// <summary>
/// Monitors Windows-paired Bluetooth devices and detects Hands-Free Profile (HFP)
/// availability without relying on MSIX package identity or hardcoded names.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsBluetoothHfpMonitor : IDisposable
{
    private static readonly Guid HfpHandsFreeAgServiceUuid = new("0000111F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HfpHandsFreeHfServiceUuid = new("0000111E-0000-1000-8000-00805F9B34FB");
    private const string ContainerIdProp = "System.Devices.ContainerId";
    private const string IsConnectedProp = "System.Devices.Connected";
    private const string DeviceInstanceIdProp = "System.Devices.DeviceInstanceId";

    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, BluetoothDevice> _watchedDevices = new(StringComparer.Ordinal);
    private DeviceWatcher? _watcher;
    private bool _disposed;

    public event Action? StateChanged;

    public WindowsBluetoothHfpMonitor(Action<string>? log = null)
    {
        _log = log;
    }

    public void StartWatching()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null) return;
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var watcher = DeviceInformation.CreateWatcher(selector, [ContainerIdProp, IsConnectedProp, DeviceInstanceIdProp]);
            watcher.Added += OnWatcherChanged;
            watcher.Updated += OnWatcherUpdated;
            watcher.Removed += OnWatcherRemoved;
            _watcher = watcher;
            watcher.Start();
        }
    }

    private void OnWatcherChanged(DeviceWatcher sender, DeviceInformation args) => StateChanged?.Invoke();
    private void OnWatcherUpdated(DeviceWatcher sender, DeviceInformationUpdate args) => StateChanged?.Invoke();
    private void OnWatcherRemoved(DeviceWatcher sender, DeviceInformationUpdate args) => StateChanged?.Invoke();

    public async Task<IReadOnlyList<BluetoothHfpDeviceInfo>> QueryPairedDevicesAsync(
        bool probeRfcommServices = false,
        CancellationToken ct = default)
    {
        var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        var infos = await DeviceInformation.FindAllAsync(selector, [ContainerIdProp, IsConnectedProp, DeviceInstanceIdProp]).AsTask(ct);
        var results = new List<BluetoothHfpDeviceInfo>(infos.Count);

        foreach (var info in infos)
        {
            ct.ThrowIfCancellationRequested();
            Guid? containerId = null;
            if (info.Properties.TryGetValue(ContainerIdProp, out var cidObj) && cidObj is Guid g && g != Guid.Empty)
            {
                containerId = g;
            }

            var addrHex = ExtractAddressHex(info);
            var isConnected = info.Properties.TryGetValue(IsConnectedProp, out var connObj) && connObj is true;
            var supportsAg = false;
            var supportsHf = false;

            if (probeRfcommServices)
            {
                try
                {
                    var btDev = await BluetoothDevice.FromIdAsync(info.Id).AsTask(ct);
                    if (btDev is not null)
                    {
                        TrackDeviceConnection(btDev);
                        isConnected = btDev.ConnectionStatus == BluetoothConnectionStatus.Connected;
                        if (string.IsNullOrEmpty(addrHex) && btDev.BluetoothAddress != 0)
                        {
                            addrHex = btDev.BluetoothAddress.ToString("X12");
                        }
                        if (!containerId.HasValue && !string.IsNullOrEmpty(addrHex))
                        {
                            var devNodes = await DeviceInformation.FindAllAsync(
                                $"System.Devices.DeviceInstanceId:~~\"DEV_{addrHex}\"",
                                [ContainerIdProp],
                                DeviceInformationKind.Device).AsTask(ct);
                            foreach (var node in devNodes)
                            {
                                if (node.Properties.TryGetValue(ContainerIdProp, out var cidNode) &&
                                    cidNode is Guid gNode && gNode != Guid.Empty)
                                {
                                    containerId = gNode;
                                    break;
                                }
                            }
                        }

                        var agResult = await btDev.GetRfcommServicesForIdAsync(
                            RfcommServiceId.FromUuid(HfpHandsFreeAgServiceUuid),
                            BluetoothCacheMode.Cached).AsTask(ct);
                        supportsAg = agResult.Services.Count > 0;

                        var hfResult = await btDev.GetRfcommServicesForIdAsync(
                            RfcommServiceId.FromUuid(HfpHandsFreeHfServiceUuid),
                            BluetoothCacheMode.Cached).AsTask(ct);
                        supportsHf = hfResult.Services.Count > 0;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[CallsHFP] Bluetooth query failed: {ex.GetType().Name}");
                }
            }

            results.Add(new BluetoothHfpDeviceInfo(
                info.Id,
                info.Name,
                addrHex,
                containerId,
                isConnected,
                supportsAg,
                supportsHf));
        }

        return results;
    }

    private void TrackDeviceConnection(BluetoothDevice btDev)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                btDev.Dispose();
                return;
            }
            if (_watchedDevices.ContainsKey(btDev.DeviceId))
            {
                btDev.Dispose();
                return;
            }
            btDev.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            _watchedDevices[btDev.DeviceId] = btDev;
        }
    }

    private void OnDeviceConnectionStatusChanged(BluetoothDevice sender, object args) => StateChanged?.Invoke();

    private static string ExtractAddressHex(DeviceInformation info)
    {
        if (info.Properties.TryGetValue(DeviceInstanceIdProp, out var instObj) && instObj is string inst)
        {
            var devIdx = inst.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
            if (devIdx >= 0 && inst.Length >= devIdx + 16)
            {
                var sub = inst.Substring(devIdx + 4, 12);
                if (sub.All(Uri.IsHexDigit)) return sub.ToUpperInvariant();
            }
        }
        return string.Empty;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_watcher is not null)
            {
                _watcher.Added -= OnWatcherChanged;
                _watcher.Updated -= OnWatcherUpdated;
                _watcher.Removed -= OnWatcherRemoved;
                if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                {
                    runSafe(() => _watcher.Stop());
                }
                _watcher = null;
            }
            foreach (var dev in _watchedDevices.Values)
            {
                dev.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
                dev.Dispose();
            }
            _watchedDevices.Clear();
        }
    }

    private static void runSafe(Action action)
    {
        try { action(); } catch { }
    }
}
