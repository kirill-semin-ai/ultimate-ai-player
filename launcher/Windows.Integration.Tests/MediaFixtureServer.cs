using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace UltimateAiPlayer.Playback.Tests;

internal sealed class MediaFixtureServer : IDisposable
{
    // The playback fixture also verifies that an HTML response wins over a media-like URL.
    public const string SourceChoicePage = "source-choice.mp4";
    public const string FirstChoiceMedia = "synthetic-sdr.mp4";
    public const string SecondChoiceMedia = "recovery-fixture.mp4";
    public const string DeferredCaption = "dash-adaptive/lazy-fr.vtt";
    private readonly TaskCompletionSource _captionResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, byte[]> _files;
    private readonly ConcurrentDictionary<string, byte> _attempted = new();
    private readonly ConcurrentDictionary<string, byte> _requested = new();
    private readonly ConcurrentQueue<(string Path, bool Range)> _downloads = new();
    private readonly Task _accepting;
    private readonly string? _rateLimitedMedia;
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

    public int Downloads(string file, bool rangesOnly = false) =>
        _downloads.Count(item => item.Path == "/" + file && (!rangesOnly || item.Range));

    public MediaFixtureServer(string assets, string? rateLimitedMedia = null)
    {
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
        _listener.Start();
        _accepting = AcceptAsync(_lifetime.Token);
    }

    public string Address(string file)
    {
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        return $"http://127.0.0.1:{port}/{file}";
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
                using var stream = client.GetStream();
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
                }
                if (!_files.TryGetValue(path, out var file))
                {
                    await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                        cancellationToken);
                    return;
                }

                var contentType = path == "/" + SourceChoicePage ? "text/html; charset=utf-8" : Path.GetExtension(path) switch
                {
                    ".html" => "text/html; charset=utf-8",
                    ".mp4" => "video/mp4",
                    ".m4a" => "audio/mp4",
                    ".m3u8" => "application/vnd.apple.mpegurl",
                    ".mpd" => "application/dash+xml",
                    ".ts" => "video/mp2t",
                    ".vtt" => "text/vtt",
                    _ => "application/octet-stream"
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
        _lifetime.Dispose();
    }
}
