using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal abstract class AdaptiveManifest(Uri address)
{
    private const int MaxManifestBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public Uri Address { get; } = address;
    public abstract AdaptiveMediaCatalog Catalog { get; }
    public virtual IReadOnlyList<MediaSubtitle> DeferredSubtitles => [];
    public abstract Task<Uri> PrepareAsync(AdaptiveSelection selection, ManifestLease lease, GuardedMediaProxy proxy, CancellationToken token);

    public static AdaptiveManifestKind? Identify(Uri uri, string? contentType = null)
    {
        if (PublisherMseManifest.HasPath(uri) || contentType == PublisherMseManifest.ContentType)
            return AdaptiveManifestKind.Mse;
        if (contentType is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/mpegurl" or "audio/x-mpegurl" or "audio/vnd.apple.mpegurl" or "video/mpegurl")
            return AdaptiveManifestKind.Hls;
        if (contentType == "application/dash+xml")
            return AdaptiveManifestKind.Dash;
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".m3u8" => AdaptiveManifestKind.Hls,
            ".mpd" => AdaptiveManifestKind.Dash,
            _ => null
        };
    }

    public static async Task<AdaptiveManifest> LoadAsync(Uri uri, AdaptiveManifestKind kind, GuardedMediaProxy proxy, CancellationToken token)
    {
        if (kind == AdaptiveManifestKind.Mse)
            return await PublisherMseManifest.LoadCheckedAsync(uri, proxy, token);
        var (final, text) = await ReadAsync(uri, proxy, token);
        return kind switch
        {
            AdaptiveManifestKind.Hls => HlsManifest.Parse(final, text),
            AdaptiveManifestKind.Dash => DashManifest.Parse(final, text),
            _ => throw Unsupported()
        };
    }

    internal static async Task<(Uri Final, string Text)> ReadAsync(Uri start, GuardedMediaProxy proxy,
        CancellationToken token, bool sameOrigin = false)
    {
        var address = start;
        using var client = proxy.CreateResolverHttpClient();
        for (var redirects = 0; redirects < 5; redirects++)
        {
            token.ThrowIfCancellationRequested();
            if (proxy.GetPendingFailure(address.AbsoluteUri) is { } held)
                throw held;
            await proxy.CheckAddressAsync(address, token);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    address = Resolve(address, location.OriginalString);
                    if (sameOrigin && Uri.Compare(start, address, UriComponents.SchemeAndServer, UriFormat.UriEscaped,
                            StringComparison.OrdinalIgnoreCase) != 0)
                        throw Unsupported();
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw UniversalLinkResolver.ResponseError(address, response, proxy, HttpAccessTarget.Manifest);
                if (response.Content.Headers.ContentLength > MaxManifestBytes ||
                    response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                    throw Unsupported();

                using var body = await response.Content.ReadAsStreamAsync(token);
                var bytes = GC.AllocateUninitializedArray<byte>(MaxManifestBytes + 1);
                var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                if (length > MaxManifestBytes)
                    throw Unsupported();
                var offset = bytes.AsSpan(0, length).StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
                try { return (address, Utf8.GetString(bytes, offset, length - offset)); }
                catch (DecoderFallbackException) { throw Unsupported(); }
            }
            catch (HttpRequestException error) { throw NetworkFault.Http(error); }
            catch (IOException) { throw NetworkFault.Error(ResolveError.ServerUnreachable); }
        }
        throw Unsupported();
    }

    internal static Uri Resolve(Uri address, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 16_384 ||
            reference.Contains('\\') || reference.Any(char.IsControl) ||
            !Uri.TryCreate(address, reference, out var target))
            throw Unsupported();
        target = NetworkAddressPolicy.Parse(target.AbsoluteUri);
        if (GuardedMediaProxy.IsManifestHost(target) || address.Scheme == "https" && target.Scheme == "http")
            throw new ResolveException(ResolveError.UnsafeAddress, "Манифест содержит адрес, недопустимый для открытого воспроизведения.");
        return target;
    }

    internal static string Id(string kind, params string?[] values) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(kind + "\0" + string.Join("\0", values))));

    internal static string? Display(string? value)
    {
        var text = value is null ? null : new string(value.Where(c => !char.IsControl(c)).Take(128).ToArray()).Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    internal static ResolveException Unsupported() => new(ResolveError.Unsupported,
        "Этот манифест HLS/DASH нельзя безопасно воспроизвести. Откройте страницу в браузере.");

    internal static ResolveException Protected() => new(ResolveError.AccessDenied,
        "В манифесте видеопотока объявлено шифрование или DRM.");

    internal static ResolveException UnavailableSelection() => new(ResolveError.NoFormats,
        "Выбранное качество или аудиодорожка больше недоступны. Выберите другой вариант.");
}

internal sealed class ManifestLease
{
    internal sealed record Entry(string ContentType, Func<CancellationToken, Task<string>> Read,
        Func<CancellationToken, Task>? Prefetch = null);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, Entry> Entries => entries;
    internal PublisherMp4Lease? PublisherMp4 { get; private set; }

    internal Uri AddPublisherMp4(PublisherMp4Lease stream)
    {
        PublisherMp4 = stream;
        return new Uri("http://" + GuardedMediaProxy.ManifestHost + stream.Path);
    }

    public Uri Add(AdaptiveManifestKind kind, Func<CancellationToken, Task<string>> read)
    {
        var hls = kind == AdaptiveManifestKind.Hls;
        var path = '/' + Guid.NewGuid().ToString("N") + (hls ? ".m3u8" : ".mpd");
        entries.Add(path, new(hls ? "application/vnd.apple.mpegurl" : "application/dash+xml", read));
        return new Uri("http://" + GuardedMediaProxy.ManifestHost + path);
    }

    public MediaSubtitle AddSubtitle(MediaSubtitle subtitle, GuardedMediaProxy proxy)
    {
        var source = NetworkAddressPolicy.Parse(subtitle.Url);
        var path = '/' + Guid.NewGuid().ToString("N") + ".vtt";
        string? cached = null;
        async Task Prefetch(CancellationToken token)
        {
            if (Volatile.Read(ref cached) is not null)
                return;
            var (_, text) = await AdaptiveManifest.ReadAsync(source, proxy, token, sameOrigin: true);
            if (!text.StartsWith("WEBVTT", StringComparison.Ordinal) ||
                text.Length > 6 && text[6] is not ('\r' or '\n' or ' ' or '\t'))
                throw AdaptiveManifest.Unsupported();
            Volatile.Write(ref cached, text);
        }
        entries.Add(path, new("text/vtt; charset=utf-8",
            _ => Task.FromResult(Volatile.Read(ref cached) ?? throw AdaptiveManifest.UnavailableSelection()), Prefetch));
        return subtitle with { PlaybackUrl = "http://" + GuardedMediaProxy.ManifestHost + path };
    }
}

public sealed partial class GuardedMediaProxy
{
    internal const string ManifestHost = "universal-stream.invalid";
    private static readonly IReadOnlyDictionary<string, string> NoAdaptiveHeaders = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, ManifestLease.Entry>? manifests;

    internal static bool IsManifestHost(Uri uri) =>
        uri.IdnHost.TrimEnd('.').Equals(ManifestHost, StringComparison.OrdinalIgnoreCase);

    internal async Task<MediaCandidate> InspectAdaptiveAsync(MediaCandidate candidate, AdaptiveManifestKind kind, CancellationToken token)
    {
        var manifest = await AdaptiveManifest.LoadAsync(NetworkAddressPolicy.Parse(candidate.Video), kind, this, token);
        return candidate with { Adaptive = manifest.Catalog };
    }

    public async Task<MediaCandidate> PrepareAdaptiveAsync(MediaCandidate candidate, AdaptiveSelection selection, CancellationToken token)
    {
        if (candidate.Adaptive is not { } catalog)
            return selection is { VideoId: null, AudioId: null } ? candidate : throw AdaptiveManifest.UnavailableSelection();

        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        setup.CancelAfter(TimeSpan.FromSeconds(15));
        var lease = new ManifestLease();
        try
        {
            var manifest = await AdaptiveManifest.LoadAsync(NetworkAddressPolicy.Parse(candidate.Video), catalog.Kind, this, setup.Token);
            var selected = manifest.Catalog.Video.FirstOrDefault(video => video.Id == selection.VideoId);
            if (selection.VideoId is not null && selected is null)
                throw AdaptiveManifest.UnavailableSelection();
            var address = await manifest.PrepareAsync(selection, lease, this, setup.Token);
            var deferred = manifest.DeferredSubtitles.Select(subtitle => lease.AddSubtitle(subtitle, this)).ToArray();
            setup.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref manifests, lease.Entries);
            Interlocked.Exchange(ref publisherMp4, lease.PublisherMp4)?.Revoke();
            return candidate with { Video = address.AbsoluteUri, Width = selected?.Width ?? candidate.Width,
                Height = selected?.Height ?? candidate.Height, Headers = NoAdaptiveHeaders, AudioHeaders = null,
                DeferredSubtitles = deferred };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw NetworkFault.Error(ResolveError.Timeout);
        }
    }

    public async Task PrefetchDeferredSubtitleAsync(string address, CancellationToken token)
    {
        var snapshot = Volatile.Read(ref manifests);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || !uri.IsDefaultPort || !IsManifestHost(uri) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
            snapshot is null || !snapshot.TryGetValue(uri.AbsolutePath, out var item) || item.Prefetch is null)
            throw AdaptiveManifest.UnavailableSelection();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        try { await item.Prefetch(budget.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw NetworkFault.Error(ResolveError.Timeout);
        }
    }

    private async Task ServeManifestAsync(ProxyRequest request, NetworkStream stream, CancellationToken token)
    {
        var valid = request.Target.Scheme == "http" && request.Target.IsDefaultPort &&
            request.Target.Host.Equals(ManifestHost, StringComparison.OrdinalIgnoreCase) &&
            request.Target.Query.Length == 0 && request.Target.Fragment.Length == 0 &&
            request.Method is "GET" or "HEAD" && request.BodyBytes == 0;
        var snapshot = Volatile.Read(ref manifests);
        if (!valid || snapshot is null || !snapshot.TryGetValue(request.Target.AbsolutePath, out var item))
        {
            await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nCache-Control: no-store\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
            return;
        }
        var body = Encoding.UTF8.GetBytes(await item.Read(token));
        var header = $"HTTP/1.1 200 OK\r\nContent-Type: {item.ContentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
        if (request.Method == "GET")
            await stream.WriteAsync(body, token);
    }
}
