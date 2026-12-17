using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal sealed record MpvObservation(
    VideoSource Source, int? OutputWidth, int? OutputHeight, double? OutputFps,
    double? Position, ActiveProfile Profile, bool AiFailed = false, bool GuardFatal = false, bool ExternalAudio = false,
    double? Duration = null, bool? Seekable = null, bool PausedForCache = false,
    IReadOnlyList<PlaybackTrack>? Tracks = null, bool UserPaused = false, VideoRaster? Viewport = null,
    int? DroppedByVo = null, int? DroppedByDecoder = null)
{
    public bool AdaptiveFailed { get; init; }
    public double? AudioVideoOffset { get; init; }
    public double? Speed { get; init; }
    public double? DisplayHz { get; init; }
    public string? VideoOutput { get; init; }
    public bool CanMeasureLoad { get; init; }
    public bool Seeking { get; init; }

    internal bool MeasuringActiveCinema(PlaybackDecision decision) =>
        CanMeasureLoad && Speed == 1 && VideoOutput is "gpu" or "gpu-next" or "direct3d" or "sdl" &&
        !UserPaused && !PausedForCache && decision.Profile == ActiveProfile.CinemaBalanced && Confirms(decision) &&
        (DisplayHz is not > 0 || DisplayHz >= decision.Fps * 0.97);

    public string Actual => PlaybackDecision.Describe(OutputWidth, OutputHeight, OutputFps);

    public bool Confirms(PlaybackDecision decision) => decision.Profile == Profile &&
        (Profile == ActiveProfile.Original ||
         (Profile == ActiveProfile.CinemaBalanced && decision.Width == OutputWidth && decision.Height == OutputHeight &&
            (decision.Fps <= Source.Fps || (decision.Fps is { } expected && OutputFps is { } measured &&
                Math.Abs(measured - expected) <= expected * 0.03))) ||
         (Profile == ActiveProfile.Anime && (OutputWidth > Source.Width || OutputHeight > Source.Height ||
            Source.Fps is { } input && OutputFps > input * 1.15)));

    public static async Task<MpvObservation> ReadAsync(MpvIpc ipc, CancellationToken cancellationToken, bool adaptive = false,
        IReadOnlyList<MediaSubtitle>? deferredSubtitles = null, bool monitorSeek = false)
    {
        string[] names = ["video-dec-params", "video-params", "track-list", "container-fps",
            "video-out-params", "estimated-vf-fps", "time-pos", "user-data/ultimate-ai/profile",
            "user-data/ultimate-ai/ai-failed", "user-data/ultimate-ai/guard-fatal", "duration", "seekable", "paused-for-cache", "pause",
            "osd-dimensions", "frame-drop-count", "decoder-frame-drop-count", "user-data/ultimate-ai/adaptive-failed"];
        if (adaptive)
            names = [.. names, "avsync", "speed", "display-fps", "current-vo", "window-minimized", "seeking"];
        else if (monitorSeek)
            names = [.. names, "seeking"];
        var values = await Task.WhenAll(names.Select(name => ipc.PropertyAsync(name, cancellationToken)));
        var raw = values[0];
        var resolved = values[1];
        var tracks = values[2];
        var video = new VideoSource(Int(raw, "w") ?? 0, Int(raw, "h") ?? 0,
            Number(values[3]), Color(raw, resolved, tracks),
            Math.Max(Math.Abs(Int(raw, "rotate") ?? 0), Math.Abs(Int(resolved, "rotate") ?? 0)));
        var profile = values[7].ValueKind == JsonValueKind.String &&
            Enum.TryParse<ActiveProfile>(values[7].GetString(), out var active) ? active : ActiveProfile.Original;
        return new(video, Int(values[4], "w"), Int(values[4], "h"),
            Number(values[5]), Number(values[6]), profile,
            values[8].ValueKind == JsonValueKind.True, values[9].ValueKind == JsonValueKind.True,
            tracks.ValueKind == JsonValueKind.Array && tracks.EnumerateArray().Any(track =>
                String(track, "type") == "audio" && Get(track, "selected").ValueKind == JsonValueKind.True &&
                Get(track, "external").ValueKind == JsonValueKind.True),
            Number(values[10]) is { } duration && duration > 0 ? duration : null, Boolean(values[11]),
            Boolean(values[12]) == true, PlaybackTracks.Parse(tracks, deferredSubtitles), Boolean(values[13]) == true,
            ViewportRaster(values[14]), Counter(values[15]), Counter(values[16]))
        {
            AdaptiveFailed = Boolean(values[17]) == true,
            AudioVideoOffset = adaptive ? Number(values[18]) : null,
            Speed = adaptive ? Number(values[19]) : null,
            DisplayHz = adaptive ? Number(values[20]) : null,
            VideoOutput = adaptive && values[21].ValueKind == JsonValueKind.String ? values[21].GetString() : null,
            CanMeasureLoad = adaptive && Boolean(values[22]) == false && Boolean(values[23]) == false,
            Seeking = (adaptive || monitorSeek) && Boolean(values[^1]) == true
        };
    }

    private static int? Counter(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var frames) && frames >= 0 ? frames : null;

    internal static VideoRaster? ViewportRaster(JsonElement osd)
    {
        // mpv reports the visible video rectangle within its output surface. Exclude
        // letterboxing and clamp negative margins from panscan to the visible surface.
        if (Int(osd, "w") is not (> 0 and var width) || Int(osd, "h") is not (> 0 and var height) ||
            Int(osd, "ml") is not { } left || Int(osd, "mr") is not { } right ||
            Int(osd, "mt") is not { } top || Int(osd, "mb") is not { } bottom)
            return null;
        var w = (long)width - Math.Max(0, left) - Math.Max(0, right);
        var h = (long)height - Math.Max(0, top) - Math.Max(0, bottom);
        return w > 0 && h > 0 ? new((int)w, (int)h) : null;
    }

    public string DescribeRendering(RenderPlan plan, AiTargetResolution target, bool disabled)
    {
        var details = new List<string>
        {
            $"Исходное видео · {PlaybackDecision.Describe(Source.Width, Source.Height, Source.Fps)}"
        };
        if (target != AiTargetResolution.Maximum)
            details.Add(plan.Target is { } limit ? $"Целевые границы · {limit}" :
                "Размер монитора пока неизвестен. Сохранён полный тракт.");
        if (plan.Decision.Profile == ActiveProfile.CinemaBalanced)
        {
            details.Add($"План SPAN 2× (LiveActionV1) · {Source.Width}×{Source.Height} → {plan.SpanOutput}");
            details.Add(plan.Decision.Interpolates ? $"План RIFE 4.26 Heavy · {plan.FilterOutput} · 2:1" :
                "Кино с исходной каденцией. Обработка завершается после SPAN 2×.");
            if (plan.Decision.Interpolates && plan.ResizePercent == 100 && plan.Target is { } box &&
                plan.SpanOutput is { } span && (span.Width > box.Width || span.Height > box.Height))
                details.Add("Промежуточный размер недоступен. Сохранён полный тракт CinemaBalanced.");
        }
        else if (plan.Decision.Profile == ActiveProfile.Anime)
            details.Add("Модели и промежуточные размеры · пользовательский слот AnimeJaNai.");
        else
            details.Add(disabled ? "AI отключён после ошибки активации." : plan.Decision.BypassReason ?? "Выбран исходный тракт.");
        details.Add($"После фильтров mpv (оценка FPS) · {Actual}");
        details.Add($"Видимое видео в окне вывода · {Viewport?.ToString() ?? "неизвестно"}");
        details.Add($"Пропуски · видеовывод {DroppedByVo?.ToString() ?? "—"} · декодер {DroppedByDecoder?.ToString() ?? "—"}");
        return string.Join(Environment.NewLine, details);
    }

    internal static VideoColor Color(JsonElement raw, JsonElement resolved, JsonElement tracks)
    {
        if (raw.ValueKind != JsonValueKind.Object || resolved.ValueKind != JsonValueKind.Object ||
            tracks.ValueKind != JsonValueKind.Array)
            return VideoColor.Unknown;

        var selected = false;
        foreach (var track in tracks.EnumerateArray())
        {
            if (String(track, "type") != "video" || Get(track, "selected").ValueKind != JsonValueKind.True)
                continue;
            selected = true;
            if (Int(track, "dolby-vision-profile") > 0)
                return VideoColor.Hdr;
        }
        if (Hdr(raw) || Hdr(resolved))
            return VideoColor.Hdr;
        var gamma = String(raw, "gamma");
        var primaries = String(raw, "primaries");
        var matrix = String(raw, "colormatrix");
        if (!selected || !SdrGamma(String(resolved, "gamma")) || !SdrPrimaries(String(resolved, "primaries")) ||
            !SdrMatrix(String(resolved, "colormatrix")) || (!Unknown(gamma) && !SdrGamma(gamma)) ||
            (!Unknown(primaries) && !SdrPrimaries(primaries)) || (!Unknown(matrix) && !SdrMatrix(matrix)))
            return VideoColor.Unknown;
        if (Unknown(gamma) || Unknown(primaries))
        {
            var format = String(raw, "hw-pixelformat") ?? String(raw, "pixelformat");
            if (format is not ("nv12" or "yuv420p" or "yuv422p" or "yuv444p" or "yuvj420p" or "yuvj422p" or "yuvj444p"))
                return VideoColor.Unknown;
        }
        return VideoColor.Sdr;
    }

    private static bool Hdr(JsonElement value) =>
        String(value, "gamma") is "pq" or "hlg" ||
        String(value, "colormatrix") is "bt.2100-pq" or "bt.2100-hlg" or "dolbyvision" ||
        Number(Get(value, "max-luma")) > 203 ||
        new[] { "max-cll", "max-fall", "scene-max-r", "scene-max-g", "scene-max-b", "max-pq-y", "avg-pq-y" }
            .Any(field => Number(Get(value, field)) > 0);

    private static bool Unknown(string? value) => value is null or "auto" or "unknown";
    private static bool SdrGamma(string? value) => value is "bt.1886" or "srgb" or "gamma2.2" or "gamma2.8";
    private static bool SdrPrimaries(string? value) => value is "bt.709" or "bt.601-525" or "bt.601-625";
    private static bool SdrMatrix(string? value) => value is "bt.601" or "bt.709" or "rgb";

    internal static JsonElement Get(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    internal static string? String(JsonElement obj, string name) =>
        Get(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static int? Int(JsonElement obj, string name) =>
        Get(obj, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    internal static bool? Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };

    internal static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
