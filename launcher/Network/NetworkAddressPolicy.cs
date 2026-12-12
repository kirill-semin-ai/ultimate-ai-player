using System.Net;
using System.Net.Sockets;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal sealed class NetworkAddressPolicy(Func<IPAddress, bool>? allowedAddress = null)
{
    public static Uri Parse(string source)
    {
        if (source.Length > 16_384 || source.Contains('\\') || source.Any(char.IsControl) ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Port is < 1 or > 65535)
            throw new ResolveException(ResolveError.InvalidInput, "Введите корректную ссылку HTTP или HTTPS без встроенных данных входа.");
        return uri;
    }

    public async Task<IPAddress[]> GetPublicAddressesAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.IdnHost.TrimEnd('.');
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            (!host.Contains('.') && !IPAddress.TryParse(host, out _)))
            throw UnsafeAddress();

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException)
        {
            throw new ResolveException(ResolveError.Network, "Не удалось определить адрес видеосервера.");
        }

        if (addresses.Length == 0)
            throw new ResolveException(ResolveError.Network, "Не удалось определить адрес видеосервера.");
        if (addresses.Any(address => !(allowedAddress ?? IsPublic)(address)))
            throw UnsafeAddress();
        return addresses;
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return bytes[0] switch
            {
                0 or 10 or 127 or >= 224 => false,
                100 => bytes[1] is < 64 or > 127,
                169 => bytes[1] != 254,
                172 => bytes[1] is < 16 or > 31,
                192 => bytes[1] switch
                {
                    0 => bytes[2] is not (0 or 2),
                    88 => bytes[2] != 99,
                    168 => false,
                    _ => true
                },
                198 => bytes[1] is not (18 or 19) && (bytes[1] != 51 || bytes[2] != 100),
                203 => bytes[1] != 0 || bytes[2] != 113,
                _ => true
            };

        // Public IPv6 global unicast with special-use and tunneling ranges excluded.
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
               address.ScopeId == 0 && (bytes[0] & 0xe0) == 0x20 &&
               !(bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] < 2 || (bytes[2] == 0x0d && bytes[3] == 0xb8))) &&
               !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
               !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }

    private static ResolveException UnsafeAddress() =>
        new(ResolveError.UnsafeAddress, "Локальные и зарезервированные сетевые адреса запрещены.");
}
