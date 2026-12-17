namespace UltimateAiPlayer.Core;

public sealed record RecoveryAttempt(int Number, TimeSpan Delay, ResolveException Failure);

public sealed class RecoveryBudget
{
    private readonly Lock gate = new();
    private int attempts;
    internal int ReserveAttempt()
    {
        lock (gate)
            return attempts < RecoveryEngine.MaximumRetries ? ++attempts : 0;
    }
}

// Playlist discovery, player restarts and stream refreshes draw from one budget per source.
// Retrying the inner HTTP handler would miss yt-dlp and mpv.
public sealed class RecoveryEngine(Action<RecoveryAttempt>? notify = null, Action? renewConnection = null,
    RecoveryBudget? budget = null)
{
    public const int MaximumRetries = 2;
    private readonly RecoveryBudget operationBudget = budget ?? new();

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await operation(cancellationToken).ConfigureAwait(false); }
            catch (ResolveException failure)
            {
                if (!await TryRecoverAsync(failure, cancellationToken).ConfigureAwait(false))
                    throw;
            }
        }
    }

    public async Task<bool> TryRecoverAsync(ResolveException failure, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsTransient(failure.Reason))
            return false;

        var remaining = failure.RetryAtUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.FromSeconds(5))
            return false; // Keep the deadline visible, without leaving the UI waiting for a long quota reset.
        var number = operationBudget.ReserveAttempt();
        if (number == 0)
            return false;
        var floorMs = failure.Reason == ResolveError.RateLimited ? 1350 : 400;
        var delay = TimeSpan.FromMilliseconds(floorMs * (1 << (number - 1)) + Random.Shared.Next(50, 251));
        if (remaining is { } wait && wait > delay)
            delay = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
        notify?.Invoke(new(number, delay, failure));
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        renewConnection?.Invoke();
        return true;
    }

    public static bool IsTransient(ResolveError reason) => reason is
        ResolveError.Network or ResolveError.Timeout or ResolveError.RateLimited or ResolveError.DnsTemporary or
        ResolveError.DnsTimeout or ResolveError.NetworkChanged or ResolveError.Offline or ResolveError.ServerUnreachable or
        ResolveError.Ipv4Unavailable or ResolveError.Ipv6Unavailable or ResolveError.SystemProxy or ResolveError.HttpServer or
        ResolveError.StreamInterrupted;

    public static PlaybackFailure ToFailure(ResolveException error, string stage = "source.resolution")
    {
        var reason = error.Reason;
        var action = reason switch
        {
            ResolveError.DnsNotFound or ResolveError.HttpNotFound => "Проверьте адрес или выберите другую ссылку.",
            ResolveError.Offline => "Подключитесь к сети и нажмите «Смотреть» ещё раз.",
            ResolveError.DnsTemporary or ResolveError.DnsTimeout or ResolveError.NetworkChanged or ResolveError.Timeout =>
                "Проверьте подключение и повторите запуск после восстановления сети.",
            ResolveError.SystemProxy or ResolveError.ManualProxy => "Проверьте режим и адрес прокси в настройках приложения.",
            ResolveError.ServerUnreachable or ResolveError.Ipv4Unavailable or ResolveError.Ipv6Unavailable or
                ResolveError.HttpServer or ResolveError.StreamInterrupted =>
                "Повторите позже или выберите другой источник.",
            ResolveError.RateLimited => "Дождитесь окончания указанной паузы и повторите просмотр.",
            ResolveError.Tls => "Проверьте дату и время на компьютере и доступность сайта через браузер.",
            ResolveError.AccessDenied =>
                "Продолжите просмотр на исходной странице в Brave. Если сайт даёт отдельную открытую видеоссылку, можно открыть её в плеере.",
            ResolveError.Unsupported or ResolveError.NoFormats =>
                "Запустите видео в Brave и проверьте список источников в расширении. Если открытый источник не найден, продолжите в браузере.",
            ResolveError.UnsafeAddress or ResolveError.InvalidInput => "Выберите локальный видеофайл или публичную ссылку HTTP/HTTPS.",
            ResolveError.MissingDependency => "Нажмите «Диагностика и восстановление», чтобы проверить и восстановить компоненты.",
            _ => "Запустите диагностику в приложении и повторите воспроизведение."
        };
        return new PlaybackFailure($"RESOLVE_{reason.ToString().ToUpperInvariant()}", stage,
            nameof(ResolveException), error.Message, action);
    }
}
