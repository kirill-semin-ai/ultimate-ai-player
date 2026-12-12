using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace UltimateAiPlayer.Updates;

public sealed class UpdateService
{
    private const string Api = "https://api.github.com/repos/" + ReleaseFormat.Repository + "/releases?per_page=30";
    private const string Download = "https://github.com/" + ReleaseFormat.Repository + "/releases/download/";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(12)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public string CurrentVersion => ReleaseFormat.Current;
    public bool CanVerify => ReleaseProof.IsTrustedKey(ReleaseFormat.PublicKey);
    public bool CanRollback
    {
        get
        {
            try
            {
                if (!WorkPaths.TryInstallRoot(out var root))
                    return false;
                using var transaction = WorkPaths.LatestTransaction(root);
                return transaction is not null &&
                    transaction.RootElement.ValueKind == JsonValueKind.Object &&
                    transaction.RootElement.TryGetProperty("Before", out var before) &&
                    before.ValueKind == JsonValueKind.String && before.GetString() is { Length: 64 };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UpdateException)
            {
                return false;
            }
        }
    }

    public string? LastUpdateStatus
    {
        get
        {
            try
            {
                var file = new FileInfo(Path.Combine(WorkPaths.Root, "status.txt"));
                return file.Exists && file.Length <= 1024 && !(file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    ? File.ReadAllText(file.FullName) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public bool IsNewer(AvailableUpdate release) => ReleaseFormat.IsNewer(release.Version, ReleaseFormat.Current);

    public async Task<UpdateCatalog> CheckAsync(CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await GetAsync(new Uri(Api), isApi: true, time.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new UpdateException("Публичный канал GitHub Releases пока недоступен.");
            if (!response.IsSuccessStatusCode)
                throw new UpdateException("GitHub сейчас не предоставил список релизов.");
            using var stream = await response.Content.ReadAsStreamAsync(time.Token);
            using var buffer = new MemoryStream();
            await VerifiedPackage.CopyBoundedAsync(stream, buffer, 2 * 1024 * 1024, null, time.Token);
            using var document = JsonDocument.Parse(buffer.ToArray());
            return new UpdateCatalog(SelectRelease(document.RootElement, null, testChannel: false),
                SelectRelease(document.RootElement, null, testChannel: true));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException("GitHub не ответил вовремя.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            throw new UpdateException("Не удалось проверить обновления через GitHub. Проверьте подключение.");
        }
    }

    internal static AvailableUpdate? SelectRelease(JsonElement releases, string? current, bool testChannel)
    {
        if (releases.ValueKind != JsonValueKind.Array)
            return null;
        AvailableUpdate? latest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (Property(release, "draft").ValueKind != JsonValueKind.False ||
                Property(release, "prerelease").ValueKind != (testChannel ? JsonValueKind.True : JsonValueKind.False) ||
                String(release, "tag_name") is not { } tag || !tag.StartsWith('v'))
                continue;
            var label = tag[1..];
            var previous = latest?.Version ?? current;
            if (ReleaseFormat.Number(label, testChannel) is null ||
                previous is not null && !ReleaseFormat.IsNewer(label, previous) ||
                testChannel && !label.Contains("-test.", StringComparison.Ordinal) ||
                !HasReleaseFiles(release, tag, ReleaseFormat.Archive(label)))
                continue;
            var notes = String(release, "body") ?? "";
            var safe = new string(notes.Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t').Take(8000).ToArray());
            latest = new AvailableUpdate(label, safe) { Tag = tag };
        }
        return latest;
    }

    private static bool HasReleaseFiles(JsonElement release, string tag, string archive)
    {
        var assets = Property(release, "assets");
        if (assets.ValueKind != JsonValueKind.Array)
            return false;
        var matches = assets.EnumerateArray().Select(asset => String(asset, "browser_download_url")).ToArray();
        return matches.Count(url => url == Download + tag + "/" + archive) == 1 &&
               matches.Count(url => url == Download + tag + "/" + archive + ".release.json") == 1;
    }

    public Task<PreparedUpdate> DownloadAsync(AvailableUpdate update, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        if (update.Tag is not { } tag || tag != "v" + update.Version || !IsNewer(update))
            throw new UpdateException("Релиз должен быть выбран из результатов проверки GitHub.");
        var url = new Uri(Download + tag + "/" + ReleaseFormat.Archive(update.Version));
        return PrepareAsync(async (directory, token) =>
        {
            await FetchFileAsync(new Uri(url.AbsoluteUri + ".release.json"), Path.Combine(directory, "release.json"),
                ReleaseFormat.MaxProof, null, token);
            var proof = ReleaseProof.Verify(await File.ReadAllTextAsync(Path.Combine(directory, "release.json"), token),
                ReleaseFormat.PublicKey);
            if (proof.Version != update.Version)
                throw new UpdateException("GitHub вернул подпись другой версии.");
            await FetchFileAsync(url, Path.Combine(directory, "package.zip"), ReleaseFormat.MaxArchive, progress, token);
        }, ct);
    }

    public Task<PreparedUpdate> VerifyLocalAsync(string path, CancellationToken ct) => PrepareAsync(async (directory, token) =>
    {
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("Выберите ZIP с соседним файлом подписи .release.json.");
        await ReadLocalAsync(path + ".release.json", Path.Combine(directory, "release.json"), ReleaseFormat.MaxProof, token);
        await ReadLocalAsync(path, Path.Combine(directory, "package.zip"), ReleaseFormat.MaxArchive, token);
    }, ct);

    private async Task<PreparedUpdate> PrepareAsync(Func<string, CancellationToken, Task> download, CancellationToken ct)
    {
        if (!CanVerify)
            throw new UpdateException("Ключ подписи релизов ещё не настроен. Установка из приложения недоступна.");
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromMinutes(8));
        var directory = WorkPaths.Create();
        var ready = false;
        try
        {
            await download(directory, time.Token);
            var (proof, package) = await VerifiedPackage.ExtractAsync(directory, ReleaseFormat.PublicKey, time.Token);
            if (!ReleaseFormat.IsNewer(proof.Version, ReleaseFormat.Current))
                throw new UpdateException("Выберите пакет новее установленной версии. Для возврата используйте откат.");
            Directory.Delete(Path.GetDirectoryName(package)!, recursive: true);
            ready = true;
            return new PreparedUpdate(directory, proof.Version);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException("Подготовка обновления превысила лимит ожидания.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or
                                      JsonException or BadImageFormatException or InvalidDataException)
        {
            throw new UpdateException("Не удалось получить или проверить пакет. Убедитесь, что ZIP и подписанный .release.json доступны.");
        }
        finally
        {
            if (!ready)
                WorkPaths.TryDelete(directory);
        }
    }

    public void StartInstall(PreparedUpdate update) => StartWorker("install", update.Directory);

    public void Discard(PreparedUpdate update) => WorkPaths.TryDelete(update.Directory);

    public void StartRollback()
    {
        if (!CanRollback)
            throw new UpdateException("Предыдущая версия недоступна для отката.");
        var directory = WorkPaths.Create();
        try { StartWorker("rollback", directory); }
        catch
        {
            WorkPaths.TryDelete(directory);
            throw;
        }
    }

    private static void StartWorker(string action, string directory)
    {
        if (!OperatingSystem.IsWindows() || !WorkPaths.TryInstallRoot(out var root))
            throw new UpdateException("Для обновления требуется лаунчер, установленный штатным установщиком Windows.");
        var source = Path.Combine(AppContext.BaseDirectory, "UltimateAIPlayer.Updater.exe");
        if (!File.Exists(source))
            throw new UpdateException("Отсутствует компонент обновления из штатного пакета.");

        try
        {
            var worker = Path.Combine(directory, "UltimateAIPlayer.Updater.exe");
            File.Copy(source, worker, overwrite: true);
            var info = new ProcessStartInfo(worker)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory
            };
            foreach (var arg in new[] { action, root, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new UpdateException("Не удалось запустить компонент обновления.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new UpdateException("Не удалось запустить компонент обновления.");
        }
    }

    private static async Task ReadLocalAsync(string source, string to, long maximum, CancellationToken ct)
    {
        await using var input = File.OpenRead(source);
        if (input.Length > maximum)
            throw new UpdateException("Файл превышает допустимый размер обновления.");
        await using var output = File.Create(to);
        await VerifiedPackage.CopyBoundedAsync(input, output, maximum, null, ct);
    }

    private static async Task FetchFileAsync(Uri uri, string path, long maximum, IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        using var response = await GetAsync(uri, isApi: false, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maximum)
            throw new UpdateException("GitHub не предоставил ожидаемый файл релиза.");
        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(path);
        progress?.Report(new UpdateProgress(0, total));
        await VerifiedPackage.CopyBoundedAsync(input, output, maximum,
            size => progress?.Report(new UpdateProgress(size, total)), ct);
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, bool isApi, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 4; redirects++)
        {
            if (!IsTrustedEndpoint(uri, isApi))
                throw new UpdateException("Сервер обновлений перенаправил запрос на недоверенный адрес.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("UltimateAIPlayer/" + ReleaseFormat.Current);
            if (isApi)
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            using (response)
            {
                var location = response.Headers.Location ??
                    throw new UpdateException("GitHub вернул неполное перенаправление.");
                uri = new Uri(uri, location);
            }
        }
        throw new UpdateException("GitHub вернул слишком много перенаправлений.");
    }

    internal static bool IsTrustedEndpoint(Uri uri, bool isApi)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            return false;
        var host = uri.IdnHost;
        return isApi
            ? host == "api.github.com" && uri.AbsolutePath == "/repos/" + ReleaseFormat.Repository + "/releases"
            : host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" ||
                host == "github.com" && uri.AbsolutePath.StartsWith("/" + ReleaseFormat.Repository + "/releases/download/",
                    StringComparison.Ordinal);
    }

    private static JsonElement Property(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal static class WorkPaths
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UltimateAIPlayer", "Updates");

    public static string Create()
    {
        var directory = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        ValidateLocalPath(directory);
        Directory.CreateDirectory(directory);
        DeleteFinishedWork();
        return directory;
    }

    private static void DeleteFinishedWork()
    {
        try
        {
            foreach (var directory in new DirectoryInfo(Root).EnumerateDirectories())
            {
                if (Guid.TryParseExact(directory.Name, "N", out _) &&
                    directory.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1) &&
                    !File.Exists(Path.Combine(directory.FullName, "package.zip")) &&
                    !File.Exists(Path.Combine(directory.FullName, "release.json")))
                    TryDelete(directory.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static bool TryInstallRoot(out string root)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        root = directory.Parent?.FullName ?? "";
        return directory.Name.Equals("app", StringComparison.OrdinalIgnoreCase) && root.Length != 0 &&
            File.Exists(Path.Combine(directory.FullName, "UltimateAIPlayer.exe"));
    }

    public static void ValidateLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && (path.AsSpan(2).Contains(':') ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)))
            throw new UpdateException("Обновление поддерживает только локальную папку установки.");
        for (var entry = new DirectoryInfo(path); entry is not null; entry = entry.Parent)
            if ((entry.Exists || entry.LinkTarget is not null) &&
                (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UpdateException("Обновление обнаружило файловую ссылку в рабочей папке.");
    }

    public static void TryDelete(string directory)
    {
        try
        {
            ValidateLocalPath(directory);
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UpdateException) { }
    }

    public static JsonDocument? LatestTransaction(string root)
    {
        var transactions = Path.Combine(root, "transactions");
        ValidateLocalPath(transactions);
        if (!Directory.Exists(transactions))
            return null;
        foreach (var directory in Directory.EnumerateDirectories(transactions).OrderDescending(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            if (name.Length != 50 || name[17] != '-' || !name.AsSpan(0, 17).ToString().All(char.IsAsciiDigit) ||
                !Guid.TryParseExact(name[18..], "N", out _))
                continue;
            ValidateLocalPath(directory);
            var journal = new FileInfo(Path.Combine(directory, "journal.json"));
            if (!journal.Exists || File.Exists(Path.Combine(directory, "restored")))
                continue;
            if (journal.Length > 4096 || journal.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
            using var stream = journal.OpenRead();
            return JsonDocument.Parse(stream);
        }
        return null;
    }
}
