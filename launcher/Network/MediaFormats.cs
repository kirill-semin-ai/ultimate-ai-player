using System.Globalization;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal static class MediaFormats
{
    private sealed record Format(string Url, int? Width, int? Height, double? Fps, double? Bitrate,
        double? AudioBitrate, bool HasVideo, bool HasAudio, bool HasHdr, IReadOnlyDictionary<string, string> Headers, int Index,
        AdaptiveManifestKind? Adaptive)
    {
        public int Tier => VideoQualityPolicy.ResolutionTier(Width, Height);
    }

    internal static IOrderedEnumerable<T> ByQuality<T>(IEnumerable<T> items, VideoQuality quality, Func<T, int> tier)
    {
        if (quality == VideoQuality.Auto)
            return items.OrderByDescending(tier);
        var limit = (int)quality;
        return items.OrderBy(item => tier(item) > limit ? 1 : tier(item) == 0 ? 2 : 0)
            .ThenBy(item => tier(item) > limit ? tier(item) : -tier(item));
    }

    public static ResolvedMedia Select(string source, JsonElement metadata, VideoQuality quality)
    {
        if (metadata.ValueKind != JsonValueKind.Object || Get(metadata, "entries").ValueKind == JsonValueKind.Array)
            throw new ResolveException(ResolveError.Unsupported, "Ссылка ведёт на список. Откройте страницу отдельного видео.");
        if (HasDrm(metadata))
            throw new ResolveException(ResolveError.AccessDenied, "В метаданных видео объявлена защита DRM.");
        if (String(metadata, "availability") is "premium_only" or "subscriber_only")
            throw new ResolveException(ResolveError.AccessDenied, "По метаданным источника для просмотра нужна подписка или платный доступ.");
        if (String(metadata, "availability") is "needs_auth" or "private")
            throw new ResolveException(ResolveError.AccessDenied, "По метаданным источника для просмотра нужен вход или разрешение владельца видео.");

        var inputs = Get(metadata, "formats");
        var rootHeaders = Get(metadata, "http_headers");
        var items = new List<Format>();
        if (inputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var (format, index) in inputs.EnumerateArray().Select((item, index) => (item, index)))
            {
                if (ReadFormat(format, rootHeaders, index) is { } parsed)
                    items.Add(parsed);
            }
        }
        if (items.Count == 0 && inputs.ValueKind != JsonValueKind.Array &&
            ReadFormat(metadata, rootHeaders, 0, topLevel: true) is { } fallback)
            items.Add(fallback);

        var audio = items.Where(item => !item.HasVideo && item.HasAudio && item.Adaptive is null)
            .OrderByDescending(item => item.AudioBitrate ?? item.Bitrate ?? 0).ThenByDescending(item => item.Index).ToArray();

        var video = ByQuality(items.Where(item => item.HasVideo && (item.HasAudio || audio.Length != 0)),
                quality, item => item.Tier)
            .ThenByDescending(item => quality == VideoQuality.Auto && item.HasHdr)
            .ThenByDescending(item => item.Fps ?? 0)
            .ThenByDescending(item => item.Bitrate ?? 0).ThenByDescending(item => item.Index);

        var subtitles = ReadSubtitles(metadata);
        var candidates = video.SelectMany((item, index) =>
        {
            // Keep an alternative audio track for the preferred video before
            // falling back to a lower-ranked video format.
            IEnumerable<Format?> tracks = item.HasAudio ? new Format?[] { null } :
                audio.Take(index == 0 ? 2 : 1).Select(track => (Format?)track);
            return tracks.Select(track => new MediaCandidate(item.Url, track?.Url, item.Width, item.Height, item.Fps,
                item.Headers, Earlier(Expiry(item.Url), Expiry(track?.Url)), subtitles, track?.Headers)
            {
                Adaptive = item.Adaptive is { } kind ? new AdaptiveMediaCatalog(kind, []) : null
            });
        }).DistinctBy(item => (item.Video, item.Audio)).Take(12).ToArray();
        if (candidates.Length == 0)
        {
            var protectedFormats = HasProtectedFormats(metadata);
            throw new ResolveException(protectedFormats ? ResolveError.AccessDenied : ResolveError.NoFormats,
                protectedFormats ? "Доступные варианты требуют DRM." : "Источник не предоставил совместимые аудио и видео.");
        }

        var title = String(metadata, "title");
        title = string.IsNullOrWhiteSpace(title) ? new Uri(source).IdnHost : new string(title.Where(c => !char.IsControl(c)).Take(240).ToArray()).Trim();
        return new ResolvedMedia(source, title, candidates, false);
    }

    internal static bool HasProtectedFormats(JsonElement metadata)
    {
        var formats = Get(metadata, "formats");
        return formats.ValueKind == JsonValueKind.Array && formats.EnumerateArray().Any(HasDrm);
    }

    private static Format? ReadFormat(JsonElement item, JsonElement rootHeaders, int index, bool topLevel = false)
    {
        var url = ValidHttpUrl(String(item, "url"));
        var protocol = String(item, "protocol");
        if (url is null || HasDrm(item) ||
            protocol is not (null or "http" or "https" or "m3u8" or "m3u8_native" or "dash"))
            return null;

        var width = PositiveInt(item, "width");
        var height = PositiveInt(item, "height");
        var adaptive = protocol switch
        {
            "m3u8" or "m3u8_native" => AdaptiveManifestKind.Hls,
            "dash" => AdaptiveManifestKind.Dash,
            _ => AdaptiveManifest.Identify(new Uri(url))
        };
        var videoCodec = String(item, "vcodec");
        var audioCodec = String(item, "acodec");
        var hasVideo = videoCodec != "none" && (videoCodec is not null || width.HasValue || height.HasValue || topLevel);
        var hasAudio = audioCodec != "none" && (audioCodec is not null || topLevel ||
            (videoCodec is null && hasVideo && adaptive == AdaptiveManifestKind.Hls));
        if (!hasVideo && !hasAudio)
            return null;
        return new Format(url, width, height, Positive(item, "fps"), Positive(item, "tbr"), Positive(item, "abr"),
            hasVideo, hasAudio, IsHdr(String(item, "dynamic_range")), Headers(rootHeaders, Get(item, "http_headers")), index, adaptive);
    }

    // Recognized yt-dlp dynamic_range values. Resolution and the existing stream compatibility checks apply first.
    private static bool IsHdr(string? range) => range?.ToUpperInvariant() is
        "HDR" or "HDR10" or "HDR10+" or "HDR12" or "HLG" or "DV" or "PQ";

    private static IReadOnlyDictionary<string, string> Headers(JsonElement common, JsonElement stream)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { common, stream })
        {
            if (source.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var prop in source.EnumerateObject())
            {
                // Only predictable media headers may reach ffmpeg.
                var key = prop.Name.ToLowerInvariant() switch
                {
                    "user-agent" => "User-Agent",
                    "referer" => "Referer",
                    "origin" => "Origin",
                    "accept" => "Accept",
                    "accept-language" => "Accept-Language",
                    _ => null
                };
                if (key is null || prop.Value.ValueKind != JsonValueKind.String)
                    continue;
                var value = prop.Value.GetString()!;
                if (value.Length is 0 or > 4096 || value.Any(char.IsControl))
                    continue;
                if (key is "Referer" or "Origin")
                {
                    if (ValidHttpUrl(value) is not { } safeUrl)
                        continue;
                    var uri = new Uri(safeUrl);
                    value = key == "Origin" ? uri.GetLeftPart(UriPartial.Authority) : uri.GetLeftPart(UriPartial.Path);
                }
                headers[key] = value;
            }
        }
        return headers;
    }

    private static IReadOnlyList<MediaSubtitle> ReadSubtitles(JsonElement metadata)
    {
        var all = Get(metadata, "subtitles");
        if (all.ValueKind != JsonValueKind.Object)
            return [];
        var result = new List<MediaSubtitle>();
        foreach (var language in all.EnumerateObject())
        {
            if (language.Value.ValueKind != JsonValueKind.Array || language.Name.Length > 24 ||
                !language.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                continue;
            foreach (var entry in language.Value.EnumerateArray())
            {
                if (String(entry, "ext") is not ("vtt" or "srt" or "ass" or "ttml") ||
                    ValidHttpUrl(String(entry, "url")) is not { } url)
                    continue;
                result.Add(new MediaSubtitle(url, language.Name));
                break;
            }
            if (result.Count >= 16)
                break;
        }
        return result;
    }

    private static bool HasDrm(JsonElement item) =>
        Get(item, "has_drm").ValueKind == JsonValueKind.True ||
        Get(item, "is_drm_protected").ValueKind == JsonValueKind.True;

    internal static DateTimeOffset? Expiry(string? url)
    {
        if (url is null)
            return null;
        var uri = new Uri(url);
        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            var fields = pair.Split('=', 2);
            if (fields.Length == 2 && fields[0].ToLowerInvariant() is "expire" or "expires" or "exp" &&
                long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
                seconds is >= 946_684_800 and <= 4_102_444_800)
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        return null;
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null || first <= second ? first : second;

    private static string? ValidHttpUrl(string? url)
    {
        if (url is null)
            return null;
        try { return NetworkAddressPolicy.Parse(url).AbsoluteUri; }
        catch (ResolveException) { return null; }
    }

    private static JsonElement Get(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value : default;

    private static string? String(JsonElement item, string property) =>
        Get(item, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? PositiveInt(JsonElement item, string property) =>
        Get(item, property) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static double? Positive(JsonElement item, string property) =>
        Get(item, property) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) &&
        double.IsFinite(number) && number > 0 ? number : null;
}
