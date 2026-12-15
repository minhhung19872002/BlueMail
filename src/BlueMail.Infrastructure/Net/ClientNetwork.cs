using System.Net;
using System.Net.Sockets;

namespace BlueMail.Infrastructure.Net;

/// <summary>
/// The unit a client is counted by for connection and guess limits: an IPv4 address, or the /64 an IPv6 address is in. One
/// subscriber usually holds a whole /64 (RFC 6177) and can take a new address for every connection, so counting full IPv6
/// addresses limits nothing (BUG-178).
/// </summary>
public static class ClientNetwork
{
    public static IPAddress Of(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            return ip.MapToIPv4();
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return ip;
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes);
    }
}
