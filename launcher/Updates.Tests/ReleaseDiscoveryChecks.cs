using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using UltimateAiPlayer.Updates;

internal static class ReleaseDiscoveryChecks
{
    private const string Root = "https://github.com/" + ReleaseFormat.Repository + "/releases";
    private const string Api = "https://api.github.com/repos/" + ReleaseFormat.Repository + "/releases?per_page=30";
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private const string EmptyFeed = """<feed xmlns="http://www.w3.org/2005/Atom"/>""";

    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var clock = new ManualClock();
        var script = new Script();
        using var client = new HttpClient(script);
        var cache = Path.Combine(folder, "catalog.json");
        var discovery = new ReleaseDiscovery(client, clock, cache);
        var blocked = Reply(HttpStatusCode.Forbidden, """
            {"message":"API rate limit exceeded for the shared address"}
            """);
        blocked.Headers.Add("X-RateLimit-Remaining", "0");
        blocked.Headers.Add("X-RateLimit-Reset", Start.AddMinutes(7).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        blocked.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(12));
        script.Add(HttpMethod.Get, Api, blocked);
        QueueStable(script, "0.3.3");
        script.Add(HttpMethod.Get, Root + ".atom", Reply(HttpStatusCode.OK,
            Feed(Root + "/tag/v0.3.4-test.2", Root + "/tag/v0.3.4-test.10", Root + "/tag/v0.3.5",
                "https://example.com/" + ReleaseFormat.Repository + "/releases/tag/v9.0.0-test.1")));
        QueueAssets(script, "0.3.4-test.10");

        var first = await discovery.CheckAsync(default);
        check(first.LatestStable?.Version == "0.3.3" && first.LatestTest?.Version == "0.3.4-test.10",
            "GitHub 403 falls back to the stable redirect and reads only test tags from the Atom listing");
        check(first.StableStatus?.Contains(DisplayDate(Start.AddMinutes(12)), StringComparison.Ordinal) == true,
            "The longer Retry-After wins over the API reset time");
        check(script.Pending == 0, "The fallback confirms both assets at their trusted, versioned locations");
        var repeat = await discovery.CheckAsync(default);
        check(repeat.LatestTest?.Version == first.LatestTest?.Version, "Fresh results avoid all requests on a repeated check");

        clock.Now = Start.AddMinutes(8);
        var restarted = new ReleaseDiscovery(client, clock, cache);
        QueueStable(script, "0.3.3");
        script.Add(HttpMethod.Get, Root + ".atom", Reply(HttpStatusCode.OK, EmptyFeed));
        var refreshed = await restarted.CheckAsync(default);
        check(refreshed.LatestStable?.Version == "0.3.3" && refreshed.LatestTest is null && script.Pending == 0,
            "A persisted cooldown suppresses API access after restart even after the cache is stale");

        clock.Now = Start.AddMinutes(14);
        script.Add(HttpMethod.Get, Api, Reply(HttpStatusCode.OK, "[]"));
        var resumed = await restarted.CheckAsync(default);
        check(resumed.LatestStable is null && resumed.StableStatus is null && script.Pending == 0,
            "API access resumes once the retry time and cache freshness have elapsed");

        clock.Now = Start;
        discovery = new ReleaseDiscovery(client, clock, null);
        var tooMany = Reply((HttpStatusCode)429);
        tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(Start.AddMinutes(9));
        script.Add(HttpMethod.Get, Api, tooMany);
        script.Add(HttpMethod.Get, Root + "/latest", Redirect("https://example.com/outside"));
        script.Add(HttpMethod.Get, Root + ".atom", Reply(HttpStatusCode.OK,
            Feed(Root + "/tag/v0.3.5", Root + "/tag/v0.3.5-test.1?query=bad",
                Root.Replace("github.com/", "user@github.com/") + "/tag/v0.3.6-test.1")));
        var invalid = await discovery.CheckAsync(default);
        check(invalid.LatestStable is null && invalid.LatestTest is null &&
              invalid.StableStatus?.Contains("неожиданный адрес", StringComparison.Ordinal) == true && script.Pending == 0,
            "Unexpected latest redirects and invalid feed links never trigger additional requests");
        check(invalid.StableStatus?.Contains(DisplayDate(Start.AddMinutes(9)), StringComparison.Ordinal) == true,
            "HTTP 429 with an HTTP-date advertises the time when requests can resume");

        discovery = new ReleaseDiscovery(client, clock, null);
        script.Add(HttpMethod.Get, Api, Reply(HttpStatusCode.Forbidden, "API rate limit exceeded."));
        script.Add(HttpMethod.Get, Root + "/latest", Redirect(Root + "/tag/v9.0.0-test.1"));
        script.Add(HttpMethod.Get, Root + ".atom", Reply(HttpStatusCode.OK,
            """<!DOCTYPE feed [<!ENTITY ext SYSTEM "file:///secret">]><feed xmlns="http://www.w3.org/2005/Atom">&ext;</feed>"""));
        var malformed = await discovery.CheckAsync(default);
        check(malformed.LatestStable is null && malformed.LatestTest is null && script.Pending == 0 &&
              malformed.TestStatus?.Contains("некорректный список", StringComparison.Ordinal) == true,
            "The stable redirect refuses preview tags and the feed rejects external entities");
        check(malformed.StableStatus?.Contains(DisplayDate(Start.AddMinutes(1)), StringComparison.Ordinal) == true,
            "A quota error without retry headers falls back to a one-minute pause");

        discovery = new ReleaseDiscovery(client, clock, null);
        script.Add(HttpMethod.Get, Api, Reply(HttpStatusCode.Forbidden, "Forbidden"));
        var websiteLimited = Reply((HttpStatusCode)429);
        websiteLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
        script.Add(HttpMethod.Get, Root + "/latest", websiteLimited);
        var web = await discovery.CheckAsync(default);
        check(web.TestStatus?.Contains("лимит запросов сайта GitHub", StringComparison.Ordinal) == true &&
              web.StableStatus?.Contains("HTTP 403", StringComparison.Ordinal) == true && script.Pending == 0,
            "Website rate limiting pauses the feed and a generic 403 is distinguished from API exhaustion");
        try
        {
            using var _ = await discovery.GetAssetAsync(new Uri(Root + "/download/v0.3.3/a.zip"), default);
            check(false, "A paused website must not be queried for downloads");
        }
        catch (UpdateException error)
        {
            check(error.Message.Contains(DisplayDate(Start.AddMinutes(3)), StringComparison.Ordinal),
                "Downloading also respects the website Retry-After");
        }

        discovery = new ReleaseDiscovery(client, clock, null);
        var quota = Reply(HttpStatusCode.OK, StableJson("0.3.3"));
        quota.Headers.Add("X-RateLimit-Remaining", "0");
        quota.Headers.Add("X-RateLimit-Reset", Start.AddMinutes(8).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        script.Add(HttpMethod.Get, Api, quota);
        var successful = await discovery.CheckAsync(default);
        check(successful.LatestStable?.Version == "0.3.3" &&
              successful.StableStatus?.Contains(DisplayDate(Start.AddMinutes(8)), StringComparison.Ordinal) == true,
            "A successful request that exhausts the API quota also saves its reset time");
        clock.Now = Start.AddMinutes(6);
        script.Offline(Root + "/latest");
        script.Offline(Root + ".atom");
        var remembered = await discovery.CheckAsync(default);
        check(remembered.LatestStable?.Version == "0.3.3" &&
              remembered.StableStatus?.Contains("Показаны сохранённые данные", StringComparison.Ordinal) == true,
            "Network loss shows the last known version with its cache status without using the paused API");
        clock.Now = Start.AddDays(2);
        script.Offline(Api);
        script.Offline(Root + "/latest");
        script.Offline(Root + ".atom");
        var offline = await discovery.CheckAsync(default);
        check(offline.LatestStable is null && offline.StableStatus?.Contains("Нет соединения", StringComparison.Ordinal) == true,
            "An old cache expires and network loss is reported instead of claiming that no updates exist");

        discovery = new ReleaseDiscovery(client, clock, null);
        script.Add(HttpMethod.Get, Api, Reply(HttpStatusCode.ServiceUnavailable));
        script.Add(HttpMethod.Get, Root + "/latest", Redirect(Root + "/tag/v0.3.3"));
        var proof = Asset("0.3.3") + ".release.json";
        script.Add(HttpMethod.Head, proof, Redirect("https://release-assets.githubusercontent.com/proof"));
        script.Add(HttpMethod.Head, "https://release-assets.githubusercontent.com/proof", Redirect("http://example.com/proof"));
        script.Add(HttpMethod.Get, Root + ".atom", Reply(HttpStatusCode.OK,
            Feed(Root + "/tag/v0.3.4-test.2", Root + "/tag/v0.3.4-test.10")));
        script.Add(HttpMethod.Head, Asset("0.3.4-test.10") + ".release.json", Reply(HttpStatusCode.NotFound));
        QueueAssets(script, "0.3.4-test.2");
        var partial = await discovery.CheckAsync(default);
        check(partial.LatestStable is null && partial.LatestTest?.Version == "0.3.4-test.2" && script.Pending == 0 &&
              partial.StableStatus?.Contains("недоверенный адрес", StringComparison.Ordinal) == true,
            "Asset redirects are validated at every hop and incomplete previews are skipped");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            await discovery.CheckAsync(stop.Token);
            check(false, "Cancelled checks must not proceed");
        }
        catch (OperationCanceledException) { check(script.Pending == 0, "Cancellation stops discovery without retrying"); }
    }

    private static string DisplayDate(DateTimeOffset value) =>
        value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss 'UTC'zzz", CultureInfo.InvariantCulture);

    private static string Asset(string version) => Root + "/download/v" + version + "/" + ReleaseFormat.Archive(version);

    private static string StableJson(string version) => $$"""
        [{"draft":false,"prerelease":false,"tag_name":"v{{version}}","assets":[
          {"browser_download_url":"{{Asset(version)}}"},{"browser_download_url":"{{Asset(version)}}.release.json"}]}]
        """;

    private static string Feed(params string[] links) => """<feed xmlns="http://www.w3.org/2005/Atom">""" +
        string.Concat(links.Select(url => $"""<entry><link rel="alternate" href="{url}"/></entry>""")) + "</feed>";

    private static void QueueStable(Script script, string version)
    {
        script.Add(HttpMethod.Get, Root + "/latest", Redirect(Root + "/tag/v" + version));
        QueueAssets(script, version);
    }

    private static void QueueAssets(Script script, string version)
    {
        script.Add(HttpMethod.Head, Asset(version) + ".release.json", Reply(HttpStatusCode.OK));
        script.Add(HttpMethod.Head, Asset(version), Reply(HttpStatusCode.OK));
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8) };

    private static HttpResponseMessage Redirect(string url)
    {
        var response = Reply(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url);
        return response;
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Script : HttpMessageHandler
    {
        private readonly Queue<(HttpMethod Method, string Uri, HttpResponseMessage? Reply)> expected = new();
        public int Pending => expected.Count;

        public void Add(HttpMethod method, string uri, HttpResponseMessage reply) => expected.Enqueue((method, uri, reply));
        public void Offline(string uri) => expected.Enqueue((HttpMethod.Get, uri, null));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.TryDequeue(out var next) || request.Method != next.Method ||
                request.RequestUri?.AbsoluteUri != next.Uri || request.Headers.Authorization is not null)
                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            return next.Reply is null ? throw new HttpRequestException("Offline test") : Task.FromResult(next.Reply);
        }
    }
}
