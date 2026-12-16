using System.Net;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.App;

public sealed class PlayerApplication
{
    private readonly UniversalLinkResolver resolver;
    private readonly DependencyManager dependencies = new();
    private readonly PlaylistResolver playlists = new();
    private readonly Func<string?, GuardedMediaProxy> startProxy;
    private readonly PlaybackTestOptions? playbackTest;

    public PlayerApplication() : this(new UniversalLinkResolver(), GuardedMediaProxy.Start, null) { }

    internal PlayerApplication(UniversalLinkResolver resolver, Func<string?, GuardedMediaProxy> startProxy,
        PlaybackTestOptions? playbackTest)
    {
        this.resolver = resolver;
        this.startProxy = startProxy;
        this.playbackTest = playbackTest;
    }

    public Task<PlaylistInfo?> InspectPlaylistAsync(string source, PlayerSettings settings, CancellationToken cancellationToken) =>
        IsHttpSource(source.Trim()) ? playlists.InspectAsync(source, Options(settings), cancellationToken) :
            Task.FromResult<PlaylistInfo?>(null);

    public async Task<PlaybackCompletion> PlayAsync(PlaybackRequest request, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken, PlaybackController? controller = null)
    {
        try { return await PlayCoreAsync(request, progress, cancellationToken, controller); }
        catch (ResolveException ex)
        {
            throw new PlaybackFailureException(new PlaybackFailure($"RESOLVE_{ex.Reason.ToString().ToUpperInvariant()}",
                "source.resolution", nameof(ResolveException), ex.Message,
                "Проверьте источник, настройки сети и наличие компонентов на вкладке «Диагностика»."));
        }
    }

    private async Task<PlaybackCompletion> PlayCoreAsync(PlaybackRequest request, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken, PlaybackController? controller)
    {
        var requestOptions = Options(request.Settings);
        var source = request.Source.Trim();
        using var proxy = IsHttpSource(source) ? startProxy(requestOptions.Proxy) : null;
        Task<ResolvedMedia> ResolveCurrent() =>
            ResolveAsync(source, request.Settings.Quality, requestOptions, proxy, cancellationToken);

        progress.Report(new PlaybackUpdate("Анализ источника"));
        var resolved = await ResolveCurrent();
        resolved = resolved with { Title = DisplayTitle(resolved.Title) };
        using var session = new PlayerSession(request.Settings, playbackTest);
        progress.Report(new PlaybackUpdate("Подготовка сеанса", resolved.Title));
        await session.PrepareAsync(dependencies.FindExecutable("pwsh", requestOptions.PlayerRoot), cancellationToken);
        var position = request.ResumeSeconds;
        var remaining = 4;
        var refreshed = false;
        var triedOriginal = false;
        var recoveries = 0;
        PlaybackFailure? lastFailure = null;

        while (remaining > 0)
        {
            var needsRefresh = false;
            var interrupted = false;
            DateTimeOffset? serverDeadline = null;
            string? recoveryNote = null;
            foreach (var candidate in resolved.Candidates.Where(PlayerSession.CompatibleAudioHeaders))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining == 0 || (remaining == 1 && needsRefresh && !refreshed))
                    break;
                if (candidate.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(15))
                {
                    needsRefresh = true;
                    continue;
                }

                if (proxy is not null)
                    serverDeadline = new[] { proxy.LastRetryAt, proxy.GetRetryAt(source), proxy.GetRetryAt(candidate.Video),
                        candidate.Audio is null ? null : proxy.GetRetryAt(candidate.Audio) }.Max();
                if (serverDeadline.HasValue)
                {
                    interrupted = true;
                    break;
                }
                remaining--;
                progress.Report(new PlaybackUpdate("Подключение к видеопотоку", resolved.Title,
                    candidate.Height is > 0 ? $"{candidate.Height}p" : "определяется плеером", Tracks: []));
                var reportedLimit = 0;
                void OnHttpRateLimit()
                {
                    Interlocked.Exchange(ref reportedLimit, 1);
                    proxy!.NoteNativeRateLimit();
                }
                var result = await session.RunAsync(resolved, candidate, proxy?.ProxyUrl,
                    request.Settings, position, progress, cancellationToken, controller,
                    proxy is null ? null : OnHttpRateLimit);
                cancellationToken.ThrowIfCancellationRequested();
                position = result.Position;
                if (!result.Failed)
                    return new PlaybackCompletion(result.EndKind, position, result.Duration);
                lastFailure = result.Failure;

                if (lastFailure?.Code is "MPV_EXIT_ABNORMAL" ||
                    lastFailure?.Code == "IPC_INTERRUPTED" && !result.TryOriginal)
                    throw new PlaybackFailureException(lastFailure);
                serverDeadline = proxy?.LastRetryAt;
                var limited = serverDeadline.HasValue || Volatile.Read(ref reportedLimit) != 0;
                if ((result.CanRecover || limited) && !resolved.IsLocal)
                {
                    interrupted = true;
                    if (!result.Seekable && result.CanRecover)
                    {
                        position = 0;
                        recoveryNote = result.Duration.HasValue ? " · с начала доступного потока" : " · с текущего момента эфира";
                    }
                    break;
                }
                if (result.TryOriginal)
                {
                    if (!triedOriginal)
                    {
                        triedOriginal = true;
                        var fallback = await session.RunOriginalFallbackAsync(resolved, candidate, proxy?.ProxyUrl,
                            request.Settings, result, progress, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!fallback.Failed)
                            return new PlaybackCompletion(fallback.EndKind, fallback.Position, fallback.Duration);
                        lastFailure = fallback.Failure ?? lastFailure;
                    }
                    if (lastFailure is not null)
                        throw new PlaybackFailureException(lastFailure);
                }
                if (!resolved.IsLocal && candidate.ExpiresAt.HasValue)
                    needsRefresh = true;
            }

            if (interrupted)
            {
                ResolvedMedia? updated = null;
                while (recoveries < 2 && updated is null)
                {
                    recoveries++;
                    var delay = RecoveryDelay(recoveries);
                    var status = $"Восстановление соединения · попытка {recoveries} из 2{recoveryNote}";
                    if (serverDeadline is { } until && until > DateTimeOffset.UtcNow)
                    {
                        var wait = until - DateTimeOffset.UtcNow;
                        var error = GuardedMediaProxy.RateLimitError(until);
                        if (wait > TimeSpan.FromSeconds(5))
                            throw error;
                        if (wait > delay)
                            delay = wait;
                        status = error.Message;
                    }
                    progress.Report(new PlaybackUpdate(status, resolved.Title, PositionSeconds: position));
                    await Task.Delay(delay, cancellationToken);
                    try { updated = await ResolveCurrent(); }
                    catch (ResolveException ex) when (ex.Reason is ResolveError.Network or ResolveError.Timeout) { }
                }
                if (updated is null && proxy?.LastRetryAt is { } retryAt)
                    throw GuardedMediaProxy.RateLimitError(retryAt);
                if (updated is null)
                    throw new PlaybackFailureException(new PlaybackFailure("NETWORK_RECOVERY_EXHAUSTED", "media.recovery",
                        "MediaRecoveryLimit", "Продолжить интернет-воспроизведение после обрыва не удалось.",
                        "Проверьте подключение или откройте исходную страницу.",
                        Events: lastFailure?.Events));
                resolved = updated with { Title = DisplayTitle(updated.Title) };
                // A recovered page gets its own bounded format budget. Prior
                // startup failures must not consume recovery for a played video.
                remaining = 2;
                refreshed = true;
                continue;
            }

            if (resolved.IsLocal || refreshed || !needsRefresh || remaining == 0)
                break;
            refreshed = true;
            progress.Report(new PlaybackUpdate("Обновление ссылки на видеопоток", resolved.Title, PositionSeconds: position));
            var refreshedMedia = await ResolveCurrent();
            resolved = refreshedMedia with { Title = DisplayTitle(refreshedMedia.Title) };
        }

        throw new PlaybackFailureException(lastFailure ?? new PlaybackFailure("MPV_NO_FORMATS", "media.selection", "NoPlayableFormat",
            "После анализа не осталось доступных совместимых вариантов.", "Проверьте доступность видео на исходной странице."));
    }

    internal static TimeSpan RecoveryDelay(int attempt) => TimeSpan.FromSeconds(attempt <= 1 ? 1 : 3);

    private static bool IsHttpSource(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private Task<ResolvedMedia> ResolveAsync(string source, VideoQuality quality, ResolverOptions options,
        GuardedMediaProxy? proxy, CancellationToken cancellationToken) =>
        proxy is null ? resolver.ResolveAsync(source, quality, options, cancellationToken)
            : resolver.ResolveAsync(source, quality, options, proxy, cancellationToken);

    public async Task<IReadOnlyList<DiagnosticItem>> DiagnoseAsync(PlayerSettings settings,
        CancellationToken cancellationToken)
    {
        var checks = await dependencies.ProbeAsync(Options(settings), cancellationToken);
        return checks.Select(check => new DiagnosticItem(check.Name,
            string.Join(" · ", new[] { check.Version, check.Detail }.Where(value => !string.IsNullOrWhiteSpace(value)))))
            .ToArray();
    }

    public async Task UpdateYtDlpAsync(PlayerSettings settings, CancellationToken cancellationToken) =>
        _ = await dependencies.UpdateYtDlpAsync(Options(settings), cancellationToken);

    public Task RollbackYtDlpAsync(CancellationToken cancellationToken) =>
        Task.Run(() => dependencies.RollbackYtDlp(), cancellationToken);

    public static Uri? BrowserUri(string source)
    {
        var cleaned = source.Trim();
        if (cleaned.Length > 16_384 || cleaned.Contains('\\') || cleaned.Any(char.IsControl) ||
            !Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || !uri.IdnHost.Contains('.') || IPAddress.TryParse(uri.IdnHost, out _))
            return null;
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ? null : uri;
    }

    private static ResolverOptions Options(PlayerSettings settings) =>
        new(PlayerSession.PlayerRoot(settings.PlayerRoot), settings.Proxy);

    private static string DisplayTitle(string title) =>
        new string(title.Where(c => !char.IsControl(c)).Take(150).ToArray()).Trim();
}
