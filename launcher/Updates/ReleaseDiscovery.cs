using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace UltimateAiPlayer.Updates;

internal sealed class ReleaseDiscovery(HttpClient client, TimeProvider clock, string? cachePath)
{
    private const string Api = "https://api.github.com/repos/" + ReleaseFormat.Repository + "/releases?per_page=30";
    private const string Latest = UpdateService.Releases + "/latest";
    private const string Feed = UpdateService.Releases + ".atom";
    private const string TagPath = "/" + ReleaseFormat.Repository + "/releases/tag/v";
    private const int MaxListing = 2 * 1024 * 1024;
    private const int MaxCache = 64 * 1024;
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim gate = new(1, 1);
    private Cache state = new();
    private bool loaded;

    public async Task<UpdateCatalog> CheckAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Load();
            var initial = state;
            try
            {
                if (Recent(state.Stable, FreshFor) && Recent(state.Test, FreshFor))
                    return Catalog("Показаны результаты недавней проверки.", "Показаны результаты недавней проверки.");

                var apiIssue = WaitMessage(state.ApiUntil, api: true);
                if (apiIssue is null)
                {
                    var (catalog, error) = await AttemptAsync(ReadApiAsync, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                    if (catalog is not null)
                    {
                        state = state with { Stable = Remember(catalog.LatestStable), Test = Remember(catalog.LatestTest) };
                        return Catalog(null, null);
                    }
                    apiIssue = error;
                }

                var (stable, stableStatus) = await RefreshAsync(state.Stable, FindStableAsync, ct).ConfigureAwait(false);
                state = state with { Stable = stable };
                var (test, testStatus) = await RefreshAsync(state.Test, FindTestAsync, ct).ConfigureAwait(false);
                state = state with { Test = test };
                return Catalog(WithNotice(stableStatus, apiIssue), WithNotice(testStatus, apiIssue));
            }
            finally
            {
                if (initial != state)
                    Save();
            }
        }
        finally { gate.Release(); }
    }

    public async Task<HttpResponseMessage> GetAssetAsync(Uri uri, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Load();
            var initial = state;
            try { return await RequestAssetAsync(uri, HttpMethod.Get, ct).ConfigureAwait(false); }
            finally { if (initial != state) Save(); }
        }
        finally { gate.Release(); }
    }

    private async Task<(Observation? Entry, string Status)> RefreshAsync(Observation? entry,
        Func<CancellationToken, Task<Observation>> find, CancellationToken ct)
    {
        if (Recent(entry, FreshFor))
            return (entry, "Показан результат недавней проверки этого канала.");
        if (WaitMessage(state.WebUntil, api: false) is { } wait)
            return (entry, ExplainUnavailable(entry, wait));
        var (result, error) = await AttemptAsync(find, TimeSpan.FromSeconds(9), ct).ConfigureAwait(false);
        if (result is not null)
            return (result, result.Version is null
                ? "В публичном канале GitHub Releases не найден подходящий пакет."
                : "Список проверен через сайт GitHub Releases.");
        return (entry, ExplainUnavailable(entry, error!));
    }

    private async Task<UpdateCatalog> ReadApiAsync(CancellationToken ct)
    {
        using var response = await UpdateService.SendAsync(client, new Uri(Api), HttpMethod.Get,
            "application/vnd.github+json", ct).ConfigureAwait(false);
        await ObserveLimitAsync(response, api: true, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException($"API GitHub не предоставил список релизов (HTTP {(int)response.StatusCode}).");
        using var listing = await ReadListingAsync(response, ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(listing, cancellationToken: ct).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new UpdateException("API GitHub вернул неожиданный формат списка релизов.");
        return new UpdateCatalog(UpdateService.SelectRelease(document.RootElement, null, testChannel: false),
            UpdateService.SelectRelease(document.RootElement, null, testChannel: true));
    }

    private async Task<Observation> FindStableAsync(CancellationToken ct)
    {
        var latest = new Uri(Latest);
        using var response = await UpdateService.SendAsync(client, latest, HttpMethod.Get, null, ct).ConfigureAwait(false);
        await ObserveLimitAsync(response, api: false, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new UpdateException("GitHub не предоставил страницу последнего стабильного выпуска.");
        if (!UpdateService.IsRedirect(response) || response.Headers.Location is not { } location ||
            !Uri.TryCreate(latest, location, out var target) || GetVersion(target, test: false) is not { } version)
            throw new UpdateException("Страница последнего стабильного выпуска GitHub вернула неожиданный адрес.");
        return await HasPackagesAsync(version, ct).ConfigureAwait(false)
            ? Remember(new AvailableUpdate(version, "")) : Remember(null);
    }

    private async Task<Observation> FindTestAsync(CancellationToken ct)
    {
        using var response = await UpdateService.SendAsync(client, new Uri(Feed), HttpMethod.Get,
            "application/atom+xml", ct).ConfigureAwait(false);
        await ObserveLimitAsync(response, api: false, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException($"Лента релизов GitHub недоступна (HTTP {(int)response.StatusCode}).");
        using var listing = await ReadListingAsync(response, ct).ConfigureAwait(false);
        using var reader = XmlReader.Create(listing, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxListing
        });
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false);
        if (document.Root?.Name != atom + "feed")
            throw new UpdateException("GitHub вернул неожиданный формат ленты релизов.");
        var versions = document.Root.Elements(atom + "entry").Elements(atom + "link")
            .Where(link => (string?)link.Attribute("rel") == "alternate")
            .Select(link => Uri.TryCreate((string?)link.Attribute("href"), UriKind.Absolute, out var href)
                ? GetVersion(href, test: true) : null)
            .OfType<string>().Distinct(StringComparer.Ordinal)
            .OrderByDescending(version => ReleaseFormat.Number(version, allowTest: true))
            .ThenByDescending(ReleaseFormat.Preview);
        foreach (var version in versions.Take(3))
            if (await HasPackagesAsync(version, ct).ConfigureAwait(false))
                return Remember(new AvailableUpdate(version, ""));
        return Remember(null);
    }

    private static string? GetVersion(Uri uri, bool test)
    {
        if (!UpdateService.IsTrustedHttps(uri) || uri.IdnHost != "github.com" || uri.Query.Length != 0 ||
            !uri.AbsolutePath.StartsWith(TagPath, StringComparison.Ordinal))
            return null;
        var version = uri.AbsolutePath[TagPath.Length..];
        return ReleaseFormat.Number(version, allowTest: test) is not null &&
               (!test || version.Contains("-test.", StringComparison.Ordinal)) ? version : null;
    }

    private async Task<bool> HasPackagesAsync(string version, CancellationToken ct)
    {
        var archive = UpdateService.Download + "v" + version + "/" + ReleaseFormat.Archive(version);
        return await AvailableAsync(archive + ".release.json", ct).ConfigureAwait(false) &&
               await AvailableAsync(archive, ct).ConfigureAwait(false);
    }

    private async Task<bool> AvailableAsync(string url, CancellationToken ct)
    {
        using var response = await RequestAssetAsync(new Uri(url), HttpMethod.Head, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
            throw new UpdateException($"GitHub не подтвердил доступность файлов релиза (HTTP {(int)response.StatusCode}).");
        return true;
    }

    private async Task<HttpResponseMessage> RequestAssetAsync(Uri uri, HttpMethod method, CancellationToken ct)
    {
        if (WaitMessage(state.WebUntil, api: false) is { } wait)
            throw new UpdateException(wait);
        var response = await UpdateService.SendAssetAsync(client, uri, method, ct).ConfigureAwait(false);
        try
        {
            await ObserveLimitAsync(response, api: false, ct).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task ObserveLimitAsync(HttpResponseMessage response, bool api, CancellationToken ct)
    {
        var exhausted = Header(response, "X-RateLimit-Remaining")?.Trim() == "0";
        var forbidden = response.StatusCode == HttpStatusCode.Forbidden;
        var limited = (int)response.StatusCode == 429 || forbidden &&
            (exhausted || response.Headers.Contains("Retry-After") ||
             api && await IsRateLimitMessageAsync(response, ct).ConfigureAwait(false));
        if (!limited && !(api && exhausted && response.IsSuccessStatusCode))
            return;
        var now = clock.GetUtcNow();
        var until = RetryTime(response, now);
        if (api)
            state = state with { ApiUntil = until };
        else
            state = state with { WebUntil = until };
        if (limited)
            throw new UpdateException(WaitMessage(until, api)!);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static DateTimeOffset RetryTime(HttpResponseMessage response, DateTimeOffset now)
    {
        var retry = response.Headers.RetryAfter;
        var after = retry?.Delta is { } delay
            ? now + (delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue - now : delay)
            : retry?.Date ?? now;
        if (long.TryParse(Header(response, "X-RateLimit-Reset")?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                out var seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (reset > after)
                after = reset;
        }
        return after > now ? after : now.AddMinutes(1);
    }

    private static async Task<bool> IsRateLimitMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var buffer = new byte[4096];
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var size = await body.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(buffer, 0, size);
        return text.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<MemoryStream> ReadListingAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new MemoryStream();
        try
        {
            await VerifiedPackage.CopyBoundedAsync(stream, buffer, MaxListing, null, ct).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static async Task<(T? Value, string? Error)> AttemptAsync<T>(Func<CancellationToken, Task<T>> operation,
        TimeSpan budget, CancellationToken ct) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try { return (await operation(deadline.Token).ConfigureAwait(false), null); }
        catch (UpdateException error) { return (null, error.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "Сервер GitHub не ответил вовремя.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return (null, "Нет соединения с GitHub. Проверьте доступ к сети.");
        }
        catch (Exception error) when (error is JsonException or XmlException)
        {
            return (null, "GitHub вернул некорректный список релизов.");
        }
    }

    private string? WaitMessage(DateTimeOffset? until, bool api) => until is { } time && time > clock.GetUtcNow()
        ? $"Исчерпан лимит запросов {(api ? "GitHub API" : "сайта GitHub")}. Повтор не раньше {FormatTime(time)}."
        : null;

    private static string FormatTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss 'UTC'zzz", CultureInfo.InvariantCulture);

    private bool Recent(Observation? observation, TimeSpan age)
    {
        if (observation is null)
            return false;
        var elapsed = clock.GetUtcNow() - observation.CheckedAt;
        return elapsed >= TimeSpan.Zero && elapsed < age;
    }

    private string ExplainUnavailable(Observation? entry, string reason) => Recent(entry, KeepFor)
        ? $"{reason} Показаны сохранённые данные от {FormatTime(entry!.CheckedAt)}."
        : reason;

    private static string? WithNotice(string? status, string? notice)
    {
        if (status is null)
            return notice;
        return notice is null || status.Contains(notice, StringComparison.Ordinal) ? status : $"{notice} {status}";
    }

    private Observation Remember(AvailableUpdate? release) => new(clock.GetUtcNow(), release?.Version, release?.Notes ?? "");

    private UpdateCatalog Catalog(string? stableStatus, string? testStatus)
    {
        var rate = WaitMessage(state.ApiUntil, api: true);
        var webRate = WaitMessage(state.WebUntil, api: false);
        return new UpdateCatalog(Candidate(state.Stable), Candidate(state.Test))
        {
            StableStatus = WithNotice(WithNotice(stableStatus, rate), webRate),
            TestStatus = WithNotice(WithNotice(testStatus, rate), webRate)
        };
    }

    private AvailableUpdate? Candidate(Observation? entry) => Recent(entry, KeepFor) && entry?.Version is { } version
        ? new AvailableUpdate(version, entry.Notes) { Tag = "v" + version } : null;

    private void Load()
    {
        if (loaded)
            return;
        loaded = true;
        if (cachePath is null)
            return;
        try
        {
            WorkPaths.ValidateLocalPath(Path.GetDirectoryName(cachePath)!);
            var file = new FileInfo(cachePath);
            if (file.Exists && file.Length <= MaxCache && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                using var stream = file.OpenRead();
                var bytes = new byte[MaxCache + 1];
                var length = stream.ReadAtLeast(bytes, bytes.Length, false);
                if (length > MaxCache)
                    return;
                var parsed = JsonSerializer.Deserialize<Cache>(bytes.AsSpan(0, length));
                if (parsed is not null)
                    state = parsed with { Stable = Valid(parsed.Stable, test: false), Test = Valid(parsed.Test, test: true) };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UpdateException) { }
    }

    private static Observation? Valid(Observation? observation, bool test) =>
        observation is { Notes.Length: <= 8000 } && (observation.Version is null ||
            ReleaseFormat.Number(observation.Version, allowTest: test) is not null &&
            (!test || observation.Version.Contains("-test.", StringComparison.Ordinal))) ? observation : null;

    private void Save()
    {
        if (cachePath is null)
            return;
        var folder = Path.GetDirectoryName(cachePath)!;
        string? pending = null;
        try
        {
            WorkPaths.ValidateLocalPath(folder);
            Directory.CreateDirectory(folder);
            var json = JsonSerializer.SerializeToUtf8Bytes(state);
            if (json.Length <= MaxCache)
            {
                pending = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".cache.tmp");
                File.WriteAllBytes(pending, json);
                File.Move(pending, cachePath, overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UpdateException) { }
        finally
        {
            try { if (pending is not null) File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Observation(DateTimeOffset CheckedAt, string? Version, string Notes);

    private sealed record Cache(Observation? Stable = null, Observation? Test = null,
        DateTimeOffset? ApiUntil = null, DateTimeOffset? WebUntil = null);
}
