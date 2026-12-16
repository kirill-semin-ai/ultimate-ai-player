using System.Net;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

// Reads declarative media elements only. No script execution, cookies or page-defined request headers.
internal sealed class HtmlVideoPage
{
    private const int PageBytes = 256 * 1024;
    private const int MaxSources = 12;
    private const int MaxFramesPerDocument = 2;
    private const int MaxFrameDepth = 3;
    // Bound actual HTML requests, including redirects, across the entire traversal.
    private const int MaxDocuments = 6;
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();
    private sealed record Source(Uri Uri, int? Width, int? Height);
    private readonly List<Source> sources = [];
    private readonly List<MediaSubtitle> subtitles = [];
    private readonly List<Uri> frames = [];

    public static async Task<ResolvedMedia?> FindAsync(Uri source, VideoQuality quality, GuardedMediaProxy proxy, CancellationToken ct)
    {
        using var client = proxy.CreateResolverHttpClient();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(Uri Uri, int Depth)>();
        pending.Enqueue((source, 0));
        ResolveException? firstMissingFrame = null;
        // Breadth-first: retain the priority of the source and its immediate frames.
        while (pending.Count != 0 && visited.Count < MaxDocuments)
        {
            ct.ThrowIfCancellationRequested();
            var (uri, depth) = pending.Dequeue();
            HtmlVideoPage? page;
            try { page = await ReadAsync(uri, client, proxy, visited, ct); }
            catch (ResolveException error) when (depth > 0 && error.Reason == ResolveError.HttpNotFound)
            {
                firstMissingFrame ??= error;
                continue;
            }
            if (page is null)
                continue;
            if (await page.MediaAsync(source, quality, proxy, ct) is { } found)
                return found;
            if (depth < MaxFrameDepth)
                foreach (var frame in page.frames)
                    pending.Enqueue((frame, depth + 1));
        }
        if (firstMissingFrame is not null)
            throw firstMissingFrame;
        return null;
    }

    private async Task<ResolvedMedia?> MediaAsync(Uri source, VideoQuality quality, GuardedMediaProxy proxy, CancellationToken ct)
    {
        if (sources.Count == 0)
            return null;
        foreach (var endpoint in sources.Select(item => item.Uri).Concat(subtitles.Select(track => new Uri(track.Url))).DistinctBy(uri => uri.IdnHost))
            await proxy.CheckAddressAsync(endpoint, ct);
        var ranked = MediaFormats.ByQuality(sources, quality, item => MediaFormats.ResolutionTier(item.Width, item.Height));
        return new(source.AbsoluteUri, source.IdnHost, ranked.Select(item => new MediaCandidate(item.Uri.AbsoluteUri,
            null, item.Width, item.Height, null, NoHeaders, MediaFormats.Expiry(item.Uri.AbsoluteUri), subtitles)).ToArray(), false);
    }

    private static async Task<HtmlVideoPage?> ReadAsync(Uri uri, HttpClient client,
        GuardedMediaProxy proxy, HashSet<string> visited, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            ct.ThrowIfCancellationRequested();
            // The HTTP request URL excludes fragments; redirect and iframe aliases
            // that differ only by a fragment must not consume further requests.
            if (visited.Count >= MaxDocuments ||
                !visited.Add(uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped)))
                return null;
            await proxy.CheckAddressAsync(uri, ct);
            if (proxy.GetRetryAt(uri.AbsoluteUri) is { } deadline)
                throw GuardedMediaProxy.RateLimitError(deadline);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                uri = NetworkAddressPolicy.Parse(new Uri(uri, location).AbsoluteUri);
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw UniversalLinkResolver.ResponseError(uri, response, proxy);
            var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (mediaType is not ("text/html" or "application/xhtml+xml"))
                return null;
            var buffer = new byte[PageBytes];
            using var body = await response.Content.ReadAsStreamAsync(ct);
            var count = await body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            return Parse(uri, Encoding.UTF8.GetString(buffer, 0, count), mediaType == "application/xhtml+xml");
        }
        return null;
    }

    internal static HtmlVideoPage Parse(Uri document, string html, bool xhtml = false)
    {
        var page = new HtmlVideoPage();
        var insideVideo = false;
        var baseUri = document;
        var hasBase = false;
        foreach (var (name, closing, attrs) in Tags(html, xhtml))
        {
            if (name == "video" && closing)
            {
                if (page.sources.Count != 0)
                    break;
                insideVideo = false;
                page.subtitles.Clear();
            }
            if (closing)
                continue;
            if (name == "base" && !hasBase && Resolve(document, attrs.GetValueOrDefault("href")) is { } basis)
            {
                baseUri = basis;
                hasBase = true;
            }
            if (name == "video")
            {
                if (page.sources.Count != 0)
                    break;
                insideVideo = true;
            }
            var mediaSource = attrs.GetValueOrDefault("src");
            // Accept explicitly declared lazy-loading URLs, not arbitrary data
            // attributes or script-generated URLs. An actual src always wins.
            if ((name is "video" or "source" or "iframe") && string.IsNullOrWhiteSpace(mediaSource))
                mediaSource = attrs.GetValueOrDefault("data-src");
            if (Resolve(baseUri, mediaSource) is not { } target)
                continue;
            if (insideVideo && name is "video" or "source" && page.sources.Count < MaxSources &&
                !page.sources.Any(item => item.Uri == target) && SupportsType(attrs.GetValueOrDefault("type")))
            {
                // Dimensions on <video> describe the displayed element. Only consider variant metadata on <source>.
                var width = name == "source" ? Dimension(attrs.GetValueOrDefault("data-width") ?? attrs.GetValueOrDefault("width")) : null;
                var height = name == "source" ? Dimension(attrs.GetValueOrDefault("data-height") ?? attrs.GetValueOrDefault("height") ??
                    attrs.GetValueOrDefault("data-res")) : null;
                page.sources.Add(new(target, width, height));
            }
            if (insideVideo && name == "track" && page.subtitles.Count < 8 &&
                attrs.GetValueOrDefault("kind")?.ToLowerInvariant() is "subtitles" or "captions")
            {
                var language = attrs.GetValueOrDefault("srclang");
                page.subtitles.Add(new(target.AbsoluteUri, language is { Length: > 0 and <= 35 } &&
                    language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? language : "und"));
            }
            if (name == "iframe" && page.frames.Count < MaxFramesPerDocument && !page.frames.Contains(target) &&
                (target.GetLeftPart(UriPartial.Authority) == document.GetLeftPart(UriPartial.Authority) ||
                 attrs.ContainsKey("allowfullscreen") || target.AbsolutePath.Contains("/embed/", StringComparison.OrdinalIgnoreCase)))
                page.frames.Add(target);
        }
        return page;
    }

    private static bool SupportsType(string? type)
    {
        var media = type?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(media) || media.StartsWith("video/", StringComparison.Ordinal) ||
            media is "application/ogg" or "application/octet-stream" or "application/vnd.apple.mpegurl" or
                "application/x-mpegurl" or "application/dash+xml" or "audio/mpegurl" or "audio/x-mpegurl";
    }

    private static int? Dimension(string? value) =>
        int.TryParse(value?.Trim().TrimEnd('p', 'P'), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var result) && result is > 0 and <= 16384 ? result : null;

    private static Uri? Resolve(Uri baseUri, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16_384 || value.Contains('\\') || value.Any(char.IsControl) ||
            value.TrimStart().StartsWith('#') || !Uri.TryCreate(baseUri, value.Trim(), out var resolved))
            return null;
        try { return NetworkAddressPolicy.Parse(resolved.AbsoluteUri); }
        catch (ResolveException) { return null; }
    }

    // A bounded forward scanner respecting quoted attributes and raw/inert element bodies.
    private static IEnumerable<(string Name, bool Closing, Dictionary<string, string> Attributes)> Tags(string html, bool xhtml)
    {
        var pos = 0;
        while ((pos = html.IndexOf('<', pos)) >= 0)
        {
            if (html.AsSpan(pos).StartsWith("<!--"))
            {
                var end = html.IndexOf("-->", pos + 4, StringComparison.Ordinal);
                if (end < 0) yield break;
                pos = end + 3;
                continue;
            }
            pos++;
            var closing = pos < html.Length && html[pos] == '/';
            if (closing) pos++;
            var start = pos;
            while (pos < html.Length && (char.IsAsciiLetterOrDigit(html[pos]) || html[pos] is ':' or '-')) pos++;
            if (pos == start) continue;
            var name = html[start..pos].ToLowerInvariant();
            var contextBoundFrame = false;
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (pos < html.Length && html[pos] != '>')
            {
                if (char.IsWhiteSpace(html[pos]) || html[pos] == '/') { pos++; continue; }
                start = pos;
                while (pos < html.Length && !char.IsWhiteSpace(html[pos]) && html[pos] is not ('=' or '/' or '>')) pos++;
                if (pos == start) { pos++; continue; }
                var key = html[start..pos];
                // Presence matters even for empty/oversized attributes or after the retained attribute cap.
                if (name == "iframe" && (key.Equals("srcdoc", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("sandbox", StringComparison.OrdinalIgnoreCase)))
                    contextBoundFrame = true;
                while (pos < html.Length && char.IsWhiteSpace(html[pos])) pos++;
                var value = "";
                if (pos < html.Length && html[pos] == '=')
                {
                    pos++;
                    while (pos < html.Length && char.IsWhiteSpace(html[pos])) pos++;
                    var quote = pos < html.Length && html[pos] is '\'' or '"' ? html[pos++] : '\0';
                    start = pos;
                    while (pos < html.Length && (quote == '\0' ? !char.IsWhiteSpace(html[pos]) && html[pos] != '>' : html[pos] != quote)) pos++;
                    value = html[start..pos];
                    if (quote != '\0' && pos < html.Length) pos++;
                }
                if (attrs.Count < 64 && key.Length <= 32 && value.Length <= 16_384)
                    attrs.TryAdd(key, WebUtility.HtmlDecode(value));
            }
            if (pos >= html.Length) yield break;
            pos++;
            if (!closing && name == "iframe")
            {
                // srcdoc supersedes src; sandbox constraints cannot accompany a standalone HTTP request.
                if (!contextBoundFrame) yield return (name, closing, attrs);
                if (xhtml && html[pos - 2] == '/') continue;
            }
            // An iframe's fallback text does not declare independently navigable players.
            if (!closing && name is "iframe" or "script" or "style" or "title" or "textarea" or "noscript" or "template" or "svg" or "math" or "object")
            {
                var marker = "</" + name;
                int end;
                do
                {
                    end = html.IndexOf(marker, pos, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) yield break;
                    pos = end + marker.Length;
                } while (pos < html.Length && !char.IsWhiteSpace(html[pos]) && html[pos] is not ('>' or '/'));
                pos = html.IndexOf('>', pos);
                if (pos < 0) yield break;
                pos++;
                continue;
            }
            yield return (name, closing, attrs);
        }
    }
}
