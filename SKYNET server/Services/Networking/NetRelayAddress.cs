using System.Net;
using System.Net.Sockets;

namespace SKYNET_server.Services.Networking;

/// <summary>Which upstream addresses the relay refuses: a relay on a host must not reach that host's own networks.</summary>
internal static class NetRelayAddress
{
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224)
            {
                return false;
            }

            if (b[0] == 172 && (b[1] & 0xF0) == 16)
            {
                return false;
            }

            if (b[0] == 192 && b[1] == 168)
            {
                return false;
            }

            if (b[0] == 169 && b[1] == 254)
            {
                return false;
            }

            return !(b[0] == 100 && (b[1] & 0xC0) == 64);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)
                || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return false;
            }

            var v6 = address.GetAddressBytes();
            if ((v6[0] & 0xFE) == 0xFC)
            {
                return false;
            }

            // ::/96 (IPv4-compatible), NAT64 64:ff9b::/96 and 6to4 2002::/16 carry an IPv4 address that must be public too.
            if (v6.Take(12).All(x => x == 0))
            {
                return false;
            }

            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B && v6.Skip(4).Take(8).All(x => x == 0))
            {
                return IsPublic(new IPAddress(v6.AsSpan(12, 4)));
            }

            return !(v6[0] == 0x20 && v6[1] == 0x02) || IsPublic(new IPAddress(v6.AsSpan(2, 4)));
        }

        return false;
    }
}
