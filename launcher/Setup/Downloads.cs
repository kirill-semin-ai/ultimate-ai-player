using UltimateAiPlayer.Core;
using UltimateAiPlayer.Maintenance;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace UltimateAiPlayer.Setup;

internal sealed class DownloadHolds
{
    public OriginRateLimits Quotas { get; } = new();
    public OriginRateLimits Outages { get; } = new();
    private readonly Dictionary<string, (ComponentRepairReason Reason, DateTimeOffset Until)> assets = new();

    public (ComponentRepairReason Reason, DateTimeOffset Until)? Get(Asset asset)
    {
        lock (assets)
        {
            if (assets.TryGetValue(asset.Id, out var hold) && hold.Until > DateTimeOffset.UtcNow) return hold;
            assets.Remove(asset.Id);
            return null;
        }
    }

    public void Set(Asset asset, ComponentRepairReason reason, DateTimeOffset until)
    {
        lock (assets) assets[asset.Id] = (reason, until);
    }
}

internal sealed class Downloads(string directory, HttpClient client, DownloadHolds? holds = null)
{
    private static readonly DownloadHolds SharedHolds = new();
    private readonly DownloadHolds limits = holds ?? SharedHolds;

    private string Partial(Asset asset) => Path.Combine(directory, asset.Id + "." + asset.Sha256 + ".part");
    private string Verified(Asset asset) => Path.Combine(directory, asset.Id + "." + asset.Sha256, asset.FileName);

    public long Remaining(Asset asset)
    {
        if (File.Exists(Verified(asset)))
            return 0;
        var partial = new FileInfo(Partial(asset));
        return partial.Exists ? asset.Bytes - Math.Clamp(partial.Length, 0, asset.Bytes) : asset.Bytes;
    }

    public async Task<string> FetchAsync(Asset asset, Action<long> progress, CancellationToken ct)
    {
        SetupFiles.EnsureLocal(directory);
        Directory.CreateDirectory(directory);
        var partial = Partial(asset);
        var verified = Verified(asset);
        SetupFiles.EnsureLocal(verified);
        SetupFiles.EnsureLocal(partial);

        if (File.Exists(verified))
        {
            if (new FileInfo(verified).Length == asset.Bytes && await MatchesAsync(verified, asset.Sha256, ct))
            {
                progress(asset.Bytes);
                return verified;
            }
            File.Delete(verified);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(25));
        var token = deadline.Token;
        try
        {
            var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (offset > asset.Bytes)
            {
                File.Delete(partial);
                offset = 0;
            }
            if (offset < asset.Bytes)
                await TransferAsync(asset, partial, offset, progress, token);
            if (!await MatchesAsync(partial, asset.Sha256, token))
            {
                File.Delete(partial);
                throw new SetupFailure("The download failed its SHA-256 check. Retry to get a fresh copy.",
                    "Контрольная сумма SHA-256 не совпала. Повторите загрузку для получения новой копии.", ComponentRepairReason.Integrity);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(verified)!);
            File.Move(partial, verified);
            return verified;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SetupFailure("Download timed out. Retry to resume.", "Время загрузки истекло. Повторите попытку для продолжения.", ComponentRepairReason.Timeout);
        }
    }

    private async Task TransferAsync(Asset asset, string partial, long offset, Action<long> progress, CancellationToken ct)
    {
        using var response = await RequestAsync(asset, offset, ct);
        if (response.StatusCode == HttpStatusCode.OK)
            offset = 0; // Some owners' CDNs ignore Range. A full reply replaces the partial file.
        else if (response.StatusCode != HttpStatusCode.PartialContent ||
                 response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                 range.From != offset || range.To != asset.Bytes - 1 || range.Length != asset.Bytes)
            throw new SetupFailure($"The official download returned HTTP {(int)response.StatusCode} or an invalid range.",
                $"Официальный сервер вернул HTTP {(int)response.StatusCode} или неверный диапазон файла.", response.StatusCode switch
                {
                    HttpStatusCode.ProxyAuthenticationRequired => ComponentRepairReason.Proxy,
                    HttpStatusCode.TooManyRequests => ComponentRepairReason.RateLimited,
                    HttpStatusCode.PartialContent => ComponentRepairReason.Integrity,
                    _ => ComponentRepairReason.Server
                });
        if (response.Content.Headers.ContentLength is { } size && size != asset.Bytes - offset)
            throw new SetupFailure("The response size differs from the pinned download.", "Размер ответа отличается от ожидаемого.", ComponentRepairReason.Integrity);

        // Start a fresh file when the server returned a full response. Keep partial bytes after interruption.
        await using var output = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        if (output.Length != offset)
            throw new IOException("Partial download changed during setup.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[128 * 1024];
        progress(offset);
        for (int count; (count = await input.ReadAsync(buffer, ct)) != 0;)
        {
            if (count > asset.Bytes - offset)
                throw new SetupFailure("The official server returned more data than expected.", "Сервер прислал больше данных, чем ожидалось.", ComponentRepairReason.Integrity);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            offset += count;
            progress(offset);
        }
        if (offset != asset.Bytes)
            throw new SetupFailure("The connection closed early. Retry to resume.", "Соединение завершилось раньше времени. Повторите попытку для продолжения.", ComponentRepairReason.Network);
    }

    private async Task<HttpResponseMessage> RequestAsync(Asset asset, long offset, CancellationToken ct)
    {
        if (limits.Get(asset) is { } hold) throw Paused(hold.Reason, hold.Until);
        var original = new Uri(asset.Url);
        var uri = original;
        for (var i = 0; i < 5; ++i)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                uri != original && uri.IdnHost is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new SetupFailure("A download redirected to an untrusted address.", "Загрузка перенаправлена на недоверенный адрес.", ComponentRepairReason.UntrustedSource);
            if (limits.Quotas.Get(uri) is { } quota) throw Remember(ComponentRepairReason.RateLimited, quota);
            if (limits.Outages.Get(uri) is { } outage) throw Remember(ComponentRepairReason.Server, outage);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("UltimateAIPlayer-Setup/0.4");
            if (offset > 0)
                request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                using (response)
                {
                    var limited = response.StatusCode == HttpStatusCode.TooManyRequests;
                    var originLimits = limited ? limits.Quotas : limits.Outages;
                    var value = response.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
                    var until = originLimits.Record(uri, value, TimeSpan.FromSeconds(limited ? 30 : 5));
                    throw Remember(limited ? ComponentRepairReason.RateLimited : ComponentRepairReason.Server, until);
                }
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            using (response)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                    break;
                uri = next;
            }
        }
        throw new SetupFailure("The official server returned invalid redirects.", "Официальный сервер вернул неверные перенаправления.", ComponentRepairReason.UntrustedSource);

        SetupFailure Remember(ComponentRepairReason reason, DateTimeOffset until)
        {
            limits.Set(asset, reason, until);
            return Paused(reason, until);
        }
    }

    private static SetupFailure Paused(ComponentRepairReason reason, DateTimeOffset until) =>
        new($"The official server paused downloads until {until.UtcDateTime:u}.",
            $"Официальный сервер приостановил загрузки до {until.UtcDateTime:u}.", reason) { RetryAtUtc = until };

    public static async Task<bool> MatchesAsync(string path, string expected, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) == expected;
    }
}
