using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal sealed partial class PlayerSession
{
    internal async Task<PlaybackResult> RunOriginalFallbackAsync(ResolvedMedia media, MediaCandidate candidate,
        string? proxy, PlayerSettings settings, PlaybackResult previous, IProgress<PlaybackUpdate> progress,
        CancellationToken cancellationToken)
    {
        if (!media.IsLocal && proxy is null)
            return previous;

        var position = previous.Position;
        var part = "fallback.configuration";
        var info = StartInfo(null, media.IsLocal, proxy, settings.Quality);
        using var process = new Process { StartInfo = info };
        using var telemetryLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var telemetry = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
        });
        Task readings = Task.CompletedTask;

        PlaybackResult Failed(string type, string description) =>
            new(true, position, Failure("MPV_ORIGINAL_FALLBACK_FAILED", part, type, description, FixPlayer, ExitedWith(process)));

        try
        {
            // Keep signed media URLs and request headers out of session files.
            var payload = JsonSerializer.Serialize(new
            {
                video = candidate.Video,
                audio = candidate.Audio,
                headers = SafeHeaders(candidate),
                resume = position > 0 && double.IsFinite(position) ? position.ToString("0.###", CultureInfo.InvariantCulture) : null,
                protocols = media.IsLocal ? "file" : RemoteProtocols,
                proxy
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            if (payload.Length > 28_000)
                return Failed("MpvInputTooLarge", "Параметры потока превышают размер резервного запуска.");
            info.Environment["ULTIMATE_AI_FALLBACK"] = payload;
            part = "fallback.start";
            cancellationToken.ThrowIfCancellationRequested();
            await StartPlayerAsync(process, cancellationToken);
            readings = Task.WhenAll(ReadTelemetryAsync(process.StandardOutput, telemetry.Writer, telemetryLifetime.Token),
                ReadTelemetryAsync(process.StandardError, telemetry.Writer, telemetryLifetime.Token));
            Trace("fallback.process.started");
            progress.Report(new PlaybackUpdate("Пробуем резервное воспроизведение в Original", media.Title,
                PositionSeconds: position, Notice: previous.Failure, Tracks: []));
            part = "fallback.playback";
            var timer = Stopwatch.StartNew();
            var loaded = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var exit = ExitedWith(process);
                if (exit is not null)
                {
                    try { await readings.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken); }
                    catch (TimeoutException) { }
                }
                string? status = null;
                string? actual = null;
                while (telemetry.Reader.TryRead(out var message))
                {
                    var observed = ParseFallbackStatus(message);
                    if (observed.Status is not null)
                    {
                        status = observed.Status;
                        actual = observed.Actual;
                        position = observed.Position ?? position;
                        if (status is "eof" or "error" or "guard")
                            break;
                    }
                }
                if (status == "loaded")
                {
                    if (!loaded)
                        Trace("fallback.media.file-loaded");
                    loaded = true;
                    progress.Report(new PlaybackUpdate("Резервное воспроизведение в Original", media.Title,
                        Actual: actual, PositionSeconds: position, Started: true));
                }
                else if (status == "eof")
                {
                    Trace("fallback.media.end-file");
                    var published = candidate.Adaptive?.Kind == AdaptiveManifestKind.Mse;
                    if (!published && !media.IsLocal && !previous.Seekable && !previous.Duration.HasValue)
                        return new(false, position);
                    var completedPosition = published ? position : previous.Duration ?? position;
                    if (!published)
                    {
                        if (!loaded)
                            progress.Report(new PlaybackUpdate("Просмотр в Original завершён", media.Title, Started: true));
                        progress.Report(new PlaybackUpdate("Просмотр завершён", media.Title,
                            PositionSeconds: completedPosition, Started: true, DurationSeconds: previous.Duration));
                    }
                    return new(false, completedPosition, EndKind: PlaybackEndKind.NaturalEnd, Duration: published ? null : previous.Duration,
                        LastObservedPosition: position);
                }
                else if (status == "error")
                    return Failed("MpvEndFileError", "Резервный запуск не смог открыть или декодировать видео.");
                else if (status == "guard")
                    return Failed("MpvGuardError", "Резервный плеер не подтвердил сетевые ограничения.");

                if (exit is not null)
                    return loaded && exit == 0 ? new(false, position) : Failed("MpvProcessExit",
                        "Резервный процесс завершился без подтверждения воспроизведения.");
                if (!loaded && timer.Elapsed > TimeSpan.FromSeconds(25))
                    return Failed(nameof(TimeoutException), "Резервный процесс не подтвердил загрузку видео вовремя.");
                await Task.Delay(loaded ? 400 : 100, cancellationToken);
            }
        }
        catch (Win32Exception)
        {
            return Failed(nameof(Win32Exception), "Windows не смогла запустить резервный процесс mpv.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed(ex.GetType().Name, "Резервный запуск не получил доступ к файлам сеанса.");
        }
        finally
        {
            await CloseAsync(process, "fallback.process.closed");
            await telemetryLifetime.CancelAsync();
            await readings;
        }
    }

    private static async Task ReadTelemetryAsync(StreamReader reader, ChannelWriter<string> writer, CancellationToken ct)
    {
        const string Prefix = "[original_fallback] UAI_ORIGINAL_STATUS ";
        try
        {
            while (await reader.ReadLineAsync(ct) is { } line)
                if (line.Length <= 128 && line.StartsWith(Prefix, StringComparison.Ordinal))
                    writer.TryWrite(line[Prefix.Length..]);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    private static (string? Status, string? Actual, double? Position) ParseFallbackStatus(string value)
    {
        var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields is ["eof" or "error" or "guard"])
            return (fields[0], null, null);
        if (fields is not ["loaded", _, _, _, _])
            return default;
        int? Dimension(int index) => int.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture,
            out var dimension) && dimension is > 0 and <= 32_768 ? dimension : null;
        double? Number(int index) => double.TryParse(fields[index], NumberStyles.Float, CultureInfo.InvariantCulture,
            out var number) && double.IsFinite(number) && number >= 0 ? number : null;
        var actual = PlaybackDecision.Describe(Dimension(1), Dimension(2), Number(3));
        return ("loaded", actual, Number(4));
    }
}
