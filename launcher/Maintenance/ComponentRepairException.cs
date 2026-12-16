using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

public enum ComponentRepairReason
{
    Integrity, Archive, Timeout, Network, Proxy, Tls, Access, Busy, Storage, Conflict,
    UnsafePath, UntrustedSource, Server, RateLimited
}

public sealed class ComponentRepairException : IOException
{
    public ComponentRepairReason Reason { get; }
    public string Detail => Message;
    public string Recommendation { get; }
    public DateTimeOffset? RetryAtUtc { get; }

    internal ComponentRepairException(ComponentRepairReason reason, Exception cause)
        : base(Describe(reason).Detail, cause)
    {
        Reason = reason;
        RetryAtUtc = (cause as SetupFailure)?.RetryAtUtc;
        Recommendation = RetryAtUtc is { } until ? $"Повторите после {until.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC." :
            Describe(reason).Recommendation;
    }

    internal static ComponentRepairException Classify(Exception error)
    {
        var reason = error switch
        {
            SetupFailure failure => failure.Reason,
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or AuthenticationException => ComponentRepairReason.Tls,
            HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } or
                HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } => ComponentRepairReason.Proxy,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => ComponentRepairReason.RateLimited,
            HttpRequestException { StatusCode: not null } => ComponentRepairReason.Server,
            HttpRequestException or HttpIOException => ComponentRepairReason.Network,
            OperationCanceledException or TimeoutException => ComponentRepairReason.Timeout,
            UnauthorizedAccessException => ComponentRepairReason.Access,
            InvalidDataException => ComponentRepairReason.Archive,
            JsonException => ComponentRepairReason.Conflict,
            IOException when (error.HResult & 0xffff) is 32 or 33 => ComponentRepairReason.Busy,
            _ => ComponentRepairReason.Storage
        };
        return new ComponentRepairException(reason, error);
    }

    private static (string Detail, string Recommendation) Describe(ComponentRepairReason reason) => reason switch
    {
        ComponentRepairReason.Integrity => ("Контрольная сумма компонента не совпала с закреплённой SHA-256.", "Повторите загрузку компонента с официального сервера."),
        ComponentRepairReason.Archive => ("Не удалось распаковать проверенный архив компонента.", "Проверьте свободное место и повторите восстановление."),
        ComponentRepairReason.Timeout => ("Истекло время ожидания загрузки компонента.", "Проверьте подключение и повторите, чтобы продолжить загрузку."),
        ComponentRepairReason.Network => ("Соединение с официальным сервером компонентов прервано или недоступно.", "Проверьте интернет-соединение и повторите восстановление."),
        ComponentRepairReason.Proxy => ("Не удалось получить компонент через прокси.", "Проверьте адрес и доступность выбранного прокси."),
        ComponentRepairReason.Tls => ("Не удалось установить защищённое соединение с сервером компонентов.", "Проверьте системные дату и время, затем повторите загрузку."),
        ComponentRepairReason.Access => ("Нет доступа к файлам управляемого компонента.", "Проверьте доступ к папке своей установки."),
        ComponentRepairReason.Busy => ("Файлы компонентов заняты другим процессом.", "Закройте другие экземпляры плеера и установщика и повторите."),
        ComponentRepairReason.Conflict => ("Файлы изменились во время восстановления либо повреждён журнал операции.", "Закройте другие процессы установки и запустите восстановление ещё раз."),
        ComponentRepairReason.UnsafePath => ("Папка компонента содержит недопустимую ссылку или сетевой путь.", "Выберите локальную папку установки без символических ссылок."),
        ComponentRepairReason.UntrustedSource => ("Сервер предложил недоверенное перенаправление загрузки.", "Проверьте подключение к официальному серверу и повторите позже."),
        ComponentRepairReason.Server => ("Официальный сервер отклонил запрос компонента.", "Повторите попытку позже и проверьте доступность источника."),
        ComponentRepairReason.RateLimited => ("Официальный сервер временно ограничил число загрузок.", "Дождитесь снятия ограничения и повторите."),
        _ => ("Не удалось прочитать или сохранить файлы компонента.", "Проверьте свободное место и доступность диска.")
    };
}
