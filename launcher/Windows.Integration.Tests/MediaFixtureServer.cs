using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace UltimateAiPlayer.Playback.Tests;

internal sealed class MediaFixtureServer : IDisposable
{
    // The playback fixture also verifies that an HTML response wins over a media-like URL.
    public const string SourceChoicePage = "source-choice.mp4";
    public const string MissingVariantPage = "variant-missing.html";
    public const string RefusedVariantPage = "variant-refused.html";
    public const string MissingVariant = "withdrawn-encoding.mp4";
    public const string RefusedVariant = "refused-encoding.mp4";
    public const string FirstChoiceMedia = "synthetic-sdr.mp4";
    public const string SecondChoiceMedia = "recovery-fixture.mp4";
    public const string DeferredCaption = "dash-adaptive/lazy-fr.vtt";
    public const string PublisherPlan = "publisher.uap-mse.json";
    private readonly TaskCompletionSource _captionResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _dashResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? _dashSeekSegment;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, byte[]> _files;
    private readonly ConcurrentDictionary<string, byte> _attempted = new();
    private readonly ConcurrentDictionary<string, byte> _requested = new();
    private readonly ConcurrentQueue<(string Path, bool Range)> _downloads = new();
    private readonly Task _accepting;
    private readonly string? _rateLimitedMedia;
    private readonly LoopbackTls? _tls;
    private readonly object _rateLock = new();
    private DateTimeOffset? _retryAt;
    private int _earlyRequests;

    public bool ObservedRetryAfter
    {
        get { lock (_rateLock) return _retryAt is not null && _earlyRequests == 0; }
    }

    public IEnumerable<string> RequestedFiles => _requested.Keys;

    public bool WasRequested(string file) => _attempted.ContainsKey("/" + file);
    public void ReleaseCaption() => _captionResponse.TrySetResult();
    public void ReleaseDashSegment() => _dashResponse.TrySetResult();
    public X509ChainPolicy PublisherTrust => LoopbackTls.Chain(_tls!.Root);

    public int Downloads(string file, bool rangesOnly = false) =>
        _downloads.Count(item => item.Path == "/" + file && (!rangesOnly || item.Range));

    public MediaFixtureServer(string assets, string? rateLimitedMedia = null, bool publisherTls = false,
        int? corruptPublisherPart = null, string? dashSeekSegment = null)
    {
        _dashSeekSegment = dashSeekSegment is null ? null : "/" + dashSeekSegment;
        _rateLimitedMedia = rateLimitedMedia is null ? null : "/" + rateLimitedMedia;
        _files = Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
            .ToDictionary(file => "/" + Path.GetRelativePath(assets, file).Replace('\\', '/'), File.ReadAllBytes);
        _files["/watch.html"] = "<!doctype html><iframe src='/embed/player.html'></iframe>"u8.ToArray();
        _files["/embed/player.html"] = "<!doctype html><video controls><source type='video/mp4' src='../synthetic-sdr.mp4'></video>"u8.ToArray();
        _files["/" + SourceChoicePage] = Encoding.UTF8.GetBytes($"""
            <!doctype html>
            <video controls><source type="video/mp4" data-height="720" src="{FirstChoiceMedia}"></video>
            <video controls><source type="video/mp4" data-height="360" src="{SecondChoiceMedia}"></video>
            """);
        foreach (var (page, firstVariant) in new[] { (MissingVariantPage, MissingVariant), (RefusedVariantPage, RefusedVariant) })
            _files["/" + page] = Encoding.UTF8.GetBytes($"""
                <!doctype html>
                <video controls>
                  <source type="video/mp4" data-height="720" src="{firstVariant}">
                  <source type="video/mp4" data-height="360" src="{SecondChoiceMedia}">
                </video>
                <video controls src="{FirstChoiceMedia}"></video>
                """);
        if (publisherTls)
        {
            AddPublisherPlan(_files["/publisher-fixture.mp4"], corruptPublisherPart);
            _tls = LoopbackTls.Create();
        }
        _listener.Start();
        _accepting = AcceptAsync(_lifetime.Token);
    }

    public string Address(string file)
    {
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        return $"{(_tls is null ? "http" : "https")}://127.0.0.1:{port}/{file}";
    }

    private void AddPublisherPlan(byte[] clip, int? corruptPart)
    {
        var offsets = new List<int> { 0 };
        var end = clip.Length;
        for (var offset = 0; offset < clip.Length;)
        {
            var source = clip.AsSpan(offset);
            var length = BinaryPrimitives.ReadUInt32BigEndian(source);
            if (length < 8 || length > source.Length)
                throw new InvalidDataException("The generated publisher fixture has an invalid MP4 box.");
            var type = source.Slice(4, 4);
            if (type.SequenceEqual("mfra"u8) && length == source.Length)
            {
                // The authored plan contains initialization and media fragments. A whole-file index is not a fragment.
                end = offset;
                break;
            }
            if (type.SequenceEqual("moof"u8))
                offsets.Add(offset);
            offset += (int)length;
        }
        offsets.Add(end);
        if (offsets.Count < 5)
            throw new InvalidDataException("The generated publisher fixture needs independently addressable fragments.");
        if (corruptPart is { } damaged && (damaged < 1 || damaged >= offsets.Count - 1))
            throw new InvalidDataException("The requested damaged fragment is absent from the publisher fixture.");

        var parts = new List<object>();
        for (var index = 0; index < offsets.Count - 1; index++)
        {
            var path = index == 0 ? "/publisher/init.mp4" : $"/publisher/part-{index}.m4s";
            var bytes = clip[offsets[index]..offsets[index + 1]];
            parts.Add(new { url = path, bytes = bytes.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) });
            if (index == corruptPart)
                bytes[^1] ^= 1;
            _files.Add(path, bytes);
        }
        _files.Add("/" + PublisherPlan, JsonSerializer.SerializeToUtf8Bytes(new { version = 1, segments = parts }));
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                using var network = client.GetStream();
                using var tls = _tls is not null ? new SslStream(network) : null;
                if (tls is not null)
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _tls!.Server },
                        cancellationToken);
                Stream stream = tls ?? (Stream)network;
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(cancellationToken);
                if (request?.Split(' ', 3) is not [var method, var path, _] || method is not ("GET" or "HEAD"))
                    return;
                _attempted.TryAdd(path, 0);

                string? range = null;
                while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } header)
                    if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        range = header[13..].Trim();

                if (path == _rateLimitedMedia && LimitFirstDownload(method))
                {
                    await stream.WriteAsync("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 2\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancellationToken);
                    return;
                }

                if (method == "GET")
                {
                    _requested.TryAdd(path, 0);
                    _downloads.Enqueue((path, range is not null));
                    if (path == "/" + DeferredCaption)
                        await _captionResponse.Task.WaitAsync(cancellationToken);
                    if (path == _dashSeekSegment)
                        await _dashResponse.Task.WaitAsync(cancellationToken);
                }
                if (path == "/" + RefusedVariant)
                {
                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                        cancellationToken);
                    return;
                }
                if (!_files.TryGetValue(path, out var file))
                {
                    await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                        cancellationToken);
                    return;
                }

                var contentType = path switch
                {
                    "/" + SourceChoicePage => "text/html; charset=utf-8",
                    "/" + PublisherPlan => "application/vnd.ultimateaiplayer.mse+json",
                    _ => Path.GetExtension(path) switch
                    {
                        ".html" => "text/html; charset=utf-8",
                        ".mp4" or ".m4s" => "video/mp4",
                        ".m4a" => "audio/mp4",
                        ".m3u8" => "application/vnd.apple.mpegurl",
                        ".mpd" => "application/dash+xml",
                        ".ts" => "video/mp2t",
                        ".vtt" => "text/vtt",
                        _ => "application/octet-stream"
                    }
                };
                var (start, end, partial) = SelectRange(range, file.Length);
                var status = partial ? "206 Partial Content" : "200 OK";
                var contentRange = partial ? $"Content-Range: bytes {start}-{end}/{file.Length}\r\n" : "";
                var length = end - start + 1;
                var headers = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {length}\r\n" +
                    $"Accept-Ranges: bytes\r\n{contentRange}Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken);
                if (method == "GET")
                    await stream.WriteAsync(file.AsMemory(start, length), cancellationToken);
            }
            catch (IOException) { }
            catch (AuthenticationException) { }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    private bool LimitFirstDownload(string method)
    {
        lock (_rateLock)
        {
            if (_retryAt.HasValue)
            {
                if (DateTimeOffset.UtcNow >= _retryAt.Value) return false;
                _earlyRequests++;
                return true;
            }
            if (method != "GET") return false;
            _retryAt = DateTimeOffset.UtcNow.AddSeconds(2);
            return true;
        }
    }

    private static (int Start, int End, bool Partial) SelectRange(string? range, int length)
    {
        if (range?.Split('-', 2) is [var lower, var upper] &&
            int.TryParse(lower, NumberStyles.None, CultureInfo.InvariantCulture, out var start) &&
            start >= 0 && start < length)
        {
            if (upper.Length == 0)
                return (start, length - 1, true);
            if (int.TryParse(upper, NumberStyles.None, CultureInfo.InvariantCulture, out var end) && end >= start)
                return (start, Math.Min(end, length - 1), true);
        }
        return (0, length - 1, false);
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _listener.Stop();
        _accepting.GetAwaiter().GetResult();
        _tls?.Dispose();
        _lifetime.Dispose();
    }
}
