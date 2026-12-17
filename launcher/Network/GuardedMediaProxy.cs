using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

// A per-operation loopback proxy. Every new destination is resolved and pinned
// before connecting. TLS stays end-to-end between the client and origin.
public sealed partial class GuardedMediaProxy : IDisposable
{
    private const int MaxHeaders = 32 * 1024;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connections = new(32);
    private readonly NetworkAddressPolicy policy;
    private readonly bool useSystemProxy;
    private readonly X509ChainPolicy? resolverTrust;
    private readonly PinnedAddresses pins;
    private long attempt;
    private readonly object failureLock = new();
    private ResolveException? lastNetworkFailure;
    private int attemptGeneration;

    public bool NetworkChangedSinceAttempt => pins.Generation != Volatile.Read(ref attemptGeneration);
    public ResolveException? LastNetworkFailure { get { lock (failureLock) return lastNetworkFailure; } }

    public void BeginNetworkAttempt()
    {
        lock (failureLock)
        {
            attempt++;
            lastNetworkFailure = null;
            Volatile.Write(ref attemptGeneration, pins.Generation);
        }
        Interlocked.Exchange(ref publisherMp4, null)?.Revoke();
    }

    private void SetFailure(long requestAttempt, ResolveException? error)
    {
        lock (failureLock)
            if (attempt == requestAttempt) lastNetworkFailure = error;
    }

    public void RefreshConnections() => pins.Refresh();
    private void OnNetworkChanged(object? sender, EventArgs args) => RefreshConnections();
    internal Task<IPAddress[]> CheckAddressAsync(Uri uri, CancellationToken ct) => IsManifestHost(uri)
        ? throw new ResolveException(ResolveError.UnsafeAddress, "Адрес зарезервирован для текущего сеанса проигрывателя.")
        : pins.GetAsync(uri, ct);
    private readonly Uri? manualProxy;
    private readonly Task acceptLoop;
    private int disposed;

    private static readonly OriginRateLimits RateLimits = new();
    private static readonly OriginRateLimits ServicePauses = new();

    private readonly object rateLock = new();
    private DateTimeOffset observedUntil;
    private DateTimeOffset nativeUntil;
    private int rateReports;

    public DateTimeOffset? GetRetryAt(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;
        return RetryAt(uri);
    }

    public ResolveException? GetPendingFailure(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        if (RetryAt(uri) is { } retry) return RateLimitError(retry);
        return ServicePauses.Get(uri) is { } until ? ServicePause(until) : null;
    }

    private static ResolveException ServicePause(DateTimeOffset until) => new(ResolveError.HttpServer,
        $"Видеосервер временно недоступен (HTTP 503). Следующая попытка с {until.UtcDateTime:yyyy-MM-dd HH:mm:ss 'UTC'}.")
        { RetryAtUtc = until };

    internal ResolveException ResponseError(Uri target, HttpStatusCode code, string? retry)
    {
        if ((int)code == 429)
            return RateLimitError(RecordRateLimit(target, retry, TimeSpan.FromSeconds(1)));
        if ((int)code == 503 && !string.IsNullOrWhiteSpace(retry))
            return ServicePause(ServicePauses.Record(target, retry, TimeSpan.FromSeconds(1)));
        return UniversalLinkResolver.HttpError(code);
    }

    private DateTimeOffset? RetryAt(Uri target)
    {
        var origin = RateLimits.Get(target);
        lock (rateLock)
            return nativeUntil > DateTimeOffset.UtcNow && (!origin.HasValue || nativeUntil > origin.Value) ? nativeUntil : origin;
    }

    public DateTimeOffset? LastRetryAt
    {
        get { lock (rateLock) return observedUntil > DateTimeOffset.UtcNow ? observedUntil : null; }
    }

    // Native TLS can report HTTP 429 for an unknown CDN, subtitle or audio origin.
    // Keep that cooldown inside this playback operation without attributing it to the page.
    public DateTimeOffset NoteNativeRateLimit()
    {
        lock (rateLock)
        {
            if (nativeUntil <= DateTimeOffset.UtcNow)
            {
                rateReports = Math.Min(5, rateReports + 1);
                nativeUntil = DateTimeOffset.UtcNow.AddSeconds(1 << rateReports);
            }
            return Remember(nativeUntil);
        }
    }

    private DateTimeOffset Remember(DateTimeOffset until)
    {
        lock (rateLock)
            if (until > observedUntil) observedUntil = until;
        return until;
    }

    internal DateTimeOffset RecordRateLimit(Uri target, string? retryAfter, TimeSpan minimum) =>
        Remember(RateLimits.Record(target, retryAfter, minimum));

    public static ResolveException RateLimitError(DateTimeOffset until)
    {
        var error = new ResolveException(ResolveError.RateLimited,
            $"Сервер ограничил число запросов (HTTP 429). Следующая попытка с {until.UtcDateTime:yyyy-MM-dd HH:mm:ss 'UTC'} ({OriginRateLimits.SecondsRemaining(until)} с).") { RetryAtUtc = until };
        return error;
    }

    public static DateTimeOffset? RetryTime(ResolveException error) =>
        error.RetryAtUtc;

    public string ProxyUrl { get; }

    public static GuardedMediaProxy Start(string? upstream = null) =>
        new(new NetworkAddressPolicy(), upstream, useSystemProxy: true);

    internal GuardedMediaProxy(NetworkAddressPolicy policy, string? upstream = null, bool useSystemProxy = false,
        X509ChainPolicy? testTrust = null)
    {
        this.policy = policy;
        this.useSystemProxy = useSystemProxy;
        resolverTrust = testTrust;
        pins = new PinnedAddresses(policy, lifetime.Token);
        if (!string.IsNullOrWhiteSpace(upstream))
            manualProxy = ParseUpstream(upstream);

        listener.Start();
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        ProxyUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        acceptLoop = RunAsync(lifetime.Token);
    }

    public static bool IsValidManualProxy(string value)
    {
        try { _ = ParseUpstream(value); return true; }
        catch (ResolveException) { return false; }
    }

    private static Uri ParseUpstream(string value)
    {
        var uri = NetworkAddressPolicy.Parse(value);
        if (uri.Scheme != "http" || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ResolveException(ResolveError.InvalidInput, "Введите адрес HTTP-прокси в формате http://сервер:порт.");
        return uri;
    }

    internal HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(ProxyUrl),
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static readonly HttpRequestOptionsKey<bool> ConnectionAttempted = new("UaiMediaConnectionAttempted");

    internal HttpClient CreateResolverHttpClient()
    {
        // HttpClient still performs hostname validation and TLS. ConnectCallback selects the same
        // public IP and upstream route as the guarded native proxy, without losing faults in a 502.
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            // Each discovery request owns its socket. Native playback keeps its long-lived stream.
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, ct) =>
            {
                var request = context.InitialRequestMessage;
                lock (request.Options)
                {
                    if (request.Options.TryGetValue(ConnectionAttempted, out _))
                        throw NetworkFault.Error(ResolveError.ServerUnreachable);
                    request.Options.Set(ConnectionAttempted, true);
                }
                var socket = await OpenAsync(request.RequestUri!, ct);
                return socket.GetStream();
            }
        };
        if (resolverTrust is not null)
            handler.SslOptions.CertificateChainPolicy = resolverTrust.Clone();
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                if (!connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = ServeAsync(client, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var replied = false;
            var id = Interlocked.Read(ref attempt);
            try
            {
                var clientStream = client.GetStream();
                using var setupTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setupTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                var setup = setupTimeout.Token;

                var header = await ReadHeaderAsync(clientStream, setup);
                var request = ParseRequest(header);
                if (IsManifestHost(request.Target))
                {
                    if (!await TryServePublisherAsync(request, clientStream, ct, () => replied = true))
                        await ServeManifestAsync(request, clientStream, setup);
                    return;
                }
                if (RetryAt(request.Target) is { } deadline)
                {
                    Remember(deadline);
                    var rejection = $"HTTP/1.1 429 Too Many Requests\r\nRetry-After: {OriginRateLimits.SecondsRemaining(deadline)}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
                    await clientStream.WriteAsync(Encoding.ASCII.GetBytes(rejection), setup);
                    return;
                }
                using var server = await OpenAsync(request.Target, setup);
                SetFailure(id, null);
                var serverStream = server.GetStream();

                if (request.Tunnel)
                {
                    await clientStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), setup);
                    replied = true;
                    using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var upload = clientStream.CopyToAsync(serverStream, relay.Token);
                    var download = serverStream.CopyToAsync(clientStream, relay.Token);
                    await Task.WhenAny(upload, download);
                    await relay.CancelAsync();
                    await ObserveRelayAsync(upload);
                    await ObserveRelayAsync(download);
                }
                else
                {
                    // A single request per plain HTTP connection. Report an
                    // origin that disconnects without ever sending a response.
                    await serverStream.WriteAsync(Encoding.Latin1.GetBytes(request.Header!), setup);
                    await CopyBodyAsync(clientStream, serverStream, request.BodyBytes, setup);
                    await RelayResponseHeadersAsync(serverStream, clientStream, request.Target, id, setup);
                    replied = true;
                    await serverStream.CopyToAsync(clientStream, ct);
                }
            }
            catch (Exception ex) when (ex is ResolveException or IOException or SocketException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                    SetFailure(id, ex as ResolveException ?? NetworkFault.Error(NetworkChangedSinceAttempt ?
                        ResolveError.NetworkChanged : ex is OperationCanceledException ? ResolveError.Timeout : ResolveError.ServerUnreachable));
                if (!replied && !ct.IsCancellationRequested)
                {
                    var quota = ex is ResolveException { RetryAtUtc: { } until } ? OriginRateLimits.SecondsRemaining(until) : null;
                    var code = ex is ResolveException { Reason: ResolveError.HttpServer } ? "503 Service Unavailable" :
                        quota is not null ? "429 Too Many Requests" :
                        ex is ResolveException { Reason: ResolveError.UnsafeAddress or ResolveError.AccessDenied } ? "403 Forbidden" :
                        ex is ResolveException { Reason: ResolveError.InvalidInput } ? "400 Bad Request" :
                        ex is OperationCanceledException ? "504 Gateway Timeout" : "502 Bad Gateway";
                    try
                    {
                        var retry = quota is null ? "" : $"Retry-After: {quota}\r\n";
                        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {code}\r\n{retry}Content-Length: 0\r\nConnection: close\r\n\r\n");
                        await client.GetStream().WriteAsync(response, ct);
                    }
                    catch (IOException) { }
                    catch (OperationCanceledException) { }
                }
            }
            finally { connections.Release(); }
        }
    }

    private Uri? SelectUpstream(Uri target)
    {
        if (manualProxy is not null)
            return manualProxy;
        var systemProxy = useSystemProxy ? HttpClient.DefaultProxy : null;
        if (systemProxy is null || systemProxy.IsBypassed(target))
            return null;
        var upstream = systemProxy.GetProxy(target);
        if (upstream == target || upstream is null)
            return null;
        return ParseUpstream(upstream.AbsoluteUri);
    }

    private async Task<TcpClient> OpenAsync(Uri target, CancellationToken ct)
    {
        var generation = pins.Generation;
        if (GetPendingFailure(target.AbsoluteUri) is { } held) throw held;
        var addresses = await CheckAddressAsync(target, ct);
        Uri? upstream;
        try { upstream = SelectUpstream(target); }
        catch (Exception ex) when (ex is ResolveException or HttpRequestException or InvalidOperationException or System.Net.Sockets.SocketException)
        { throw NetworkFault.Error(ResolveError.SystemProxy); }

        if (upstream is not null && GetPendingFailure(upstream.AbsoluteUri) is { } proxyPause)
        {
            if (proxyPause.Reason == ResolveError.RateLimited && proxyPause.RetryAtUtc is { } pause) Remember(pause);
            throw proxyPause;
        }
        var proxyError = manualProxy is null ? ResolveError.SystemProxy : ResolveError.ManualProxy;
        ResolveError? last = null;
        var attempted = 0;
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TimeSpan.FromSeconds(12));
        // Alternate families early so an unreachable first IPv6 route cannot consume the whole operation.
        var firstFamily = addresses[0].AddressFamily;
        var primary = addresses.Where(a => a.AddressFamily == firstFamily).ToArray();
        var secondary = addresses.Where(a => a.AddressFamily != firstFamily).ToArray();
        for (var index = 0; index < Math.Max(primary.Length, secondary.Length); index++)
        {
            foreach (var address in new[] { primary.ElementAtOrDefault(index), secondary.ElementAtOrDefault(index) }.OfType<IPAddress>())
            {
                ct.ThrowIfCancellationRequested();
                if (total.IsCancellationRequested || attempted++ >= 6) break;
                using var trial = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                trial.CancelAfter(TimeSpan.FromSeconds(addresses.Length == 1 ? 12 : 3));
                TcpClient? server = null;
                try
                {
                    server = upstream is null ? new TcpClient(address.AddressFamily) : new TcpClient();
                    if (upstream is null)
                        await server.ConnectAsync(address, target.Port, trial.Token);
                    else
                    {
                        try { await server.ConnectAsync(upstream.IdnHost, upstream.Port, trial.Token); }
                        catch (SocketException) { throw NetworkFault.Error(proxyError); }
                        var authority = address.AddressFamily == AddressFamily.InterNetworkV6
                            ? $"[{address}]:{target.Port}" : $"{address}:{target.Port}";
                        var stream = server.GetStream();
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n"), trial.Token);
                        var response = await ReadHeaderAsync(stream, trial.Token);
                        var headers = response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        var status = headers[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                        if (status.Length >= 2 && status[1] is "429" or "503")
                        {
                            var retry = headers.Skip(1).FirstOrDefault(line => line.StartsWith("Retry-After:", StringComparison.OrdinalIgnoreCase));
                            throw ResponseError(upstream, status[1] == "429" ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable,
                                retry?["Retry-After:".Length..].Trim());
                        }
                        if (status.Length < 2 || status[1] != "200")
                            throw NetworkFault.Error(proxyError);
                    }
                    if (generation != pins.Generation) throw NetworkFault.Error(ResolveError.NetworkChanged);
                    return server;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { last = upstream is null ? ResolveError.Timeout : proxyError; }
                catch (SocketException ex)
                { last = upstream is null ? NetworkFault.Connect(ex, address.AddressFamily) : proxyError; }
                catch (IOException) when (upstream is not null)
                { last = proxyError; }
                catch { server?.Dispose(); throw; }
                server?.Dispose();
            }
            if (total.IsCancellationRequested || attempted >= 6) break;
        }
        ct.ThrowIfCancellationRequested();
        throw NetworkFault.Error(generation != pins.Generation ? ResolveError.NetworkChanged :
            !policy.IsOnline() ? ResolveError.Offline : last ?? ResolveError.ServerUnreachable);
    }

    private sealed record ProxyRequest(Uri Target, bool Tunnel, string? Header, long BodyBytes, string Method, string? Range = null);

    private static ProxyRequest ParseRequest(string header)
    {
        var lines = header.Split("\r\n", StringSplitOptions.None);
        var parts = lines[0].Split(' ', 3);
        if (parts.Length != 3 || parts[2] is not ("HTTP/1.0" or "HTTP/1.1"))
            throw InvalidRequest();
        if (parts[0] == "CONNECT")
        {
            if (parts[1].IndexOfAny(['/', '?', '#']) >= 0)
                throw InvalidRequest();
            var target = NetworkAddressPolicy.Parse("https://" + parts[1]);
            return new ProxyRequest(target, true, null, 0, parts[0]);
        }

        if (parts[0] is not ("GET" or "HEAD" or "POST" or "OPTIONS"))
            throw InvalidRequest();
        var uri = NetworkAddressPolicy.Parse(parts[1]);
        if (uri.Scheme != "http")
            throw InvalidRequest();
        var outbound = new StringBuilder($"{parts[0]} {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Authority}\r\nConnection: close\r\n");
        long? length = null;
        string? range = null;
        string[] hopHeaders = ["Host", "Connection", "Proxy-Connection", "Proxy-Authorization", "Keep-Alive", "Upgrade", "Expect"];
        foreach (var line in lines.Skip(1).TakeWhile(line => line.Length != 0))
        {
            var split = line.IndexOf(':');
            if (split <= 0 || line.Any(c => char.IsControl(c) && c != '\t'))
                throw InvalidRequest();
            var name = line[..split];
            if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                throw InvalidRequest();
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                throw InvalidRequest();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (length is not null || !long.TryParse(line[(split + 1)..].Trim(), out var value) || value is < 0 or > 8_388_608)
                    throw InvalidRequest();
                length = value;
            }
            if (name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                range = range is null ? line[(split + 1)..].Trim() : "";
            if (!hopHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
                outbound.Append(line).Append("\r\n");
        }
        return new ProxyRequest(uri, false, outbound.Append("\r\n").ToString(), length ?? 0, parts[0], range);
    }

    private static ResolveException InvalidRequest() => new(ResolveError.InvalidInput, "Некорректный запрос прокси.");

    private async Task RelayResponseHeadersAsync(Stream server, Stream client, Uri origin, long attemptId, CancellationToken ct)
    {
        var bytes = new byte[MaxHeaders];
        var count = 0;
        while (true)
        {
            var end = bytes.AsSpan(0, count).IndexOf("\r\n\r\n"u8);
            if (end < 0 && count < bytes.Length)
            {
                var read = await server.ReadAsync(bytes.AsMemory(count, Math.Min(8192, bytes.Length - count)), ct);
                if (read == 0)
                    throw new IOException("Incomplete origin response headers.");
                count += read;
                continue;
            }

            // A read may contain 103 + final headers + initial body bytes.
            var headers = Encoding.Latin1.GetString(bytes, 0, end < 0 ? count : end).Split("\r\n");
            var status = headers[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var code = status.Length > 1 && int.TryParse(status[1], out var parsed) ? parsed : 0;
            if (code >= 400 && code < 600)
            {
                var retry = headers.Skip(1).FirstOrDefault(line => line.StartsWith("Retry-After:", StringComparison.OrdinalIgnoreCase));
                SetFailure(attemptId, ResponseError(origin, (HttpStatusCode)code, retry?["Retry-After:".Length..].Trim()));
            }
            if (end < 0 || code is < 100 or >= 200 or 101)
            {
                await client.WriteAsync(bytes.AsMemory(0, count), ct);
                return;
            }

            var consumed = end + 4;
            await client.WriteAsync(bytes.AsMemory(0, consumed), ct);
            count -= consumed;
            Buffer.BlockCopy(bytes, consumed, bytes, 0, count);
        }
    }

    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[MaxHeaders];
        for (var index = 0; index < bytes.Length; index++)
        {
            // Reading exactly through CRLF avoids swallowing the first TLS or
            // request-body bytes when the tunnel is opened.
            if (await stream.ReadAsync(bytes.AsMemory(index, 1), ct) == 0)
                throw new IOException("Incomplete request header.");
            if (index >= 3 && bytes[index] == '\n' && bytes[index - 1] == '\r' &&
                bytes[index - 2] == '\n' && bytes[index - 3] == '\r')
                return Encoding.Latin1.GetString(bytes, 0, index + 1);
        }
        throw InvalidRequest();
    }

    private static async Task CopyBodyAsync(Stream source, Stream destination, long remaining, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (remaining > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0)
                throw new IOException("Incomplete request body.");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private static async Task ObserveRelayAsync(Task task)
    {
        try { await task; }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        lifetime.Cancel();
        Interlocked.Exchange(ref publisherMp4, null)?.Revoke();
        listener.Stop();
        _ = acceptLoop.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
