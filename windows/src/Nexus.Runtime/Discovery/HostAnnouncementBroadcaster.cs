using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Nexus.Core.Networking;

namespace Nexus.Host.Discovery;

/// <summary>
/// Sends bounded, zero-secret LAN/hotspot UDP presence announcements on port 5444
/// so paired Android devices (especially on mobile hotspots where mDNS multicast may be filtered)
/// can immediately detect host readiness and recover endpoints.
/// </summary>
public sealed class HostAnnouncementBroadcaster : IDisposable
{
    public const int AnnouncementPort = 5444;

    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private readonly int _wssPort;
    private readonly string _instanceId;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public HostAnnouncementBroadcaster(
        string hostDeviceId,
        string hostName,
        int wssPort,
        Action<string>? log = null,
        string? instanceId = null)
    {
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
        _wssPort = wssPort;
        _instanceId = string.IsNullOrWhiteSpace(instanceId) ? Guid.NewGuid().ToString("N")[..12] : instanceId;
        _log = log;
    }

    public void Start(IReadOnlyList<IPAddress> activeLanIps)
    {
        lock (_lock)
        {
            if (_disposed) return;
            StopInternal();
            if (activeLanIps.Count == 0) return;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var targets = ComputeSubnetBroadcasts(activeLanIps);
            _loopTask = Task.Run(() => RunLoopAsync(targets, ct), ct);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _loopTask = null;
    }

    private async Task RunLoopAsync(IReadOnlyList<(IPAddress LocalIp, IPAddress BroadcastIp)> targets, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1,
            id = _hostDeviceId,
            name = _hostName,
            port = _wssPort,
            instanceId = _instanceId
        });

        var failedIps = new HashSet<string>(StringComparer.Ordinal);
        while (!ct.IsCancellationRequested)
        {
            foreach (var (localIp, broadcastIp) in targets)
            {
                if (ct.IsCancellationRequested) break;
                var ipKey = localIp.ToString();
                try
                {
                    using var udp = new UdpClient(new IPEndPoint(localIp, 0));
                    udp.EnableBroadcast = true;
                    await udp.SendAsync(payload, payload.Length, new IPEndPoint(broadcastIp, AnnouncementPort));
                    failedIps.Remove(ipKey);
                }
                catch (Exception ex)
                {
                    if (failedIps.Add(ipKey))
                    {
                        _log?.Invoke($"[Discovery] UDP announcement send error on {localIp}: {ex.Message}");
                    }
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public static IReadOnlyList<(IPAddress LocalIp, IPAddress BroadcastIp)> ComputeSubnetBroadcasts(IReadOnlyList<IPAddress> activeLanIps)
    {
        var results = new List<(IPAddress, IPAddress)>();
        var activeSet = activeLanIps.Select(ip => ip.ToString()).ToHashSet(StringComparer.Ordinal);

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (LanAddressFilter.IsExcludedInterface(nic.Name, nic.Description, nic.NetworkInterfaceType)) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (!activeSet.Contains(ua.Address.ToString())) continue;

                    var ipBytes = ua.Address.GetAddressBytes();
                    var maskBytes = ua.IPv4Mask?.GetAddressBytes() ?? [255, 255, 255, 0];
                    var bcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    }
                    results.Add((ua.Address, new IPAddress(bcastBytes)));
                }
            }
        }
        catch
        {
            // Fallback to /24 broadcast if NIC enumeration throws.
            foreach (var ip in activeLanIps)
            {
                var b = ip.GetAddressBytes();
                results.Add((ip, new IPAddress([b[0], b[1], b[2], 255])));
            }
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
