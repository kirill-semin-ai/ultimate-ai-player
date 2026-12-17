using System.Net;
using System.Text;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class OpenGraphChecks
{
    internal static async Task RunAsync()
    {
        const string url = """<meta property="og:video" content="/candidate.mp4">""";
        const string type = """<meta property="og:video:type" content="video/mp4">""";
        const string metadata = url + type;
        var requestsWithBrowserData = 0;
        using var origin = new LocalFixture(tls: true, respond: (method, path, headers) =>
        {
            if (path is "/candidate.mp4" or "/confirmed.mp4" &&
                (method != "HEAD" || headers.Any(header => header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ||
                    header.StartsWith("Referer:", StringComparison.OrdinalIgnoreCase) ||
                    header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))))
                Interlocked.Increment(ref requestsWithBrowserData);

            return path switch
            {
                "/watch" => Page(url + url + type, "<noscript><video src='/ignored.mp4'></video></noscript>"),
                "/conflict" => Page(metadata + """<meta property="og:video:secure_url" content="/other.mp4">"""),
                "/different-mime" => Page(metadata + """<meta property="og:video:type" content="video/webm">"""),
                "/missing-type" => Page(url),
                "/wrong-type-order" => Page(type + url),
                "/no-root" => Page(url.Replace("og:video", "og:video:secure_url") + type),
                "/non-video" => Page("""<meta property="og:image" content="/candidate.mp4">""" + type),
                "/outside-head" => Page("", metadata),
                "/inert-head" => Page($"<template>{metadata}</template>"),
                "/unclosed-head" => new("text/html", Encoding.UTF8.GetBytes($"<head><div>{metadata}</div>")),
                "/cross-origin" => Page(url.Replace("/candidate.mp4", "https://127.0.0.1:1/candidate.mp4") + type),
                "/embedded-credentials" => Page(url.Replace("/candidate.mp4", "https://user:pass@127.0.0.1/candidate.mp4") + type),
                "/query" => Page(url.Replace("/candidate.mp4", "/candidate.mp4?token=forbidden") + type),
                "/signed-path" => Page(url.Replace("/candidate.mp4", "/token/forbidden/candidate.mp4") + type),
                "/signed-redirect" => Page(url.Replace("/candidate.mp4", "/redirect-signed.mp4") + type),
                "/fragment" => Page(url.Replace("/candidate.mp4", "/candidate.mp4#frame") + type),
                "/mislabelled-url" => Page(url.Replace("/candidate.mp4", "/candidate.webm") + type),
                "/mislabelled-http" => Page(url.Replace("/candidate.mp4", "/html.mp4") + type),
                "/plain-redirect" => Page(url.Replace("/candidate.mp4", "/redirect-http.mp4") + type),
                "/query-redirect" => Page(url.Replace("/candidate.mp4", "/redirect-query.mp4") + type),
                "/refusal" => Page(url.Replace("/candidate.mp4", "/denied.mp4") + type),
                "/truncated" => Page(metadata, new string(' ', 256 * 1024) + "<video src='/primary.mp4'></video>"),
                "/html-player" or "/frame" => Page(path == "/frame" ? "" : metadata, "<video src='/primary.mp4'></video>"),
                "/framed-player" => Page(metadata, "<iframe src='/frame'></iframe>"),
                "/context-bound-frame" => Page(metadata, "<iframe src='/frame' sandbox></iframe>"),
                "/browser-only-video" => Page(metadata, "<video src='blob:https://example.com/id'></video>"),
                "/candidate.mp4" => new("video/mp4", [], 302, "Location: /confirmed.mp4\r\nSet-Cookie: session=fixture\r\n"),
                "/confirmed.mp4" => new("video/mp4", []),
                "/html.mp4" => Page(""),
                "/redirect-http.mp4" => new("video/mp4", [], 302, "Location: http://127.0.0.1:1/other.mp4\r\n"),
                "/redirect-query.mp4" => new("video/mp4", [], 302, "Location: /confirmed.mp4?token=forbidden\r\n"),
                "/redirect-signed.mp4" => new("video/mp4", [], 302, "Location: /signature%3Dforbidden/confirmed.mp4\r\n"),
                "/denied.mp4" => new("video/mp4", [], 403),
                _ => null
            };
        });

        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var resolver = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
        using var proxy = new GuardedMediaProxy(policy, testTrust: LoopbackTls.Chain(origin.TestRoot!));

        Task<ResolvedMedia> Open(string path) => resolver.ResolveAsync(origin.BaseUrl + path, VideoQuality.Auto,
            new ResolverOptions(Path.GetTempPath()), proxy, default);

        var media = await Open("/watch");
        Require(media.Candidates.Single().Video == origin.BaseUrl + "/confirmed.mp4" &&
            origin.Requests.GetValueOrDefault("/candidate.mp4") == 1 && origin.Requests.GetValueOrDefault("/confirmed.mp4") == 1 &&
            Volatile.Read(ref requestsWithBrowserData) == 0, "The confirmed typed Open Graph route must be anonymous and deduplicated.");

        foreach (var path in new[] { "/conflict", "/different-mime", "/missing-type", "/wrong-type-order", "/no-root",
            "/non-video", "/outside-head", "/inert-head", "/unclosed-head", "/cross-origin", "/embedded-credentials",
            "/query", "/signed-path", "/fragment", "/mislabelled-url", "/mislabelled-http", "/plain-redirect",
            "/query-redirect", "/signed-redirect", "/truncated", "/context-bound-frame", "/browser-only-video" })
            await Expect(ResolveError.MissingDependency, path, Open);

        Require(origin.Requests.GetValueOrDefault("/candidate.mp4") == 1 && origin.Requests.GetValueOrDefault("/confirmed.mp4") == 1 &&
            !origin.Requests.ContainsKey("/frame") && !origin.Requests.ContainsKey("/other.mp4") &&
            !origin.Requests.Keys.Any(path => path.Contains('?') || path.Contains("forbidden", StringComparison.Ordinal)),
            "Rejected metadata or a context-bound frame reached the origin.");
        await Expect(ResolveError.AccessDenied, "/refusal", Open);
        Require(origin.Requests.GetValueOrDefault("/denied.mp4") == 1, "The metadata probe retried a refused resource.");

        foreach (var path in new[] { "/html-player", "/framed-player" })
            Require((await Open(path)).Candidates.Single().Video == origin.BaseUrl + "/primary.mp4",
                "Open Graph took priority over normal HTML5 media or an iframe.");
        Require(origin.Requests.GetValueOrDefault("/candidate.mp4") == 1, "The optional metadata was fetched despite normal media.");
    }

    private static FixtureReply Page(string head, string body = "") =>
        new("text/html", Encoding.UTF8.GetBytes($"<!doctype html><html><head>{head}</head><body>{body}</body></html>"));

    private static async Task Expect(ResolveError reason, string path, Func<string, Task<ResolvedMedia>> open)
    {
        try { _ = await open(path); }
        catch (ResolveException error) when (error.Reason == reason) { return; }
        throw new InvalidOperationException($"Expected {reason} for {path}.");
    }

    private static void Require(bool accepted, string failure)
    {
        if (!accepted)
            throw new InvalidOperationException(failure);
    }
}
