using System.Net;
using System.Net.Sockets;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class TransportChecks
{
    internal static IEnumerable<(string Name, Func<Task> Run)> Tests()
    {
        foreach (var (error, online, expected) in new[]
        {
            (SocketError.HostNotFound, true, ResolveError.DnsNotFound),
            (SocketError.TryAgain, true, ResolveError.DnsTemporary),
            (SocketError.TimedOut, true, ResolveError.DnsTimeout),
            (SocketError.NetworkDown, false, ResolveError.Offline)
        })
            yield return ($"DNS observation {error} classifies as {expected}", async () =>
            {
                var policy = new NetworkAddressPolicy(lookup: (_, _) => throw new SocketException((int)error), available: () => online);
                await Reject(expected, () => policy.GetPublicAddressesAsync(new Uri("https://fixture.example/"), default));
            });

        yield return ("Independent DNS deadline and caller cancellation", async () =>
        {
            var policy = new NetworkAddressPolicy(lookup: async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            }, available: () => true, dnsTimeout: TimeSpan.FromMilliseconds(100));
            var uri = new Uri("https://fixture.example/");
            await Reject(ResolveError.DnsTimeout, () => policy.GetPublicAddressesAsync(uri, default));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { await policy.GetPublicAddressesAsync(uri, canceled.Token); }
            catch (OperationCanceledException) { return; }
            throw new Exception("Canceled DNS query was retried.");
        });

        yield return ("Real HTTP and native proxy share checked DNS pins across requests and recover after network change", async () =>
        {
            using var server = new LocalFixture();
            var lookups = 0;
            var policy = new NetworkAddressPolicy(IPAddress.IsLoopback, (host, _) =>
            {
                Interlocked.Increment(ref lookups);
                return host == "working.example" ? Task.FromResult(new[] { IPAddress.IPv6Loopback, IPAddress.Loopback }) :
                    throw new SocketException((int)SocketError.HostNotFound);
            }, () => true);
            using var proxy = new GuardedMediaProxy(policy);
            var resolver = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
            var url = server.BaseUrl.Replace("127.0.0.1", "working.example") + "/file.mp4";
            Task<ResolvedMedia> Open(string target) => resolver.ResolveOnceAsync(target, VideoQuality.Auto, new(Path.GetTempPath()), proxy, default);
            await Reject(ResolveError.DnsNotFound, () => Open(url.Replace("working.example", "unavailable.example")));
            await Open(url);
            using var native = proxy.CreateHttpClient();
            var bytes = await native.GetByteArrayAsync(url);
            if (bytes.Length != 3 || lookups != 2)
                throw new Exception($"Expected one lookup per domain. Received {lookups}.");
            proxy.RefreshConnections();
            if (!proxy.NetworkChangedSinceAttempt) throw new Exception("Lost network generation change.");
            await Open(url);
            if (lookups != 3 || proxy.NetworkChangedSinceAttempt) throw new Exception("New attempt retained stale pins.");
        });

        yield return ("Transient DNS recovers once through the public playback resolver", async () =>
        {
            using var origin = new LocalFixture();
            var requests = 0;
            var policy = new NetworkAddressPolicy(IPAddress.IsLoopback, (_, _) =>
                Interlocked.Increment(ref requests) == 1 ? throw new SocketException((int)SocketError.TryAgain) :
                    Task.FromResult(new[] { IPAddress.Loopback }), () => true);
            using var proxy = new GuardedMediaProxy(policy);
            var url = origin.BaseUrl.Replace("127.0.0.1", "recover.example") + "/file.mp4";
            var result = await new UniversalLinkResolver(policy).ResolveAsync(url, VideoQuality.Auto,
                new(Path.GetTempPath()), proxy, default);
            if (result.Candidates.Count != 1 || requests != 2 || origin.Requests.Values.Sum() != 1)
                throw new Exception("Failed DNS answer was retained or the origin was requested more than once.");
        });

        yield return ("DNS renewal rejects private answers and drops an obsolete in-flight resolution", async () =>
        {
            var answer = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = true;
            var policy = new NetworkAddressPolicy(lookup: (_, _) => first ? answer.Task : Task.FromResult(new[] {IPAddress.Loopback}));
            using var proxy = new GuardedMediaProxy(policy);
            var uri = new Uri("https://video.example/");
            var pending = proxy.CheckAddressAsync(uri, default);
            first = false;
            proxy.RefreshConnections();
            answer.SetResult([IPAddress.Parse("8.8.8.8")]);
            await Reject(ResolveError.NetworkChanged, () => pending);
            await Reject(ResolveError.UnsafeAddress, () => proxy.CheckAddressAsync(uri, default));
        });

        yield return ("Dead manual proxy and dead system proxy remain distinguishable from origin or TLS", async () =>
        {
            var policy = new NetworkAddressPolicy(IPAddress.IsLoopback, available: () => true);
            using var origin = new LocalFixture();
            using var offline = new TcpListener(IPAddress.Loopback, 0);
            offline.Start();
            var dead = $"http://127.0.0.1:{((IPEndPoint)offline.LocalEndpoint).Port}";
            offline.Stop();
            using var manual = new GuardedMediaProxy(policy, dead);
            var resolver = new UniversalLinkResolver(policy);
            Task<ResolvedMedia> Open(GuardedMediaProxy proxy, string url) =>
                resolver.ResolveOnceAsync(url + "/file.mp4", VideoQuality.Auto, new(Path.GetTempPath()), proxy, default);
            await Reject(ResolveError.ManualProxy, () => Open(manual, origin.BaseUrl));
            var previous = HttpClient.DefaultProxy;
            try
            {
                HttpClient.DefaultProxy = new WebProxy(dead);
                using var system = new GuardedMediaProxy(policy, useSystemProxy: true);
                await Reject(ResolveError.SystemProxy, () => Open(system, origin.BaseUrl));
            }
            finally { HttpClient.DefaultProxy = previous; }
            using var direct = new GuardedMediaProxy(policy);
            await Reject(ResolveError.ServerUnreachable, () => Open(direct, dead));
            using var untrusted = new LocalFixture(tls: true);
            await Reject(ResolveError.Tls, () => Open(direct, untrusted.BaseUrl));
        });

        yield return ("HTTP 503 Retry-After preserves its status and blocks a second upstream request", async () =>
        {
            using var server = new LocalFixture();
            var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
            using var proxy = new GuardedMediaProxy(policy);
            var url = server.BaseUrl + "/maintenance.mp4";
            var resolver = new UniversalLinkResolver(policy);
            await Reject(ResolveError.HttpServer, () => resolver.ResolveAsync(url, VideoQuality.Auto, new(Path.GetTempPath()), proxy, default));
            if (proxy.GetPendingFailure(url) is not { Reason: ResolveError.HttpServer, RetryAtUtc: { } until } ||
                until <= DateTimeOffset.UtcNow.AddSeconds(55) || proxy.GetRetryAt(url) != null)
                throw new Exception("HTTP 503 turned into a quota or lost Retry-After.");
            using var native = proxy.CreateHttpClient();
            using var second = await native.GetAsync(url);
            if ((int)second.StatusCode != 503 || second.Headers.RetryAfter?.Delta < TimeSpan.FromSeconds(55) ||
                server.Requests.Values.Sum() != 1) throw new Exception("Native retry reached unavailable origin.");
        });

        yield return ("Upstream CONNECT Retry-After gates proxy route without falsely rate-limiting the media origin", async () =>
        {
            using var limiting = new TcpListener(IPAddress.Loopback, 0);
            limiting.Start();
            var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)limiting.LocalEndpoint).Port}";
            var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
            using var guarded = new GuardedMediaProxy(policy, proxyUrl);
            using var origin = new LocalFixture();
            var resolver = new UniversalLinkResolver(policy);
            async Task Reply()
            {
                using var incoming = await limiting.AcceptTcpClientAsync();
                using var reader = new StreamReader(incoming.GetStream(), System.Text.Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                await incoming.GetStream().WriteAsync("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 120\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
            }
            var replied = Reply();
            Task<ResolvedMedia> Open() => resolver.ResolveOnceAsync(origin.BaseUrl + "/file.mp4", VideoQuality.Auto,
                new(Path.GetTempPath()), guarded, default);
            await Reject(ResolveError.RateLimited, Open);
            await replied.WaitAsync(TimeSpan.FromSeconds(5));
            await Reject(ResolveError.RateLimited, Open);
            if (guarded.LastRetryAt < DateTimeOffset.UtcNow.AddSeconds(110) || guarded.GetRetryAt(origin.BaseUrl) != null ||
                limiting.Pending() || !origin.Requests.IsEmpty)
                throw new Exception("Proxy rate limit was lost or wrongly attributed.");
        });

        yield return ("IPv4 and IPv6 routing failures have separate reasons", () =>
        {
            var failure = new SocketException((int)SocketError.NetworkUnreachable);
            if (NetworkFault.Connect(failure, AddressFamily.InterNetwork) != ResolveError.Ipv4Unavailable ||
                NetworkFault.Connect(failure, AddressFamily.InterNetworkV6) != ResolveError.Ipv6Unavailable)
                throw new Exception("Address-family diagnostic mismatch.");
            return Task.CompletedTask;
        });
    }

    private static async Task Reject(ResolveError error, Func<Task> operation)
    {
        try { await operation(); }
        catch (ResolveException ex) when (ex.Reason == error) { return; }
        throw new Exception($"Expected {error}.");
    }
}
