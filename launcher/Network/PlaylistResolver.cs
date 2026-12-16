using System.Net;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

public sealed class PlaylistResolver
{
    internal const int MaxEpisodes = 120;
    private readonly NetworkAddressPolicy addresses;
    private readonly Func<string, string, string?> findExecutable;
    private readonly UniversalLinkResolver argumentBuilder;
    private readonly TimeSpan timeout;

    public PlaylistResolver() : this(new NetworkAddressPolicy()) { }

    internal PlaylistResolver(NetworkAddressPolicy addresses, Func<string, string, string?>? executableLookup = null,
        TimeSpan? timeout = null)
    {
        this.addresses = addresses;
        findExecutable = executableLookup ?? new DependencyManager().FindExecutable;
        argumentBuilder = new UniversalLinkResolver(addresses, executableLookup: findExecutable);
        this.timeout = timeout ?? TimeSpan.FromSeconds(18);
    }

    public async Task<PlaylistInfo?> InspectAsync(string source, ResolverOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;
        uri = NetworkAddressPolicy.Parse(source.Trim());
        if (KnownSingle(uri))
            return null;

        var explicitList = ExplicitList(uri);
        var binary = findExecutable("yt-dlp", options.PlayerRoot);
        if (binary is null)
        {
            if (explicitList)
                throw new ResolveException(ResolveError.MissingDependency, "Для анализа списка выпусков нужен yt-dlp.");
            return null;
        }

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            using var proxy = new GuardedMediaProxy(addresses, options.Proxy, useSystemProxy: true);
            await proxy.CheckAddressAsync(uri, timer.Token);
            if (proxy.GetRetryAt(uri.AbsoluteUri) is { } deadline)
                throw GuardedMediaProxy.RateLimitError(deadline);
            var args = argumentBuilder.ExtractorArguments(options.PlayerRoot, proxy.ProxyUrl, MaxEpisodes + 1);
            var child = await SafeProcess.RunAsync(binary, [.. args, "--", uri.AbsoluteUri],
                proxy.ProxyUrl, 8 * 1024 * 1024, timer.Token);
            if (child.Code != 0)
            {
                var error = UniversalLinkResolver.ExtractorError(child.StandardError);
                if (error.Reason == ResolveError.RateLimited)
                    throw GuardedMediaProxy.RateLimitError(proxy.LastRetryAt ?? proxy.NoteNativeRateLimit());
                throw proxy.LastNetworkFailure ?? error;
            }
            using var json = JsonDocument.Parse(child.StandardOutput, new JsonDocumentOptions { MaxDepth = 32 });
            var playlist = Parse(json.RootElement, uri);
            if (playlist is null && explicitList)
                throw new ResolveException(ResolveError.NoFormats, "Источник не предоставил доступный список выпусков.");
            return playlist;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (explicitList)
                throw new ResolveException(ResolveError.Timeout, "Не удалось получить список выпусков за отведённое время.");
            return null;
        }
        catch (JsonException)
        {
            if (explicitList)
                throw new ResolveException(ResolveError.Unsupported, "Источник вернул нечитаемый список выпусков.");
            return null;
        }
        catch (ResolveException ex) when (!explicitList && ex.Reason is ResolveError.Unsupported or ResolveError.NoFormats or ResolveError.MissingDependency)
        {
            // A best-effort list probe cannot block the existing single-video resolver.
            return null;
        }
    }

    internal static bool KnownSingle(Uri uri)
    {
        if (UniversalLinkResolver.IsMediaExtension(uri))
            return true;
        if (IsAtHost(uri, "youtu.be"))
            return !HasQuery(uri, "list");
        if (IsAtHost(uri, "youtube.com"))
        {
            var path = uri.AbsolutePath;
            return (path.Equals("/watch", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/live/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase)) && !HasQuery(uri, "list");
        }
        return IsAtHost(uri, "rutube.ru") && uri.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) ||
            IsAtHost(uri, "vimeo.com") && uri.AbsolutePath.Trim('/').All(char.IsAsciiDigit) && uri.AbsolutePath.Length > 1;
    }

    private static bool ExplicitList(Uri uri)
    {
        if ((IsAtHost(uri, "youtube.com") || IsAtHost(uri, "youtu.be")) && HasQuery(uri, "list"))
            return true;
        return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part =>
            part.Equals("playlist", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("playlists", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("showcase", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("season", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("seasons", StringComparison.OrdinalIgnoreCase));
    }

    internal static PlaylistInfo? Parse(JsonElement json, Uri input)
    {
        var entries = Get(json, "entries");
        if (entries.ValueKind != JsonValueKind.Array)
            return null;
        if (Restricted(json))
            throw new ResolveException(ResolveError.AccessDenied, "Список выпусков требует входа, подписки или защищён DRM.");

        var title = Display(String(json, "title")) ?? "Список выпусков";
        var series = Display(String(json, "series"));
        var season = PositiveInt(json, "season_number");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var episodes = new List<PlaylistEpisode>();
        var truncated = entries.GetArrayLength() > MaxEpisodes || PositiveInt(json, "playlist_count") > MaxEpisodes;
        var ordinal = 0;
        foreach (var item in entries.EnumerateArray().Take(MaxEpisodes))
        {
            ordinal++;
            if (item.ValueKind != JsonValueKind.Object || Restricted(item) ||
                Get(item, "entries").ValueKind == JsonValueKind.Array ||
                String(item, "_type") is "playlist" or "multi_video" ||
                SourceOf(item, input) is not { } source || !seen.Add(source))
                continue;

            var episodeNumber = PositiveInt(item, "episode_number") ?? PositiveInt(item, "playlist_index") ??
                PositiveInt(item, "index") ?? ordinal;
            var itemTitle = Display(String(item, "title")) ?? Display(String(item, "episode")) ?? $"Выпуск {episodeNumber}";
            episodes.Add(new PlaylistEpisode(source, itemTitle, Display(String(item, "series")) ?? series,
                PositiveInt(item, "season_number") ?? season, episodeNumber, PositiveDuration(item)));
        }

        if (episodes.Count == 0)
        {
            if (entries.EnumerateArray().Take(MaxEpisodes).Any(Restricted))
                throw new ResolveException(ResolveError.AccessDenied, "Доступные выпуски списка требуют авторизации или защищены.");
            return null;
        }
        return new PlaylistInfo(title, episodes, truncated);
    }

    private static string? SourceOf(JsonElement item, Uri input)
    {
        var candidate = String(item, "webpage_url") ?? String(item, "original_url") ?? String(item, "url");
        if (candidate is null)
            return null;

        // Some flat YouTube results contain a video ID in place of a URL.
        if ((IsAtHost(input, "youtube.com") || IsAtHost(input, "youtu.be")) && String(item, "ie_key") is "Youtube" &&
            ValidYoutubeId(candidate))
            return "https://www.youtube.com/watch?v=" + candidate;

        Uri link;
        try { link = NetworkAddressPolicy.Parse(candidate); }
        catch (ResolveException) { return null; }
        var host = link.IdnHost.TrimEnd('.');
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) ? !NetworkAddressPolicy.IsPublic(address) : !host.Contains('.')) ||
            HasSensitiveQuery(link) || MediaFormats.Expiry(link.AbsoluteUri).HasValue)
            return null;

        if (IsAtHost(link, "youtube.com") || IsAtHost(link, "youtu.be"))
        {
            var id = IsAtHost(link, "youtu.be") ? link.AbsolutePath.Trim('/') :
                link.AbsolutePath.Equals("/watch", StringComparison.OrdinalIgnoreCase) ? Query(link, "v") : null;
            if (id is not null && ValidYoutubeId(id))
                return "https://www.youtube.com/watch?v=" + id;
        }
        return link.GetLeftPart(UriPartial.Query);
    }

    private static bool ValidYoutubeId(string id) =>
        id.Length == 11 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool HasSensitiveQuery(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Any(item =>
        {
            var key = Uri.UnescapeDataString(item.Split('=', 2)[0]).ToLowerInvariant();
            return key.Length > 80 || key.StartsWith("x-amz-", StringComparison.Ordinal) ||
                key.StartsWith("x-goog-", StringComparison.Ordinal) ||
                key is "sig" or "signature" or "expire" or "expires" or "exp" or "policy" or "key" or "auth" or "hdnea" or "hdnts" ||
                key.Contains("token", StringComparison.Ordinal) || key.Contains("session", StringComparison.Ordinal) ||
                key.Contains("password", StringComparison.Ordinal) || key.Contains("cookie", StringComparison.Ordinal) ||
                key.Contains("auth", StringComparison.Ordinal) || key.Contains("signature", StringComparison.Ordinal);
        });

    private static bool HasQuery(Uri uri, string key) => Query(uri, key) is not null;

    private static string? Query(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && Uri.UnescapeDataString(pair[0]).Equals(key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[1]);
        }
        return null;
    }

    private static bool IsAtHost(Uri uri, string host)
    {
        var name = uri.IdnHost.TrimEnd('.');
        return name.Equals(host, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Restricted(JsonElement item) =>
        Get(item, "has_drm").ValueKind == JsonValueKind.True || Get(item, "is_drm_protected").ValueKind == JsonValueKind.True ||
        String(item, "availability") is "private" or "premium_only" or "subscriber_only" or "needs_auth";

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;

    private static string? String(JsonElement value, string key) =>
        Get(value, key) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;

    private static int? PositiveInt(JsonElement value, string key) =>
        Get(value, key) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt32(out var n) && n > 0 ? n : null;

    private static double? PositiveDuration(JsonElement value) =>
        Get(value, "duration") is { ValueKind: JsonValueKind.Number } item &&
        item.TryGetDouble(out var n) && double.IsFinite(n) && n is > 0 and <= 2_592_000 ? n : null;

    private static string? Display(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains("://", StringComparison.Ordinal) ||
            text.Contains("token=", StringComparison.OrdinalIgnoreCase) || text.Contains("cookie=", StringComparison.OrdinalIgnoreCase))
            return null;
        var display = new string(text.Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Take(180).ToArray()).Trim();
        return display.Length == 0 ? null : display;
    }
}
