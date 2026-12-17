using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal enum HttpAccessTarget { Page, EmbeddedPage, Manifest, Media }

public sealed class UniversalLinkResolver
{
    private static readonly string[] PageDomains =
        ["youtube.com", "youtu.be", "youtube-nocookie.com", "vk.com", "vkvideo.ru", "rutube.ru", "vimeo.com"];
    private static readonly string[] VideoExtensions =
        [".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".mpeg", ".mpg", ".ts", ".wmv", ".ogv", ".flv", ".m2ts", ".mts", ".m2v", ".3gp", ".3g2", ".vob"];
    private static readonly string[] ManifestExtensions = [".m3u8", ".mpd"];
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();
    private readonly NetworkAddressPolicy addressPolicy;
    private readonly Func<string, string, string?> findExecutable;
    private readonly TimeSpan operationTimeout;

    public UniversalLinkResolver() : this(new NetworkAddressPolicy()) { }
    internal UniversalLinkResolver(NetworkAddressPolicy addressPolicy, TimeSpan? operationTimeout = null,
        Func<string, string, string?>? executableLookup = null)
    {
        this.addressPolicy = addressPolicy;
        findExecutable = executableLookup ?? new DependencyManager().FindExecutable;
        this.operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(45);
    }

    public async Task<ResolvedMedia> ResolveAsync(string source, VideoQuality quality, ResolverOptions options,
        CancellationToken cancellationToken)
    {
        if (TryLocal(source, out var local))
            return local;
        using var proxy = new GuardedMediaProxy(addressPolicy, options.Proxy, useSystemProxy: true);
        return await ResolveAsync(source, quality, options, proxy, cancellationToken);
    }

    public Task<ResolvedMedia> ResolveAsync(string source, VideoQuality quality, ResolverOptions options,
        GuardedMediaProxy proxy, CancellationToken cancellationToken) =>
        new RecoveryEngine(renewConnection: proxy.RefreshConnections).ExecuteAsync(token => ResolveOnceAsync(source, quality, options, proxy, token), cancellationToken);

    public async Task<ResolvedMedia> ResolveOnceAsync(string source, VideoQuality quality, ResolverOptions options,
        GuardedMediaProxy proxy, CancellationToken cancellationToken)
    {
        proxy.BeginNetworkAttempt();
        cancellationToken.ThrowIfCancellationRequested();
        if (TryLocal(source, out var local))
            return local;

        var uri = NetworkAddressPolicy.Parse(source.Trim());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(operationTimeout);
        var ct = timeout.Token;
        try
        {
            if (proxy.GetPendingFailure(uri.AbsoluteUri) is { } held) throw held;
            await proxy.CheckAddressAsync(uri, ct);
            if (PublisherMseManifest.HasPath(uri))
            {
                var candidate = new MediaCandidate(uri.AbsoluteUri, null, null, null, null, NoHeaders);
                candidate = await proxy.InspectAdaptiveAsync(candidate, AdaptiveManifestKind.Mse, ct);
                return new ResolvedMedia(uri.AbsoluteUri, uri.IdnHost, [candidate], false);
            }
            var knownPage = PageDomains.Any(domain => AtDomain(uri.IdnHost, domain));
            if (!knownPage)
            {
                var direct = await ProbeDirectAsync(uri, proxy, ct);
                if (direct is not null)
                    return direct;
            }

            var executable = findExecutable("yt-dlp", options.PlayerRoot);
            ResolveException fallbackReason;
            if (executable is null)
            {
                fallbackReason = new ResolveException(ResolveError.MissingDependency,
                    "На странице нет открытого HTML5-видео. Для других плееров проверьте yt-dlp в разделе диагностики.");
            }
            else
            {
                var args = ExtractorArguments(options.PlayerRoot, proxy.ProxyUrl);
                try
                {
                    try
                    {
                        var extracted = await ExtractAsync(executable, args, uri, quality, proxy, ct);
                        var result = extracted.CanEnrichHtml && !knownPage
                            ? await AddSourceChoicesAsync(extracted.Media, uri, quality, proxy, ct, cancellationToken)
                            : extracted.Media;
                        return await InspectAdaptiveCandidatesAsync(result, proxy, ct, cancellationToken);
                    }
                    catch (ResolveException ex) when (ex.Reason == ResolveError.Unsupported && !WasGeneric(ex))
                    {
                        args.Add("--force-generic-extractor");
                        var extracted = await ExtractAsync(executable, args, uri, quality, proxy, ct);
                        var result = !extracted.CanEnrichHtml || knownPage ? extracted.Media :
                            await AddSourceChoicesAsync(extracted.Media, uri, quality, proxy, ct, cancellationToken);
                        return await InspectAdaptiveCandidatesAsync(result, proxy, ct, cancellationToken);
                    }
                }
                catch (ResolveException ex) when (ex.Reason is ResolveError.Unsupported or ResolveError.NoFormats)
                {
                    fallbackReason = ex;
                }
            }

            var html = await HtmlVideoPage.FindAsync(uri, quality, proxy, ct, cancellationToken);
            if (html is not null)
                return await InspectAdaptiveCandidatesAsync(html, proxy, ct, cancellationToken);
            if (fallbackReason.Reason != ResolveError.Unsupported)
                throw fallbackReason;
            throw new ResolveException(ResolveError.Unsupported,
                "Поток не найден в метаданных сайта и открытой HTML5-разметке. Если видео уже играет в браузере, выберите его в расширении. Плееры с DRM или обязательным входом не поддерживаются.");
        }
        catch (HttpRequestException ex)
        {
            throw NetworkFault.Http(ex);
        }
        catch (IOException)
        {
            throw NetworkFault.Error(proxy.NetworkChangedSinceAttempt ? ResolveError.NetworkChanged : ResolveError.ServerUnreachable);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw NetworkFault.Error(ResolveError.ApplicationFault);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ResolveException(ResolveError.Timeout, "Время анализа источника истекло.");
        }
    }

    private static async Task<ResolvedMedia> InspectAdaptiveCandidatesAsync(ResolvedMedia media, GuardedMediaProxy proxy,
        CancellationToken operation, CancellationToken caller)
    {
        const int maxManifests = 8;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(operation);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var catalogues = new Dictionary<(string Url, AdaptiveManifestKind Kind), AdaptiveMediaCatalog?>();
        ResolveException? error = null;

        async Task<MediaCandidate[]> InspectAsync(IReadOnlyList<MediaCandidate> candidates)
        {
            var result = new List<MediaCandidate>(candidates.Count);
            foreach (var candidate in candidates)
            {
                caller.ThrowIfCancellationRequested();
                if (Uri.TryCreate(candidate.Audio, UriKind.Absolute, out var audioAddress) && AdaptiveManifest.Identify(audioAddress) is not null)
                {
                    error ??= AdaptiveManifest.Unsupported();
                    continue;
                }
                var kindHint = candidate.Adaptive?.Kind;
                if (kindHint is null && Uri.TryCreate(candidate.Video, UriKind.Absolute, out var address))
                    kindHint = AdaptiveManifest.Identify(address);
                if (kindHint is not { } kind)
                {
                    result.Add(candidate);
                    continue;
                }
                var key = (candidate.Video, kind);
                if (!catalogues.TryGetValue(key, out var catalog) && catalogues.Count < maxManifests)
                {
                    try
                    {
                        catalog = (await proxy.InspectAdaptiveAsync(candidate, kind, budget.Token)).Adaptive;
                    }
                    catch (ResolveException failure) when (failure.Reason != ResolveError.RateLimited)
                    {
                        error ??= failure;
                    }
                    catch (OperationCanceledException) when (!caller.IsCancellationRequested)
                    {
                        error ??= NetworkFault.Error(ResolveError.Timeout);
                    }
                    catalogues.Add(key, catalog);
                }
                if (catalog is not null)
                    result.Add(candidate with { Adaptive = catalog });
            }
            return result.ToArray();
        }

        var candidates = await InspectAsync(media.Candidates);
        var groups = new List<MediaSourceChoice>(media.SourceChoices.Count);
        foreach (var group in media.SourceChoices)
        {
            var checkedGroup = await InspectAsync(group.Candidates);
            if (checkedGroup.Length > 0)
                groups.Add(group with { Candidates = checkedGroup });
        }
        if (candidates.Length == 0)
            candidates = groups.FirstOrDefault()?.Candidates.ToArray() ?? throw (error ?? AdaptiveManifest.Unsupported());
        return media with { Candidates = candidates, SourceChoices = groups.ToArray() };
    }

    private static async Task<ResolvedMedia> AddSourceChoicesAsync(ResolvedMedia extracted, Uri source,
        VideoQuality quality, GuardedMediaProxy proxy, CancellationToken operation, CancellationToken caller)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(operation);
        timer.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var html = await HtmlVideoPage.FindAsync(source, quality, proxy, timer.Token, caller, allowOpenGraph: false);
            if (html is { SourceChoices.Count: > 1 } && html.SourceChoices.Any(choice => choice.Candidates
                .Any(option => extracted.Candidates.Any(candidate => candidate.Video == option.Video))))
                return extracted with { SourceChoices = html.SourceChoices };
        }
        catch (Exception error) when (!caller.IsCancellationRequested &&
            error is ResolveException { Reason: not ResolveError.RateLimited } or HttpRequestException or IOException or OperationCanceledException)
        {
            // A successful extractor result remains available if the optional HTML check fails.
        }
        caller.ThrowIfCancellationRequested();
        return extracted;
    }

    internal List<string> ExtractorArguments(string playerRoot, string proxy, int? playlistLimit = null)
    {
        var args = new List<string>
        {
            "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-cache-dir",
            playlistLimit.HasValue ? "--yes-playlist" : "--no-playlist",
            "--playlist-end", (playlistLimit ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--dump-single-json", "--skip-download",
            "--socket-timeout", "8", "--retries", "0", "--extractor-retries", "0",
            "--proxy", proxy, "--no-js-runtimes"
        };
        if (playlistLimit.HasValue)
            args.Add("--flat-playlist");
        if (findExecutable("ffmpeg", playerRoot) is { } ffmpeg)
            args.AddRange(["--ffmpeg-location", ffmpeg]);
        foreach (var runtime in new[] { "node", "deno" })
        {
            if (findExecutable(runtime, playerRoot) is { } path)
                args.AddRange(["--js-runtimes", $"{runtime}:{path}"]);
        }
        return args;
    }

    private static bool AtDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    internal static bool TryLocal(string source, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolvedMedia? result)
    {
        result = null;
        var value = source.Trim();
        if (value.Length == 0 || value.Length > 16_384 || value.Any(char.IsControl))
            throw new ResolveException(ResolveError.InvalidInput, "Укажите путь к видео или ссылку HTTP/HTTPS.");
        if (value.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) ||
            value.Contains("://", StringComparison.Ordinal))
            throw new ResolveException(ResolveError.InvalidInput, "Сетевые пути и этот протокол не поддерживаются.");
        string path;
        try
        {
            path = Path.GetFullPath(value);
            var root = Path.GetPathRoot(path)!;
            if (OperatingSystem.IsWindows() && (path[root.Length..].Contains(':') || new DriveInfo(root).DriveType == DriveType.Network))
                throw new ResolveException(ResolveError.InvalidInput, "Сетевые пути и альтернативные файловые потоки не поддерживаются.");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new ResolveException(ResolveError.InvalidInput, "Некорректный путь к файлу.");
        }

        if (!File.Exists(path))
            throw new ResolveException(ResolveError.InvalidInput, "Локальный видеофайл не найден. Для сайта укажите ссылку HTTP/HTTPS.");
        if (!VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            throw new ResolveException(ResolveError.Unsupported, "Тип локального файла не поддерживается.");

        try
        {
            for (string? component = path; component is not null; component = Path.GetDirectoryName(component))
            {
                if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                    throw new ResolveException(ResolveError.InvalidInput, "Ссылки на файлы и расположения не поддерживаются.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ResolveException(ResolveError.InvalidInput, "Не удалось проверить расположение файла.");
        }
        result = new ResolvedMedia(path, Path.GetFileName(path), [new MediaCandidate(path, null, null, null, null, NoHeaders)], true);
        return true;
    }

    internal static ResolveException ResponseError(Uri target, HttpResponseMessage response, GuardedMediaProxy proxy,
        HttpAccessTarget accessTarget)
    {
        var retry = response.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
        var error = proxy.ResponseError(target, response.StatusCode, retry);
        if (error.Reason != ResolveError.AccessDenied)
            return error;

        var resource = accessTarget switch
        {
            HttpAccessTarget.EmbeddedPage => "Вложенный проигрыватель",
            HttpAccessTarget.Manifest => "Манифест видеопотока",
            HttpAccessTarget.Media => "Прямая видеоссылка",
            _ => "Исходная страница"
        };
        return new ResolveException(error.Reason, $"{resource}. {error.Message}");
    }

    private async Task<ResolvedMedia?> ProbeDirectAsync(Uri source, GuardedMediaProxy proxy, CancellationToken ct)
    {
        var expectMedia = IsMediaExtension(source);
        using var client = proxy.CreateResolverHttpClient();
        var current = source;
        var method = HttpMethod.Head;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (proxy.GetPendingFailure(current.AbsoluteUri) is { } held) throw held;
            await proxy.CheckAddressAsync(current, ct);
            using var request = new HttpRequestMessage(method, current);
            if (method == HttpMethod.Get)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 4095);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    if (redirects == 5)
                        throw new ResolveException(ResolveError.Unsupported, "Слишком много перенаправлений видеоссылки.");
                    current = NetworkAddressPolicy.Parse(new Uri(current, location).AbsoluteUri);
                    expectMedia |= IsMediaExtension(current);
                    continue;
                }

                if (method == HttpMethod.Head && (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                    (response.StatusCode == HttpStatusCode.Forbidden && expectMedia)))
                {
                    method = HttpMethod.Get;
                    redirects--;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var reason = ResponseError(current, response, proxy,
                        expectMedia ? HttpAccessTarget.Media : HttpAccessTarget.Page);
                    if (method == HttpMethod.Head && !expectMedia && response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        method = HttpMethod.Get;
                        redirects--;
                        continue;
                    }
                    throw reason;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                var manifestKind = AdaptiveManifest.Identify(current, mediaType);
                if (!expectMedia && mediaType is null or "application/octet-stream" or "text/plain" or "text/xml" or "application/xml")
                {
                    if (method == HttpMethod.Head)
                    {
                        method = HttpMethod.Get;
                        redirects--;
                        continue;
                    }
                    var signature = await CheckMediaSignatureAsync(response, ct);
                    if (!signature.IsMedia)
                        return null;
                    manifestKind ??= signature.Kind;
                }
                else if (!IsMediaType(mediaType) && !(IsMediaExtension(current) &&
                    mediaType is null or "application/octet-stream" or "application/xml" or "text/xml" or "text/plain"))
                    return null;

                var candidate = new MediaCandidate(current.AbsoluteUri, null, null, null, null, NoHeaders, MediaFormats.Expiry(current.AbsoluteUri));
                if (manifestKind is { } kind)
                    candidate = await proxy.InspectAdaptiveAsync(candidate, kind, ct);
                return new ResolvedMedia(source.AbsoluteUri, current.IdnHost, [candidate], false);
            }
        }
        throw new ResolveException(ResolveError.Unsupported, "Слишком много перенаправлений видеоссылки.");
    }

    private static async Task<(bool IsMedia, AdaptiveManifestKind? Kind)> CheckMediaSignatureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[512];
        int length;
        try { length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, ct); }
        catch (IOException) { throw NetworkFault.Error(ResolveError.ServerUnreachable); }
        var bytes = buffer.AsSpan(0, length);
        var text = bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? bytes[3..] : bytes;
        while (!text.IsEmpty && text[0] is 9 or 10 or 13 or 32)
            text = text[1..];
        if (text.StartsWith("#EXTM3U"u8))
            return (true, AdaptiveManifestKind.Hls);
        if (text.StartsWith("<MPD"u8) || text.StartsWith("<?xml"u8) && text.IndexOf("<MPD"u8) >= 0)
            return (true, AdaptiveManifestKind.Dash);
        return (bytes.StartsWith("OggS"u8) || bytes.StartsWith("FLV"u8) ||
               (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("AVI "u8)) ||
               bytes.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) ||
               (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8)), null);
    }

    internal static bool IsMediaExtension(Uri uri) =>
        PublisherMseManifest.HasPath(uri) ||
        VideoExtensions.Contains(Path.GetExtension(uri.AbsolutePath), StringComparer.OrdinalIgnoreCase) ||
        ManifestExtensions.Contains(Path.GetExtension(uri.AbsolutePath), StringComparer.OrdinalIgnoreCase);

    private static bool IsMediaType(string? contentType) =>
        contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ||
        contentType is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "application/dash+xml" or "audio/mpegurl" or "audio/x-mpegurl" or "audio/vnd.apple.mpegurl" or PublisherMseManifest.ContentType;

    public static ResolveException HttpError(HttpStatusCode code) => (int)code switch
    {
        401 => new(ResolveError.AccessDenied, "Сервер требует авторизацию (HTTP 401)."),
        403 => new(ResolveError.AccessDenied, "Сервер отказал в доступе (HTTP 403). Этот код не объясняет причину отказа."),
        451 => new(ResolveError.AccessDenied, "Сервер сообщил об ограничении доступа по юридическим причинам (HTTP 451)."),
        404 or 410 => new(ResolveError.HttpNotFound, $"Видео недоступно (HTTP {(int)code})."),
        408 or 504 => new(ResolveError.Timeout, $"Время ожидания сервера истекло (HTTP {(int)code})."),
        429 => new(ResolveError.RateLimited, "Сайт временно ограничил число запросов (HTTP 429)."),
        >= 500 => new(ResolveError.HttpServer, $"Видеосервер временно недоступен (HTTP {(int)code})."),
        _ => new(ResolveError.Unsupported, $"Сервер не предоставил видеопоток (HTTP {(int)code}).")
    };

    private static async Task<(ResolvedMedia Media, bool CanEnrichHtml)> ExtractAsync(string executable, List<string> args, Uri source,
        VideoQuality quality, GuardedMediaProxy proxy, CancellationToken ct)
    {
        var response = await SafeProcess.RunAsync(executable, [.. args, "--", source.AbsoluteUri],
            proxy.ProxyUrl, 24 * 1024 * 1024, ct);
        if (response.Code != 0)
        {
            var error = ExtractorError(response.StandardError);
            if (error.Reason is ResolveError.Network or ResolveError.HttpServer or ResolveError.ServerUnreachable &&
                proxy.LastNetworkFailure is { } failure)
                throw failure;
            if (error.Reason == ResolveError.RateLimited)
                throw GuardedMediaProxy.RateLimitError(proxy.LastRetryAt ?? proxy.NoteNativeRateLimit());
            throw error;
        }
        try
        {
            using var metadata = JsonDocument.Parse(response.StandardOutput, new JsonDocumentOptions { MaxDepth = 64 });
            var root = metadata.RootElement;
            var media = MediaFormats.Select(source.AbsoluteUri, root, quality);
            var generic = root.TryGetProperty("extractor_key", out var key) && key.ValueKind == JsonValueKind.String &&
                string.Equals(key.GetString(), "Generic", StringComparison.OrdinalIgnoreCase);
            return (media, generic && !MediaFormats.HasProtectedFormats(root));
        }
        catch (JsonException)
        {
            throw new ResolveException(ResolveError.Unsupported, "Источник вернул нечитаемые метаданные.");
        }
    }

    private const string GenericMarker = "GenericExtractorWasUsed";

    private static bool WasGeneric(ResolveException ex) => ex.Data.Contains(GenericMarker);

    internal static ResolveException ExtractorError(string stderr)
    {
        // Never expose child output; extractor errors may contain tokens and complete URLs.
        // Earlier optional requests can fail without causing the terminal failure.
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var terminal = Array.FindLast(lines, line => line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase));
        var error = (terminal ?? stderr).ToLowerInvariant();
        var httpCode = Regex.Match(error, @"\bhttp(?:/\d(?:\.\d)?)?(?:\s+(?:error|status(?:\s+code)?))?[\s:]+([45][0-9]{2})\b");
        if (httpCode.Success && int.TryParse(httpCode.Groups[1].Value, out var code))
            return HttpError((HttpStatusCode)code);
        if (error.Contains("drm"))
            return new ResolveException(ResolveError.AccessDenied, "Источник сообщил, что поток защищён DRM.");
        if (error.Contains("captcha"))
            return new ResolveException(ResolveError.AccessDenied, "Сайт запросил CAPTCHA. Откройте исходную страницу в браузере.");
        if (error.Contains("confirm you") && error.Contains("bot"))
            return new ResolveException(ResolveError.AccessDenied,
                "Сайт потребовал проверку браузера при автоматическом запросе. Откройте исходную страницу в браузере.");
        if (error.Contains("not available in your country"))
            return new ResolveException(ResolveError.AccessDenied, "Источник сообщил о региональном ограничении доступности видео.");
        if (error.Contains("paywall") || error.Contains("members-only"))
            return new ResolveException(ResolveError.AccessDenied, "Источник требует подписку или платный доступ.");
        if (error.Contains("sign in") || error.Contains("sign-in") || error.Contains("login") || error.Contains("private video"))
            return new ResolveException(ResolveError.AccessDenied, "Источник требует входа или разрешения на просмотр закрытого видео.");
        if (error.Contains("timed out") || error.Contains("timeout"))
            return new ResolveException(ResolveError.Timeout, "Истекло время ожидания данных источника.");
        if (error.Contains("ejs") || error.Contains("javascript runtime") || error.Contains("signature solving"))
            return new ResolveException(ResolveError.MissingDependency, "Для источника требуется совместимый Deno или Node.js и актуальный yt-dlp с EJS.");
        if (error.Contains("certificate") || error.Contains("tls handshake") || error.Contains("sslerror"))
            return NetworkFault.Error(ResolveError.Tls);
        if (error.Contains("name resolution")) return NetworkFault.Error(ResolveError.DnsTemporary);
        if (error.Contains("network") || error.Contains("connection") || error.Contains("remote end closed"))
            return NetworkFault.Error(ResolveError.ServerUnreachable);
        if (error.Contains("requested format") || error.Contains("no video formats"))
            return new ResolveException(ResolveError.NoFormats, "Источник не предоставил подходящий формат.");
        var unsupported = new ResolveException(ResolveError.Unsupported, "Не удалось найти открытый видеопоток на этой странице.");
        if (error.Contains("generic]") || error.Contains("unsupported url"))
            unsupported.Data[GenericMarker] = true;
        return unsupported;
    }
}
