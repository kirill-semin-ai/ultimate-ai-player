using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal sealed class DashManifest : AdaptiveManifest
{
    private const int MaxOptions = 64;
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";
    private static readonly string[] ProtectedNames = ["ContentProtection", "pssh", "default_KID", "laurl", "pro"];

    private sealed record AudioTrack(XElement Element, AdaptiveAudioOption Option);
    private sealed record VideoTrack(XElement Element, XElement Set, string Id, int? Width, int? Height, long? Bandwidth, string? Codecs);
    private readonly XDocument document;
    private readonly VideoTrack[] video;
    private readonly AudioTrack[] audio;

    private DashManifest(Uri address, XDocument document, VideoTrack[] video, AudioTrack[] audio) : base(address)
    {
        this.document = document;
        this.video = video;
        this.audio = audio;
        Catalog = new(AdaptiveManifestKind.Dash, video.Select(track => new AdaptiveVideoOption(
            track.Id, track.Width, track.Height, track.Bandwidth, Display(track.Codecs),
            audio.Select(item => item.Option).ToArray())).ToArray());
    }

    public override AdaptiveMediaCatalog Catalog { get; }
    private XElement Root => document.Root!;
    private bool Dynamic => (string?)Root.Attribute("type") == "dynamic";

    public static DashManifest Parse(Uri address, string text)
    {
        XDocument document;
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            });
            document = XDocument.Load(reader);
        }
        catch (XmlException) { throw Unsupported(); }

        if (document.Root is not { Name.LocalName: "MPD" } root ||
            root.Name.NamespaceName is not ("" or "urn:mpeg:dash:schema:mpd:2011") ||
            (string?)root.Attribute("type") is not (null or "static" or "dynamic"))
            throw Unsupported();
        var all = root.DescendantsAndSelf().Take(32_769).ToArray();
        if (all.Length > 32_768 || all.Any(element => element.Ancestors().Take(33).Count() > 32))
            throw Unsupported();
        if (all.Any(element => ProtectedNames.Contains(element.Name.LocalName, StringComparer.OrdinalIgnoreCase) ||
            element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                ProtectedNames.Contains(attribute.Name.LocalName, StringComparer.OrdinalIgnoreCase))))
            throw Protected();
        if (all.Any(element => element.Attributes().Any(attribute =>
            attribute.Name.Namespace == XLink || attribute.Name == XNamespace.Xml + "base")))
            throw Unsupported();

        var ns = root.Name.Namespace;
        var periods = root.Elements(ns + "Period").Take(65).ToArray();
        if (periods.Length is 0 or > 64)
            throw Unsupported();
        RebaseAndValidate(root, address);
        if (periods.Length != 1)
            return new(address, document, [], []);

        var period = periods[0];
        var dynamic = (string?)root.Attribute("type") == "dynamic";
        if (dynamic && string.IsNullOrWhiteSpace((string?)period.Attribute("id")))
            return new(address, document, [], []);
        var video = new List<VideoTrack>();
        var audio = new List<AudioTrack>();
        foreach (var set in period.Elements(ns + "AdaptationSet"))
        {
            var replicas = set.Elements(ns + "Representation").ToArray();
            if (replicas.Length == 0)
                continue;
            var types = replicas.Select(element => TrackType(element, set)).Distinct().ToArray();
            var type = types.Length == 1 ? types[0] : null;
            if (type is not ("audio" or "video"))
            {
                // A mixed AdaptationSet has no unambiguous representation-to-track mapping.
                if (types.Any(kind => kind is "audio" or "video"))
                    return new(address, document, [], []);
                continue;
            }
            var setId = (string?)set.Attribute("id");
            if (dynamic && string.IsNullOrWhiteSpace(setId))
                return new(address, document, [], []);
            setId ??= Id("dash-anonymous-set", set.ToString(SaveOptions.DisableFormatting));
            if (type == "audio")
            {
                var language = Display((string?)set.Attribute("lang"));
                var role = set.Elements(ns + "Role").Select(item => (string?)item.Attribute("value")).FirstOrDefault();
                var label = Display(set.Element(ns + "Label")?.Value) ?? language ?? "Аудиодорожка";
                audio.Add(new(set, new(Id("dash-audio", (string?)period.Attribute("id"), setId, language, role), label, language, role == "main")));
            }
            else
            {
                foreach (var element in replicas)
                {
                    var width = Dimension((string?)element.Attribute("width") ?? (string?)set.Attribute("width"));
                    var height = Dimension((string?)element.Attribute("height") ?? (string?)set.Attribute("height"));
                    var bandwidth = long.TryParse((string?)element.Attribute("bandwidth"), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && bits > 0
                        ? (long?)bits : null;
                    var codecs = (string?)element.Attribute("codecs") ?? (string?)set.Attribute("codecs");
                    var representationId = (string?)element.Attribute("id");
                    if (dynamic && string.IsNullOrWhiteSpace(representationId))
                        return new(address, document, [], []);
                    representationId ??= Id("dash-anonymous-representation", element.ToString(SaveOptions.DisableFormatting));
                    var id = Id("dash-video", (string?)period.Attribute("id"), setId, representationId,
                        width?.ToString(CultureInfo.InvariantCulture), height?.ToString(CultureInfo.InvariantCulture),
                        bandwidth?.ToString(CultureInfo.InvariantCulture), codecs);
                    video.Add(new(element, set, id, width, height, bandwidth, codecs));
                }
            }
            if (video.Count > MaxOptions || audio.Count > MaxOptions)
                return new(address, document, [], []);
        }

        if (video.Select(item => item.Id).Distinct().Count() != video.Count || audio.Select(item => item.Option.Id).Distinct().Count() != audio.Count)
            return new(address, document, [], []);
        return new(address, document, video.ToArray(), audio.ToArray());
    }

    public override Task<Uri> PrepareAsync(AdaptiveSelection selection, ManifestLease lease, GuardedMediaProxy proxy, CancellationToken token)
    {
        var filtered = Filter(selection);
        var uri = !Dynamic ? lease.Add(AdaptiveManifestKind.Dash, _ => Task.FromResult(filtered)) :
            lease.Add(AdaptiveManifestKind.Dash, async refreshToken =>
            {
                var fresh = (DashManifest)await LoadAsync(Address, AdaptiveManifestKind.Dash, proxy, refreshToken);
                return fresh.Filter(selection);
            });
        return Task.FromResult(uri);
    }

    private string Filter(AdaptiveSelection selection)
    {
        if (selection.VideoId is { } videoId)
        {
            var selected = video.FirstOrDefault(track => track.Id == videoId) ?? throw UnavailableSelection();
            foreach (var set in video.Select(track => track.Set).Distinct().Where(set => set != selected.Set))
                set.Remove();
            foreach (var track in video.Where(track => track.Set == selected.Set && track.Element != selected.Element))
                track.Element.Remove();
        }
        if (selection.AudioId is { } audioId)
        {
            var selected = audio.FirstOrDefault(track => track.Option.Id == audioId) ?? throw UnavailableSelection();
            foreach (var track in audio.Where(track => track != selected))
                track.Element.Remove();
        }
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static int? Dimension(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is > 0 and <= 16_384 ? value : null;

    private static string? TrackType(XElement representation, XElement set)
    {
        var content = (string?)representation.Attribute("contentType") ?? (string?)set.Attribute("contentType");
        if (content is "video" or "audio" or "text" or "image")
            return content;
        var mime = (string?)representation.Attribute("mimeType") ?? (string?)set.Attribute("mimeType");
        return mime?.Split('/')[0] switch
        {
            "video" => "video",
            "audio" => "audio",
            _ when representation.Attribute("width") is not null && representation.Attribute("height") is not null => "video",
            _ when representation.Attribute("audioSamplingRate") is not null => "audio",
            _ => null
        };
    }

    private static void RebaseAndValidate(XElement root, Uri address)
    {
        var ns = root.Name.Namespace;
        var alternatives = root.Elements(ns + "BaseURL").ToArray();
        if (alternatives.Length == 0)
            root.AddFirst(new XElement(ns + "BaseURL", new Uri(address, ".").AbsoluteUri));
        else
            foreach (var basis in alternatives)
                basis.Value = Resolve(address, basis.Value.Trim()).AbsoluteUri;

        // The lease reloads against the checked origin and cannot be replaced by a remote location or patch.
        foreach (var location in root.Elements().Where(element => element.Name.LocalName is "Location" or "PatchLocation").ToArray())
            location.Remove();

        void Visit(XElement element, Uri inherited)
        {
            var bases = element.Elements(ns + "BaseURL").ToArray();
            Uri? first = null;
            foreach (var basis in bases)
            {
                var target = Resolve(inherited, basis.Value.Trim());
                first ??= target;
            }
            var current = first ?? inherited;
            foreach (var attribute in element.Attributes().Where(attribute => attribute.Name.LocalName is "media" or "initialization" or "sourceURL" or "index" or "bitstreamSwitching"))
                Resolve(current, attribute.Value);
            foreach (var child in element.Elements().Where(child => child.Name != ns + "BaseURL"))
                Visit(child, current);
        }

        Visit(root, address);
    }
}
