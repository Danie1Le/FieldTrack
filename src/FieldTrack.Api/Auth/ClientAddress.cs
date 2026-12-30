using System.Net;
using System.Net.Sockets;

namespace FieldTrack.Api.Auth;

/// <summary>Which client a request comes from, for the rate limits that count per address.</summary>
internal static class ClientAddress
{
    /// <summary>
    /// The client an address belongs to: an IPv4 address (an IPv4-mapped IPv6 one in its IPv4 form), or the /64 of an IPv6 address,
    /// since one IPv6 host usually holds a whole /64 and can change its address within it.
    /// </summary>
    public static string Of(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address?.ToString() ?? string.Empty;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        var prefix = address.GetAddressBytes()[..8];
        return $"{new IPAddress([.. prefix, 0, 0, 0, 0, 0, 0, 0, 0])}/64";
    }
}
