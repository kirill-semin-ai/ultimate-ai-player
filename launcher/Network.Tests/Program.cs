using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

if (args.Contains("--flat-playlist", StringComparer.Ordinal))
    return await PlaylistChecks.RunExtractorAsync(args);
if (args.Contains("--no-playlist", StringComparer.Ordinal) && Uri.TryCreate(args[^1], UriKind.Absolute, out var extractorSource))
{
    var clear = new Uri(extractorSource, "/clips/small.mp4").AbsoluteUri;
    var protectedUrl = new Uri(extractorSource, "/clips/next.mp4").AbsoluteUri;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        extractor_key = "Generic",
        title = "Extracted fixture",
        has_drm = extractorSource.AbsolutePath.EndsWith("-drm", StringComparison.Ordinal),
        url = clear,
        vcodec = "avc1",
        acodec = "aac",
        ext = "mp4",
        formats = extractorSource.AbsolutePath.EndsWith("-mixed", StringComparison.Ordinal) ? new[]
        {
            new { url = clear, vcodec = "avc1", acodec = "aac", has_drm = false, ext = "mp4" },
            new { url = protectedUrl, vcodec = "avc1", acodec = "aac", has_drm = true, ext = "mp4" }
        } : null
    }));
    return 0;
}
if (args is ["--resolve-restart-fixture", var restartUrl])
    return await RestartRecoveryChecks.ResolveInChildAsync(restartUrl);

var tests = new List<(string Name, Func<Task> Run)>();
void Add(string name, Action action) => tests.Add((name, () => { action(); return Task.CompletedTask; }));
void AddAsync(string name, Func<Task> test) => tests.Add((name, test));

AddAsync("Interrupted component activation rolls back atomically and preserves newer user changes", ComponentMaintenanceChecks.RunAsync);
AddAsync("User retry in a new process recovers after previous playback exhausted its network budget", RestartRecoveryChecks.RunAsync);
foreach (var (name, test) in AdaptiveManifestChecks.Tests()) AddAsync(name, test);
foreach (var (name, test) in PublisherMseChecks.Tests()) AddAsync(name, test);

using var fixture = new LocalFixture();
var policy = new NetworkAddressPolicy(address => address.Equals(IPAddress.Loopback));
using var guarded = new GuardedMediaProxy(policy);
var resolver = new UniversalLinkResolver(policy);
var options = new ResolverOptions(Path.GetTempPath());
Task<ResolvedMedia> Resolve(string path, CancellationToken ct = default) =>
    resolver.ResolveAsync(fixture.BaseUrl + path, VideoQuality.Auto, options, guarded, ct);

AddAsync("File input passes absolute path as media", async () =>
{
    var path = Path.Combine(Path.GetTempPath(), $"-local video {Guid.NewGuid():N}.mkv");
    try
    {
        await File.WriteAllTextAsync(path, "fixture");
        var item = await resolver.ResolveAsync(path, VideoQuality.Auto, options, guarded, default);
        Check(item.IsLocal && item.Candidates.Single().Video == path, "The file was not identified.");
    }
    finally { File.Delete(path); }
});

foreach (var path in new[] { "/file.mp4", "/stream.m3u8", "/stream.mpd", "/without-extension", "/binary-file", "/hls-no-extension", "/dash-no-extension", "/redirect.mp4", "/get-only.mp4" })
    AddAsync($"Direct media: {path}", async () =>
    {
        var result = await Resolve(path);
        Check(!result.IsLocal && result.Candidates.Count == 1, path);
        if (path == "/redirect.mp4")
            Check(result.Candidates[0].Video.EndsWith("/file.mp4", StringComparison.Ordinal), "Redirect target differed.");
        if (path == "/get-only.mp4")
            Check(fixture.Requests[path] == 2, "Expected HEAD and bounded GET fallback.");
    });

foreach (var (code, reason, count) in new[]
{
    (403, ResolveError.AccessDenied, 2), (404, ResolveError.HttpNotFound, 1),
    (500, ResolveError.HttpServer, 3), (502, ResolveError.HttpServer, 3)
})
    AddAsync($"HTTP {code}, bounded handling", async () =>
    {
        var path = $"/status-{code}.mp4";
        await ExpectReason(reason, () => Resolve(path));
        Check(fixture.Requests[path] == count, $"Expected {count} requests.");
    });

AddAsync("Access refusals identify the requested resource without exposing its URL", async () =>
{
    using var origin = new LocalFixture();
    using var proxy = new GuardedMediaProxy(policy);
    var testResolver = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    foreach (var (path, status, target) in new[]
    {
        ("/status-401.htm", 401, "Исходная страница"),
        ("/status-403.mp4", 403, "Прямая видеоссылка"),
        ("/refused.m3u8", 403, "Манифест видеопотока"),
        ("/episode-denied-root", 403, "Вложенный проигрыватель")
    })
    {
        try
        {
            await testResolver.ResolveAsync(origin.BaseUrl + path, VideoQuality.Auto, options, proxy, default);
            throw new InvalidOperationException("The refused resource was accepted.");
        }
        catch (ResolveException error) when (error.Reason == ResolveError.AccessDenied)
        {
            Check(error.Message.Contains(target, StringComparison.Ordinal) &&
                error.Message.Contains($"HTTP {status}", StringComparison.Ordinal) &&
                !error.Message.Contains(origin.BaseUrl, StringComparison.Ordinal),
                "The resource, status, or anonymity of the diagnostic was lost.");
        }
    }

    var legal = UniversalLinkResolver.HttpError(HttpStatusCode.UnavailableForLegalReasons);
    Check(legal.Reason == ResolveError.AccessDenied && legal.Message.Contains("юридическим", StringComparison.Ordinal),
        "HTTP 451 must explain the server's reply.");
});

AddAsync("Interim and final HTTP headers retain all prefetched media bytes", async () =>
{
    using var client = guarded.CreateHttpClient();
    using var result = await client.GetAsync(fixture.BaseUrl + "/early.mp4");
    Check(result.IsSuccessStatusCode && await result.Content.ReadAsStringAsync() == "MP4",
        "Interim headers swallowed part of the application response.");
});

AddAsync("HTTP 429 without Retry-After makes at most two delayed retries", async () =>
{
    using var origin = new LocalFixture();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    await ExpectReason(ResolveError.RateLimited, () => resolver.ResolveAsync(origin.BaseUrl + "/status-429.mp4",
        VideoQuality.Auto, options, guarded, default));
    Check(origin.Requests["/status-429.mp4"] == 3 && watch.Elapsed >= TimeSpan.FromSeconds(4),
        "Expected a bounded, increasing retry delay.");
});

AddAsync("HTTP 429 origin cooldown suppresses range seeks, other paths and repeated resolves", async () =>
{
    using var origin = new LocalFixture();
    var url = origin.BaseUrl + "/limited.mp4?token=private";
    using var localProxy = new GuardedMediaProxy(policy);
    try { await resolver.ResolveAsync(url, VideoQuality.Auto, options, localProxy, default); }
    catch (ResolveException error) when (error.Reason == ResolveError.RateLimited)
    {
        Check(GuardedMediaProxy.RetryTime(error) > DateTimeOffset.UtcNow.AddSeconds(55) &&
            !error.Message.Contains("private") && error.Message.Contains("429"), "Retry deadline or privacy lost.");
    }
    Check(localProxy.LastRetryAt > DateTimeOffset.UtcNow.AddSeconds(55), "Playback did not receive cooldown.");
    using var otherSession = new GuardedMediaProxy(policy);
    using var client = otherSession.CreateHttpClient();
    using var seek = new HttpRequestMessage(HttpMethod.Get, origin.BaseUrl + "/segment.mp4");
    seek.Headers.Range = new(12000, 14000);
    using var response = await client.SendAsync(seek);
    Check((int)response.StatusCode == 429 && response.Headers.RetryAfter?.Delta > TimeSpan.FromSeconds(55),
        "Proxy forwarded an unbuffered seek or lost Retry-After.");
    await ExpectReason(ResolveError.RateLimited, () => resolver.ResolveAsync(url, VideoQuality.Auto, options, otherSession, default));
    Check(origin.Requests.Values.Sum() == 1 && otherSession.GetRetryAt(fixture.BaseUrl) == null,
        "A seek reached the limited origin or poisoned an independent origin.");
});

AddAsync("Unattributed native HTTPS 429 blocks only playback's own proxy", async () =>
{
    using var origin = new LocalFixture();
    using var affected = new GuardedMediaProxy(policy);
    using var independent = new GuardedMediaProxy(policy);
    var until = affected.NoteNativeRateLimit();
    Check(affected.LastRetryAt == until && affected.NoteNativeRateLimit() == until, "Duplicate notices extended the wait.");
    using var held = affected.CreateHttpClient();
    using var rejected = await held.GetAsync(origin.BaseUrl + "/file.mp4");
    Check((int)rejected.StatusCode == 429 && origin.Requests.IsEmpty, "Unattributed 429 did not gate new requests.");
    using var free = independent.CreateHttpClient();
    using var allowed = await free.GetAsync(origin.BaseUrl + "/file.mp4");
    Check(allowed.IsSuccessStatusCode && origin.Requests.Values.Sum() == 1 &&
        independent.GetRetryAt(origin.BaseUrl) == null, "Unknown native origin poisoned independent playback.");
});

Add("Retry-After HTTP date is retained and cannot be shortened", () =>
{
    var limits = new OriginRateLimits();
    var uri = new Uri("https://media.example/video");
    var date = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120);
    Check(limits.Record(uri, date.ToString("R"), TimeSpan.FromSeconds(1)) == date &&
        limits.Record(uri, "2", TimeSpan.FromSeconds(1)) == date, "Server deadline changed.");
    Check(limits.Record(uri, "99999999999999999999999999", TimeSpan.Zero) == DateTimeOffset.MaxValue,
        "Long but valid Retry-After must not fall back to an immediate retry.");
});

AddAsync("HTML5 frame, first video variants, entity decoding and captions work without yt-dlp", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var result = await simple.ResolveAsync(fixture.BaseUrl + "/html-outer", VideoQuality.Auto, options, guarded, default);
    Check(result.Source.EndsWith("/html-outer") && result.Candidates.Count == 2, "Candidate list or page identity lost.");
    Check(result.Candidates[0].Video == fixture.BaseUrl + "/clips/video.webm?a=1&b=2" &&
        result.Candidates[1].Video.EndsWith("/clips/alternative.mp4") &&
        result.Candidates[0].Subtitles?.Single() is { Language: "en" } track && track.Url.EndsWith("/clips/en.vtt"),
        "Incorrect relative sources/subtitles or executed inert markup.");
    var limited = await simple.ResolveAsync(fixture.BaseUrl + "/html-inner", VideoQuality.P1080, options, guarded, default);
    Check(limited.Candidates[0].Height == 1080 && limited.Candidates[0].Video.EndsWith("/clips/alternative.mp4"),
        "Declared HTML variant heights ignored the explicit source-quality cap.");
});

AddAsync("HTML5 video choices retain individual variants, captions and document positions", async () =>
{
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var root = origin.BaseUrl + "/episode-choice-root";
    var result = await simple.ResolveAsync(root, VideoQuality.P1080, options, localProxy, default);
    Check(result.SourceChoices.Select(choice => choice.Number).SequenceEqual([2, 3]) &&
        result.SourceChoices.All(choice => choice.Document == root), "The video positions or document identity changed.");
    var first = result.SourceChoices[0];
    var second = result.SourceChoices[1];
    Check(result.Candidates.SequenceEqual(first.Candidates) &&
        first.Candidates.Select(candidate => candidate.Height).SequenceEqual([1080, 2160]) &&
        first.Candidates.All(candidate => candidate.Subtitles?.Single().Language == "en") &&
        second.Candidates.Single().Subtitles?.Single().Language == "ru",
        "Variants or caption tracks leaked between HTML5 players.");
    Check(!origin.Requests.ContainsKey("/episode-choice-deeper"), "A page with its own video opened an embedded page.");
    var xhtml = await simple.ResolveAsync(origin.BaseUrl + "/episode-choice-xhtml", VideoQuality.Auto, options, localProxy, default);
    Check(xhtml.SourceChoices.Select(choice => choice.Number).SequenceEqual([1, 3]) &&
        xhtml.SourceChoices.All(choice => choice.Candidates.Single().Subtitles?.Count == 0),
        "Self-closing XHTML video elements collected a neighboring fallback source or track.");
});

AddAsync("HTML5 traversal discovers players in peer frames without fetching deeper frames", async () =>
{
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var root = origin.BaseUrl + "/episode-choice-siblings";
    var result = await simple.ResolveAsync(root, VideoQuality.Auto, options, localProxy, default);
    Check(result.SourceChoices.Select(choice => choice.Document).SequenceEqual(
        [origin.BaseUrl + "/episode-choice-first", origin.BaseUrl + "/episode-choice-second"]),
        "A peer source or the final redirected document identity was lost.");
    Check(result.SourceChoices.All(choice => choice.Number == 1) &&
        result.Candidates.Single().Video == origin.BaseUrl + "/clips/first-peer.mp4" &&
        !origin.Requests.ContainsKey("/episode-choice-deeper"), "Breadth-first priority or depth changed.");
});

AddAsync("A successful generic extractor can expose checked HTML5 alternatives while access refusals stay terminal", async () =>
{
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var executable = Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "UltimateAiPlayer.Network.Tests.exe" : "UltimateAiPlayer.Network.Tests");
    var resolverWithExtractor = new UniversalLinkResolver(policy, executableLookup: (name, _) => name == "yt-dlp" ? executable : null);
    var root = origin.BaseUrl + "/episode-choice-root";
    var result = await resolverWithExtractor.ResolveAsync(root, VideoQuality.Auto, options, localProxy, default);
    Check(result.Title == "Extracted fixture" && result.Candidates.Single().Video.EndsWith("/clips/small.mp4") &&
        result.SourceChoices.Count == 2, "The successful generic extractor masked available HTML5 choices or changed its default.");
    await ExpectReason(ResolveError.AccessDenied, () => resolverWithExtractor.ResolveAsync(root + "-drm", VideoQuality.Auto, options, localProxy, default));
    Check(origin.Requests["/episode-choice-root-drm"] == 1, "A DRM result triggered another HTML request beyond the initial direct HEAD check.");
    var mixed = await resolverWithExtractor.ResolveAsync(root + "-mixed", VideoQuality.Auto, options, localProxy, default);
    Check(mixed.Candidates.Single().Video.EndsWith("/clips/small.mp4") && mixed.SourceChoices.Count == 0 &&
        origin.Requests["/episode-choice-root-mixed"] == 1,
        "HTML discovery put a DRM-marked format back into a mixed extractor result.");
});

AddAsync("HTML5 catalog stops on refusal or unsafe destination and respects missing and limited peers", async () =>
{
    foreach (var (path, expected) in new[] { ("401", 1), ("403", 1), ("451", 1), ("503", 1), ("unsafe", 1), ("404", 2), ("410", 2), ("429", 0) })
    {
        using var origin = new LocalFixture();
        using var localProxy = new GuardedMediaProxy(policy);
        var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
        var root = origin.BaseUrl + "/episode-choice-peer-root-" + path;
        Task<ResolvedMedia> ResolveChoices() => simple.ResolveAsync(root, VideoQuality.Auto, options, localProxy, default);
        if (expected == 0)
        {
            await ExpectReason(ResolveError.RateLimited, ResolveChoices);
            Check(localProxy.GetRetryAt(origin.BaseUrl) > DateTimeOffset.UtcNow.AddSeconds(50), "Peer Retry-After was lost.");
        }
        else
        {
            var result = await ResolveChoices();
            Check(result.SourceChoices.Count == expected && result.Candidates.Single().Video.EndsWith("/first-peer.mp4"),
                "A peer failure removed a checked player or added an unavailable one.");
        }
        Check(origin.Requests.ContainsKey("/episode-choice-second") == (expected == 2),
            $"Traversal did not stop or continue as required after peer {path}.");
    }
});

AddAsync("HTML5 catalog limits the number of players and variants independently", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var manyPlayers = await simple.ResolveAsync(fixture.BaseUrl + "/episode-choice-max-players", VideoQuality.Auto, options, guarded, default);
    Check(manyPlayers.SourceChoices.Select(choice => choice.Number).SequenceEqual(Enumerable.Range(1, 12)) &&
        manyPlayers.SourceChoices.All(choice => choice.Candidates.Count == 1), "The catalog contained too many HTML5 players.");
    var manyVariants = await simple.ResolveAsync(fixture.BaseUrl + "/episode-choice-max-variants", VideoQuality.Auto, options, guarded, default);
    Check(manyVariants.SourceChoices.Select(choice => choice.Candidates.Count).SequenceEqual([12, 12, 12]),
        "The catalog contained too many playable variants.");
});

AddAsync("An optional HTML5 peer timeout preserves the first player while caller cancellation stops discovery", async () =>
{
    const string peer = "/episode-choice-slow";
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var source = origin.BaseUrl + "/episode-choice-slow-root";
    var result = await simple.ResolveAsync(source, VideoQuality.Auto, options, localProxy, default);
    Check(result.SourceChoices.Count == 1 && result.Candidates.Single().Video.EndsWith("/first-peer.mp4") &&
        origin.Requests[peer] == 1, "A slow optional peer discarded the checked player or was retried.");

    using var otherOrigin = new LocalFixture();
    using var cancellation = new CancellationTokenSource();
    var pending = simple.ResolveAsync(otherOrigin.BaseUrl + "/episode-choice-slow-root", VideoQuality.Auto,
        options, localProxy, cancellation.Token);
    await otherOrigin.WaitForRequestAsync(peer);
    cancellation.Cancel();
    try { await pending; }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
    throw new InvalidOperationException("A checked player replaced requested cancellation.");
});

AddAsync("HTML5 frame depth is bounded and private media destinations are refused", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/html-loop",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/html-loop"] <= 3, "Recursive HTML traversal.");
    await ExpectReason(ResolveError.UnsafeAddress, () => simple.ResolveAsync(fixture.BaseUrl + "/html-private",
        VideoQuality.Auto, options, guarded, default));
});

AddAsync("Context-bound frames are skipped without requesting their URLs, preserving nested eligible siblings", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var root = fixture.BaseUrl + "/episode-context-root";
    var result = await simple.ResolveAsync(root, VideoQuality.Auto, options, guarded, default);
    Check(result.Source == root && result.Candidates.Single().Video == fixture.BaseUrl + "/clips/context-test.mp4",
        "The statically resolved source did not come from the eligible sibling.");
    var xhtml = await simple.ResolveAsync(fixture.BaseUrl + "/episode-context-xhtml", VideoQuality.Auto, options, guarded, default);
    Check(xhtml.Candidates.Single().Video == fixture.BaseUrl + "/clips/xhtml.mp4",
        "A self-closing XHTML frame hid its eligible sibling.");
    Check(fixture.Requests["/episode-context-middle"] == 1 && fixture.Requests["/episode-context-leaf"] == 1 &&
        !fixture.Requests.Keys.Any(path => path.StartsWith("/episode-context-blocked", StringComparison.Ordinal)),
        "A context-bound URL was requested or consumed the eligible siblings' traversal budget.");
});

AddAsync("Nested public HTML player supports lazy iframes and sources, preserving root, quality and captions", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var root = fixture.BaseUrl + "/episode-lazy-root";
    var result = await simple.ResolveAsync(root, VideoQuality.Auto, options, guarded, default);
    Check(result.Source == root && result.Candidates.Count == 2, "Root identity or candidate variants lost.");
    Check(result.Candidates[0].Video == fixture.BaseUrl + "/clips/lazy-large.webm?a=1&b=2" &&
        result.Candidates[1].Video == fixture.BaseUrl + "/clips/lazy-small.mp4" &&
        result.Candidates[0].Subtitles?.Single() is { Language: "ru" } track &&
        track.Url == fixture.BaseUrl + "/clips/ru.vtt" &&
        result.Candidates.All(candidate => candidate.Headers.Count == 0),
        "Lazy sources, normal src precedence, captions, or privacy changed.");
    var limited = await simple.ResolveAsync(root, VideoQuality.P1080, options, guarded, default);
    Check(limited.Candidates[0].Height == 1080 && limited.Candidates[0].Video.EndsWith("/clips/lazy-small.mp4"),
        "Source-quality ordering changed.");
    var single = await simple.ResolveAsync(fixture.BaseUrl + "/episode-lazy-video", VideoQuality.Auto, options, guarded, default);
    Check(single.Candidates.Single().Video == fixture.BaseUrl + "/clips/single.mp4", "A lazy video element was not read.");
});

AddAsync("Nonempty src and inert or unrelated markup cannot activate lazy media", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-inert",
        VideoQuality.Auto, options, guarded, default));
    Check(!fixture.Requests.ContainsKey("/episode-hidden"), "An ignored lazy frame was requested.");
});

AddAsync("HTML traversal detects nested cycles, including different URL fragments", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-cycle-a",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/episode-cycle-a"] == 2 && fixture.Requests["/episode-cycle-b"] == 1,
        "An iframe cycle made repeated requests.");
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-redirect-loop",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/episode-redirect-a"] == 1 && fixture.Requests["/episode-redirect-b"] == 1,
        "A redirect cycle made repeated requests.");
});

AddAsync("HTML traversal enforces frame depth, per-page fanout and total request cap including redirects", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-depth-0",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/episode-depth-3"] == 1 && !fixture.Requests.ContainsKey("/episode-depth-4"),
        "A frame beyond the maximum depth was requested.");
    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-fanout",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/episode-fanout-a"] == 1 && fixture.Requests["/episode-fanout-b"] == 1 &&
        !fixture.Requests.ContainsKey("/episode-fanout-c"), "A third immediate frame was requested.");

    await ExpectReason(ResolveError.MissingDependency, () => simple.ResolveAsync(fixture.BaseUrl + "/episode-budget-root",
        VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests["/episode-budget-root"] == 2 &&
        new[] {"/episode-budget-a", "/episode-budget-a-final", "/episode-budget-b", "/episode-budget-aa", "/episode-budget-ab"}
            .All(path => fixture.Requests[path] == 1) &&
        !fixture.Requests.ContainsKey("/episode-budget-ba") && !fixture.Requests.ContainsKey("/episode-budget-bb"),
        "The HTML request cap did not include redirect targets or allowed an extra request.");
});

AddAsync("Nested lazy frames, media and redirects retain the public-address guard", async () =>
{
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    foreach (var path in new[] {"/episode-private-frame", "/episode-private-media", "/episode-private-redirect-root"})
        await ExpectReason(ResolveError.UnsafeAddress, () => simple.ResolveAsync(fixture.BaseUrl + path,
            VideoQuality.Auto, options, guarded, default));
});

AddAsync("Missing frames and redirect targets preserve eligible siblings within the HTML request cap", async () =>
{
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    var root = origin.BaseUrl + "/episode-missing-root";
    var result = await simple.ResolveAsync(root, VideoQuality.Auto, options, localProxy, default);
    Check(result.Source == root && result.Candidates.Single().Video == origin.BaseUrl + "/clips/fallback.mp4",
        "An absent frame prevented the eligible nested sibling from resolving.");
    Check(origin.Requests.Values.Sum() == 7 && origin.Requests["/episode-missing-root"] == 2 &&
        new[] { "/episode-missing-404", "/episode-missing-middle", "/episode-missing-redirect",
            "/episode-missing-410", "/episode-public-fallback" }.All(path => origin.Requests.GetValueOrDefault(path) == 1),
        "Missing frames or their redirects changed traversal or caused repeat requests.");
});

AddAsync("An exhausted HTML traversal preserves the first missing frame status", async () =>
{
    using var origin = new LocalFixture();
    using var localProxy = new GuardedMediaProxy(policy);
    var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    try
    {
        await simple.ResolveAsync(origin.BaseUrl + "/episode-missing-all", VideoQuality.Auto, options, localProxy, default);
        throw new Exception("Expected a missing frame error.");
    }
    catch (ResolveException error) when (error.Reason == ResolveError.HttpNotFound)
    {
        Check(error.Message.Contains("HTTP 410", StringComparison.Ordinal), "The first missing frame status was lost.");
    }
    Check(origin.Requests["/episode-missing-410"] == 1 && origin.Requests["/episode-missing-404"] == 1,
        "Expected both missing siblings to be checked once.");
});

foreach (var status in new[] { 404, 410 })
    AddAsync($"Top-level HTML GET preserves HTTP {status}", async () =>
    {
        var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
        var path = $"/episode-missing-{status}";
        await ExpectReason(ResolveError.HttpNotFound, () => simple.ResolveAsync(fixture.BaseUrl + path,
            VideoQuality.Auto, options, guarded, default));
        Check(fixture.Requests[path] == 2, "Expected a successful HEAD probe and one failed HTML GET.");
    });

AddAsync("Nested player HTTP refusal and quota cooldown are not bypassed via a second frame", async () =>
{
    foreach (var (path, reason) in new[] { ("/episode-denied-root", ResolveError.AccessDenied),
        ("/episode-limited-root", ResolveError.RateLimited),
        ("/episode-missing-denied-root", ResolveError.AccessDenied),
        ("/episode-missing-limited-root", ResolveError.RateLimited) })
    {
        using var origin = new LocalFixture();
        using var localProxy = new GuardedMediaProxy(policy);
        var simple = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
        await ExpectReason(reason, () => simple.ResolveAsync(origin.BaseUrl + path,
            VideoQuality.Auto, options, localProxy, default));
        var child = reason == ResolveError.AccessDenied ? "/episode-denied-frame" : "/episode-limited-frame";
        Check(origin.Requests[child] == 1 && !origin.Requests.ContainsKey("/episode-public-fallback"),
            "A denial or a quota failure led to a fallback or repeat request.");
        if (reason == ResolveError.RateLimited)
            Check(localProxy.GetRetryAt(origin.BaseUrl) > DateTimeOffset.UtcNow.AddSeconds(50), "Retry-After was lost.");
    }
});

AddAsync("Missing extractor reports a dependency error for a page", async () =>
{
    var withoutExtractor = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
    await ExpectReason(ResolveError.MissingDependency, () =>
        withoutExtractor.ResolveAsync(fixture.BaseUrl + "/video-page", VideoQuality.Auto, options, guarded, default));
});
Add("Node is explicitly enabled when Deno is unavailable", () =>
{
    var node = Path.Combine(Path.GetTempPath(), "Program Files", "nodejs", "node.exe");
    var withOnlyNode = new UniversalLinkResolver(policy, executableLookup: (name, _) => name == "node" ? node : null);
    var argv = withOnlyNode.ExtractorArguments(options.PlayerRoot, guarded.ProxyUrl);
    var index = argv.IndexOf("--js-runtimes");
    Check(argv.Contains("--no-js-runtimes") && index > argv.IndexOf("--no-js-runtimes"), "Implicit runtime is still enabled.");
    Check(argv[index + 1] == "node:" + node && argv.Count(arg => arg == "--js-runtimes") == 1,
        "Node's runtime option must retain the complete unquoted executable path as one argument.");
});
AddAsync("Manual and system HTTP proxies use the checked destination", async () =>
{
    using var upstream = new LocalFixture(forwardPort: new Uri(fixture.BaseUrl).Port);
    var previous = HttpClient.DefaultProxy;
    try
    {
        HttpClient.DefaultProxy = new WebProxy(upstream.BaseUrl);
        using var manual = new GuardedMediaProxy(policy, upstream.BaseUrl);
        using var system = new GuardedMediaProxy(policy, useSystemProxy: true);
        foreach (var route in new[] { manual, system })
        {
            var result = await resolver.ResolveAsync(fixture.BaseUrl + "/file.mp4",
                VideoQuality.Auto, options, route, default);
            Check(result.Candidates.Count == 1, "The proxied media was not resolved.");
        }
        Check(upstream.Requests.GetValueOrDefault("CONNECT") == 2, "Expected one CONNECT via each upstream mode.");
    }
    finally { HttpClient.DefaultProxy = previous; }
});
AddAsync("Connection reset gets a bounded retry", async () =>
{
    const string path = "/reset.mp4";
    await ExpectReason(ResolveError.ServerUnreachable, () => Resolve(path));
    Check(fixture.Requests[path] == 3, $"Expected three bounded requests, got {fixture.Requests[path]}.");
});
AddAsync("Cancellation stops network analysis", async () =>
{
    using var ct = new CancellationTokenSource();
    var pending = Resolve("/cancel.mp4", ct.Token);
    await fixture.WaitForRequestAsync("/cancel.mp4");
    await ct.CancelAsync();
    try { await pending; }
    catch (OperationCanceledException) { return; }
    throw new Exception("Operation completed without observing cancellation.");
});
AddAsync("Timeout reports a separate result", async () =>
{
    var shortResolver = new UniversalLinkResolver(policy, TimeSpan.FromMilliseconds(450));
    await ExpectReason(ResolveError.Timeout, () =>
        shortResolver.ResolveAsync(fixture.BaseUrl + "/timeout.mp4", VideoQuality.Auto, options, guarded, default));
    Check(fixture.Requests.ContainsKey("/timeout.mp4"), "Timeout happened before the fixture got the request.");
});
AddAsync("Unsafe redirect is refused", async () =>
    await ExpectReason(ResolveError.UnsafeAddress, () => Resolve("/redirect-private.mp4")));
AddAsync("Production validation rejects private and special host addresses", async () =>
{
    var production = new NetworkAddressPolicy();
    foreach (var value in new[] { "http://127.0.0.1/", "http://169.254.169.254/", "http://192.168.0.5/", "http://[::1]/", "http://[::ffff:10.0.0.1]/", "http://example.local/" })
        await ExpectReason(ResolveError.UnsafeAddress, () => production.GetPublicAddressesAsync(new Uri(value), default));
    Check(NetworkAddressPolicy.IsPublic(IPAddress.Parse("8.8.8.8")), "Public IPv4 rejected.");
    Check(NetworkAddressPolicy.IsPublic(IPAddress.Parse("2606:4700:4700::1111")), "Public IPv6 rejected.");
});

Add("Input rejects unapproved protocols, unsafe syntax and embedded credentials", () =>
{
    foreach (var value in new[] { "file:///var/data", "ftp://example.com/o", "https://user:pw@example.com/", "https://example.com\r\nX-Test: one", "https://example.com\\video" })
        ExpectReasonSync(ResolveError.InvalidInput, () => NetworkAddressPolicy.Parse(value));
});
if (!OperatingSystem.IsWindows() && File.Exists("/usr/bin/printf"))
    AddAsync("Process arguments are literal and are passed unshelled", async () =>
    {
        const string input = "--exec=unexpected; \"quoted\" &$(not-a-command)";
        var result = await SafeProcess.RunAsync("/usr/bin/printf", ["%s", input], null, 512, default);
        Check(result.Code == 0 && result.StandardOutput == input, "Input was not delivered as a literal argument.");
    });

using var tlsFixture = new LocalFixture(tls: true);
AddAsync("HTTPS tunnel retains end-to-end TLS and correct hostname", async () =>
{
    using var handler = new SocketsHttpHandler
    {
        Proxy = new WebProxy(guarded.ProxyUrl),
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = LoopbackTls.Chain(tlsFixture.TestRoot!)
        }
    };
    using var client = new HttpClient(handler);
    using var response = await client.GetAsync(tlsFixture.BaseUrl + "/file.mp4");
    Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).Length == 3, "TLS stream was not fetched.");
});
AddAsync("Default TLS policy rejects the fixture's untrusted certificate", async () =>
{
    using var client = guarded.CreateHttpClient();
    try { await client.GetAsync(tlsFixture.BaseUrl + "/file.mp4"); }
    catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError) { return; }
    throw new Exception("Untrusted certificate was accepted.");
});

const string metadata = """
{
  "title": "Fixture",
  "tags": ["anime"],
  "http_headers":{"Referer":"https://example.test/watch?token=private","Authorization":"Bearer private","Accept":"video/*"},
  "formats": [
    {"format_id":"a","url":"https://example.test/a.webm?expire=2000000000","vcodec":"none","acodec":"opus","abr":160},
    {"format_id":"a2","url":"https://example.test/a.m4a","vcodec":"none","acodec":"mp4a","abr":120},
    {"format_id":"small","url":"https://example.test/small.mp4","vcodec":"h264","acodec":"aac","width":1280,"height":720,"fps":30},
    {"format_id":"full","url":"https://example.test/full.mp4","vcodec":"h264","acodec":"none","width":1920,"height":1080,"fps":24},
    {"format_id":"cropped","url":"https://cdn.example.test/full.mp4?expire=2000000001","vcodec":"vp9","acodec":"none","width":3840,"height":1600,
        "http_headers":{"User-Agent":"invalid\r\nX-Sensitive: value","Cookie":"SESSION=private"}},
    {"format_id":"unsupported","url":"sftp://example.test/large.mkv","vcodec":"vp9","acodec":"opus","width":7680,"height":4320},
    {"format_id":"drm","url":"https://example.test/large.mkv","has_drm":true,"width":7680,"height":4320}
  ],
  "subtitles":{"ru":[{"ext":"vtt","url":"https://example.test/sub.vtt"}]}
}
""";
ResolvedMedia Select(VideoQuality quality)
{
    using var json = JsonDocument.Parse(metadata);
    return MediaFormats.Select("https://example.test/watch", json.RootElement, quality);
}

Add("Maximum native 4K beats compatible lower formats with separate audio", () =>
{
    var result = Select(VideoQuality.Auto);
    var first = result.Candidates[0];
    Check(first.Width == 3840 && first.Height == 1600, "Cropped native 4K should win.");
    Check(first.Audio?.Contains("/a.webm", StringComparison.Ordinal) == true && first.Subtitles?.Single().Language == "ru", "Missing split audio or subtitles.");
    Check(first.Headers.Count == 2 && first.Headers["Referer"] == "https://example.test/watch", "Sensitive extractor headers reached media options.");
    Check(result.Candidates[1].Video == first.Video && result.Candidates[1].Audio != first.Audio,
        "The preferred video lacks a fallback audio format.");
});
Add("Auto preserves declared HDR at equal source resolution before bitrate and FPS", () =>
{
    using var meta = JsonDocument.Parse("""
    {"formats":[
      {"url":"https://media.example/hdr.mp4","dynamic_range":"HDR10","height":2160,"width":3840,"vcodec":"hevc","acodec":"aac","fps":24,"tbr":8000},
      {"url":"https://media.example/sdr.mp4","dynamic_range":"SDR","height":2160,"width":3840,"vcodec":"avc1","acodec":"aac","fps":60,"tbr":18000},
      {"url":"https://media.example/protected.mp4","dynamic_range":"HDR10+","has_drm":true,"height":4320,"vcodec":"hevc","acodec":"aac"},
      {"url":"https://media.example/lower.mp4","dynamic_range":"HDR10+","height":1080,"vcodec":"hevc","acodec":"aac","fps":120,"tbr":24000}
    ]}
    """);
    var auto = MediaFormats.Select("https://media.example/page", meta.RootElement, VideoQuality.Auto);
    Check(auto.Candidates[0].Video.EndsWith("/hdr.mp4") && auto.Candidates.All(item => !item.Video.EndsWith("/protected.mp4")),
        "Auto discarded native HDR or selected protected media.");
    var manual = MediaFormats.Select("https://media.example/page", meta.RootElement, VideoQuality.P2160);
    Check(manual.Candidates[0].Video.EndsWith("/sdr.mp4"), "Manual source-quality ranking regressed.");
});
Add("Explicit quality prefers a compatible format at or below the limit", () =>
{
    Check(Select(VideoQuality.P1080).Candidates[0].Height == 1080, "1080p limit ignored.");
    Check(Select(VideoQuality.P480).Candidates[0].Height == 720, "Nearest available fallback incorrect.");
});
Add("Expired signed URL has a deterministic timestamp from either track", () =>
{
    var candidate = Select(VideoQuality.Auto).Candidates[0];
    Check(candidate.ExpiresAt == DateTimeOffset.FromUnixTimeSeconds(2_000_000_000), "Wrong earliest track expiry.");
    Check(MediaFormats.Expiry("https://example.test/watch?expires=946684800") < DateTimeOffset.UtcNow, "Already expired URL not detected.");
});
Add("Malformed or protected metadata gets actionable results", () =>
{
    foreach (var (json, reason) in new[]
    {
        ("""{"formats": []}""", ResolveError.NoFormats),
        ("""{"formats":[{"url":"https://example.test/video","has_drm":true}]}""", ResolveError.AccessDenied),
        ("""{"availability":"needs_auth"}""", ResolveError.AccessDenied),
        ("""{"entries":[{}]}""", ResolveError.Unsupported)
    })
    {
        using var parsed = JsonDocument.Parse(json);
        ExpectReasonSync(reason, () => MediaFormats.Select("https://example.test/watch", parsed.RootElement, VideoQuality.Auto));
    }
});
Add("Extractor diagnostic strips paths, URLs and secrets", () =>
{
    const string secret = "https://user:password@example.test/media.mp4?token=do-not-leak";
    var error = UniversalLinkResolver.ExtractorError($"ERROR: HTTP Error 403: Forbidden: {secret}");
    Check(error.Reason == ResolveError.AccessDenied && !error.ToString().Contains("password") &&
          !error.ToString().Contains("token") && !error.ToString().Contains("example.test"), "Raw extractor error leaked.");
    foreach (var (description, detail) in new[]
    {
        ("CAPTCHA challenge", "CAPTCHA"),
        ("Clip 403 is DRM protected", "DRM"),
        ("Please sign in", "входа"),
        ("not available in your country", "региональном"),
        ("members-only media", "подписку")
    })
    {
        var refusal = UniversalLinkResolver.ExtractorError($"{description}: {secret}");
        Check(refusal.Reason == ResolveError.AccessDenied && refusal.Message.Contains(detail, StringComparison.Ordinal) &&
            !refusal.Message.Contains("example.test", StringComparison.Ordinal),
            "An extractor refusal lost its reason or exposed a private address.");
    }
    Check(UniversalLinkResolver.ExtractorError("Requested format is not available").Reason == ResolveError.NoFormats, "Unavailable format classification.");
    Check(UniversalLinkResolver.ExtractorError("Remote end closed connection").Reason == ResolveError.ServerUnreachable, "Interrupted connection classification.");
});
Add("Extractor diagnosis uses the final failure instead of warnings from earlier requests", () =>
{
    const string warning = "WARNING: An optional request got HTTP Error 403.\r\n";
    var challenge = UniversalLinkResolver.ExtractorError(warning +
        "ERROR: [youtube] Sign in to confirm you're not a bot.\r\n");
    Check(challenge.Reason == ResolveError.AccessDenied &&
          challenge.Message.Contains("проверку браузера", StringComparison.Ordinal) &&
          !challenge.Message.Contains("403", StringComparison.Ordinal) &&
          !challenge.Message.Contains("CAPTCHA", StringComparison.Ordinal),
        "A warning masked a terminal browser check.");
    var missing = UniversalLinkResolver.ExtractorError(
        "WARNING: Optional authenticated clients can require login.\nERROR: HTTP Error 410: Gone");
    Check(missing.Reason == ResolveError.HttpNotFound, "An authentication warning masked a removed video.");
    var forbidden = UniversalLinkResolver.ExtractorError(
        "WARNING: Signature solving failed.\nERROR: HTTP Error 403: Forbidden");
    Check(forbidden.Reason == ResolveError.AccessDenied, "A final access refusal must remain terminal.");
});
Add("Update checksum parser accepts only a single official asset hash", () =>
{
    var hash = new string('a', 64);
    Check(DependencyManager.ReadChecksum($"{hash}  yt-dlp.exe\r\n") == hash, "Checksum file was not parsed.");
    ExpectReasonSync(ResolveError.Unsupported, () => DependencyManager.ReadChecksum($"{hash}  unrelated.exe"));
    ExpectReasonSync(ResolveError.Unsupported, () => DependencyManager.ReadChecksum($"{hash}  yt-dlp.exe\n{hash}  yt-dlp.exe\n"));
});

AddAsync("Open Graph is a confirmed anonymous HTTPS fallback for pages without players", OpenGraphChecks.RunAsync);
tests.AddRange(PlaylistChecks.Tests());
tests.AddRange(TransportChecks.Tests());
var failures = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS  {test.Name}"); }
    catch (Exception ex) { Console.WriteLine($"FAIL  {test.Name}: {ex.GetBaseException().Message}"); failures++; }
}
Console.WriteLine($"{tests.Count - failures}/{tests.Count} network checks passed.");
return failures == 0 ? 0 : 1;

static void Check(bool condition, string reason)
{
    if (!condition)
        throw new Exception(reason);
}

static async Task ExpectReason(ResolveError expected, Func<Task> call)
{
    try { await call(); }
    catch (ResolveException ex) when (ex.Reason == expected) { return; }
    throw new Exception($"Expected {expected}.");
}

static void ExpectReasonSync(ResolveError expected, Action call)
{
    try { call(); }
    catch (ResolveException ex) when (ex.Reason == expected) { return; }
    throw new Exception($"Expected {expected}.");
}

sealed record FixtureReply(string ContentType, byte[] Bytes, int Status = 200, string Headers = "");

sealed class LocalFixture : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    public ConcurrentDictionary<string, int> Requests { get; } = new();
    public X509Certificate2? TestRoot => certificates?.Root;
    public string BaseUrl { get; }
    private readonly int? forwardPort;
    private readonly Func<string, string, IReadOnlyList<string>, FixtureReply?>? respond;
    private readonly LoopbackTls? certificates;

    public LocalFixture(bool tls = false, int? forwardPort = null,
        Func<string, string, IReadOnlyList<string>, FixtureReply?>? respond = null)
    {
        this.forwardPort = forwardPort;
        this.respond = respond;
        certificates = tls ? LoopbackTls.Create() : null;
        listener.Start();
        BaseUrl = $"{(tls ? "https" : "http")}://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        _ = RunAsync(lifetime.Token);
    }

    public async Task WaitForRequestAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Requests.ContainsKey(path))
            await Task.Delay(15, timeout.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(ct);
                _ = ServeAsync(socket, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient socket, CancellationToken ct)
    {
        using (socket)
        {
            try
            {
                var network = socket.GetStream();
                using var tls = certificates is not null ? new SslStream(network) : null;
                if (tls is not null)
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificates!.Server }, ct);
                Stream stream = tls ?? (Stream)network;
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                    return;
                List<string>? requestHeaders = respond is null ? null : [];
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } requestHeader)
                    requestHeaders?.Add(requestHeader);

                var parts = line.Split(' ');
                if (forwardPort is { } port)
                {
                    if (parts[0] == "CONNECT" && parts[1] == $"127.0.0.1:{port}")
                        await ForwardAsync(stream, port, ct);
                    return;
                }
                var path = parts[1];
                Requests.AddOrUpdate(path, 1, (_, count) => count + 1);
                if (respond?.Invoke(parts[0], path, requestHeaders!) is { } custom)
                {
                    var header = $"HTTP/1.1 {custom.Status} Fixture\r\n{custom.Headers}Content-Type: {custom.ContentType}\r\n" +
                        $"Content-Length: {custom.Bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
                    if (parts[0] != "HEAD")
                        await stream.WriteAsync(custom.Bytes, ct);
                    return;
                }
                if (path is "/cancel.mp4" or "/timeout.mp4" or "/episode-choice-slow")
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return;
                }
                if (path == "/reset.mp4")
                {
                    socket.LingerState = new LingerOption(true, 0);
                    return;
                }

                var code = 200;
                var headers = "";
                var media = path switch
                {
                    "/stream.m3u8" => "application/vnd.apple.mpegurl",
                    "/stream.mpd" => "application/dash+xml",
                    "/without-extension" => "video/webm",
                    "/binary-file" => "application/octet-stream",
                    "/hls-no-extension" => "text/plain",
                    "/dash-no-extension" => "application/xml",
                    "/video-page" or "/html-outer" or "/html-inner" or "/html-loop" or "/html-private" => "text/html",
                    "/episode-context-xhtml" or "/episode-choice-xhtml" => "application/xhtml+xml",
                    var episode when episode.StartsWith("/episode-", StringComparison.Ordinal) => "text/html",
                    _ => "video/mp4"
                };
                if (path == "/redirect.mp4")
                {
                    code = 302;
                    headers = "Location: /file.mp4\r\n";
                }
                if (path == "/redirect-private.mp4")
                {
                    code = 302;
                    headers = "Location: http://127.0.0.2/file.mp4\r\n";
                }
                if (path == "/adaptive/redirect-internal.m3u8")
                {
                    code = 302;
                    headers = "Location: http://universal-stream.invalid/unminted.m3u8\r\n";
                }
                if (path == "/episode-choice-redirect")
                {
                    code = 302;
                    headers = "Location: /episode-choice-first#current\r\n";
                }
                if (path.StartsWith("/episode-choice-status-", StringComparison.Ordinal))
                {
                    code = int.Parse(path[^3..]);
                    if (code == 429)
                        headers = "Retry-After: 60\r\n";
                }
                if (path is "/episode-redirect-a" or "/episode-redirect-b" or "/episode-budget-a" or
                    "/episode-missing-redirect" or "/episode-private-redirect")
                {
                    code = 302;
                    headers = path switch
                    {
                        "/episode-redirect-a" => "Location: /episode-redirect-b\r\n",
                        "/episode-redirect-b" => "Location: /episode-redirect-a#again\r\n",
                        "/episode-budget-a" => "Location: /episode-budget-a-final\r\n",
                        "/episode-missing-redirect" => "Location: /episode-missing-410\r\n",
                        _ => "Location: http://127.0.0.2/private.mp4\r\n"
                    };
                }
                if (parts[0] == "GET" && path is ("/episode-missing-404" or "/episode-missing-410"))
                    code = int.Parse(path[^3..]);
                if (path == "/episode-denied-frame" || path == "/refused.m3u8" && parts[0] == "GET")
                    code = 403;
                if (path == "/episode-limited-frame")
                {
                    code = 429;
                    headers = "Retry-After: 60\r\n";
                }
                if (path == "/get-only.mp4" && parts[0] == "HEAD")
                    code = 405;
                if (path.StartsWith("/status-", StringComparison.Ordinal))
                    code = int.Parse(path[8..^4]);
                if (path == "/restart.mp4" && Requests[path] <= 4)
                    code = 503;
                if (path.StartsWith("/limited.mp4", StringComparison.Ordinal) || path == "/maintenance.mp4")
                {
                    code = path == "/maintenance.mp4" ? 503 : 429;
                    headers = "Retry-After: 60\r\n";
                }
                var body = AdaptiveManifestChecks.Fixture(path, Requests[path]) ?? (path switch
                {
                    "/binary-file" => "1234ftypisom",
                    "/hls-no-extension" or "/stream.m3u8" => AdaptiveManifestChecks.BasicHls,
                    "/dash-no-extension" or "/stream.mpd" => AdaptiveManifestChecks.BasicDash,
                    "/html-outer" => """<iframe src="/html-inner" allowfullscreen></iframe>""",
                    "/html-loop" => """<iframe src="/html-loop"></iframe>""",
                    "/html-private" => """<video src="http://127.0.0.2/private.mp4"></video>""",
                    "/episode-choice-root" or "/episode-choice-root-mixed" => """
                        <video><track src="/clips/ignored.vtt" kind="captions" srclang="es"></video>
                        <video><source src="/clips/large.mp4" data-res="2160p"><source src="/clips/small.mp4" data-res="1080p">
                        <track src="/clips/english.vtt" kind="subtitles" srclang="en"></video>
                        <video src="/clips/next.mp4"><track src="/clips/russian.vtt" kind="captions" srclang="ru"></video>
                        <iframe src="/episode-choice-deeper"></iframe>
                        """,
                    "/episode-choice-xhtml" => """
                        <video src="/clips/self-closed.mp4"/><track src="/clips/orphan.vtt" kind="captions" srclang="ru"/>
                        <video/><source src="/clips/orphan.mp4"/><video src="/clips/third.mp4"/>
                        """,
                    "/episode-choice-siblings" => """<iframe src="/episode-choice-redirect"></iframe><iframe src="/episode-choice-second"></iframe>""",
                    "/episode-choice-slow-root" => """<iframe src="/episode-choice-first"></iframe><iframe src="/episode-choice-slow"></iframe>""",
                    "/episode-choice-first" => """<video src="/clips/first-peer.mp4"></video><iframe src="/episode-choice-deeper"></iframe>""",
                    "/episode-choice-second" => """<video src="/clips/second-peer.mp4"></video>""",
                    "/episode-choice-deeper" => """<video src="/clips/deeper.mp4"></video>""",
                    "/episode-choice-peer-right" => """<iframe src="/episode-choice-second"></iframe>""",
                    var peerRoot when peerRoot.StartsWith("/episode-choice-peer-root-", StringComparison.Ordinal) =>
                        $"<iframe src='/episode-choice-peer-left-{peerRoot["/episode-choice-peer-root-".Length..]}'></iframe>" +
                        "<iframe src='/episode-choice-peer-right'></iframe>",
                    var peerLeft when peerLeft.StartsWith("/episode-choice-peer-left-", StringComparison.Ordinal) =>
                        "<iframe src='/episode-choice-first'></iframe>" + (peerLeft.EndsWith("-unsafe", StringComparison.Ordinal)
                            ? "<iframe allowfullscreen src='http://127.0.0.2/private'></iframe>"
                            : $"<iframe src='/episode-choice-status-{peerLeft[^3..]}'></iframe>"),
                    "/episode-choice-max-players" => string.Concat(Enumerable.Range(1, 15)
                        .Select(player => $"<video src='/clips/player-{player}.mp4'></video>")),
                    "/episode-choice-max-variants" => string.Concat(Enumerable.Range(1, 4).Select(player => "<video>" +
                        string.Concat(Enumerable.Range(1, 14).Select(variant => $"<source src='/clips/player-{player}-{variant}.mp4'>")) + "</video>")),
                    "/episode-context-root" => """
                        <iframe src="/episode-context-blocked-srcdoc" SrCdOc=""><video src="/clips/iframe-fallback.mp4"></video></iframe>
                        <iframe SANDBOX data-src="/episode-context-blocked-sandbox"></iframe>
                        <iframe src="/episode-context-middle"></iframe>
                        """,
                    "/episode-context-middle" =>
                        "<iframe src='/episode-context-blocked-large' srcdoc='" + new string('x', 16_385) + "'></iframe>" +
                        "<iframe data-src='/episode-context-blocked-late' " +
                        string.Join(" ", Enumerable.Range(0, 64).Select(i => $"data-field{i}='x'")) +
                        " sandbox='allow-scripts'></iframe><iframe data-src='/episode-context-leaf'></iframe>",
                    "/episode-context-xhtml" => """
                        <html xmlns="http://www.w3.org/1999/xhtml"><body>
                        <iframe src="/episode-context-blocked-xhtml" sandbox=""/>
                        <iframe src="/episode-context-xhtml-player"/></body></html>
                        """,
                    "/episode-context-xhtml-player" => """<video src="/clips/xhtml.mp4"></video>""",
                    "/episode-context-leaf" => """<video src="/clips/context-test.mp4"></video>""",
                    "/episode-lazy-root" => """<iframe loading="lazy" data-src="/episode-lazy-middle"></iframe>""",
                    "/episode-lazy-middle" => """<iframe src=" " data-src="/episode-lazy-second"></iframe>""",
                    "/episode-lazy-second" => """<iframe src="/episode-lazy-leaf" data-src="http://127.0.0.2/private"></iframe>""",
                    "/episode-lazy-leaf" => """
                        <base href="/clips/"><video><source data-src="lazy-large.webm?a=1&amp;b=2" data-res="2160p">
                        <source src="lazy-small.mp4" data-src="http://127.0.0.2/private.mp4" data-res="1080p">
                        <track src="ru.vtt" kind="captions" srclang="ru"></video><video src="ignored.mp4"></video>
                        """,
                    "/episode-lazy-video" => """<video data-src="/clips/single.mp4"></video>""",
                    "/episode-inert" => """
                        <iframe src="about:blank" data-src="/episode-hidden"></iframe>
                        <iframe data-src="http://127.0.0.2/unapproved-frame"></iframe>
                        <div data-src="/episode-hidden"></div><source data-src="/clips/not-inside-video.mp4">
                        <script>const text='<iframe data-src="/episode-hidden"></iframe>';</script>
                        <template><iframe data-src="/episode-hidden"></iframe><video data-src="/clips/inert.mp4"></video></template>
                        """,
                    "/episode-cycle-a" => """<iframe src="/episode-cycle-b"></iframe>""",
                    "/episode-cycle-b" => """<iframe src="/episode-cycle-a#again"></iframe>""",
                    "/episode-redirect-loop" => """<iframe data-src="/episode-redirect-a"></iframe>""",
                    "/episode-depth-0" => """<iframe data-src="/episode-depth-1"></iframe>""",
                    "/episode-depth-1" => """<iframe data-src="/episode-depth-2"></iframe>""",
                    "/episode-depth-2" => """<iframe data-src="/episode-depth-3"></iframe>""",
                    "/episode-depth-3" => """<iframe data-src="/episode-depth-4"></iframe>""",
                    "/episode-depth-4" => """<video data-src="/clips/too-deep.mp4"></video>""",
                    "/episode-fanout" => """<iframe src="/episode-fanout-a"></iframe><iframe src="/episode-fanout-b"></iframe><iframe src="/episode-fanout-c"></iframe>""",
                    "/episode-fanout-c" => """<video src="/clips/too-many.mp4"></video>""",
                    "/episode-budget-root" => """<iframe src="/episode-budget-a"></iframe><iframe src="/episode-budget-b"></iframe>""",
                    "/episode-budget-a-final" => """<iframe src="/episode-budget-aa"></iframe><iframe src="/episode-budget-ab"></iframe>""",
                    "/episode-budget-b" => """<iframe src="/episode-budget-ba"></iframe><iframe src="/episode-budget-bb"></iframe>""",
                    "/episode-budget-ba" => """<video src="/clips/over-budget.mp4"></video>""",
                    "/episode-private-frame" => """<iframe data-src="/episode-private-frame-child"></iframe>""",
                    "/episode-private-frame-child" => """<iframe allowfullscreen data-src="http://127.0.0.2/private"></iframe>""",
                    "/episode-private-media" => """<iframe data-src="/episode-private-media-child"></iframe>""",
                    "/episode-private-media-child" => """<video data-src="http://127.0.0.2/private.mp4"></video>""",
                    "/episode-private-redirect-root" => """<iframe data-src="/episode-private-redirect"></iframe>""",
                    "/episode-missing-root" => """<iframe src="/episode-missing-404"></iframe><iframe src="/episode-missing-middle"></iframe>""",
                    "/episode-missing-middle" => """<iframe src="/episode-missing-redirect"></iframe><iframe src="/episode-public-fallback"></iframe>""",
                    "/episode-missing-all" => """<iframe src="/episode-missing-410"></iframe><iframe src="/episode-missing-404"></iframe>""",
                    "/episode-missing-denied-root" => """<iframe src="/episode-missing-404"></iframe><iframe src="/episode-denied-frame"></iframe>""",
                    "/episode-missing-limited-root" => """<iframe src="/episode-missing-404"></iframe><iframe src="/episode-limited-frame"></iframe>""",
                    "/episode-denied-root" => """<iframe data-src="/episode-denied-frame"></iframe><iframe src="/episode-public-fallback"></iframe>""",
                    "/episode-limited-root" => """<iframe data-src="/episode-limited-frame"></iframe><iframe src="/episode-public-fallback"></iframe>""",
                    "/episode-public-fallback" => """<video src="/clips/fallback.mp4"></video>""",
                    "/html-inner" => """
                        <!doctype html><base href="/clips/"><script>let s="<video src='bad.mp4'>";</script>
                        <!-- <video src="comment.mp4"/> --><div title="<video src='attr.mp4'>">Fixture</div>
                        <video poster="not-a-video.png"><source src="audio.opus" type="audio/opus">
                        <source src="video.webm?a=1&amp;b=2" width="3840" height="1600">
                        <source src="alternative.mp4" data-res="1080p"><track kind="captions" srclang="en" src="en.vtt"></video>
                        <video src="unrelated.mp4"></video>
                        """,
                    _ => "MP4"
                });
                var wire = $"HTTP/1.1 {code} Fixture\r\n{headers}Content-Type: {media}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                if (path.StartsWith("/limited.mp4", StringComparison.Ordinal) || path == "/early.mp4")
                    wire = "HTTP/1.1 103 Early Hints\r\nLink: </example>\r\n\r\n" + wire;
                await stream.WriteAsync(Encoding.ASCII.GetBytes(wire + (parts[0] == "HEAD" ? "" : body)), ct);
            }
            catch (IOException) { }
            catch (AuthenticationException) { }
            catch (OperationCanceledException) { }
        }
    }

    private async Task ForwardAsync(Stream client, int port, CancellationToken ct)
    {
        Requests.AddOrUpdate("CONNECT", 1, (_, count) => count + 1);
        using var origin = new TcpClient();
        await origin.ConnectAsync(IPAddress.Loopback, port, ct);
        var target = origin.GetStream();
        await client.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upload = client.CopyToAsync(target, relay.Token);
        var download = target.CopyToAsync(client, relay.Token);
        await Task.WhenAny(upload, download);
        await relay.CancelAsync();
        await Task.WhenAll(upload, download);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        listener.Stop();
        certificates?.Dispose();
        lifetime.Dispose();
    }
}
