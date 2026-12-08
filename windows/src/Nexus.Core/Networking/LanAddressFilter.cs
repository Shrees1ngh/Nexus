using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Nexus.Core.Networking;

public sealed record NicAddressCandidate(
    string Name,
    string Description,
    NetworkInterfaceType InterfaceType,
    OperationalStatus Status,
    IPAddress Address);

/// <summary>
/// Filters network interfaces and IP addresses for safe LAN-only mDNS advertisement
/// and discovery validation, excluding loopback, APIPA, public, and virtual/VPN adapters.
/// </summary>
public static class LanAddressFilter
{
    private static readonly string[] ExcludedAdapterKeywords =
    [
        "wsl", "hyper-v", "vethernet", "virtualbox", "vmware", "docker",
        "vpn", "wireguard", "tailscale", "zerotier", "openvpn", "tap-", "tun",
        "hamachi", "bluetooth", "npcap", "loopback"
    ];

    public static bool IsPrivateLanIpv4(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        var b = address.GetAddressBytes();
        // 169.254.0.0/16 (APIPA link-local)
        if (b[0] == 169 && b[1] == 254)
        {
            return false;
        }

        // 10.0.0.0/8
        if (b[0] == 10)
        {
            return true;
        }

        // 172.16.0.0/12
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
        {
            return true;
        }

        // 192.168.0.0/16
        if (b[0] == 192 && b[1] == 168)
        {
            return true;
        }

        return false;
    }

    public static bool IsExcludedInterface(string? name, string? description, NetworkInterfaceType interfaceType)
    {
        if (interfaceType is NetworkInterfaceType.Loopback
            or NetworkInterfaceType.Tunnel
            or NetworkInterfaceType.Ppp)
        {
            return true;
        }

        var combined = $"{name} {description}".ToLowerInvariant();
        foreach (var keyword in ExcludedAdapterKeywords)
        {
            if (combined.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<IPAddress> SelectLanIpv4Addresses(IEnumerable<NicAddressCandidate> candidates)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IPAddress>();

        foreach (var c in candidates)
        {
            if (c.Status != OperationalStatus.Up)
            {
                continue;
            }

            if (IsExcludedInterface(c.Name, c.Description, c.InterfaceType))
            {
                continue;
            }

            if (!IsPrivateLanIpv4(c.Address))
            {
                continue;
            }

            var key = c.Address.ToString();
            if (seen.Add(key))
            {
                result.Add(c.Address);
            }
        }

        return result;
    }

    public static IReadOnlyList<IPAddress> GetActiveSystemLanIpv4Addresses()
    {
        var candidates = new List<NicAddressCandidate>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                candidates.Add(new NicAddressCandidate(
                    ni.Name,
                    ni.Description,
                    ni.NetworkInterfaceType,
                    ni.OperationalStatus,
                    ua.Address));
            }
        }

        return SelectLanIpv4Addresses(candidates);
    }

    /// <summary>
    /// Computes which LAN IPv4 addresses should be advertised via mDNS, strictly intersecting
    /// active non-virtual LAN interfaces with actual bound Kestrel listener endpoints.
    /// Loopback-only listeners never advertise.
    /// </summary>
    public static IReadOnlyList<(IPAddress Address, int Port)> SelectAdvertisableEndpoints(
        IEnumerable<string> boundUrls,
        IReadOnlyList<IPAddress> activeLanIpv4s)
    {
        var activeSet = activeLanIpv4s.Select(ip => ip.ToString()).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<(IPAddress, int)>();

        foreach (var url in boundUrls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var port = uri.Port > 0 ? uri.Port : 5443;

            if (uri.Host is "0.0.0.0" or "[::]" or "*")
            {
                foreach (var ip in activeLanIpv4s)
                {
                    var key = $"{ip}:{port}";
                    if (seen.Add(key))
                    {
                        results.Add((ip, port));
                    }
                }
            }
            else if (IPAddress.TryParse(uri.Host, out var boundIp)
                && IsPrivateLanIpv4(boundIp)
                && activeSet.Contains(boundIp.ToString()))
            {
                var key = $"{boundIp}:{port}";
                if (seen.Add(key))
                {
                    results.Add((boundIp, port));
                }
            }
        }

        return results;
    }

    public static bool HaveLanAddressesChanged(
        IReadOnlyList<IPAddress> currentActiveLanIps,
        IEnumerable<string> currentlyBoundUrls,
        int port)
    {
        var expected = currentActiveLanIps
            .Select(ip => $"https://{ip}:{port}")
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var actual = currentlyBoundUrls
            .Select(u => u.TrimEnd('/'))
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return !expected.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase);
    }
}
