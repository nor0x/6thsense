using System.Net;
using System.Net.Sockets;

namespace SixthSense.Gateway;

/// <summary>The HTTP handler gateway connections use (replaced in tests).</summary>
public sealed class GatewayHttp(Func<bool, HttpMessageHandler>? factory = null)
{
    public HttpMessageHandler CreateHandler(bool allowPrivateNetworks) =>
        factory?.Invoke(allowPrivateNetworks) ?? GatewayNetwork.CreateHandler(allowPrivateNetworks);
}

/// <summary>
/// Keeps a hosted server from being used to reach its own network: unless private networks are allowed, connections only go
/// to public addresses. Checked when connecting (after DNS, for every redirect too), so a name can't resolve its way around it.
/// </summary>
public static class GatewayNetwork
{
    public static HttpMessageHandler CreateHandler(bool allowPrivateNetworks) => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(20),
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
            if (!allowPrivateNetworks) addresses = addresses.Where(IsPublic).ToArray();
            if (addresses.Length == 0)
                throw new HttpRequestException($"{host} is on a private network, which this server doesn't connect to.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>False for loopback, private, link-local, carrier-grade NAT, multicast, reserved and documentation ranges.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal || address.IsIPv6Teredo) return false;
            var b6 = address.GetAddressBytes();
            return !(b6[0] == 0x20 && b6[1] == 0x01 && b6[2] == 0x0d && b6[3] == 0xb8); // 2001:db8::/32 documentation
        }
        var b = address.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 => false,
            100 when b[1] is >= 64 and <= 127 => false,       // 100.64/10 carrier-grade NAT
            169 when b[1] == 254 => false,                    // link-local, cloud metadata
            172 when b[1] is >= 16 and <= 31 => false,
            192 when b[1] == 168 => false,
            192 when b[1] == 0 && b[2] is 0 or 2 => false,    // 192.0.0/24, 192.0.2/24
            198 when b[1] is 18 or 19 => false,               // benchmarking
            198 when b[1] == 51 && b[2] == 100 => false,
            203 when b[1] == 0 && b[2] == 113 => false,
            >= 224 => false,                                  // multicast, reserved, broadcast
            _ => true,
        };
    }
}
