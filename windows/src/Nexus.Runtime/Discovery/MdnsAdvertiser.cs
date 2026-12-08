using System.Net;
using System.Net.NetworkInformation;
using Makaretu.Dns;
using Nexus.Core.Networking;

namespace Nexus.Host.Discovery;

/// <summary>
/// Advertises the Nexus host on the local network via mDNS/DNS-SD (_nexus._tcp.local.)
/// strictly for actual reachable, non-virtual LAN listener endpoints.
/// Never advertises loopback, wildcard, virtual/VPN interfaces, or pairing secrets.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_nexus._tcp";

    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private readonly string _instanceId;
    private readonly Func<IReadOnlyList<string>> _getBoundUrls;
    private readonly Func<IReadOnlyList<IPAddress>> _getActiveLanIps;
    private readonly Action<string>? _log;
    private readonly object _lock = new();

    private MulticastService? _mdns;
    private ServiceDiscovery? _sd;
    private ServiceProfile? _currentProfile;
    private string _currentSignature = string.Empty;
    private IReadOnlyList<(IPAddress Address, int Port)> _advertisedEndpoints = [];
    private CancellationTokenSource? _debounceCts;
    private bool _started;
    private bool _disposed;

    public MdnsAdvertiser(
        string hostDeviceId,
        string hostName,
        Func<IReadOnlyList<string>> getBoundUrls,
        Func<IReadOnlyList<IPAddress>>? getActiveLanIps = null,
        Action<string>? log = null,
        string? instanceId = null)
    {
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
        _instanceId = string.IsNullOrWhiteSpace(instanceId) ? Guid.NewGuid().ToString("N")[..12] : instanceId;
        _getBoundUrls = getBoundUrls;
        _getActiveLanIps = getActiveLanIps ?? LanAddressFilter.GetActiveSystemLanIpv4Addresses;
        _log = log;
    }

    public IReadOnlyList<(IPAddress Address, int Port)> AdvertisedEndpoints
    {
        get { lock (_lock) { return _advertisedEndpoints; } }
    }

    public bool IsAdvertising
    {
        get { lock (_lock) { return _currentProfile is not null; } }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _started) return;
            _started = true;
        }

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        RefreshAdvertisement();
    }

    public void RefreshAdvertisement()
    {
        IReadOnlyList<(IPAddress Address, int Port)> endpoints;
        try
        {
            var boundUrls = _getBoundUrls();
            var activeIps = _getActiveLanIps();
            endpoints = LanAddressFilter.SelectAdvertisableEndpoints(boundUrls, activeIps);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[mDNS] Failed to evaluate LAN endpoints: {ex.Message}");
            return;
        }

        var signature = string.Join(",", endpoints.Select(e => $"{e.Address}:{e.Port}").OrderBy(s => s, StringComparer.Ordinal));

        lock (_lock)
        {
            if (_disposed || !_started) return;
            if (string.Equals(signature, _currentSignature, StringComparison.Ordinal))
            {
                return;
            }

            UnadvertiseInternal();
            _currentSignature = signature;
            _advertisedEndpoints = endpoints;

            if (endpoints.Count == 0)
            {
                _log?.Invoke("[mDNS] Advertisement inactive (localhost-only or no active bound LAN IPv4).");
                return;
            }

            try
            {
                var allowedIps = endpoints.Select(e => e.Address).ToHashSet();
                var mdns = new MulticastService(ifaces =>
                    ifaces.Where(ni =>
                        ni.OperationalStatus == OperationalStatus.Up
                        && !LanAddressFilter.IsExcludedInterface(ni.Name, ni.Description, ni.NetworkInterfaceType)
                        && ni.GetIPProperties().UnicastAddresses.Any(ua => allowedIps.Contains(ua.Address))));

                var sd = new ServiceDiscovery(mdns);
                var primaryPort = (ushort)endpoints[0].Port;
                var instanceName = BuildInstanceName(_hostName, _hostDeviceId);

                var profile = new ServiceProfile(instanceName, ServiceType, primaryPort, endpoints.Select(e => e.Address));
                profile.AddProperty("v", "1");
                profile.AddProperty("id", _hostDeviceId);
                profile.AddProperty("name", _hostName);
                profile.AddProperty("instanceId", _instanceId);

                mdns.Start();
                sd.Advertise(profile);
                sd.Announce(profile);

                _mdns = mdns;
                _sd = sd;
                _currentProfile = profile;

                var epText = string.Join(", ", endpoints.Select(e => $"wss://{e.Address}:{e.Port}/ws"));
                _log?.Invoke($"[mDNS] Advertising {ServiceType}.local. -> {epText}");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[mDNS] Could not start mDNS advertisement: {ex.Message}");
                UnadvertiseInternal();
                _currentSignature = string.Empty;
                _advertisedEndpoints = [];
            }
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        CancellationToken token;
        lock (_lock)
        {
            if (_disposed || !_started) return;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            token = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token);
                RefreshAdvertisement();
            }
            catch (OperationCanceledException)
            {
                // Debounced by newer network change.
            }
        }, token);
    }

    private void UnadvertiseInternal()
    {
        if (_sd is not null && _currentProfile is not null)
        {
            try { _sd.Unadvertise(_currentProfile); } catch { }
        }
        try { _sd?.Dispose(); } catch { }
        try { _mdns?.Stop(); } catch { }
        try { _mdns?.Dispose(); } catch { }

        _sd = null;
        _mdns = null;
        _currentProfile = null;
    }

    private static string BuildInstanceName(string hostName, string deviceId)
    {
        var cleanName = new string(hostName.Where(c => char.IsLetterOrDigit(c) || c == '-').Take(24).ToArray());
        if (string.IsNullOrWhiteSpace(cleanName)) cleanName = "NexusHost";
        var shortId = deviceId.Length >= 12 ? deviceId[^8..] : deviceId;
        return $"{cleanName}-{shortId}";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            UnadvertiseInternal();
            _advertisedEndpoints = [];
            _currentSignature = string.Empty;
        }
    }
}
