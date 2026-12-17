using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class PublisherMseChecks
{
    private const string Manifest = "/fixture.uap-mse.json";
    private const string Mime = "application/vnd.ultimateaiplayer.mse+json";
    private static readonly NetworkAddressPolicy Policy = new(IPAddress.IsLoopback);
    // Synthetic FFmpeg fixture: 16x16 black H.264 frames at 4 fps plus silent AAC,
    // with two keyframe fragments and default-base-is-moof.
    private static readonly byte[] Clip = ReadClip();
    private static readonly byte[][] Parts = [Clip[..1248], Clip[1248..2172], Clip[2172..]];
    private static readonly string[] Paths = ["/parts/init.mp4", "/parts/first.m4s", "/parts/second.m4s"];

    internal static IEnumerable<(string Name, Func<Task> Run)> Tests()
    {
        yield return ("Authored MediaSource plan offers a seekable and isolated anonymous lease", Ranges);
        yield return ("Overlapping native seek ranges wait for an available bounded reader", ReaderTurnover);
        yield return ("HTML5 only offers an authored MediaSource plan declared on its own video", PageDeclaration);
        yield return ("Authored MediaSource plan rejects cross-origin, credentialed and malformed documents", RefusePlans);
        yield return ("Authored MediaSource plan and segment redirects are not followed", Redirects);
        yield return ("Authored MediaSource lease exposes no invalid, protected or mismatched part", RefuseParts);
    }

    private static async Task ReaderTurnover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var guard = new GuardedMediaProxy(Policy);
        var token = timeout.Token;
        var plan = PublisherMseManifest.Parse(new Uri("https://media.example" + Manifest), Plan().Bytes);
        var tracks = PublisherMp4.ValidateInitialization(Parts[0]);
        var lease = new PublisherMp4Lease(plan, guard, tracks, Parts[0], Parts[1], PublisherMp4.ValidateFragment(Parts[1], tracks));
        var held = Enumerable.Range(0, 4).Select(_ => new RangeWriter()).ToArray();
        var ranges = held.Select(writer => lease.ServeAsync("GET", "bytes=0-7", writer, token, () => { })).ToArray();
        try
        {
            await Task.WhenAll(held.Select(writer => writer.Entered.Task)).WaitAsync(token);
            using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(token);
            var cancelled = lease.ServeAsync("GET", "bytes=8-15", Stream.Null, abandoned.Token, () => { });
            using var replacementBytes = new MemoryStream();
            var replacement = lease.ServeAsync("GET", "bytes=8-15", replacementBytes, token, () => { });
            Check(!replacement.IsCompleted && !cancelled.IsCompleted,
                "A replacement seek must wait for an available reader.");
            await abandoned.CancelAsync();
            try { await cancelled; }
            catch (OperationCanceledException) when (abandoned.IsCancellationRequested) { }
            Check(cancelled.IsCanceled && !replacement.IsCompleted,
                "A cancelled waiter must not release an occupied reader.");
            held[0].Release.TrySetResult();
            await replacement;
            var reply = replacementBytes.ToArray();
            Check(reply.AsSpan().StartsWith("HTTP/1.1 206 "u8) && reply.AsSpan()[^8..].SequenceEqual(Parts[0].AsSpan(8, 8)),
                "The queued seek did not receive the exact verified byte range.");
        }
        finally
        {
            foreach (var writer in held)
                writer.Release.TrySetResult();
            await Task.WhenAll(ranges);
            foreach (var writer in held)
                writer.Dispose();
            lease.Revoke();
        }
    }

    private sealed class RangeWriter : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static async Task PageDeclaration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var origin = Start(path => path switch
        {
            "/watch.html" => Html($"<video src='blob:https://media.example/ephemeral' data-uap-public-source='{Manifest}'></video>"),
            "/ordinary.html" => Html($"<video src='/ordinary.mp4' data-uap-public-source='{Manifest}'></video>"),
            "/outside.html" => Html($"<base href='https://other.example/'><video data-uap-public-source='{Manifest}'></video>"),
            "/unsafe.html" => Html($"<video data-uap-public-source='{Manifest}?signature=fixture'></video>"),
            "/nested.html" => Html($"<video><source src='{Manifest}'></video>"),
            _ => null
        });
        using var guard = Guard(origin);
        var authored = await Open(origin, guard, token, "/watch.html");
        Check(authored.Candidates.Single() is { Adaptive.Kind: AdaptiveManifestKind.Mse } selected &&
            selected.Video == origin.BaseUrl + Manifest && origin.Requests.GetValueOrDefault(Manifest) == 1,
            "The own-origin plan explicitly declared by the HTML5 video was not selected.");
        var ordinary = await Open(origin, guard, token, "/ordinary.html");
        Check(ordinary.Candidates.Single().Video == origin.BaseUrl + "/ordinary.mp4",
            "An authored plan replaced the ordinary video source.");
        foreach (var invalid in new[] { "/outside.html", "/unsafe.html", "/nested.html" })
            await ExpectResolveRefusal(() => Open(origin, guard, token, invalid), invalid);
        Check(origin.Requests.GetValueOrDefault(Manifest) == 1 && Paths.All(path => !origin.Requests.ContainsKey(path)),
            "An invalid declaration caused the plan or a media fragment to be fetched.");

        static FixtureReply Html(string document) => new("text/html", Encoding.UTF8.GetBytes(document));
    }

    private static async Task Ranges()
    {
        var originHeaders = new ConcurrentQueue<(string Path, IReadOnlyList<string> Headers)>();
        using var origin = Start(originHeaders: originHeaders);
        using var guard = Guard(origin);
        using var isolated = new GuardedMediaProxy(Policy);
        using var client = guard.CreateHttpClient();
        using var other = isolated.CreateHttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var lease = await OpenLease(origin, guard, token);
        Check(new Uri(lease).Host == "universal-stream.invalid" && lease.EndsWith(".mp4", StringComparison.Ordinal),
            "mpv must receive an opaque lease scoped to the proxy, not the plan or segment URL.");

        var originBeforeHead = Paths.Select(path => origin.Requests.GetValueOrDefault(path)).ToArray();
        Check(originBeforeHead is [> 0, > 0, 0],
            "Preparation must validate the initialization and first fragment while leaving later fragments on demand.");
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, lease);
        using var head = await client.SendAsync(headRequest, token);
        Check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == Clip.Length &&
            head.Headers.AcceptRanges.Contains("bytes") && (await head.Content.ReadAsByteArrayAsync(token)).Length == 0 &&
            originBeforeHead.SequenceEqual(Paths.Select(path => origin.Requests.GetValueOrDefault(path))),
            "HEAD must describe the seekable MP4 without fetching additional media fragments.");
        using var privateResponse = await other.GetAsync(lease, token);
        Check(privateResponse.StatusCode == HttpStatusCode.NotFound, "A different playback proxy could read the private lease.");

        await ExpectRange(client, lease, new RangeHeaderValue(Parts[0].Length - 3, Parts[0].Length + 7),
            Parts[0].Length - 3, Parts[0].Length + 7, token);
        Check(!guard.ReachedPublisherEnd(3), "Playback completion was accepted before the last fragment was validated.");
        await ExpectRange(client, lease, new RangeHeaderValue(Clip.Length - 9, null), Clip.Length - 9, Clip.Length - 1, token);
        Check(!guard.ReachedPublisherEnd(0.1) && guard.ReachedPublisherEnd(3),
            "A tail probe must not turn a short playback position into a natural end.");
        await ExpectRange(client, lease, new RangeHeaderValue(null, 13), Clip.Length - 13, Clip.Length - 1, token);
        await ExpectRange(client, lease, new RangeHeaderValue(1, 9), 1, 9, token);

        using var invalid = new HttpRequestMessage(HttpMethod.Get, lease);
        invalid.Headers.TryAddWithoutValidation("Range", "bytes=1-9,11-20");
        using var invalidResponse = await client.SendAsync(invalid, token);
        Check(invalidResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable,
            "A multi-range request must not cause a media download.");
        using var pastEnd = new HttpRequestMessage(HttpMethod.Get, lease);
        pastEnd.Headers.Range = new(Clip.Length, null);
        using var pastEndResponse = await client.SendAsync(pastEnd, token);
        Check(pastEndResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable,
            "An out-of-bounds range was accepted.");
        Check(originHeaders.Where(entry => Paths.Contains(entry.Path)).All(entry => entry.Headers.All(header =>
                !header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) &&
                !header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))),
            "Publisher Set-Cookie or a media access credential reached the origin.");

        var replacement = await OpenLease(origin, guard, token);
        Check(replacement != lease, "New playback reused an old lease URL.");
        using var stale = await client.GetAsync(lease, token);
        Check(stale.StatusCode == HttpStatusCode.NotFound, "A superseded lease remained accessible.");
    }

    private static async Task ExpectRange(HttpClient client, string lease, RangeHeaderValue range, int start, int end,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, lease);
        request.Headers.Range = range;
        request.Headers.TryAddWithoutValidation("Cookie", "browser-fixture=never-forward");
        request.Headers.Authorization = new("Bearer", "browser-fixture");
        using var response = await client.SendAsync(request, token);
        var content = await response.Content.ReadAsByteArrayAsync(token);
        Check(response.StatusCode == HttpStatusCode.PartialContent &&
            response.Content.Headers.ContentRange is { } parsed && parsed.From == start && parsed.To == end &&
            parsed.Length == Clip.Length && content.AsSpan().SequenceEqual(Clip.AsSpan(start, end - start + 1)),
            "The lease did not return the exact verified bytes and Content-Range for a seek.");
    }

    private static async Task RefusePlans()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Parts[1]));
        var plan = Encoding.UTF8.GetString(Plan().Bytes);
        foreach (var (label, body, mime) in new[]
        {
            ("mime", plan, "application/json"),
            ("version", plan.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal), Mime),
            ("duplicates", plan.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal), Mime),
            ("cross origin", plan.Replace(Paths[1], "https://other.example/parts/first.m4s", StringComparison.Ordinal), Mime),
            ("scheme", plan.Replace(Paths[1], "http://127.0.0.1/parts/first.m4s", StringComparison.Ordinal), Mime),
            ("query", plan.Replace(Paths[1], Paths[1] + "?signature=fixture", StringComparison.Ordinal), Mime),
            ("fragment", plan.Replace(Paths[1], Paths[1] + "#hidden", StringComparison.Ordinal), Mime),
            ("bad digest", plan.Replace(hash, "not-a-digest", StringComparison.Ordinal), Mime)
        })
        {
            using var origin = Start(path => path == Manifest ? new(mime, Encoding.UTF8.GetBytes(body)) : null);
            using var guard = Guard(origin);
            await ExpectResolveRefusal(() => Open(origin, guard, token), label);
            Check(Paths.All(path => !origin.Requests.ContainsKey(path)), "An invalid plan caused a fragment request.");
        }
    }

    private static async Task Redirects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string target = "/redirect-target.uap-mse.json";
        using var manifest = Start(path => path switch
        {
            Manifest => new(Mime, [], 302, $"Location: {target}\r\n"),
            target => Plan(),
            _ => null
        });
        using var firstGuard = Guard(manifest);
        await ExpectResolveRefusal(() => Open(manifest, firstGuard, token), "manifest redirect");
        Check(!manifest.Requests.ContainsKey(target), "The plan redirect reached its target.");

        using var segment = Start(path => path == Paths[1] ? new("video/mp4", [], 302, $"Location: {Paths[2]}\r\n") : null);
        using var segmentGuard = Guard(segment);
        await ExpectPartRefusal(segment, segmentGuard, Parts[0].Length, token);
        Check(segment.Requests.ContainsKey(Paths[1]) && !segment.Requests.ContainsKey(Paths[2]),
            "The redirected fragment destination was fetched.");
    }

    private static async Task RefuseParts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var mismatched = Parts[2].ToArray();
        mismatched[^1] ^= 1;
        using var mismatch = Start(path => path == Paths[2] ? new("video/mp4", mismatched) : null);
        using var mismatchGuard = Guard(mismatch);
        await ExpectPartRefusal(mismatch, mismatchGuard, Parts[0].Length + Parts[1].Length, token);
        Check(mismatch.Requests.ContainsKey(Paths[2]), "Corrupt bytes were never exercised after successful startup.");

        using var repeated = Start(path => path switch
        {
            Manifest => Plan([Parts[0], Parts[1], Parts[1]]),
            var part when part == Paths[2] => new("video/mp4", Parts[1]),
            _ => null
        });
        using var repeatedGuard = Guard(repeated);
        await ExpectPartRefusal(repeated, repeatedGuard, Parts[0].Length + Parts[1].Length, token);
        Check(repeated.Requests.ContainsKey(Paths[2]), "A late fragment with a repeated timeline was never exercised.");

        var encrypted = Parts[0].ToArray();
        var entry = encrypted.AsSpan().LastIndexOf("avc1"u8);
        Check(entry >= 0, "The video fixture lacks its AVC sample entry.");
        "encv"u8.CopyTo(encrypted.AsSpan(entry, 4));
        using var protectedOrigin = Start(path => path switch
        {
            Manifest => Plan([encrypted, Parts[1], Parts[2]]),
            var init when init == Paths[0] => new("video/mp4", encrypted),
            _ => null
        });
        using var protectedGuard = Guard(protectedOrigin);
        await ExpectPartRefusal(protectedOrigin, protectedGuard, 0, token);
        Check(protectedOrigin.Requests.ContainsKey(Paths[0]) &&
            !protectedOrigin.Requests.ContainsKey(Paths[1]) && !protectedOrigin.Requests.ContainsKey(Paths[2]),
            "The invalid initialization was followed by media requests.");
    }

    private static async Task ExpectPartRefusal(LocalFixture origin, GuardedMediaProxy guard, int at, CancellationToken token)
    {
        try
        {
            var lease = await OpenLease(origin, guard, token);
            using var client = guard.CreateHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, lease);
            request.Headers.Range = new(at, at + 15);
            using var response = await client.SendAsync(request, token);
            Check(!response.IsSuccessStatusCode, "The lease exposed bytes of an invalid publisher part.");
        }
        catch (ResolveException) { }
    }

    private static async Task ExpectResolveRefusal(Func<Task<ResolvedMedia>> open, string label)
    {
        try { _ = await open(); }
        catch (ResolveException error) when (error.Reason is ResolveError.Unsupported or ResolveError.AccessDenied or
            ResolveError.NoFormats or ResolveError.InvalidInput or ResolveError.UnsafeAddress or ResolveError.MissingDependency) { return; }
        throw new InvalidOperationException($"The publisher resolver accepted an invalid document ({label}).");
    }

    private static Task<ResolvedMedia> Open(LocalFixture origin, GuardedMediaProxy guard, CancellationToken token,
        string path = Manifest) =>
        new UniversalLinkResolver(Policy, executableLookup: (_, _) => null).ResolveOnceAsync(origin.BaseUrl + path,
            VideoQuality.Auto, new ResolverOptions(Path.GetTempPath()), guard, token);

    private static async Task<string> OpenLease(LocalFixture origin, GuardedMediaProxy guard, CancellationToken token)
    {
        var selected = (await Open(origin, guard, token)).Candidates.Single();
        Check(selected.Adaptive?.Kind == AdaptiveManifestKind.Mse, "The authored plan was offered as raw media.");
        return (await guard.PrepareAdaptiveAsync(selected, new(), token)).Video;
    }

    private static GuardedMediaProxy Guard(LocalFixture origin) => new(Policy, testTrust: LoopbackTls.Chain(origin.TestRoot!));

    private static LocalFixture Start(Func<string, FixtureReply?>? custom = null,
        ConcurrentQueue<(string Path, IReadOnlyList<string> Headers)>? originHeaders = null) =>
        new(tls: true, respond: (_, path, headers) =>
        {
            originHeaders?.Enqueue((path, headers));
            if (custom?.Invoke(path) is { } reply)
                return reply;
            if (path == Manifest)
                return Plan();
            var index = Array.IndexOf(Paths, path);
            return index >= 0 ? new("video/mp4", Parts[index]) : new("text/plain", [], 404);
        });

    private static FixtureReply Plan(byte[][]? parts = null) => new(Mime, JsonSerializer.SerializeToUtf8Bytes(new
    {
        version = 1,
        segments = (parts ?? Parts).Select((part, index) => new
        {
            url = Paths[index], bytes = part.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(part))
        })
    }), Headers: "Set-Cookie: publisher-fixture=never-forward\r\n");

    private static byte[] ReadClip()
    {
        using var resource = typeof(PublisherMseChecks).Assembly.GetManifestResourceStream("PublisherMse16x16.mp4")!;
        using var content = new MemoryStream();
        resource.CopyTo(content);
        return content.ToArray();
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }
}
