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

            return (address.GetAddressBytes()[0] & 0xFE) != 0xFC;
        }

        return false;
    }
}
