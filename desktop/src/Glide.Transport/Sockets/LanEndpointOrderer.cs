using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Glide.Core.Pairing;

namespace Glide.Transport.Sockets;

/// <summary>
/// Orders candidate invitation endpoints so addresses matching active local IPv4 subnets
/// (e.g., an active Mobile Hotspot or Wi-Fi Direct virtual interface) are attempted first before
/// falling back to other interfaces.
/// </summary>
public static class LanEndpointOrderer
{
    public static IReadOnlyList<LanEndpoint> OrderForLocalSubnets(
        IReadOnlyList<LanEndpoint> endpoints,
        IEnumerable<(IPAddress Address, IPAddress Mask)>? localSubnetsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.Count <= 1) return endpoints;

        IReadOnlyList<(uint Network, uint Mask)> subnets = (localSubnetsOverride ?? CollectLocalSubnets())
            .Where(static s => s.Address.AddressFamily == AddressFamily.InterNetwork &&
                               s.Mask.AddressFamily == AddressFamily.InterNetwork)
            .Select(static s => (ToUInt32(s.Address) & ToUInt32(s.Mask), ToUInt32(s.Mask)))
            .ToList();

        if (subnets.Count == 0) return endpoints;

        var onSubnet = new List<LanEndpoint>(endpoints.Count);
        var others = new List<LanEndpoint>(endpoints.Count);

        foreach (LanEndpoint endpoint in endpoints)
        {
            if (IPAddress.TryParse(endpoint.Address, out IPAddress? ip) &&
                ip.AddressFamily == AddressFamily.InterNetwork)
            {
                uint addrVal = ToUInt32(ip);
                bool matches = subnets.Any(s => (addrVal & s.Mask) == s.Network);
                if (matches)
                {
                    onSubnet.Add(endpoint);
                    continue;
                }
            }

            others.Add(endpoint);
        }

        if (onSubnet.Count == 0 || others.Count == 0)
        {
            return endpoints;
        }

        onSubnet.AddRange(others);
        return onSubnet;
    }

    private static IEnumerable<(IPAddress Address, IPAddress Mask)> CollectLocalSubnets()
    {
        var results = new List<(IPAddress, IPAddress)>();
        try
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties props;
                try { props = adapter.GetIPProperties(); }
                catch { continue; }

                try
                {
                    foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(unicast.Address)) continue;
                        byte[] b = unicast.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;

                        IPAddress mask = unicast.IPv4Mask ?? PrefixToMask(unicast.PrefixLength is >= 1 and <= 32 ? unicast.PrefixLength : 24);
                        results.Add((unicast.Address, mask));
                    }
                }
                catch { }
            }
        }
        catch { }

        return results;
    }

    private static IPAddress PrefixToMask(int prefix)
    {
        uint mask = uint.MaxValue << (32 - Math.Clamp(prefix, 1, 32));
        return new IPAddress([(byte)(mask >> 24), (byte)(mask >> 16), (byte)(mask >> 8), (byte)mask]);
    }

    private static uint ToUInt32(IPAddress addr)
    {
        byte[] b = addr.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }
}
