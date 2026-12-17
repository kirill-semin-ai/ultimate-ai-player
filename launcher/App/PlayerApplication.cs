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

    public Task<PlaylistInfo?> InspectPlaylistAsync(string source, PlayerSettings settings, CancellationToken cancellationToken,
        RecoveryBudget? budget = null) => IsHttpSource(source.Trim())
            ? Task.Run(() => new RecoveryEngine(budget: budget).ExecuteAsync(
                token => playlists.InspectAsync(source, Options(settings), token), cancellationToken), cancellationToken)
            : Task.FromResult<PlaylistInfo?>(null);

    public async Task<PlaybackCompletion> PlayAsync(PlaybackRequest request, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken, PlaybackController? controller = null, RecoveryBudget? budget = null,
        Func<IReadOnlyList<MediaSourceChoice>, CancellationToken, Task<MediaSourceChoice>>? chooseSource = null,
        Func<AdaptiveMediaCatalog, CancellationToken, Task<AdaptiveSelection>>? chooseAdaptive = null)
    {
        // Tool discovery and native player setup perform synchronous filesystem checks.
        // Keep them off the window dispatcher; IProgress marshals updates to its owner.
        try { return await Task.Run(() => PlayCoreAsync(request, progress, cancellationToken, controller, budget, chooseSource, chooseAdaptive),
            cancellationToken).ConfigureAwait(false); }
        catch (ResolveException ex)
        {
            throw new PlaybackFailureException(RecoveryEngine.ToFailure(ex));
        }
    }

    private async Task<PlaybackCompletion> PlayCoreAsync(PlaybackRequest request, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken, PlaybackController? controller, RecoveryBudget? budget,
        Func<IReadOnlyList<MediaSourceChoice>, CancellationToken, Task<MediaSourceChoice>>? chooseSource,
        Func<AdaptiveMediaCatalog, CancellationToken, Task<AdaptiveSelection>>? chooseAdaptive)
    {
        var requestOptions = Options(request.Settings);
        var source = request.Source.Trim();
        var position = request.ResumeSeconds;
        string? title = null;
        string? recoveryNote = null;
        MediaSourceChoice? selectedSource = null;
        string? selectedManifest = null;
        string? manifestQualityOverride = null;
        AdaptiveSelection adaptiveSelection = new();
        var initialResolution = true;
        using var route = new PlaybackNetworkRoute(source, request.Settings.Quality, requestOptions, resolver, startProxy);
        var recovery = new RecoveryEngine(attempt =>
        {
            var detail = attempt.Failure.RetryAtUtc.HasValue ? $" · {attempt.Failure.Message}" : recoveryNote;
            progress.Report(new PlaybackUpdate($"Восстановление соединения · попытка {attempt.Number} из {RecoveryEngine.MaximumRetries}{detail}",
                title, PositionSeconds: position));
        }, route.ResetTransport, budget);
        async Task<ResolvedMedia> ResolveCurrent()
        {
            var result = await recovery.ExecuteAsync(token =>
            {
                progress.Report(new PlaybackUpdate(IsHttpSource(source) ? "Проверяем видеосервер" : "Проверяем видеофайл",
                    title, PositionSeconds: position));
                return route.ResolveAsync(token);
            }, cancellationToken);
            title = DisplayTitle(result.Title);
            var offerChoices = initialResolution;
            initialResolution = false;
            if (offerChoices && chooseSource is not null && result.SourceChoices.Count > 1)
            {
                var choice = await chooseSource(result.SourceChoices, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                selectedSource = result.SourceChoices.FirstOrDefault(item => ReferenceEquals(item, choice));
                if (selectedSource is null)
                    throw MissingSelectedSource();
                // Saved positions on a page do not identify its individual video elements.
                position = 0;
            }
            var candidates = result.Candidates;
            if (selectedSource is not null)
                candidates = (MatchSource(selectedSource, result.SourceChoices) ?? throw MissingSelectedSource()).Candidates;
            if (offerChoices && chooseAdaptive is not null &&
                candidates.FirstOrDefault(PlayerSession.CompatibleAudioHeaders) is { Adaptive: { } catalog } adaptive &&
                (catalog.Video.Count > 1 || catalog.Video.Any(video => video.Audio.Count > 1)))
            {
                adaptiveSelection = await chooseAdaptive(catalog, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!adaptiveSelection.KeepQualityPreference)
                    manifestQualityOverride = adaptive.Video;
                if (adaptiveSelection is not { VideoId: null, AudioId: null })
                    selectedManifest = adaptive.Video;
            }
            if (selectedManifest is not null)
            {
                var match = candidates.FirstOrDefault(candidate => candidate.Video == selectedManifest && candidate.Adaptive is not null);
                if (match is null || !HasAdaptiveSelection(match.Adaptive!, adaptiveSelection))
                    throw new ResolveException(ResolveError.NoFormats, "Выбранное качество или аудиодорожка исчезли. Повторите выбор потока.");
                candidates = [match];
            }
            return result with { Title = title, Candidates = candidates };
        }

        progress.Report(new PlaybackUpdate(IsHttpSource(source) ? "Проверяем подключение" : "Анализ источника"));
        var resolved = await ResolveCurrent();
        progress.Report(new PlaybackUpdate("Проверяем компоненты", resolved.Title));
        using var session = new PlayerSession(request.Settings, playbackTest);
        await session.PrepareAsync(dependencies.FindExecutable("pwsh", requestOptions.PlayerRoot), cancellationToken);
        var remaining = 4;
        var refreshed = false;
        var triedOriginal = false;
        PlaybackFailure? lastFailure = null;
        ResolveException? absentVariant = null;

        while (remaining > 0)
        {
            var needsRefresh = false;
            ResolveException? interruption = null;
            recoveryNote = null;
            var proxy = route.Proxy;
            var attempts = new Queue<(MediaCandidate Candidate, AdaptiveSelection Selection)>();
            var excludedByQualityLimit = false;
            foreach (var candidate in resolved.Candidates.Where(PlayerSession.CompatibleAudioHeaders))
            {
                var selections = candidate.Adaptive is { } catalog
                    ? AdaptiveStartupSelections(catalog, adaptiveSelection,
                        candidate.Video == manifestQualityOverride ? VideoQuality.Auto : request.Settings.Quality)
                    : [new AdaptiveSelection()];
                excludedByQualityLimit |= selections.Count == 0;
                foreach (var selection in selections)
                    attempts.Enqueue((candidate, selection));
            }
            if (attempts.Count == 0 && excludedByQualityLimit)
                throw new ResolveException(ResolveError.NoFormats,
                    "В DASH больше нет потока в пределах выбранного качества. Откройте «Качество и звук…» и выберите вариант.");
            while (attempts.TryDequeue(out var attempt))
            {
                var (candidate, startupSelection) = attempt;
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining == 0 || (remaining == 1 && needsRefresh && !refreshed))
                    break;
                if (candidate.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(15))
                {
                    needsRefresh = true;
                    continue;
                }

                proxy?.BeginNetworkAttempt();
                if (proxy is not null)
                {
                    interruption = new[] {
                        proxy.LastRetryAt is { } until ? GuardedMediaProxy.RateLimitError(until) : null,
                        proxy.GetPendingFailure(source), proxy.GetPendingFailure(candidate.Video),
                        candidate.Audio is null ? null : proxy.GetPendingFailure(candidate.Audio)
                    }.OfType<ResolveException>().MaxBy(failure => failure.RetryAtUtc);
                    if (interruption is not null)
                        break;
                }
                remaining--;
                var playable = candidate;
                var playbackSettings = request.Settings;
                if (candidate.Adaptive is not null && proxy is not null)
                {
                    try { playable = await proxy.PrepareAdaptiveAsync(candidate, startupSelection, cancellationToken); }
                    catch (ResolveException error)
                    {
                        if (CanTryAnotherVariant(error))
                        {
                            absentVariant ??= error;
                            continue;
                        }
                        interruption = error;
                        break;
                    }
                    if (candidate.Video == manifestQualityOverride)
                        playbackSettings = playbackSettings with { Quality = VideoQuality.Auto };
                }
                progress.Report(new PlaybackUpdate("Подключение к видеопотоку", resolved.Title,
                    playable.Height is > 0 ? $"{playable.Height}p" : "определяется плеером", Tracks: []));
                var nativeStatus = 0;
                void OnHttpFailure(int status)
                {
                    Interlocked.Exchange(ref nativeStatus, status);
                    if (status == 429)
                        proxy!.NoteNativeRateLimit();
                }
                var startPosition = position;
                var result = await session.RunAsync(resolved, playable, proxy?.ProxyUrl,
                    playbackSettings, position, progress, cancellationToken, controller,
                    proxy is null ? null : OnHttpFailure, proxy is null ? null : proxy.PrefetchDeferredSubtitleAsync);
                cancellationToken.ThrowIfCancellationRequested();
                position = result.Position;
                var published = candidate.Adaptive?.Kind == AdaptiveManifestKind.Mse;
                if (published && PublishedInterruption(proxy!, result) is { } publisherFailure)
                {
                    position = result.LastObservedPosition ?? position;
                    interruption = publisherFailure;
                    break;
                }
                if (!result.Failed)
                {
                    if (published && result.EndKind == PlaybackEndKind.NaturalEnd)
                        progress.Report(new PlaybackUpdate("Просмотр завершён", resolved.Title,
                            PositionSeconds: position, Started: true, DurationSeconds: result.Duration));
                    return new PlaybackCompletion(result.EndKind, position, result.Duration);
                }
                lastFailure = result.Failure;
                var startupFailure = !result.CanRecover && position <= startPosition + 0.5 &&
                    lastFailure?.Code is "MPV_MEDIA_ERROR" or "MPV_MEDIA_TIMEOUT";

                if (lastFailure?.Code is "MPV_EXIT_ABNORMAL" ||
                    lastFailure?.Code == "IPC_INTERRUPTED" && !result.TryOriginal)
                    throw new PlaybackFailureException(lastFailure);
                if (proxy is not null && !result.TryOriginal)
                {
                    interruption = TransportFailure(proxy, result, Volatile.Read(ref nativeStatus));
                    // An expired CDN credential may produce 403/404. A fresh signed link
                    // from the same public page is the only appropriate repair.
                    if (candidate.ExpiresAt.HasValue && !refreshed &&
                        interruption?.Reason is ResolveError.AccessDenied or ResolveError.HttpNotFound)
                    {
                        interruption = null;
                        needsRefresh = true;
                        break;
                    }
                    if (interruption is not null)
                    {
                        if (startupFailure && CanTryAnotherVariant(interruption))
                        {
                            absentVariant ??= interruption;
                            interruption = null;
                            continue;
                        }
                        if (result.CanRecover && !result.Seekable)
                        {
                            position = 0;
                            recoveryNote = result.Duration.HasValue ? " · с начала доступного потока" : " · с текущего момента эфира";
                        }
                        break;
                    }
                }
                if (result.TryOriginal)
                {
                    if (!triedOriginal)
                    {
                        triedOriginal = true;
                        var fallback = await session.RunOriginalFallbackAsync(resolved, playable, proxy?.ProxyUrl,
                            playbackSettings, result, progress, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (published && PublishedInterruption(proxy!, fallback) is { } fallbackPublisherFailure)
                        {
                            position = fallback.LastObservedPosition ?? fallback.Position;
                            interruption = fallbackPublisherFailure;
                            break;
                        }
                        if (!fallback.Failed)
                        {
                            if (published && fallback.EndKind == PlaybackEndKind.NaturalEnd)
                                progress.Report(new PlaybackUpdate("Просмотр завершён", resolved.Title,
                                    PositionSeconds: fallback.Position, Started: true, DurationSeconds: fallback.Duration));
                            return new PlaybackCompletion(fallback.EndKind, fallback.Position, fallback.Duration);
                        }
                        lastFailure = fallback.Failure ?? lastFailure;
                    }
                    if (lastFailure is not null)
                        throw new PlaybackFailureException(lastFailure);
                }
                if (!resolved.IsLocal && candidate.ExpiresAt.HasValue)
                    needsRefresh = true;
                // Automatic alternatives share the same raster. Try another
                // encoding only when the initial media never began playing.
                if (!startupFailure)
                    while (attempts.TryPeek(out var next) && ReferenceEquals(candidate, next.Candidate))
                        attempts.Dequeue();

                // The queue contains variants of the selected video only. A 404/410
                // can mark a withdrawn encoding; access denials and quotas remain terminal.
                bool CanTryAnotherVariant(ResolveException error) => error.Reason == ResolveError.HttpNotFound &&
                    remaining > 0 && attempts.Count > 0;
            }

            if (interruption is not null)
            {
                if (!await recovery.TryRecoverAsync(interruption, cancellationToken))
                    throw new PlaybackFailureException(RecoveryEngine.ToFailure(interruption, "media.recovery"));
                resolved = await ResolveCurrent();
                progress.Report(new PlaybackUpdate("Повторяем воспроизведение", resolved.Title, PositionSeconds: position));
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
            resolved = await ResolveCurrent();
        }

        if (lastFailure is null && absentVariant is not null)
            throw new PlaybackFailureException(RecoveryEngine.ToFailure(absentVariant, "media.selection"));
        throw new PlaybackFailureException(lastFailure ?? new PlaybackFailure("MPV_NO_FORMATS", "media.selection", "NoPlayableFormat",
            "После анализа не осталось доступных совместимых вариантов.", "Проверьте доступность видео на исходной странице."));
    }

    internal static bool HasAdaptiveSelection(AdaptiveMediaCatalog catalog, AdaptiveSelection selection) =>
        (selection.VideoId is null && selection.AudioId is null) ||
        catalog.Video.Any(video => (selection.VideoId is null || video.Id == selection.VideoId) &&
            (selection.AudioId is null || video.Audio.Any(audio => audio.Id == selection.AudioId)));

    internal static IReadOnlyList<AdaptiveSelection> AdaptiveStartupSelections(AdaptiveMediaCatalog catalog, AdaptiveSelection selection,
        VideoQuality quality)
    {
        if (!catalog.RequiresSingleVideoStartup || selection.VideoId is not null)
            return [selection];
        // FFmpeg opens every SegmentBase index before the first picture. Start
        // one representation at a time, retaining alternative encodings of
        // the best eligible raster if the first one is unavailable.
        var eligible = catalog.Video.Where(video => video is { Width: > 0, Height: > 0 } &&
                (selection.AudioId is null || video.Audio.Any(audio => audio.Id == selection.AudioId)))
            .Select(video => (Video: video, Tier: VideoQualityPolicy.ResolutionTier(video.Width, video.Height)))
            .Where(option => quality == VideoQuality.Auto || option.Tier <= (int)quality)
            .OrderByDescending(option => option.Tier)
            .ThenByDescending(option => (long)option.Video.Width!.Value * option.Video.Height!.Value)
            .ThenByDescending(option => option.Video.Bandwidth)
            .Select(option => option.Video).ToArray();
        if (eligible.Length == 0)
            return quality == VideoQuality.Auto ? [selection] : [];
        var best = eligible[0];
        return eligible.Where(video => video.Width == best.Width && video.Height == best.Height &&
                video.VideoRange == best.VideoRange && (selection.AudioId is not null || video.Audio.SequenceEqual(best.Audio)))
            .Select(video => selection with { VideoId = video.Id }).ToArray();
    }

    internal static MediaSourceChoice? MatchSource(MediaSourceChoice original, IReadOnlyList<MediaSourceChoice> choices)
    {
        var urls = original.Candidates.Select(candidate => candidate.Video).ToHashSet(StringComparer.Ordinal);
        return choices.FirstOrDefault(choice => choice.Document == original.Document && choice.Number == original.Number &&
            urls.SetEquals(choice.Candidates.Select(candidate => candidate.Video)));
    }

    private static ResolveException MissingSelectedSource() => new(ResolveError.NoFormats,
        "Выбранный видеоплеер на странице изменился. Запустите поиск снова и выберите источник.");

    private static ResolveException? PublishedInterruption(GuardedMediaProxy proxy, PlaybackResult result)
    {
        if (!result.Failed && result.EndKind != PlaybackEndKind.NaturalEnd)
            return null;
        return proxy.PublisherStreamFailure ?? (result.EndKind == PlaybackEndKind.NaturalEnd &&
            !proxy.ReachedPublisherEnd(result.LastObservedPosition ?? double.NaN)
                ? new ResolveException(ResolveError.StreamInterrupted, "Опубликованный поток завершился до подтверждённого конца видео.")
                : null);
    }

    private static ResolveException? TransportFailure(GuardedMediaProxy proxy, PlaybackResult result, int nativeStatus)
    {
        if (proxy.LastRetryAt is { } deadline)
            return GuardedMediaProxy.RateLimitError(deadline);
        // A failure of the local guard (e.g. an unsafe destination or broken proxy)
        // can itself generate a native HTTP status and is more specific than that status.
        var cause = proxy.LastNetworkFailure ??
            (nativeStatus != 0 ? UniversalLinkResolver.HttpError((HttpStatusCode)nativeStatus) : null);
        if (proxy.NetworkChangedSinceAttempt && (cause is null || RecoveryEngine.IsTransient(cause.Reason)))
            return new(ResolveError.NetworkChanged, "Во время просмотра изменилось сетевое подключение.");
        if (cause is not null)
            return cause.Reason == ResolveError.AccessDenied
                ? new ResolveException(cause.Reason, $"Чтение видеопотока или дорожки. {cause.Message}")
                : cause;
        return result.CanRecover
            ? new(ResolveError.StreamInterrupted, result.Failure?.Detail ?? "Передача видеопотока прервалась.")
            : null;
    }

    private static bool IsHttpSource(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public async Task<DiagnosticItem> CheckSourceAsync(string source, PlayerSettings settings, CancellationToken cancellationToken)
    {
        var options = Options(settings);
        using var route = new PlaybackNetworkRoute(source.Trim(), settings.Quality, options, resolver, startProxy);
        var recovery = new RecoveryEngine(renewConnection: route.ResetTransport);
        var resolved = await Task.Run(() => recovery.ExecuteAsync(route.ResolveAsync, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!resolved.Candidates.Any(PlayerSession.CompatibleAudioHeaders))
            throw new ResolveException(ResolveError.NoFormats, "Источник не предоставил совместимого видеопотока.");
        return new("Источник", "Адрес проверен. Получены совместимые варианты видеопотока.");
    }

    public async Task<IReadOnlyList<DiagnosticItem>> DiagnoseAsync(PlayerSettings settings,
        CancellationToken cancellationToken)
    {
        var checks = await Task.Run(() => dependencies.ProbeAsync(Options(settings), cancellationToken),
            cancellationToken).ConfigureAwait(false);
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
            uri.UserInfo.Length != 0 || !uri.IdnHost.Contains('.') || IPAddress.TryParse(uri.IdnHost, out _) ||
            IsPublishedMediaSourceUri(uri))
            return null;
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ? null : uri;
    }

    public static bool IsPublishedMediaSourceUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath.EndsWith(".uap-mse.json", StringComparison.OrdinalIgnoreCase);

    private static ResolverOptions Options(PlayerSettings settings) =>
        new(PlayerSession.PlayerRoot(settings.PlayerRoot), settings.Proxy);

    private static string DisplayTitle(string title) =>
        new string(title.Where(c => !char.IsControl(c)).Take(150).ToArray()).Trim();
}
