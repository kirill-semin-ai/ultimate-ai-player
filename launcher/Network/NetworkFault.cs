using System.Net.Sockets;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal static class NetworkFault
{
    internal static ResolveException Error(ResolveError reason) => new(reason, reason switch
    {
        ResolveError.DnsNotFound => "Системный DNS не нашёл адрес видеосервера. Проверьте ссылку и подключение к вашей сети или VPN.",
        ResolveError.DnsTemporary => "Системный DNS временно не может ответить на запрос видеосервера.",
        ResolveError.DnsTimeout => "Системный DNS не ответил вовремя. Проверьте подключение к сети или VPN.",
        ResolveError.Offline => "Windows не обнаружила активного сетевого подключения.",
        ResolveError.ServerUnreachable => "Не удалось установить или сохранить соединение с этим видеосервером.",
        ResolveError.Ipv4Unavailable => "Нет доступного пути IPv4 до видеосервера.",
        ResolveError.Ipv6Unavailable => "Нет доступного пути IPv6 до видеосервера.",
        ResolveError.SystemProxy => "Системный прокси недоступен или отклонил соединение с проверенным адресом видеосервера.",
        ResolveError.ManualProxy => "Указанный в приложении прокси недоступен или отклонил соединение с проверенным адресом видеосервера.",
        ResolveError.Tls => "Не удалось установить защищённое TLS-соединение с видеосервером. Проверьте системное время и доверие к сертификату.",
        ResolveError.NetworkChanged => "Сетевое подключение изменилось во время открытия видеосервера.",
        ResolveError.Timeout => "Видеосервер не ответил вовремя.",
        _ => "Не удалось выполнить внутреннюю операцию сетевого соединения."
    });

    internal static ResolveException Http(HttpRequestException error)
    {
        for (Exception? inner = error; inner is not null; inner = inner.InnerException)
            if (inner is ResolveException known) return known;
        return Error(error.HttpRequestError switch
        {
            HttpRequestError.SecureConnectionError => ResolveError.Tls,
            HttpRequestError.NameResolutionError => ResolveError.DnsTemporary,
            HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded => ResolveError.ServerUnreachable,
            _ => ResolveError.ApplicationFault
        });
    }

    internal static ResolveError Connect(SocketException ex, AddressFamily family) => ex.SocketErrorCode switch
    {
        SocketError.AddressFamilyNotSupported or SocketError.ProtocolFamilyNotSupported or
        SocketError.AddressNotAvailable or SocketError.NetworkUnreachable => family == AddressFamily.InterNetworkV6 ?
            ResolveError.Ipv6Unavailable : ResolveError.Ipv4Unavailable,
        SocketError.TimedOut => ResolveError.Timeout,
        _ => ResolveError.ServerUnreachable
    };
}
