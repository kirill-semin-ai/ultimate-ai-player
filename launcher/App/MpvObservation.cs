using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal sealed record MpvObservation(
    VideoSource Source, int? OutputWidth, int? OutputHeight, double? OutputFps,
    double? Position, ActiveProfile Profile, bool AiFailed = false, bool GuardFatal = false, bool ExternalAudio = false,
    double? Duration = null, bool? Seekable = null, bool PausedForCache = false,
    IReadOnlyList<PlaybackTrack>? Tracks = null, bool UserPaused = false)
{
    public string Actual => PlaybackDecision.Describe(OutputWidth, OutputHeight, OutputFps);

    public bool Confirms(PlaybackDecision decision) => decision.Profile == Profile &&
        (Profile == ActiveProfile.Original ||
         (Profile == ActiveProfile.CinemaBalanced && decision.Width == OutputWidth && decision.Height == OutputHeight &&
            (decision.Fps <= Source.Fps || (decision.Fps is { } expected && OutputFps is { } measured &&
                Math.Abs(measured - expected) <= expected * 0.03))) ||
         (Profile == ActiveProfile.Anime && (OutputWidth > Source.Width || OutputHeight > Source.Height ||
            Source.Fps is { } input && OutputFps > input * 1.15)));

    public static async Task<MpvObservation> ReadAsync(MpvIpc ipc, CancellationToken cancellationToken)
    {
        string[] names = ["video-dec-params", "video-params", "track-list", "container-fps",
            "video-out-params", "estimated-vf-fps", "time-pos", "user-data/ultimate-ai/profile",
            "user-data/ultimate-ai/ai-failed", "user-data/ultimate-ai/guard-fatal", "duration", "seekable", "paused-for-cache", "pause"];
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
            Boolean(values[12]) == true, PlaybackTracks.Parse(tracks), Boolean(values[13]) == true);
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
