using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal sealed class PublisherMseManifest(Uri address, PublisherMseManifest.Part[] parts, long length)
    : AdaptiveManifest(address)
{
    internal const string ContentType = "application/vnd.ultimateaiplayer.mse+json";
    private const int MaxPlanBytes = 1024 * 1024;
    private const int MaxInitBytes = 1024 * 1024;
    private const int MaxSegmentBytes = 12 * 1024 * 1024;
    private const int MaxParts = 4096;
    private const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;

    internal sealed record Part(Uri Url, int Bytes, byte[] Hash, long Offset);
    internal readonly record struct ByteRange(long Start, long End, bool Partial)
    {
        public long Length => End - Start + 1;
    }

    public override AdaptiveMediaCatalog Catalog { get; } = new(AdaptiveManifestKind.Mse, []);
    internal IReadOnlyList<Part> Parts { get; } = parts;
    internal long Length { get; } = length;
    internal static bool HasPath(Uri uri) => uri.AbsolutePath.EndsWith(".uap-mse.json", StringComparison.OrdinalIgnoreCase);

    internal static Uri? DeclaredBy(Uri document, Uri baseUri, string? value) =>
        document.Scheme == Uri.UriSchemeHttps &&
        TryResolveSegment(document, baseUri, value) is { } target && HasPath(target) ? target : null;

    internal static async Task<PublisherMseManifest> LoadCheckedAsync(Uri uri, GuardedMediaProxy proxy, CancellationToken ct)
    {
        RequirePlanAddress(uri);
        var data = await ReadCheckedAsync(uri, proxy, MaxPlanBytes, exactBytes: null, ct);
        return Parse(uri, data);
    }

    internal static PublisherMseManifest Parse(Uri uri, ReadOnlyMemory<byte> data)
    {
        RequirePlanAddress(uri);
        if (data.Length > MaxPlanBytes)
            throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (!ExactObject(root, "version", "segments") ||
                root.GetProperty("version") is not { ValueKind: JsonValueKind.Number } version ||
                !version.TryGetInt32(out var value) || value != 1 ||
                root.GetProperty("segments") is not { ValueKind: JsonValueKind.Array } segments ||
                segments.GetArrayLength() is < 2 or > MaxParts)
                throw Invalid();

            var result = new List<Part>(segments.GetArrayLength());
            var urls = new HashSet<string>(StringComparer.Ordinal);
            long total = 0;
            foreach (var item in segments.EnumerateArray())
            {
                if (!ExactObject(item, "url", "bytes", "sha256") ||
                    item.GetProperty("url") is not { ValueKind: JsonValueKind.String } rawUrl ||
                    item.GetProperty("bytes") is not { ValueKind: JsonValueKind.Number } rawBytes ||
                    !rawBytes.TryGetInt32(out var bytes) || bytes < 8 ||
                    bytes > (result.Count == 0 ? MaxInitBytes : MaxSegmentBytes) ||
                    item.GetProperty("sha256") is not { ValueKind: JsonValueKind.String } rawHash)
                    throw Invalid();

                var hash = rawHash.GetString()!;
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
                    throw Invalid();
                var reference = rawUrl.GetString()!;
                if (TryResolveSegment(uri, uri, reference) is not { } target || !urls.Add(target.AbsoluteUri))
                    throw Invalid();
                result.Add(new(target, bytes, Convert.FromHexString(hash), total));
                total += bytes;
                if (total > MaxTotalBytes)
                    throw Invalid();
            }
            return new(uri, result.ToArray(), total);
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static bool SameOrigin(Uri source, Uri target) =>
        target.Scheme == Uri.UriSchemeHttps && source.Port == target.Port &&
        source.IdnHost.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static Uri? TryResolveSegment(Uri document, Uri baseUri, string? reference) =>
        reference is { Length: > 0 and <= 8192 } &&
        !reference.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
        reference.IndexOfAny(['\\', '?', '#']) < 0 && Uri.TryCreate(baseUri, reference, out var target) &&
        SameOrigin(document, target) && target.UserInfo.Length == 0 && target.Query.Length == 0 &&
        target.Fragment.Length == 0 && target.Port is >= 1 and <= 65535
            ? target : null;

    private static bool ExactObject(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var fields = value.EnumerateObject().Select(field => field.Name).Take(names.Length + 1).ToArray();
        return fields.Length == names.Length && names.All(name => fields.Contains(name, StringComparer.Ordinal));
    }

    private static void RequirePlanAddress(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !HasPath(uri) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            GuardedMediaProxy.IsManifestHost(uri))
            throw Invalid();
    }

    internal static ResolveException Invalid() => new(ResolveError.Unsupported,
        "Страница предоставила несовместимый или повреждённый медиаплан. Продолжите просмотр в браузере.");

    internal static ByteRange? ParseRange(string? value, long length)
    {
        if (length <= 0)
            return null;
        if (value is null)
            return new(0, length - 1, false);
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || value.Length > 48)
            return null;
        var raw = value.AsSpan(6);
        var dash = raw.IndexOf('-');
        if (dash < 0)
            return null;
        var first = raw[..dash];
        var last = raw[(dash + 1)..];
        if (first.IsEmpty)
            return TryNumber(last, out var count) && count > 0
                ? new(Math.Max(0, length - count), length - 1, true) : null;
        if (!TryNumber(first, out var start) || start >= length)
            return null;
        if (last.IsEmpty)
            return new(start, length - 1, true);
        return TryNumber(last, out var end) && end >= start ? new(start, Math.Min(end, length - 1), true) : null;

        static bool TryNumber(ReadOnlySpan<char> text, out long number) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 0;
    }

    public override async Task<Uri> PrepareAsync(AdaptiveSelection selection, ManifestLease lease, GuardedMediaProxy proxy,
        CancellationToken token)
    {
        if (selection is not { AudioId: null, VideoId: null })
            throw UnavailableSelection();
        var initialization = await LoadPartAsync(0, proxy, token);
        var tracks = PublisherMp4.ValidateInitialization(initialization);
        var first = await LoadPartAsync(1, proxy, token);
        var timeline = PublisherMp4.ValidateFragment(first, tracks);
        return lease.AddPublisherMp4(new PublisherMp4Lease(this, proxy, tracks, initialization, first, timeline));
    }

    internal async Task<byte[]> LoadPartAsync(int index, GuardedMediaProxy proxy, CancellationToken token)
    {
        var part = Parts[index];
        var bytes = await ReadCheckedAsync(part.Url, proxy, part.Bytes, part.Bytes, token);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), part.Hash))
            throw Invalid();
        return bytes;
    }

    private static async Task<byte[]> ReadCheckedAsync(Uri uri, GuardedMediaProxy proxy, int maximum, int? exactBytes,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        var requestToken = budget.Token;
        try
        {
            await proxy.CheckAddressAsync(uri, requestToken);
            using var client = proxy.CreateResolverHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd(exactBytes is null ? ContentType : "*/*");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw Invalid();
            if (response.StatusCode != HttpStatusCode.OK)
                throw UniversalLinkResolver.ResponseError(uri, response, proxy,
                    exactBytes is null ? HttpAccessTarget.Manifest : HttpAccessTarget.Media);
            var headers = response.Content.Headers;
            if ((exactBytes is null && !string.Equals(headers.ContentType?.MediaType, ContentType, StringComparison.OrdinalIgnoreCase)) ||
                headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                headers.ContentRange is not null || headers.ContentLength is { } length &&
                (length > maximum || exactBytes is { } exact && length != exact))
                throw Invalid();
            using var body = await response.Content.ReadAsStreamAsync(requestToken);
            var buffer = GC.AllocateUninitializedArray<byte>(exactBytes ?? maximum + 1);
            var count = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, requestToken);
            if (exactBytes is not null)
            {
                if (count != buffer.Length || await body.ReadAsync(new byte[1], requestToken) != 0)
                    throw Invalid();
                return buffer;
            }
            if (count > maximum)
                throw Invalid();
            return buffer[..count];
        }
        catch (HttpRequestException ex) { throw NetworkFault.Http(ex); }
        catch (IOException) { throw NetworkFault.Error(ResolveError.ServerUnreachable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw NetworkFault.Error(ResolveError.Timeout);
        }
    }
}

internal sealed class PublisherMp4Lease(PublisherMseManifest manifest, GuardedMediaProxy proxy,
    IReadOnlyDictionary<uint, PublisherMp4.Track> tracks, byte[] initialization, byte[] first,
    PublisherMp4.FragmentTiming timeline)
{
    private sealed record PartFailure(int Index, ResolveException Error);
    private readonly SemaphoreSlim readers = new(4);
    private readonly SemaphoreSlim fetch = new(1);
    private readonly CancellationTokenSource expiration = new();
    private readonly SortedDictionary<int, PublisherMp4.FragmentTiming> decoded = new() { [1] = timeline };
    private (int Index, byte[] Bytes) cached = (1, first);
    private ResolveException? invalidContent;
    private PartFailure? failedRead;
    private PublisherMp4.FragmentTiming? finalTiming = manifest.Parts.Count == 2 ? timeline : null;

    internal string Path { get; } = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant() + ".mp4";
    internal ResolveException? Failure => Volatile.Read(ref invalidContent) ?? Volatile.Read(ref failedRead)?.Error;
    internal void Revoke() => expiration.Cancel();

    internal bool ReachedEnd(double position)
    {
        var last = Volatile.Read(ref finalTiming);
        if (last is null || !double.IsFinite(position))
            return false;
        var video = tracks.Single(entry => entry.Value.Video);
        var endpoint = (last.Times[video.Key].End - timeline.Times[video.Key].Start) / (double)video.Value.Timescale;
        // Leave room for sample polling and timestamp reordering at EOF.
        return position >= endpoint - Math.Min(1, endpoint / 4);
    }

    internal async Task ServeAsync(string method, string? range, Stream output, CancellationToken ct, Action markReplied)
    {
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct, expiration.Token);
        var token = lease.Token;
        ThrowIfInvalid();
        if (PublisherMseManifest.ParseRange(range, manifest.Length) is not { } selection)
        {
            await WriteHeadersAsync(output, $"416 Range Not Satisfiable\r\nContent-Range: bytes */{manifest.Length}\r\nContent-Length: 0\r\n",
                markReplied, token);
            return;
        }
        var extra = selection.Partial ? $"Content-Range: bytes {selection.Start}-{selection.End}/{manifest.Length}\r\n" : "";
        var metadata = $"{(selection.Partial ? "206 Partial Content" : "200 OK")}\r\nContent-Type: video/mp4\r\n" +
            $"Accept-Ranges: bytes\r\nContent-Length: {selection.Length}\r\n" + extra;
        if (method == "HEAD")
        {
            await WriteHeadersAsync(output, metadata, markReplied, token);
            return;
        }
        // A demuxer can open replacement and tail-probe ranges before the
        // abandoned readers finish unwinding. Keep those reads bounded while
        // letting the new request wait for departures instead of truncating playback.
        if (!await readers.WaitAsync(TimeSpan.FromSeconds(8), token))
        {
            var error = NetworkFault.Error(ResolveError.Timeout);
            Volatile.Write(ref failedRead, new PartFailure(FindPart(selection.Start), error));
            throw error;
        }
        try
        {
            var first = FindPart(selection.Start);
            var data = await FetchPartAsync(first, token);
            await WriteHeadersAsync(output, metadata, markReplied, token);
            for (var index = first; index < manifest.Parts.Count; index++)
            {
                var part = manifest.Parts[index];
                if (part.Offset > selection.End)
                    break;
                if (index != first)
                    data = await FetchPartAsync(index, token);
                ThrowIfInvalid();
                var from = (int)Math.Max(0, selection.Start - part.Offset);
                var to = (int)Math.Min(part.Bytes, selection.End - part.Offset + 1);
                using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                writeBudget.CancelAfter(TimeSpan.FromSeconds(15));
                await output.WriteAsync(data.AsMemory(from, to - from), writeBudget.Token);
                ClearFailure(index);
            }
        }
        finally { readers.Release(); }
    }

    private int FindPart(long offset)
    {
        var lo = 0;
        var hi = manifest.Parts.Count - 1;
        while (lo < hi)
        {
            var middle = lo + (hi - lo) / 2;
            var part = manifest.Parts[middle];
            if (offset >= part.Offset + part.Bytes)
                lo = middle + 1;
            else
                hi = middle;
        }
        return lo;
    }

    private async Task<byte[]> FetchPartAsync(int index, CancellationToken token)
    {
        if (index == 0)
            return initialization;
        await fetch.WaitAsync(token);
        try
        {
            ThrowIfInvalid();
            if (cached.Index == index)
                return cached.Bytes;
            var bytes = await manifest.LoadPartAsync(index, proxy, token);
            var current = PublisherMp4.ValidateFragment(bytes, tracks);
            if (!decoded.ContainsKey(index))
            {
                var earlier = decoded.LastOrDefault(entry => entry.Key < index).Value;
                var later = decoded.FirstOrDefault(entry => entry.Key > index).Value;
                if (earlier is not null && !Ordered(earlier, current) ||
                    later is not null && !Ordered(current, later))
                    throw PublisherMseManifest.Invalid();
                decoded.Add(index, current);
            }
            cached = (index, bytes);
            if (index == manifest.Parts.Count - 1)
                Volatile.Write(ref finalTiming, current);
            ClearFailure(index);
            return bytes;
        }
        catch (ResolveException error) when (error.Reason is ResolveError.AccessDenied or ResolveError.Unsupported)
        {
            Volatile.Write(ref invalidContent, error);
            throw;
        }
        catch (ResolveException error)
        {
            Volatile.Write(ref failedRead, new PartFailure(index, error));
            throw;
        }
        finally { fetch.Release(); }
    }

    private void ClearFailure(int index)
    {
        if (Volatile.Read(ref failedRead) is { } previous && previous.Index == index)
            Interlocked.CompareExchange(ref failedRead, null, previous);
    }

    private void ThrowIfInvalid()
    {
        if (Volatile.Read(ref invalidContent) is { } error)
            throw new ResolveException(error.Reason, error.Message);
    }

    private static bool Ordered(PublisherMp4.FragmentTiming earlier, PublisherMp4.FragmentTiming later) =>
        earlier.Sequence < later.Sequence &&
        earlier.Times.All(track => track.Value.End <= later.Times[track.Key].Start);

    private static async Task WriteHeadersAsync(Stream output, string metadata, Action markReplied, CancellationToken token)
    {
        using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        writeBudget.CancelAfter(TimeSpan.FromSeconds(8));
        markReplied();
        await output.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + metadata + "Cache-Control: no-store\r\nConnection: close\r\n\r\n"),
            writeBudget.Token);
    }
}

public sealed partial class GuardedMediaProxy
{
    private PublisherMp4Lease? publisherMp4;

    // Native demuxing may report EOF after an interrupted HTTP response.
    // Expose origin/validation failures independently of the player's EOF.
    public ResolveException? PublisherStreamFailure => Volatile.Read(ref publisherMp4)?.Failure;

    public bool ReachedPublisherEnd(double position) => Volatile.Read(ref publisherMp4)?.ReachedEnd(position) == true;

    private async Task<bool> TryServePublisherAsync(ProxyRequest request, Stream stream, CancellationToken token, Action markReplied)
    {
        var lease = Volatile.Read(ref publisherMp4);
        if (lease is null || request.Target.AbsolutePath != lease.Path ||
            request.Target.Scheme != Uri.UriSchemeHttp || !request.Target.IsDefaultPort ||
            !request.Target.Host.Equals(ManifestHost, StringComparison.OrdinalIgnoreCase) ||
            request.Target.Query.Length != 0 || request.Target.Fragment.Length != 0 ||
            request.Method is not ("GET" or "HEAD") || request.BodyBytes != 0)
            return false;
        await lease.ServeAsync(request.Method, request.Range, stream, token, markReplied);
        return true;
    }
}
