using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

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
    }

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

        var network = "wifi";
        try
        {
            var active = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n =>
                    n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet);
            if (active?.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            {
                network = "ethernet";
            }
        }
        catch { }

        return new
        {
            hostName = Environment.MachineName,
            batteryPercent,
            chargingState,
            osVersion = osLabel,
            networkTransport = network
        };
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
        _timer.Dispose();
    }
}
