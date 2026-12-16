using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class AdaptiveManifestChecks
{
    private static readonly NetworkAddressPolicy Policy = new(address => address.Equals(IPAddress.Loopback));
    internal const string BasicHls = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\npart.ts\n#EXT-X-ENDLIST\n";
    internal const string BasicDash = """
        <?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
          <Period><AdaptationSet mimeType="video/mp4"><Representation id="only" width="640" height="360" bandwidth="250000"><BaseURL>stream.mp4</BaseURL></Representation></AdaptationSet></Period>
        </MPD>
        """;

    internal static string? Fixture(string path, int observed) => path switch
    {
        "/adaptive/master.m3u8" or "/adaptive/opaque" => """
            #EXTM3U
            #EXT-X-VERSION:6
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="English, stereo",LANGUAGE="en",DEFAULT=YES,AUTOSELECT=YES,URI="audio/en.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Spanish",LANGUAGE="es",AUTOSELECT=YES,URI="audio/es.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="b",NAME="Deutsch",LANGUAGE="de",DEFAULT=YES,URI="audio/de.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=640x360,CODECS="avc1.42001e,mp4a.40.2",AUDIO="a"
            video/360.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=1300000,RESOLUTION=1280x720,CODECS="avc1.4d001f,mp4a.40.2",AUDIO="a"
            video/720.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1920x1080,AUDIO="b"
            video/1080.m3u8
            """,
        "/adaptive/secure.m3u8" => "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=SAMPLE-AES,URI=\"/adaptive/key\"\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nvideo/360.m3u8\n",
        "/adaptive/rolling.m3u8" => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=640x360\nvideo/live.m3u8\n",
        "/adaptive/video/live.m3u8" => observed <= 2 ?
            "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:6,\npart7.ts\n" :
            "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"/adaptive/key\"\n#EXTINF:6,\npart8.ts\n",
        "/adaptive/video/360.m3u8" => BasicHls.Replace("part.ts", "third.ts", StringComparison.Ordinal),
        "/adaptive/video/720.m3u8" => BasicHls.Replace("part.ts", "selected.ts", StringComparison.Ordinal),
        "/adaptive/audio/es.m3u8" => BasicHls.Replace("part.ts", "spanish.m4s", StringComparison.Ordinal),
        "/adaptive/dash.mpd" => """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT6S">
              <BaseURL>./tracks/</BaseURL><Period id="p0" start="PT0S">
                <AdaptationSet id="v" contentType="video" mimeType="video/mp4">
                  <SegmentTemplate media="$RepresentationID$/seg-$Number%05d$.m4s" initialization="$RepresentationID$/init.mp4" startNumber="1" duration="6" />
                  <Representation id="small" width="640" height="360" bandwidth="250000"/>
                  <Representation id="large" width="1280" height="720" bandwidth="900000"/>
                </AdaptationSet>
                <AdaptationSet id="en" contentType="audio" mimeType="audio/mp4" lang="en"><Role value="main"/><Representation id="english" bandwidth="96000"><BaseURL>en.m4a</BaseURL></Representation></AdaptationSet>
                <AdaptationSet id="fr" contentType="audio" mimeType="audio/mp4" lang="fr"><Label>French stereo</Label><Representation id="french" bandwidth="96000"><BaseURL>fr.m4a</BaseURL></Representation></AdaptationSet>
              </Period>
            </MPD>
            """,
        "/adaptive/protected.mpd" => BasicDash.Replace("<Period>", "<Period><ContentProtection schemeIdUri=\"urn:mpeg:dash:mp4protection:2011\"/>", StringComparison.Ordinal),
        "/adaptive/xlink.mpd" => "<MPD xmlns:xlink=\"http://www.w3.org/1999/xlink\"><Period xlink:href=\"/adaptive/unrequested.xml\" /></MPD>",
        "/adaptive/dtd.mpd" => "<!DOCTYPE MPD [<!ENTITY item SYSTEM 'http://127.0.0.1/unrequested'>]><MPD>&item;</MPD>",
        "/adaptive/anonymous-live.mpd" => BasicDash.Replace("type=\"static\"", "type=\"dynamic\"", StringComparison.Ordinal),
        "/episode-adaptive" => """
            <video><source src="/adaptive/secure.m3u8" type="application/vnd.apple.mpegurl"></video>
            <video><source src="/adaptive/master.m3u8" type="application/vnd.apple.mpegurl"></video>
            """,
        "/episode-adaptive-extensionless" => """
            <video><source src="/adaptive/opaque" type="application/vnd.apple.mpegurl"></video>
            """,
        _ => null
    };

    internal static IEnumerable<(string Name, Func<Task> Run)> Tests()
    {
        yield return ("HLS exact quality and audio expose only selected clear playlists through the guard", HlsSelection);
        yield return ("HLS live refresh refuses encryption before the native demuxer can see a key", HlsLiveProtection);
        yield return ("DASH exact presentation selection preserves templates and the checked origin", DashSelection);
        yield return ("Adaptive formats reject DRM metadata, external XML and reserved redirects", RejectProtected);
        yield return ("HTML adaptive discovery preserves other checked public candidates", HtmlDiscovery);
        yield return ("Declared extensionless manifests are inspected and unsupported split adaptive audio stays out", ManifestHints);
        yield return ("DASH live decisions with no stable authored identities are Auto-only", AnonymousDash);
    }

    private static Task<ResolvedMedia> Open(LocalFixture origin, GuardedMediaProxy guard, string path) =>
        new UniversalLinkResolver(Policy, executableLookup: (_, _) => null).ResolveAsync(origin.BaseUrl + path,
            VideoQuality.Auto, new ResolverOptions(Path.GetTempPath()), guard, default);

    private static async Task HlsSelection()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        var candidate = (await Open(origin, guard, "/adaptive/master.m3u8")).Candidates.Single();
        var options = candidate.Adaptive!.Video;
        var medium = options.Single(item => item.Height == 720);
        var spanish = medium.Audio.Single(item => item.Language == "es");
        Check(options.Count == 3 && medium.Audio[0].Name == "English, stereo", "Quoted CODECS or audio display names were split.");
        Check(medium.Id.Length == 64 && !medium.Id.Contains(origin.BaseUrl, StringComparison.Ordinal), "UI metadata unexpectedly contains a source URL.");

        var selected = await guard.PrepareAdaptiveAsync(candidate, new(medium.Id, spanish.Id), default);
        using var native = guard.CreateHttpClient();
        var master = await native.GetStringAsync(selected.Video);
        Check(selected.Height == 720 && Count(master, "#EXT-X-STREAM-INF:") == 1 &&
            Count(master, "#EXT-X-MEDIA:") == 1 && master.Contains("LANGUAGE=\"es\"", StringComparison.Ordinal),
            "Exact HLS selection was not carried to the served manifest.");
        var paths = master.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("http://", StringComparison.Ordinal)).ToArray();
        Check(paths.Length == 1 && (await native.GetStringAsync(paths.Single())).Contains(origin.BaseUrl + "/adaptive/video/selected.ts", StringComparison.Ordinal),
            "The video child URI was not guarded and rebased against its original document.");
        var audioPath = master.Split('\n').Single(line => line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)).Split("URI=\"")[1].Split('"')[0];
        Check((await native.GetStringAsync(audioPath)).Contains(origin.BaseUrl + "/adaptive/audio/spanish.m4s", StringComparison.Ordinal),
            "The selected audio child was not available alongside the selected video.");
        Check(!origin.Requests.ContainsKey("/adaptive/video/360.m3u8") && !origin.Requests.ContainsKey("/adaptive/audio/en.m3u8"),
            "Explicit selection fetched a nonselected child playlist.");

        var automatic = await guard.PrepareAdaptiveAsync(candidate, new(AudioId: spanish.Id), default);
        var automaticMaster = await native.GetStringAsync(automatic.Video);
        Check(Count(automaticMaster, "#EXT-X-STREAM-INF:") == 2 && !automaticMaster.Contains("1920x1080", StringComparison.Ordinal),
            "Auto video kept a variant that cannot deliver the selected audio.");
        using var stale = await native.GetAsync(selected.Video);
        Check(stale.StatusCode == HttpStatusCode.NotFound, "Superseded playback lease is still accessible.");
        await Expect(ResolveError.NoFormats, () => guard.PrepareAdaptiveAsync(candidate, new(medium.Id, "missing-track"), default));
    }

    private static async Task HlsLiveProtection()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        using var native = guard.CreateHttpClient();
        var candidate = (await Open(origin, guard, "/adaptive/rolling.m3u8")).Candidates.Single();
        var prepared = await guard.PrepareAdaptiveAsync(candidate, new(), default);
        var master = await native.GetStringAsync(prepared.Video);
        var uri = master.Split('\n').Single(line => line.StartsWith("http://", StringComparison.Ordinal)).Trim();
        Check((await native.GetStringAsync(uri)).Contains("part7.ts", StringComparison.Ordinal), "Clear live media was omitted.");
        using var rejected = await native.GetAsync(uri);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden && guard.LastNetworkFailure?.Reason == ResolveError.AccessDenied &&
            !origin.Requests.ContainsKey("/adaptive/key"), "Protected live refresh did not fail before exposing its key URI.");
    }

    private static async Task DashSelection()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        var candidate = (await Open(origin, guard, "/adaptive/dash.mpd")).Candidates.Single();
        var low = candidate.Adaptive!.Video.Single(track => track.Height == 360);
        var french = low.Audio.Single(track => track.Language == "fr");
        Check(french.Name == "French stereo" && low.Audio.Single(track => track.Language == "en").IsDefault,
            "DASH track labels or primary role disappeared.");
        var selected = await guard.PrepareAdaptiveAsync(candidate, new(low.Id, french.Id), default);
        using var native = guard.CreateHttpClient();
        var mpd = XDocument.Parse(await native.GetStringAsync(selected.Video));
        var ns = mpd.Root!.Name.Namespace;
        Check(mpd.Descendants(ns + "Representation").Select(x => (string?)x.Attribute("id")).SequenceEqual(new[] { "small", "french" }),
            "Filtered DASH manifest does not carry the requested representation and audio group.");
        Check(mpd.Root.Element(ns + "BaseURL")!.Value == origin.BaseUrl + "/adaptive/tracks/" &&
            (string?)mpd.Descendants(ns + "SegmentTemplate").Single().Attribute("media") == "$RepresentationID$/seg-$Number%05d$.m4s",
            "DASH selection changed relative path resolution or segment templates.");
        Check(origin.Requests.Keys.All(path => path == "/adaptive/dash.mpd"), "DASH analysis downloaded media before selection.");
    }

    private static async Task RejectProtected()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        await Expect(ResolveError.AccessDenied, () => Open(origin, guard, "/adaptive/secure.m3u8"));
        await Expect(ResolveError.AccessDenied, () => Open(origin, guard, "/adaptive/protected.mpd"));
        await Expect(ResolveError.Unsupported, () => Open(origin, guard, "/adaptive/xlink.mpd"));
        await Expect(ResolveError.Unsupported, () => Open(origin, guard, "/adaptive/dtd.mpd"));
        await Expect(ResolveError.UnsafeAddress, () => Open(origin, guard, "/adaptive/redirect-internal.m3u8"));
        using var native = guard.CreateHttpClient();
        using var unknown = await native.GetAsync("http://universal-stream.invalid/unminted.m3u8");
        Check(unknown.StatusCode == HttpStatusCode.NotFound && !origin.Requests.ContainsKey("/adaptive/key") &&
            !origin.Requests.ContainsKey("/adaptive/unrequested.xml"), "The proxy requested a key or followed an external XML reference.");
    }

    private static async Task HtmlDiscovery()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        var media = await Open(origin, guard, "/episode-adaptive");
        Check(media.Candidates.Single().Adaptive?.Video.Count == 3 && media.SourceChoices.Single().Number == 2,
            "A protected neighboring player either blocked the available source or appeared as an option.");
    }

    private static async Task ManifestHints()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        var media = await Open(origin, guard, "/episode-adaptive-extensionless");
        Check(media.Candidates.Single().Adaptive is { Kind: AdaptiveManifestKind.Hls, Video.Count: 3 },
            "An extensionless source with a declared HLS media type did not reach the checked manifest reader.");

        using var detected = JsonDocument.Parse("""
            {"formats":[{"url":"https://media.example/opaque","protocol":"m3u8_native","vcodec":"avc1","acodec":"aac"}]}
            """);
        var declared = MediaFormats.Select("https://media.example/page", detected.RootElement, VideoQuality.Auto);
        Check(declared.Candidates.Single().Adaptive?.Kind == AdaptiveManifestKind.Hls,
            "Extractor protocol did not preserve the extensionless video routing hint.");

        using var split = JsonDocument.Parse("""
            {"formats":[{"url":"https://media.example/video.mp4","protocol":"https","vcodec":"avc1","acodec":"none"},
             {"url":"https://media.example/opaque-audio","protocol":"m3u8_native","vcodec":"none","acodec":"aac"}]}
            """);
        await Expect(ResolveError.NoFormats, () => Task.FromResult(MediaFormats.Select(
            "https://media.example/page", split.RootElement, VideoQuality.Auto)));
    }

    private static async Task AnonymousDash()
    {
        using var origin = new LocalFixture();
        using var guard = new GuardedMediaProxy(Policy);
        var candidate = (await Open(origin, guard, "/adaptive/anonymous-live.mpd")).Candidates.Single();
        Check(candidate.Adaptive is { Kind: AdaptiveManifestKind.Dash, Video.Count: 0 }, "Unstable live identities were offered as exact selections.");
        var automatic = await guard.PrepareAdaptiveAsync(candidate, new(), default);
        using var native = guard.CreateHttpClient();
        Check((await native.GetStringAsync(automatic.Video)).Contains("id=\"only\"", StringComparison.Ordinal), "The clear live Auto route lost its representation.");
    }

    private static int Count(string body, string prefix) => body.Split('\n').Count(line => line.StartsWith(prefix, StringComparison.Ordinal));

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static async Task Expect(ResolveError reason, Func<Task> action)
    {
        try { await action(); }
        catch (ResolveException error) when (error.Reason == reason) { return; }
        throw new InvalidOperationException($"Expected {reason} error.");
    }
}
