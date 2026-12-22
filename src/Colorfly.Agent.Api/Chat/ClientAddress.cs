using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Finds the address a request really comes from (BR-API-E03-13).</summary>
internal sealed class ClientAddress(IOptions<ChatApiOptions> options)
{
    private readonly IPNetwork[] trusted = [.. options.Value.TrustedProxies.Select(p => ParseNetwork(p)!.Value)];

    /// <summary>
    /// The address of the connection or, when that is a trusted proxy, the last address in <c>X-Forwarded-For</c> that
    /// is not one. Everything further left was written by the client and means nothing.
    /// </summary>
    public IPAddress Of(HttpContext http)
    {
        var address = Plain(http.Connection.RemoteIpAddress ?? IPAddress.None);
        if (!IsTrusted(address))
        {
            return address;
        }

        var hops = http.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries);
        for (var i = hops.Length - 1; i >= 0; i--)
        {
            if (!TryParse(hops[i], out var hop))
            {
                break;
            }

            address = hop;
            if (!IsTrusted(address))
            {
                break;
            }
        }

        return address;
    }

    /// <summary>Null when the text is neither a network nor a single address.</summary>
    public static IPNetwork? ParseNetwork(string? text)
    {
        if (IPNetwork.TryParse(text, out var network))
        {
            return network;
        }

        return IPAddress.TryParse(text, out var address) && Plain(address) is var plain
            ? new IPNetwork(plain, plain.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)
            : null;
    }

    private static bool TryParse(string text, out IPAddress address)
    {
        address = IPAddress.None;
        if (IPAddress.TryParse(text, out var parsed))
        {
            address = Plain(parsed);
            return true;
        }

        // Some proxies add the port.
        if (IPEndPoint.TryParse(text, out var endPoint))
        {
            address = Plain(endPoint.Address);
            return true;
        }

        return false;
    }

    // An IPv4 client of a dual-stack socket appears as ::ffff:a.b.c.d.
    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private bool IsTrusted(IPAddress address) => Array.Exists(trusted, network => network.Contains(address));
}
