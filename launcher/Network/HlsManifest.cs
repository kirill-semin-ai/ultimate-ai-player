using System.Globalization;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal sealed class HlsManifest : AdaptiveManifest
{
    private const int MaxOptions = 128;
    private sealed record Rendition(string Type, string Group, string Name, string? Language, Uri? Uri, Attributes Fields)
    {
        public string Id => AdaptiveManifest.Id("hls-audio", Group, Name, Language, Uri?.AbsoluteUri);
        public AdaptiveAudioOption Audio => new(Id, Display(Name) ?? "Аудиодорожка", Display(Language), Fields.Get("DEFAULT") == "YES");
    }

    private sealed record Variant(Uri Uri, Attributes Fields, string Id, int? Width, int? Height, long? Bandwidth, string? AudioGroup);
    private readonly string[] lines;
    private readonly Variant[] variants;
    private readonly Rendition[] renditions;

    private HlsManifest(Uri address, string[] lines, Variant[] variants, Rendition[] renditions) : base(address)
    {
        this.lines = lines;
        this.variants = variants;
        this.renditions = renditions;
        Catalog = new(AdaptiveManifestKind.Hls, variants.Select(variant => new AdaptiveVideoOption(
            variant.Id, variant.Width, variant.Height, variant.Bandwidth, Display(variant.Fields.Get("CODECS")),
            AudioFor(variant).Select(audio => audio.Audio).ToArray(),
            variant.Fields.Get("VIDEO-RANGE") is "SDR" or "HLG" or "PQ" ? variant.Fields.Get("VIDEO-RANGE") : null)).ToArray());
    }

    public override AdaptiveMediaCatalog Catalog { get; }
    private IEnumerable<Rendition> AudioFor(Variant variant) =>
        renditions.Where(item => item.Type == "AUDIO" && item.Group == variant.AudioGroup);

    public static HlsManifest Parse(Uri address, string text)
    {
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
        if (lines is not ["#EXTM3U", ..] || lines.Length > 20_000)
            throw Unsupported();

        var variants = new List<Variant>();
        var renditions = new List<Rendition>();
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            AssertClear(line);
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var fields = Attributes.Parse(line[13..]);
                if (fields.Get("TYPE") is not { } type || fields.Get("GROUP-ID") is not { } group ||
                    fields.Get("NAME") is not { } name || renditions.Count >= MaxOptions ||
                    renditions.Any(item => item.Type == type && item.Group == group && item.Name == name))
                    throw Unsupported();
                var url = fields.Get("URI") is { } reference ? Resolve(address, reference) : null;
                renditions.Add(new(type, group, name, fields.Get("LANGUAGE"), url, fields));
            }
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var fields = Attributes.Parse(line[18..]);
                if (++index >= lines.Length || lines[index].StartsWith('#') || variants.Count >= MaxOptions ||
                    !long.TryParse(fields.Get("BANDWIDTH"), NumberStyles.None, CultureInfo.InvariantCulture, out var bandwidth) || bandwidth <= 0)
                    throw Unsupported();
                var uri = Resolve(address, lines[index]);
                var resolution = fields.Get("RESOLUTION")?.Split('x');
                var dimensions = resolution is [var w, var h] && int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var width) &&
                    int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var height) && width is > 0 and <= 16_384 && height is > 0 and <= 16_384
                    ? ((int?)width, (int?)height) : (null, null);
                var audioGroup = fields.Get("AUDIO");
                // Alternative video groups describe angles. Do not silently flatten them into a resolution selector.
                if (fields.Get("VIDEO") is not null)
                    throw Unsupported();
                var id = Id("hls-video", uri.AbsoluteUri, fields.Get("BANDWIDTH"), fields.Get("RESOLUTION"), fields.Get("CODECS"), audioGroup,
                    fields.Get("SUBTITLES"), fields.Get("CLOSED-CAPTIONS"), fields.Get("VIDEO-RANGE"));
                variants.Add(new(uri, fields, id, dimensions.Item1, dimensions.Item2, bandwidth, audioGroup));
            }
        }

        if (variants.Count == 0)
            BuildMedia(address, lines);
        else if (lines.Any(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal) || line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal)) ||
            variants.Any(variant => variant.AudioGroup is { } group && !renditions.Any(item => item.Type == "AUDIO" && item.Group == group)))
            throw Unsupported();

        return new(address, lines, variants.DistinctBy(item => item.Id).ToArray(), renditions.ToArray());
    }

    public override async Task<Uri> PrepareAsync(AdaptiveSelection selection, ManifestLease lease, GuardedMediaProxy proxy, CancellationToken token)
    {
        if (variants.Length == 0)
        {
            if (selection is not { VideoId: null, AudioId: null })
                throw UnavailableSelection();
            var media = BuildMedia(Address, lines);
            return LeaseMedia(Address, lease, proxy, media);
        }

        var compatible = variants.Where(variant => (selection.VideoId is null || variant.Id == selection.VideoId) &&
            (selection.AudioId is null || AudioFor(variant).Any(audio => audio.Id == selection.AudioId))).ToArray();
        if (compatible.Length == 0)
            throw UnavailableSelection();

        var master = new StringBuilder("#EXTM3U\n");
        foreach (var tag in lines.Where(line => line.StartsWith("#EXT-X-VERSION:", StringComparison.Ordinal) || line == "#EXT-X-INDEPENDENT-SEGMENTS").Distinct())
            master.AppendLine(tag);

        var originals = new Dictionary<Uri, Uri>();
        async Task<Uri> RouteAsync(Uri address, bool preflight)
        {
            if (originals.TryGetValue(address, out var known))
                return known;
            var initial = preflight ? await LoadMediaAsync(address, proxy, token) : null;
            var route = LeaseMedia(address, lease, proxy, initial);
            originals.Add(address, route);
            return route;
        }

        foreach (var rendition in renditions)
        {
            var used = rendition.Type switch
            {
                "AUDIO" => compatible.Any(variant => variant.AudioGroup == rendition.Group) &&
                    (selection.AudioId is null || selection.AudioId == rendition.Id),
                "SUBTITLES" or "CLOSED-CAPTIONS" => compatible.Any(variant => variant.Fields.Get(rendition.Type) == rendition.Group),
                _ => false
            };
            if (!used)
                continue;
            var attributes = rendition.Fields;
            if (rendition.Uri is { } uri)
            {
                var rendered = await RouteAsync(uri, rendition.Type == "AUDIO" && selection.AudioId is not null);
                attributes = attributes.Set("URI", rendered.AbsoluteUri, quoted: true);
            }
            if (rendition.Type == "AUDIO" && selection.AudioId is not null)
                attributes = attributes.Set("DEFAULT", "YES").Set("AUTOSELECT", "YES");
            master.Append("#EXT-X-MEDIA:").AppendLine(attributes.Render());
        }

        foreach (var variant in compatible)
        {
            master.Append("#EXT-X-STREAM-INF:").AppendLine(variant.Fields.Render());
            var address = await RouteAsync(variant.Uri, preflight: compatible.Length == 1);
            master.AppendLine(address.AbsoluteUri);
        }
        return lease.Add(AdaptiveManifestKind.Hls, _ => Task.FromResult(master.ToString()));
    }

    private sealed record HlsMedia(string Text, bool IsComplete);

    private static Uri LeaseMedia(Uri address, ManifestLease lease, GuardedMediaProxy proxy, HlsMedia? initial)
    {
        // A complete, already checked snapshot and its byte ranges remain exact for this session.
        var complete = initial is { IsComplete: true } ? initial : null;
        return lease.Add(AdaptiveManifestKind.Hls, async token => (complete ?? await LoadMediaAsync(address, proxy, token)).Text);
    }

    private static async Task<HlsMedia> LoadMediaAsync(Uri address, GuardedMediaProxy proxy, CancellationToken token)
    {
        var (final, text) = await ReadAsync(address, proxy, token);
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
        return BuildMedia(final, lines);
    }

    private static HlsMedia BuildMedia(Uri address, string[] lines)
    {
        if (lines is not ["#EXTM3U", ..] || lines.Length > 20_000 ||
            !lines.Any(line => line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal)))
            throw Unsupported();
        var media = new StringBuilder("#EXTM3U\n");
        foreach (var line in lines.Skip(1))
        {
            AssertClear(line);
            if (!line.StartsWith('#'))
            {
                media.AppendLine(Resolve(address, line).AbsoluteUri);
                if (media.Length > 2 * 1024 * 1024)
                    throw Unsupported();
                continue;
            }
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) || line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                throw Unsupported();
            // Report URLs point at other variants and are unnecessary for a fixed media route.
            if (line.StartsWith("#EXT-X-RENDITION-REPORT:", StringComparison.Ordinal))
                continue;
            var separator = line.IndexOf(':');
            var tag = separator >= 0 ? line[..separator] : line;
            if (tag is "#EXT-X-MAP" or "#EXT-X-PART" or "#EXT-X-PRELOAD-HINT")
            {
                if (separator < 0)
                    throw Unsupported();
                var fields = Attributes.Parse(line[(separator + 1)..]);
                if (fields.Get("URI") is not { } reference)
                    throw Unsupported();
                media.Append(tag).Append(':').AppendLine(fields.Set("URI", Resolve(address, reference).AbsoluteUri, quoted: true).Render());
            }
            else if (!line.Contains("URI=", StringComparison.OrdinalIgnoreCase))
            {
                media.AppendLine(line);
            }
            if (media.Length > 2 * 1024 * 1024)
                throw Unsupported();
        }
        return new(media.ToString(), lines.Contains("#EXT-X-ENDLIST", StringComparer.Ordinal));
    }

    private static void AssertClear(string line)
    {
        if (line.StartsWith("#EXT-X-SESSION-KEY", StringComparison.OrdinalIgnoreCase))
            throw Protected();
        if (line.StartsWith("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase))
        {
            if (!line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
                throw Protected();
            var attributes = Attributes.Parse(line[11..]);
            if (attributes.Get("METHOD") != "NONE" || attributes.Get("URI") is not null || attributes.Get("KEYFORMAT") is not null)
                throw Protected();
        }
        if (line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal) || line.Contains("{$", StringComparison.Ordinal))
            throw Unsupported();
    }

    private sealed class Attributes(Dictionary<string, (string Value, bool Quoted)> values)
    {
        public string? Get(string name) => values.TryGetValue(name, out var entry) ? entry.Value : null;

        public Attributes Set(string name, string value, bool quoted = false) =>
            new(new Dictionary<string, (string, bool)>(values, StringComparer.Ordinal) { [name] = (value, quoted) });

        public string Render() => string.Join(',', values.Select(pair => pair.Value.Quoted
            ? $"{pair.Key}=\"{pair.Value.Value}\"" : $"{pair.Key}={pair.Value.Value}"));

        public static Attributes Parse(string body)
        {
            var result = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
            var cursor = 0;
            while (cursor < body.Length)
            {
                var nameStart = cursor;
                while (cursor < body.Length && (char.IsAsciiLetterUpper(body[cursor]) || char.IsAsciiDigit(body[cursor]) || body[cursor] == '-'))
                    cursor++;
                if (cursor == nameStart || cursor == body.Length || body[cursor] != '=')
                    throw Unsupported();
                var name = body[nameStart..cursor++];
                var quoted = cursor < body.Length && body[cursor] == '"';
                if (quoted) cursor++;
                var start = cursor;
                while (cursor < body.Length && body[cursor] != (quoted ? '"' : ',')) cursor++;
                var value = body[start..cursor];
                if (value.Length == 0 || value.Any(char.IsControl) || (!quoted && value.Contains('"')) ||
                    !result.TryAdd(name, (value, quoted)) || result.Count > 64)
                    throw Unsupported();
                if (quoted && (cursor++ == body.Length))
                    throw Unsupported();
                if (cursor < body.Length && (body[cursor++] != ',' || cursor == body.Length))
                    throw Unsupported();
            }
            return new(result);
        }
    }
}
