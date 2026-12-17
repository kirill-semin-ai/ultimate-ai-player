using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal sealed partial class PlayerSession
{
    private static readonly TimeSpan NetworkStallTimeout = TimeSpan.FromSeconds(20);
    private const string RemoteProtocols = "http,https,tcp,tls,httpproxy,crypto";
    private const string FixPlayer = "Проверьте версию mpv-AnimeJaNai и сведения диагностического отчёта.";
    private const string TrySource = "Откройте файл или исходную страницу вручную и проверьте доступ к видео.";

    public async Task<PlaybackResult> RunAsync(ResolvedMedia media, MediaCandidate candidate,
        string? proxy, PlayerSettings settings, double resume, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken, PlaybackController? controller = null, Action<int>? onHttpFailure = null,
        Func<string, CancellationToken, Task>? prefetchDeferred = null)
    {
        if (!media.IsLocal && proxy is null)
            throw FailureException("MEDIA_PROXY_REQUIRED", "network.guard", nameof(InvalidOperationException),
                "Защищённое подключение к видеопотоку недоступно.", "Проверьте параметры прокси.");
        cancellationToken.ThrowIfCancellationRequested();
        var name = OperatingSystem.IsWindows()
            ? "UltimateAIPlayer-" + Guid.NewGuid().ToString("N")
            : Path.Combine(sessionRoot, "mpv-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        using var process = new Process { StartInfo = StartInfo(name, media.IsLocal, proxy, settings.Quality) };
        var presentationRate = settings.MeasureOutputFps || adaptivePlayback is not null ? new PresentationRate(sessionRoot) : null;
        if (presentationRate is not null)
            process.StartInfo.ArgumentList.Add("--dump-stats=" + presentationRate.TracePath);
        var state = new RunState(resume, media.IsLocal);
        var stage = "process.start";
        MpvIpc? peer = null;
        PlaybackResult Failed(string code, string type, string detail, string recommendation,
            string? command = null, bool infrastructure = true) =>
            new(true, state.Position, Failure(code, stage, type, detail, recommendation,
                ExitedWith(process), command), infrastructure);
        try
        {
            await StartPlayerAsync(process, cancellationToken);
            Trace("process.started");
            stage = "ipc.connect";
            await using var ipc = await ConnectPlayerAsync(process, name, cancellationToken);
            peer = ipc;
            Trace("ipc.connected");
            test?.Connected?.Invoke(ipc);

            stage = "session.guard";
            await ApplyGuardAsync(ipc, media.IsLocal, proxy, cancellationToken);
            Trace("guard.applied");

            stage = "lua.startup";
            await ipc.SendAsync(cancellationToken, "load-script", Path.Combine(data, "ultimate_ai_session.lua"));
            await WaitUntilReadyAsync(ipc, cancellationToken);
            Trace("lua.ready");
            var hasAnime = (await ipc.PropertyAsync("user-data/ultimate-ai/anime-available", cancellationToken)).ValueKind == JsonValueKind.True;
            var warning = preparationWarning;
            if (mode == PlaybackMode.Anime && !hasAnime)
                warning = Failure("AI_PROFILE_UNAVAILABLE", "anime.preparation", "PlayerProfileUnavailable",
                    "Профиль аниме установленного плеера недоступен в этом сеансе.", "Проверьте активный пользовательский слот в mpv-AnimeJaNai.");
            if (warning is not null)
                progress.Report(new PlaybackUpdate("Доступно воспроизведение в Original", media.Title, Notice: warning));

            stage = "media.load";
            if (!media.IsLocal)
            {
                ipc.OnHttpFailure = onHttpFailure;
                if (onHttpFailure is not null)
                    await ipc.SendAsync(cancellationToken, "request_log_messages", "warn");
                await ipc.SendAsync(cancellationToken, "set_property", "http-header-fields", SafeHeaders(candidate));
            }
            if (candidate.Audio is not null)
                await ipc.SendAsync(cancellationToken, "set_property", "audio-files", new[] { candidate.Audio });

            if (resume > 0 && double.IsFinite(resume))
            {
                var options = new Dictionary<string, string> { ["start"] = resume.ToString("0.###", CultureInfo.InvariantCulture) };
                await ipc.SendAsync(cancellationToken, "loadfile", candidate.Video, "replace", -1, options);
            }
            else
            {
                await ipc.SendAsync(cancellationToken, "loadfile", candidate.Video, "replace");
            }
            Trace("media.load.accepted");
            stage = "media.playback";
            using var tracksLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                return await MonitorAsync(ipc, media, candidate, hasAnime, process, state, settings, progress,
                    controller, presentationRate, prefetchDeferred, tracksLifetime.Token);
            }
            finally
            {
                await tracksLifetime.CancelAsync();
                state.TrackConnection?.Dispose();
            }
        }
        catch (EarlyProcessExitException)
        {
            return Failed("MPV_EXIT_BEFORE_IPC", nameof(EarlyProcessExitException),
                "Процесс плеера завершился до подключения IPC.", FixPlayer);
        }
        catch (Win32Exception)
        {
            return Failed("MPV_START_FAILED", nameof(Win32Exception), "Windows не смогла запустить плеер.", FixPlayer);
        }
        catch (UnauthorizedAccessException)
        {
            return Failed("IPC_OWNER_OR_ACCESS", nameof(UnauthorizedAccessException),
                "Не удалось подтвердить владельца и процесс локального канала mpv.",
                "Запустите лаунчер и плеер в одной учётной записи Windows.");
        }
        catch (TimeoutException)
        {
            if (stage == "lua.startup")
                return Failed("LUA_READY_TIMEOUT", nameof(TimeoutException), "Сценарий защиты сеанса не сообщил о готовности.", FixPlayer, "load-script");
            return Failed("IPC_CONNECT_TIMEOUT", nameof(TimeoutException), "Плеер не открыл локальный канал управления вовремя.", FixPlayer);
        }
        catch (MpvLinkException ex) when (ex.TimedOut && state.PendingDashSeek && !state.UserPaused && ExitedWith(process) is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DashSeekFailure(state);
        }
        catch (Exception ex) when (ex is IOException or MpvCommandException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage is "media.load" or "media.playback")
            {
                var exit = await WaitForPlayerExitAsync(process, cancellationToken);
                if (exit is not null and not 0)
                    return state.Failed(Failure("MPV_EXIT_ABNORMAL", stage, "MpvProcessExit",
                        "Процесс плеера завершился с ошибкой.", FixPlayer, exit), canRecover: false);
                if (peer?.Closing == true || state.Loaded && exit == 0)
                    return state.Completed();
            }
            if (ex is MpvCommandException command)
                return Failed("IPC_COMMAND_REJECTED", nameof(MpvCommandException), "Плеер отклонил команду локального управления.",
                    FixPlayer, command.Command, infrastructure: !state.Loaded && command.Command != "loadfile");
            var link = ex as MpvLinkException;
            return Failed("IPC_INTERRUPTED", ex.GetType().Name, link?.TimedOut == true
                ? "Плеер не ответил на команду локального управления." : "Связь с плеером внезапно закрылась.",
                FixPlayer, link?.Command, infrastructure: !state.Loaded);
        }
        finally { await CloseAsync(process); }
    }

    private static async Task<MpvIpc> ConnectPlayerAsync(Process process, string address, CancellationToken cancellationToken)
    {
        using var untilExit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connecting = MpvIpc.ConnectAsync(address, process.Id, TimeSpan.FromSeconds(10), untilExit.Token);
        var exiting = process.WaitForExitAsync(untilExit.Token);
        try
        {
            if (await Task.WhenAny(connecting, exiting) == connecting)
                return await connecting;
            cancellationToken.ThrowIfCancellationRequested();
            await untilExit.CancelAsync();
            try { await using var abandoned = await connecting; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or TimeoutException) { }
            throw new EarlyProcessExitException();
        }
        finally
        {
            await untilExit.CancelAsync();
            try { await exiting; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<PlaybackResult> FinishQuitAsync(Process process, RunState state, CancellationToken cancellationToken)
    {
        var exit = await WaitForPlayerExitAsync(process, cancellationToken);
        return exit is null or 0 ? state.Completed() :
            state.Failed(Failure("MPV_EXIT_ABNORMAL", "media.playback", "MpvProcessExit",
                "Процесс плеера завершился с ошибкой.", FixPlayer, exit), canRecover: false);
    }

    private static async Task<int?> WaitForPlayerExitAsync(Process process, CancellationToken cancellationToken)
    {
        if (ExitedWith(process) is { } exit)
            return exit;
        // WinForms may close its IPC pipe before its main process reports exit.
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        grace.CancelAfter(TimeSpan.FromSeconds(4));
        try { await process.WaitForExitAsync(grace.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        return ExitedWith(process);
    }

    private async Task CloseAsync(Process process, string closedEvent = "process.closed")
    {
        await Task.Run(() => Stop(process), CancellationToken.None);
        if (ExitedWith(process).HasValue)
            Trace(closedEvent);
    }

    private static int? ExitedWith(Process process)
    {
        try { return process.HasExited ? process.ExitCode : null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    private ProcessStartInfo StartInfo(string? pipeName, bool isLocal, string? proxy, VideoQuality quality)
    {
        var fallbackExecutable = pipeName is null ? alternateExecutable : null;
        var info = new ProcessStartInfo(fallbackExecutable ?? executable) { UseShellExecute = false, WorkingDirectory = root };
        info.Environment["MPVNET_HOME"] = configDirectory;
        info.Environment["MPV_HOME"] = configDirectory;
        var args = info.ArgumentList;
        if (isMpvNet && fallbackExecutable is null)
        {
            args.Add("--process-instance=multi");
            args.Add("--auto-load-folder=no");
            args.Add("--recent-count=0");
        }
        foreach (var option in new[] {
            "--config-dir=" + configDirectory, "--idle=yes", "--force-window=no", "--log-file=",
            "--load-scripts=no", "--load-auto-profiles=no",
            "--input-conf=" + Path.Combine(configDirectory, "input.conf"), "--input-terminal=no",
            "--use-filedir-conf=no", "--load-unsafe-playlists=no", "--autocreate-playlist=no", "--ytdl=no", "--sub-auto=no",
            "--audio-file-auto=no", "--cookies=no", "--tls-verify=yes", "--network-timeout=15",
            "--resume-playback=no", "--save-position-on-quit=no"
        })
            args.Add(option);

        if (pipeName is not null)
        {
            info.Environment["ULTIMATE_AI_SESSION_CONFIG"] = sessionConfiguration ??
                throw new InvalidOperationException("Сеанс плеера ещё не подготовлен.");
            args.Add("--terminal=no");
            args.Add("--input-ipc-server=" + pipeName);
            args.Add("--scripts=");
            if (animeSlot is null)
                args.Add("--vf=");
            if (cinemaAvailable)
                args.Add("--hwdec=nvdec");
        }
        else
        {
            // Independent of the user's configuration and primary IPC/Lua guard.
            // The minimal fallback script controls all reads and can only play Original.
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            args.Add("--config=no");
            args.Add("--vf=");
            args.Add("--terminal=yes");
            args.Add("--msg-color=no");
            args.Add("--msg-level=all=no,original_fallback=info");
            args.Add("--script=" + Path.Combine(data, "original_fallback.lua"));
        }
        if (test?.Headless == true)
        {
            args.Add("--vo=null");
            args.Add("--ao=null");
            args.Add("--hwdec=no");
        }
        var protocols = isLocal ? "file" : RemoteProtocols;
        args.Add($"--demuxer-lavf-o=protocol_whitelist=%{protocols.Length}%{protocols}");
        if (!isLocal && proxy is not null)
        {
            foreach (var variable in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY" })
                info.Environment[variable] = proxy;
            foreach (var variable in new[] { "no_proxy", "NO_PROXY", "all_proxy", "ALL_PROXY" })
                info.Environment.Remove(variable);
            args.Add("--cache=yes");
            args.Add("--cache-on-disk=no");
            args.Add("--demuxer-seekable-cache=yes");
            args.Add("--demuxer-max-back-bytes=32MiB");
            args.Add("--http-proxy=" + proxy);
            args.Add("--hls-bitrate=" + HlsBitrate(quality));
        }
        return info;
    }

    private async Task ApplyGuardAsync(MpvIpc ipc, bool isLocal, string? proxy, CancellationToken cancellationToken)
    {
        // A listening mpv.net IPC server can precede frontend post-init options.
        // Load no media until the current session has these exact restrictions.
        foreach (var flag in new[] { "ytdl", "load-unsafe-playlists", "autocreate-playlist", "cookies", "use-filedir-conf",
                     "load-auto-profiles", "sub-auto", "audio-file-auto", "resume-playback", "save-position-on-quit" })
            await ipc.SendAsync(cancellationToken, "set_property", flag, "no");
        await ipc.SendAsync(cancellationToken, "set_property", "tls-verify", true);
        if (!isLocal)
            await ipc.SendAsync(cancellationToken, "set_property", "http-proxy", proxy);
        await ipc.SendAsync(cancellationToken, "set_property", "demuxer-lavf-o",
            new Dictionary<string, string> { ["protocol_whitelist"] = isLocal ? "file" : RemoteProtocols });
        if (test?.Headless == true)
            await ipc.SendAsync(cancellationToken, "set_property", "hwdec", "no");
    }

    private static string HlsBitrate(VideoQuality quality) => quality switch
    {
        VideoQuality.P480 => "1800000",
        VideoQuality.P720 => "4000000",
        VideoQuality.P1080 => "8000000",
        VideoQuality.P1440 => "15000000",
        VideoQuality.P2160 => "35000000",
        _ => "max"
    };

    private static async Task WaitUntilReadyAsync(MpvIpc ipc, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            if ((await ipc.PropertyAsync("user-data/ultimate-ai/ready", cancellationToken)).ValueKind == JsonValueKind.True)
                return;
            await Task.Delay(100, cancellationToken);
        }
        throw new TimeoutException();
    }

    private static string[] SafeHeaders(MediaCandidate candidate)
    {
        string[] allowed = ["User-Agent", "Referer", "Origin", "Accept", "Accept-Language"];
        return candidate.Headers.Where(entry => allowed.Contains(entry.Key, StringComparer.OrdinalIgnoreCase) &&
            entry.Value.Length <= 4096 && !entry.Value.Any(char.IsControl)).Select(entry => $"{entry.Key}: {entry.Value}").ToArray();
    }

    internal static bool CompatibleAudioHeaders(MediaCandidate candidate)
    {
        if (candidate.Audio is null || candidate.AudioHeaders is not { Count: > 0 } audioHeaders)
            return true;
        var videoHeaders = new Dictionary<string, string>(candidate.Headers, StringComparer.OrdinalIgnoreCase);
        return audioHeaders.All(item => videoHeaders.TryGetValue(item.Key, out var value) && value == item.Value);
    }

    private async Task<PlaybackResult> MonitorAsync(MpvIpc ipc, ResolvedMedia media, MediaCandidate candidate,
        bool hasAnime, Process process, RunState state, PlayerSettings settings, IProgress<PlaybackUpdate> progress,
        PlaybackController? controller, PresentationRate? presentationRate,
        Func<string, CancellationToken, Task>? prefetchDeferred, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var requested = ActiveProfile.Original;
        var requestedVariant = 0;
        (int Width, int Height) requestedInput = default;
        var aiDisabled = false;
        var externalAudioConfirmed = false;
        var trackSelection = new SemaphoreSlim(1);
        var deferred = candidate.DeferredSubtitles;
        var deferredLoads = new Dictionary<int, Task<int?>>();
        var selectionLock = new object();
        CancellationTokenSource? pendingSubtitle = null;

        async Task<bool> SelectDeferredAsync(int index, CancellationToken token)
        {
            if (index <= 0 || index > deferred.Count || prefetchDeferred is null)
                return false;
            if (!deferredLoads.TryGetValue(index, out var load) || load.IsCompletedSuccessfully && load.Result is null)
                deferredLoads[index] = load = PlaybackTracks.LoadDeferredAsync(ipc, deferred[index - 1],
                    prefetchDeferred, cancellationToken);
            var nativeId = await load.WaitAsync(token);
            return nativeId is not null &&
                await PlaybackTracks.SelectExistingAsync(ipc, PlaybackTrackKind.Subtitle, nativeId, token);
        }

        async Task<bool> SelectTrackAsync(PlaybackTrackKind kind, int? id, bool loadDeferred, CancellationToken token)
        {
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            if (kind == PlaybackTrackKind.Subtitle)
                lock (selectionLock)
                {
                    pendingSubtitle?.Cancel();
                    pendingSubtitle = active;
                }
            try
            {
                await trackSelection.WaitAsync(active.Token);
                try
                {
                    return loadDeferred && id is { } index
                        ? await SelectDeferredAsync(index, active.Token)
                        : await PlaybackTracks.SelectExistingAsync(ipc, kind, id, active.Token);
                }
                finally { trackSelection.Release(); }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            finally
            {
                lock (selectionLock)
                    if (ReferenceEquals(pendingSubtitle, active))
                        pendingSubtitle = null;
            }
        }
        async Task ApplyInitialPreferencesAsync()
        {
            using var preference = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (selectionLock)
                pendingSubtitle = preference;
            try
            {
                await ApplyDeferredTrackPreferencesAsync(ipc, settings, deferred, trackSelection,
                    SelectDeferredAsync, preference.Token);
            }
            finally
            {
                lock (selectionLock)
                    if (ReferenceEquals(pendingSubtitle, preference))
                        pendingSubtitle = null;
            }
        }
        Task ChangeTraceAsync(string path, CancellationToken token) => ipc.SendAsync(token, "set_property", "options/dump-stats", path);
        adaptivePlayback?.ResetWindow();
        var quality = candidate.Height is > 0 ? $"{candidate.Height}p" : "определяется плеером";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (ipc.Events.TryRead(out var message))
            {
                switch (MpvObservation.String(message, "event"))
                {
                    case "seek":
                        adaptivePlayback?.ResetWindow();
                        adaptiveCinema?.InvalidateObservation();
                        if (state.Loaded && candidate.Adaptive?.Kind == AdaptiveManifestKind.Dash)
                        {
                            state.PendingDashSeek = true;
                            state.Buffering = null;
                        }
                        break;
                    case "playback-restart":
                        state.PendingDashSeek = false;
                        break;
                    case "start-file":
                        adaptiveCinema?.InvalidateObservation();
                        Trace("media.start-file");
                        break;
                    case "shutdown":
                        Trace("ipc.shutdown");
                        return await FinishQuitAsync(process, state, cancellationToken);
                    case "end-file":
                        var reason = MpvObservation.String(message, "reason");
                        Trace(reason == "error" ? "media.end-file.error" : "media.end-file");
                        if (reason == "quit")
                            return await FinishQuitAsync(process, state, cancellationToken);
                        if (reason == "error")
                        {
                            var fileError = MpvObservation.String(message, "file_error");
                            var detail = fileError switch
                            {
                                "unrecognized file format" => "Плеер не распознал формат источника.",
                                "no audio or video data played" => "Источник не передал плееру аудио или видео.",
                                "not supported" => "Плеер не поддерживает этот поток.",
                                _ => "Плеер сообщил об ошибке открытия или декодирования видео."
                            };
                            var canRecover = !media.IsLocal && state.Loaded &&
                                fileError is null or "loading failed" or "something happened";
                            return state.Failed(Failure("MPV_MEDIA_ERROR", "media.playback", "MpvEndFileError",
                                detail, TrySource, ExitedWith(process)), canRecover);
                        }
                        if (reason == "stop" && (await ipc.PropertyAsync("user-data/ultimate-ai/guard-fatal", cancellationToken)).ValueKind == JsonValueKind.True)
                            return GuardFailure(state.Position);
                        if (reason == "eof" && state.Loaded)
                        {
                            if (!media.IsLocal && IsPrematureEnd(state.Position, state.Duration))
                                return state.Failed(Failure("MPV_REMOTE_EOF", "media.playback", "PrematureEndOfStream",
                                    "Интернет-поток завершился раньше известной длительности.", TrySource), canRecover: true);
                            // An unbounded live session gives no proof that a queued item finished.
                            if (!media.IsLocal && !state.Seekable && !state.Duration.HasValue &&
                                candidate.Adaptive?.Kind != AdaptiveManifestKind.Mse)
                                return state.Completed();
                            var completion = state.Completed(PlaybackEndKind.NaturalEnd);
                            if (candidate.Adaptive?.Kind != AdaptiveManifestKind.Mse)
                                progress.Report(new PlaybackUpdate("Просмотр завершён", media.Title, quality,
                                    PositionSeconds: completion.Position, Started: true, DurationSeconds: completion.Duration));
                            return completion;
                        }
                        if (state.Loaded)
                            return state.Completed();
                        break;
                    case "file-loaded":
                        state.Loaded = true;
                        Trace("media.file-loaded");
                        await AddSubtitlesAsync(ipc, candidate, settings.PreferredSubtitleLanguage, cancellationToken);
                        state.TrackConnection?.Dispose();
                        if (deferred.Count == 0)
                            await PlaybackTracks.ApplyPreferencesAsync(ipc, settings, cancellationToken);
                        else
                            _ = ApplyInitialPreferencesAsync();
                        state.TrackConnection = controller?.Attach(SelectTrackAsync);
                        break;
                }
            }

            if (ExitedWith(process) is { } exit)
            {
                if (exit == 0 && (state.Loaded || ipc.Closing))
                    return state.Completed();
                if (state.Loaded)
                    return state.Failed(Failure("MPV_EXIT_ABNORMAL", "media.playback", "MpvProcessExit",
                        "Процесс плеера завершился с ошибкой.", FixPlayer, exit), canRecover: false);
                return new(true, state.Position, Failure("MPV_EXIT_EARLY", "media.playback", "MpvProcessExit",
                    "Процесс плеера завершился без подтверждения воспроизведения.", FixPlayer, exit), !state.Loaded);
            }
            if (ipc.Events.Completion.IsCompleted)
                throw new MpvLinkException("events", timedOut: false);
            if (!state.Loaded && timer.Elapsed > TimeSpan.FromSeconds(25))
                return new(true, state.Position, Failure("MPV_MEDIA_TIMEOUT", "media.playback", nameof(TimeoutException),
                    "Плеер не подтвердил загрузку видео вовремя.", TrySource, command: "loadfile"));

            if (state.Loaded)
            {
                var observation = await MpvObservation.ReadAsync(ipc, cancellationToken, adaptivePlayback is not null,
                    deferred, monitorSeek: state.PendingDashSeek);
                state.Position = observation.Position ?? state.Position;
                state.Duration = observation.Duration ?? state.Duration;
                state.Seekable = observation.Seekable ?? state.Seekable;
                state.UserPaused = observation.UserPaused;
                var waitingForDashSeek = state.PendingDashSeek && observation.Seeking;
                if (!media.IsLocal && !observation.UserPaused && (observation.PausedForCache || waitingForDashSeek))
                {
                    state.Buffering ??= Stopwatch.StartNew();
                    var limit = waitingForDashSeek ? test?.DashSeekTimeout ?? NetworkStallTimeout : NetworkStallTimeout;
                    if (state.Buffering.Elapsed >= limit)
                    {
                        if (waitingForDashSeek)
                            return DashSeekFailure(state);
                        return state.Failed(Failure("MPV_NETWORK_STALL", "media.playback", nameof(TimeoutException),
                            "Плеер долго ожидает данные интернет-потока.", TrySource), canRecover: true);
                    }
                }
                else
                    state.Buffering = null;
                if (!externalAudioConfirmed && candidate.Audio is not null && observation.ExternalAudio)
                {
                    externalAudioConfirmed = true;
                    Trace("media.external-audio-selected");
                }
                if (observation.GuardFatal)
                    return GuardFailure(state.Position);
                if (observation.AiFailed && !aiDisabled)
                {
                    aiDisabled = true;
                    Trace("ai.disabled");
                    if (mode is PlaybackMode.Auto or PlaybackMode.Cinema)
                    {
                        progress.Report(new PlaybackUpdate("Проверяем компоненты кино после ошибки AI…", media.Title,
                            PositionSeconds: state.Position, Started: true));
                        await CheckFailedManagedAiAsync(cancellationToken);
                    }
                    var warning = Failure("AI_ACTIVATION_FAILED", "media.profile", "MpvFilterError",
                        "Плеер остановил AI-обработку и продолжил воспроизведение в Original.",
                        "Проверьте компоненты выбранного профиля на вкладке «Диагностика».");
                    progress.Report(new PlaybackUpdate("AI-профиль недоступен · воспроизведение в Original",
                        media.Title, PositionSeconds: state.Position, Notice: warning));
                }
                var approved = PlaybackPolicy.Select(aiDisabled ? PlaybackMode.Original : mode, observation.Source, cinemaAvailable, hasAnime);
                var adaptiveCinemaSource = adaptivePlayback is not null && approved.Profile == ActiveProfile.CinemaBalanced;
                if (adaptiveCinemaSource && adaptivePlayback!.UseOriginal)
                    approved = PlaybackPolicy.Select(PlaybackMode.Original, observation.Source, cinemaAvailable, hasAnime);
                var display = settings.AiTarget is AiTargetResolution.Auto or AiTargetResolution.Adaptive ? PlaybackDisplay.ForProcess(process) : null;
                var renderPlan = AdaptiveRendering.Plan(settings.AiTarget, approved, adaptivePlayback?.Limit(display) ?? display);
                var variant = observation.AdaptiveFailed ? 0 : adaptiveCinema?.Configuration(renderPlan) ?? 0;
                if (variant != 0 && variant == requestedVariant && requestedInput == (observation.Source.Width, observation.Source.Height) &&
                    adaptiveCinema!.RejectMismatchedOutput(observation, renderPlan, Environment.TickCount64))
                    variant = 0;
                if (variant == 0 && renderPlan.ResizePercent < 100)
                    renderPlan = AdaptiveRendering.Plan(AiTargetResolution.Maximum, approved, null) with { Target = renderPlan.Target };
                var decision = renderPlan.Decision;
                var input = variant == 0 ? default : (observation.Source.Width, observation.Source.Height);
                if (decision.Profile != requested || requestedVariant != variant || requestedInput != input)
                {
                    adaptivePlayback?.ResetWindow();
                    requested = decision.Profile;
                    adaptiveCinema?.InvalidateObservation();
                    requestedVariant = variant;
                    requestedInput = input;
                    await ipc.SendAsync(cancellationToken, "script-message-to", "ultimate_ai_session", "profile",
                        requested.ToString(), variant.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        input.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        input.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                var status = observation.Confirms(decision) ? decision.Profile switch
                {
                    ActiveProfile.CinemaBalanced => "CinemaBalanced работает",
                    ActiveProfile.Anime => "Пользовательский профиль аниме работает",
                    _ => "Воспроизведение в оригинале"
                } : decision.Profile == ActiveProfile.Original
                    ? "Отключение обработки"
                    : "Воспроизведение · обработка ещё не подтверждена";
                if (decision.Profile == ActiveProfile.Original && !cinemaAvailable && mode == PlaybackMode.Cinema)
                    status = "Оригинал · проверьте зависимости CinemaBalanced";
                if (decision.Profile == ActiveProfile.Original && !hasAnime && mode == PlaybackMode.Anime)
                    status = "Оригинал · пользовательский профиль аниме недоступен";
                if (state.Buffering is not null)
                    status = "Буферизация интернет-потока";
                else if (adaptiveCinemaSource && adaptivePlayback!.Explanation is not null)
                    status += adaptivePlayback.UseOriginal ? " · автонастройка выбрала Original" :
                        variant != 0 ? " · автонастройка RIFE" : " · проверка доступной ступени AI";
                var rendering = observation.DescribeRendering(renderPlan, settings.AiTarget, aiDisabled);
                if (adaptiveCinema?.ObservedStages(variant, observation, renderPlan) is { } stages)
                    rendering += Environment.NewLine + stages;
                double? presented = null;
                if (settings.MeasureOutputFps || adaptivePlayback is not null)
                {
                    var rate = presentationRate is null ? null : await presentationRate.SampleAsync(ChangeTraceAsync, cancellationToken);
                    if (!observation.UserPaused && !observation.PausedForCache && rate is not null)
                    {
                        var driver = observation.VideoOutput;
                        if (adaptivePlayback is null)
                        {
                            var value = await ipc.PropertyAsync("current-vo", cancellationToken);
                            driver = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                        }
                        if (driver is "gpu" or "gpu-next" or "direct3d" or "sdl")
                            presented = rate;
                    }
                    rendering += Environment.NewLine + (presented is { } fps
                        ? $"Измеренная частота видеовывода (VO) · {fps:0.##} FPS"
                        : "Частота видеовывода (VO) · пока нет измерения.");
                }
                if (adaptivePlayback is not null)
                {
                    var av = observation.Tracks?.Any(track => track.Kind == PlaybackTrackKind.Audio && track.Selected) == true
                        ? observation.AudioVideoOffset : null;
                    if (av is { } offset) rendering += $"\nA/V (mpv) · {offset * 1000:0} мс";
                    if (adaptiveCinemaSource && adaptivePlayback.Explanation is { } reason)
                        rendering += Environment.NewLine + reason;
                    if (adaptiveCinemaSource && !adaptivePlayback.UseOriginal && !observation.UserPaused && !observation.PausedForCache)
                    {
                        if (observation.DisplayHz is > 0 && observation.DisplayHz < decision.Fps * 0.97)
                            rendering += "\nАвтонастройка ожидает дисплей с частотой, достаточной для выбранной каденции.";
                        else if (!observation.CanMeasureLoad || observation.DroppedByVo is null || observation.DroppedByDecoder is null ||
                            observation.VideoOutput is not ("gpu" or "gpu-next" or "direct3d" or "sdl"))
                            rendering += "\nАвтонастройка ожидает видимое видео и доступные счётчики mpv.";
                        else if (observation.Speed != 1)
                            rendering += "\nАвтонастройка работает при обычной скорости воспроизведения (1×).";
                    }
                    if (observation.MeasuringActiveCinema(decision) && observation.DroppedByVo is { } vo &&
                        observation.DroppedByDecoder is { } decoder && observation.Position is { } pos)
                        adaptivePlayback.Observe(renderPlan, new(Environment.TickCount64, pos, vo, decoder, presented, av));
                    else
                        adaptivePlayback.ResetWindow();
                }
                progress.Report(new PlaybackUpdate(status, media.Title, quality, observation.Actual,
                    decision.Expected, state.Position, Started: true, DurationSeconds: state.Duration, Tracks: observation.Tracks,
                    RenderingDetails: rendering, PresentedFps: presented));
            }
            await Task.Delay(state.Loaded ? 400 : 100, cancellationToken);
        }
    }

    internal static bool IsPrematureEnd(double position, double? duration) =>
        duration is { } known && known > 0 && known - position > Math.Clamp(known * 0.035, 2, 15);

    private PlaybackResult GuardFailure(double position) =>
        new(true, position, Failure("MPV_GUARD_FAILED", "media.profile", "MpvFilterError",
            "Плеер не подтвердил снятие фильтров. Этот сеанс остановлен.", FixPlayer), true);

    private static async Task AddSubtitlesAsync(MpvIpc ipc, MediaCandidate candidate, string? preferredLanguage,
        CancellationToken cancellationToken)
    {
        var preference = PlaybackTracks.NormalizeLanguage(preferredLanguage);
        var subtitles = candidate.Subtitles ?? [];
        foreach (var subtitle in subtitles.OrderByDescending(subtitle => preference is not null &&
                     PlaybackTracks.NormalizeLanguage(subtitle.Language) == preference).Take(3))
        {
            try { await ipc.SendAsync(cancellationToken, "sub-add", subtitle.Url, "auto", "", subtitle.Language); }
            catch (MpvCommandException) { }
        }
    }

    private static async Task ApplyDeferredTrackPreferencesAsync(MpvIpc ipc, PlayerSettings settings,
        IReadOnlyList<MediaSubtitle> deferred, SemaphoreSlim selection,
        Func<int, CancellationToken, Task<bool>> selectDeferred, CancellationToken cancellationToken)
    {
        try
        {
            // Declared subtitles must not hold up the first picture. If a preference is set,
            // enqueue it before enabling manual track selection for the running file.
            await selection.WaitAsync(cancellationToken);
            try { await PlaybackTracks.ApplyPreferencesAsync(ipc, settings, cancellationToken, deferred, selectDeferred); }
            finally { selection.Release(); }
        }
        catch (Exception error) when (error is MpvCommandException or IOException or ObjectDisposedException ||
                                      error is OperationCanceledException && cancellationToken.IsCancellationRequested) { }
    }

    private PlaybackResult DashSeekFailure(RunState state)
    {
        Trace("media.dash-seek.stalled");
        return state.Failed(Failure("MPV_DASH_SEEK_STALL", "media.playback", nameof(TimeoutException),
            "Плеер долго не может возобновить DASH после перемотки.", TrySource), canRecover: true);
    }

    private sealed class EarlyProcessExitException : Exception;
    private sealed class RunState(double position, bool seekable)
    {
        public bool Loaded;
        public double Position = position;
        public double? Duration;
        public bool Seekable = seekable;
        public Stopwatch? Buffering;
        public bool PendingDashSeek;
        public bool UserPaused;
        public IDisposable? TrackConnection;

        public PlaybackResult Completed(PlaybackEndKind kind = PlaybackEndKind.Stopped) =>
            new(false, kind == PlaybackEndKind.NaturalEnd ? Duration ?? Position : Position,
                EndKind: kind, Duration: Duration, Seekable: Seekable, LastObservedPosition: Position);

        public PlaybackResult Failed(PlaybackFailure failure, bool canRecover) =>
            new(true, Position, failure, Duration: Duration, Seekable: Seekable, CanRecover: canRecover);
    }
}

internal sealed record PlaybackResult(bool Failed, double Position, PlaybackFailure? Failure = null, bool TryOriginal = false,
    PlaybackEndKind EndKind = PlaybackEndKind.Stopped, double? Duration = null, bool Seekable = false, bool CanRecover = false,
    double? LastObservedPosition = null);
