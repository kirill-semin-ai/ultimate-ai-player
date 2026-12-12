using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace UltimateAiPlayer.Playback.Tests;

internal sealed class MediaFixtureServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, byte[]> _files;
    private readonly ConcurrentDictionary<string, byte> _requested = new();
    private readonly Task _accepting;

    public IEnumerable<string> RequestedFiles => _requested.Keys;

    public MediaFixtureServer(string assets)
    {
        _files = Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
            .ToDictionary(file => "/" + Path.GetRelativePath(assets, file).Replace('\\', '/'), File.ReadAllBytes);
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

                string? range = null;
                while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } header)
                    if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        range = header[13..].Trim();

                if (method == "GET")
                    _requested.TryAdd(path, 0);
                if (!_files.TryGetValue(path, out var file))
                {
                    await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                        cancellationToken);
                    return;
                }

                var contentType = Path.GetExtension(path) switch
                {
                    ".mp4" => "video/mp4",
                    ".m4a" => "audio/mp4",
                    ".m3u8" => "application/vnd.apple.mpegurl",
                    ".mpd" => "application/dash+xml",
                    ".ts" => "video/mp2t",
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
