using System.Net;
using System.Net.Sockets;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

// A per-operation loopback proxy. Every new destination is resolved and pinned
// before connecting. TLS stays end-to-end between the client and origin.
public sealed class GuardedMediaProxy : IDisposable
{
    private const int MaxHeaders = 32 * 1024;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connections = new(32);
    private readonly NetworkAddressPolicy policy;
    private readonly IWebProxy? systemProxy;
    private readonly Uri? manualProxy;
    private readonly Task acceptLoop;
    private int disposed;

    private static readonly OriginRateLimits RateLimits = new();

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
            $"Сервер ограничил число запросов (HTTP 429). Следующая попытка с {until.UtcDateTime:yyyy-MM-dd HH:mm:ss 'UTC'} ({OriginRateLimits.SecondsRemaining(until)} с).");
        error.Data["RetryAtUtc"] = until;
        return error;
    }

    public static DateTimeOffset? RetryTime(ResolveException error) =>
        error.Data["RetryAtUtc"] as DateTimeOffset?;

    public string ProxyUrl { get; }

    public static GuardedMediaProxy Start(string? upstream = null) =>
        new(new NetworkAddressPolicy(), upstream, useSystemProxy: true);

    internal GuardedMediaProxy(NetworkAddressPolicy policy, string? upstream = null, bool useSystemProxy = false)
    {
        this.policy = policy;
        if (string.IsNullOrWhiteSpace(upstream))
            systemProxy = useSystemProxy ? HttpClient.DefaultProxy : null;
        else
            manualProxy = ParseUpstream(upstream);

        listener.Start();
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
            try
            {
                var clientStream = client.GetStream();
                using var setupTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setupTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                var setup = setupTimeout.Token;

                var header = await ReadHeaderAsync(clientStream, setup);
                var request = ParseRequest(header);
                if (RetryAt(request.Target) is { } deadline)
                {
                    Remember(deadline);
                    var rejection = $"HTTP/1.1 429 Too Many Requests\r\nRetry-After: {OriginRateLimits.SecondsRemaining(deadline)}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
                    await clientStream.WriteAsync(Encoding.ASCII.GetBytes(rejection), setup);
                    return;
                }
                var publicAddresses = await policy.GetPublicAddressesAsync(request.Target, setup);
                var upstream = SelectUpstream(request.Target);
                using var server = await ConnectAsync(publicAddresses, request.Target.Port, upstream, setup);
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
                    await RelayResponseHeadersAsync(serverStream, clientStream, request.Target, setup);
                    replied = true;
                    await serverStream.CopyToAsync(clientStream, ct);
                }
            }
            catch (Exception ex) when (ex is ResolveException or IOException or SocketException or OperationCanceledException)
            {
                if (!replied && !ct.IsCancellationRequested)
                {
                    var code = ex is ResolveException { Reason: ResolveError.UnsafeAddress } ? "403 Forbidden" :
                        ex is ResolveException { Reason: ResolveError.InvalidInput } ? "400 Bad Request" :
                        ex is OperationCanceledException ? "504 Gateway Timeout" : "502 Bad Gateway";
                    try
                    {
                        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {code}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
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
        if (systemProxy is null || systemProxy.IsBypassed(target))
            return null;
        var upstream = systemProxy.GetProxy(target);
        if (upstream == target || upstream is null)
            return null;
        return ParseUpstream(upstream.AbsoluteUri);
    }

    private static async Task<TcpClient> ConnectAsync(IPAddress[] addresses, int port, Uri? upstream, CancellationToken ct)
    {
        foreach (var address in addresses)
        {
            var server = new TcpClient();
            try
            {
                if (upstream is null)
                    await server.ConnectAsync(address, port, ct);
                else
                {
                    await server.ConnectAsync(upstream.IdnHost, upstream.Port, ct);
                    var authority = address.AddressFamily == AddressFamily.InterNetworkV6
                        ? $"[{address}]:{port}" : $"{address}:{port}";
                    var stream = server.GetStream();
                    var request = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
                    await stream.WriteAsync(request, ct);
                    var response = await ReadHeaderAsync(stream, ct);
                    var firstLine = response.Split("\r\n", 2)[0].Split(' ', 3);
                    if (firstLine.Length < 2 || firstLine[1] != "200")
                        throw new IOException("Upstream proxy rejected the connection.");
                }

                return server;
            }
            catch (Exception ex) when (ex is SocketException or IOException) { server.Dispose(); }
            catch { server.Dispose(); throw; }
        }

        throw new IOException("Unable to reach the origin.");
    }

    private sealed record ProxyRequest(Uri Target, bool Tunnel, string? Header, long BodyBytes);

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
            return new ProxyRequest(target, true, null, 0);
        }

        if (parts[0] is not ("GET" or "HEAD" or "POST" or "OPTIONS"))
            throw InvalidRequest();
        var uri = NetworkAddressPolicy.Parse(parts[1]);
        if (uri.Scheme != "http")
            throw InvalidRequest();
        var outbound = new StringBuilder($"{parts[0]} {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Authority}\r\nConnection: close\r\n");
        long? length = null;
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
            if (!hopHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
                outbound.Append(line).Append("\r\n");
        }
        return new ProxyRequest(uri, false, outbound.Append("\r\n").ToString(), length ?? 0);
    }

    private static ResolveException InvalidRequest() => new(ResolveError.InvalidInput, "Некорректный запрос прокси.");

    private async Task RelayResponseHeadersAsync(Stream server, Stream client, Uri origin, CancellationToken ct)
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
            if (code == 429)
            {
                var retry = headers.Skip(1).FirstOrDefault(line => line.StartsWith("Retry-After:", StringComparison.OrdinalIgnoreCase));
                RecordRateLimit(origin, retry?["Retry-After:".Length..].Trim(), TimeSpan.FromSeconds(1));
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
        lifetime.Cancel();
        listener.Stop();
        _ = acceptLoop.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
