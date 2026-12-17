using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Nexus.Runtime;

/// <summary>
/// Periodically broadcasts lightweight Windows laptop status (battery %, charging state,
/// OS version, network type) to authenticated Android companions over encrypted WSS.
/// </summary>
public sealed class HostTelemetryPublisher : IDisposable
{
    public const string MessageType = "host.info.v1";

    private readonly Func<IReadOnlyList<AuthenticatedSessionInfo>> _getSessions;
    private readonly Func<string, string, object, string?, bool> _sendControlMessage;
    private readonly Timer _timer;
    private bool _disposed;

    public HostTelemetryPublisher(
        Func<IReadOnlyList<AuthenticatedSessionInfo>> getSessions,
        Func<string, string, object, string?, bool> sendControlMessage)
    {
        _getSessions = getSessions;
        _sendControlMessage = sendControlMessage;
        _timer = new Timer(_ => BroadcastAll(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
        try { NetworkChange.NetworkAddressChanged += OnEnvironmentChanged; } catch { }
        try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }
    }

    private void OnEnvironmentChanged(object? sender, EventArgs e) => BroadcastAll();
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e) => BroadcastAll();

    public void SendTo(string deviceId, string? sessionId = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId)) return;
        try
        {
            var payload = ReadCurrentHostInfo();
            _sendControlMessage(deviceId, MessageType, payload, sessionId);
        }
        catch { }
    }

    public void BroadcastAll()
    {
        if (_disposed) return;
        try
        {
            var sessions = _getSessions();
            if (sessions.Count == 0) return;
            var payload = ReadCurrentHostInfo();
            foreach (var session in sessions
                .OrderByDescending(s => s.ConnectedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .DistinctBy(s => s.DeviceId))
            {
                _sendControlMessage(session.DeviceId, MessageType, payload, session.SessionId);
            }
        }
        catch { }
    }

    private static object ReadCurrentHostInfo()
    {
        int? batteryPercent = null;
        var chargingState = "unknown";

        if (GetSystemPowerStatus(out var status))
        {
            if (status.BatteryLifePercent <= 100)
            {
                batteryPercent = status.BatteryLifePercent;
            }
            var isAc = status.ACLineStatus == 1;
            var isChargingFlag = (status.BatteryFlag & 8) != 0;
            if (batteryPercent == 100 && isAc)
            {
                chargingState = "full";
            }
            else if (isAc || isChargingFlag)
            {
                chargingState = "charging";
            }
            else if (batteryPercent.HasValue)
            {
                chargingState = "discharging";
            }
        }

        var osVer = Environment.OSVersion.Version;
        var osLabel = osVer.Build >= 22000 ? "Windows 11" : $"Windows {osVer.Major}";

        var network = ResolveActiveNetworkTransport();

        return new
        {
            hostName = Environment.MachineName,
            batteryPercent,
            chargingState,
            osVersion = osLabel,
            networkTransport = network
        };
    }

    private static string ResolveActiveNetworkTransport()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Where(n => !IsVirtualOrTunnelAdapter(n.Name, n.Description))
                .Select(n =>
                {
                    var props = n.GetIPProperties();
                    var hasIpv4 = props.UnicastAddresses.Any(u =>
                        u.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !System.Net.IPAddress.IsLoopback(u.Address) &&
                        !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                    var hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork);
                    return (Nic: n, HasIpv4: hasIpv4, HasGateway: hasGateway);
                })
                .Where(x => x.HasIpv4)
                .ToList();

            var bestEthernet = candidates.FirstOrDefault(x =>
                x.Nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet && x.HasGateway);
            if (bestEthernet.Nic is not null) return "ethernet";

            var bestWifi = candidates.FirstOrDefault(x =>
                x.Nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && x.HasGateway);
            if (bestWifi.Nic is not null) return "wifi";

            if (candidates.Any(x => x.Nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet))
                return "ethernet";
        }
        catch { }
        return "wifi";
    }

    private static bool IsVirtualOrTunnelAdapter(string name, string description)
    {
        var text = $"{name} {description}".ToLowerInvariant();
        return text.Contains("virtual") ||
               text.Contains("vethernet") ||
               text.Contains("hyper-v") ||
               text.Contains("vmware") ||
               text.Contains("virtualbox") ||
               text.Contains("wsl") ||
               text.Contains("tap-") ||
               text.Contains("tun") ||
               text.Contains("loopback") ||
               text.Contains("bluetooth") ||
               text.Contains("npcap");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { NetworkChange.NetworkAddressChanged -= OnEnvironmentChanged; } catch { }
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        _timer.Dispose();
    }
}
