using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Maintenance;

namespace UltimateAiPlayer.Network;

public sealed record DependencyStatus(string Name, string Version, bool Ready, string Detail);

public sealed partial class DependencyManager
{
    private static readonly string[] ApprovedModels = ["2xLiveActionV1_SPAN_490000.onnx", "rife_v4.26_heavy.onnx"];
    private static readonly string ManagedDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UltimateAIPlayer", "Dependencies");
    private const string ReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string AssetName = "yt-dlp.exe";
    private const string ChecksumName = "SHA2-256SUMS";
    private const int MaxExecutableSize = 100 * 1024 * 1024;
    private const string BackupName = "yt-dlp.previous.exe";

    public string? FindExecutable(string name, string playerRoot)
    {
        if (name is not ("yt-dlp" or "ffmpeg" or "ffprobe" or "deno" or "node" or "nvidia-smi" or "mpv" or "pwsh"))
            return null;
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        if (name == "yt-dlp" && TryFile(ManagedDirectory, fileName) is { } managed)
            return managed;
        // A dedicated pinned yt-dlp includes EJS. The older copy bundled within our
        // managed mpv directory must not take priority over a repaired dedicated copy.
        if (name == "yt-dlp" && OperatingSystem.IsWindows() &&
            string.Equals(Path.TrimEndingDirectorySeparator(playerRoot), ManagedSetup.Player, StringComparison.OrdinalIgnoreCase) &&
            TryFile(Path.Combine(ManagedSetup.Tools, "yt-dlp"), fileName) is { } bundled)
            return bundled;
        if (IsLocalAbsolutePath(playerRoot))
        {
            foreach (var folder in new[] { playerRoot, Path.Combine(playerRoot, "portable_config"), Path.Combine(playerRoot, "bin") })
                if (TryFile(folder, fileName) is { } file)
                    return file;
        }
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (IsLocalAbsolutePath(folder) && TryFile(folder, fileName) is { } file)
                return file;
        if (OperatingSystem.IsWindows())
        {
            return name switch
            {
                "pwsh" => TryFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"), fileName)
                    ?? TryFile(Path.Combine(ManagedSetup.Tools, "powershell"), fileName),
                "ffmpeg" or "ffprobe" => TryFile(Path.Combine(ManagedSetup.Tools, "ffmpeg", "bin"), fileName),
                "yt-dlp" or "deno" => TryFile(Path.Combine(ManagedSetup.Tools, name), fileName),
                _ => null
            };
        }
        return null;
    }

    private static string? TryFile(string folder, string name)
    {
        var file = Path.Combine(folder, name);
        if (!File.Exists(file) || !ManagedExecutable.Available(file))
            return null;
        if (name == "yt-dlp.exe" && ExternalYtDlp.NeedsFallback(file))
            return null;
        if (name == "pwsh.exe")
        {
            try
            {
                var version = FileVersionInfo.GetVersionInfo(file);
                if (version.ProductMajorPart < 7 || version.ProductMajorPart == 7 && version.ProductMinorPart < 4)
                    return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        }
        return file;
    }

    private static bool IsLocalAbsolutePath(string path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal);

    public Task<IReadOnlyList<DependencyStatus>> ProbeAsync(ResolverOptions options, CancellationToken cancellationToken) =>
        Task.Run(() => ProbeCoreAsync(options, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DependencyStatus>> ProbeCoreAsync(ResolverOptions options, CancellationToken cancellationToken)
    {
        var root = IsLocalAbsolutePath(options.PlayerRoot) ? options.PlayerRoot : "";
        var tasks = new List<Task<DependencyStatus>>
        {
            Task.FromResult(ProbeMpv(root)),
            ProbeVersionAsync("yt-dlp", "yt-dlp", root, ["--ignore-config", "--no-plugin-dirs", "--version"], cancellationToken),
            ProbeVersionAsync("FFmpeg", "ffmpeg", root, ["-version"], cancellationToken),
            ProbeVersionAsync("FFprobe", "ffprobe", root, ["-version"], cancellationToken),
            ProbeVersionAsync("Deno", "deno", root, ["--version"], cancellationToken, v => v >= new Version(2, 3)),
            ProbeVersionAsync("Node.js", "node", root, ["--version"], cancellationToken, v => v >= new Version(22, 0)),
            ProbeEjsAsync(root, cancellationToken),
            Task.FromResult(ProbeCuda(root)),
            ProbeGpuAsync(root, cancellationToken),
            ProbeNetworkAsync(options.Proxy, cancellationToken)
        };

        using var resource = typeof(DependencyManager).Assembly.GetManifestResourceStream("ApprovedModels.json")!;
        using var catalog = JsonDocument.Parse(resource);
        foreach (var model in catalog.RootElement.GetProperty("models").EnumerateArray())
        {
            var name = model.GetProperty("file").GetString()!;
            if (ApprovedModels.Contains(name, StringComparer.Ordinal))
                tasks.Add(ProbeModelAsync(root, model.GetProperty("directory").GetString()!, name,
                    model.GetProperty("sha256").GetString()!, cancellationToken));
        }
        var rows = await Task.WhenAll(tasks);
        var deno = Array.FindIndex(rows, row => row.Name == "Deno");
        var node = Array.FindIndex(rows, row => row.Name == "Node.js");
        if (rows[deno].Ready && !rows[node].Ready)
            rows[node] = rows[node] with { Ready = true, Detail = "Не требуется: используется совместимый Deno." };
        else if (rows[node].Ready && !rows[deno].Ready)
            rows[deno] = rows[deno] with { Ready = true, Detail = "Не требуется: используется совместимый Node.js." };
        return rows;
    }

    private static DependencyStatus ProbeMpv(string root)
    {
        try
        {
            if (root.Length == 0 || (!File.Exists(Path.Combine(root, "mpvnet.exe")) && !File.Exists(Path.Combine(root, "mpv.exe"))))
                return new("mpv-AnimeJaNai", "", false, "Проверьте путь к плееру.");
            var file = Path.Combine(root, "version.txt");
            if (!File.Exists(file) || new FileInfo(file).Length > 128)
                return new("mpv-AnimeJaNai", "", false, "Версия установки не определена.");
            var version = VersionNumber().Match(File.ReadAllText(file).Trim()).Groups[1].Value;
            return new("mpv-AnimeJaNai", version, version == "3.13.0", version == "3.13.0" ? "Найдена подтверждённая версия пакета." : "Для кино-профиля требуется 3.13.0.");
        }
        catch (IOException) { return new("mpv-AnimeJaNai", "", false, "Не удалось прочитать сведения об установке."); }
        catch (UnauthorizedAccessException) { return new("mpv-AnimeJaNai", "", false, "Нет доступа к сведениям об установке."); }
    }

    private static DependencyStatus ProbeCuda(string root)
    {
        var exists = root.Length != 0 && File.Exists(Path.Combine(root, "animejanai", "inference", "aji_cuda.dll"));
        return new("Native CUDA", "", exists, exists ? "Библиотека найдена. Загрузка проверяется во время просмотра." : "Библиотека aji_cuda.dll отсутствует.");
    }

    private async Task<DependencyStatus> ProbeVersionAsync(string label, string command, string root,
        string[] args, CancellationToken cancellationToken, Func<Version, bool>? compatible = null)
    {
        var file = FindExecutable(command, root);
        if (file is null)
            return new(label, "", false, "Компонент отсутствует.");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var result = await SafeProcess.RunAsync(file, args, null, 64 * 1024, timer.Token);
            var version = VersionNumber().Match(result.StandardOutput).Groups[1].Value;
            var ready = result.Code == 0 && version.Length > 0 &&
                (compatible is null || Version.TryParse(version, out var parsed) && compatible(parsed));
            return new(label, version, ready,
                ready ? "Готов." : version.Length == 0 ? "Версия не определена." : "Требуется совместимая версия.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(label, "", false, "Проверка версии превысила лимит времени.");
        }
        catch (ResolveException) { return new(label, "", false, "Компонент не запустился."); }
        catch (IOException) { return new(label, "", false, "Не удалось получить ответ компонента."); }
    }

    private async Task<DependencyStatus> ProbeEjsAsync(string root, CancellationToken cancellationToken)
    {
        var file = FindExecutable("yt-dlp", root);
        if (file is null)
            return new("yt-dlp-ejs", "", false, "Для проверки установите yt-dlp.");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var result = await SafeProcess.RunAsync(file, ExternalYtDlp.ProbeArguments(),
                "http://127.0.0.1:1", 64 * 1024, timer.Token);
            var version = EjsVersion().Match(result.StandardError).Groups[1].Value;
            return new("yt-dlp-ejs", version, version.Length > 0,
                version.Length > 0 ? "Модуль обнаружен в сборке yt-dlp." : "Модуль не подтверждён. Обновите официальный yt-dlp при ошибках YouTube.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("yt-dlp-ejs", "", false, "Проверка превысила лимит времени.");
        }
        catch (ResolveException) { return new("yt-dlp-ejs", "", false, "Не удалось проверить состав сборки."); }
        catch (IOException) { return new("yt-dlp-ejs", "", false, "Не удалось проверить состав сборки."); }
    }

    private async Task<DependencyStatus> ProbeGpuAsync(string root, CancellationToken cancellationToken)
    {
        const string label = "NVIDIA GPU";
        var file = FindExecutable("nvidia-smi", root);
        if (file is null)
            return new(label, "", false, "Утилита nvidia-smi не найдена.");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var result = await SafeProcess.RunAsync(file, ["--query-gpu=name,driver_version", "--format=csv,noheader"], null, 4096, timer.Token);
            var first = result.StandardOutput.Split('\n')[0].Trim();
            var match = GpuResult().Match(first);
            return result.Code == 0 && match.Success
                ? new(label, match.Groups[2].Value, true, match.Groups[1].Value)
                : new(label, "", false, "Графический процессор не подтверждён.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(label, "", false, "Проверка превысила лимит времени.");
        }
        catch (ResolveException) { return new(label, "", false, "Утилита NVIDIA не запустилась."); }
        catch (IOException) { return new(label, "", false, "Нет ответа утилиты NVIDIA."); }
    }

    private static async Task<DependencyStatus> ProbeModelAsync(string root, string directory, string name, string expected, CancellationToken ct)
    {
        var label = name.StartsWith("rife", StringComparison.Ordinal) ? "RIFE 4.26 Heavy" : "LiveActionV1 SPAN";
        var path = Path.Combine(root, "animejanai", directory, name);
        if (root.Length == 0 || !File.Exists(path))
            return new(label, "", false, "Файл модели отсутствует.");
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            var matches = digest.Equals(expected, StringComparison.OrdinalIgnoreCase);
            return new(label, "", matches, matches ? "SHA-256 соответствует профилю 0.1.3." : "SHA-256 отличается от утверждённой модели.");
        }
        catch (IOException) { return new(label, "", false, "Не удалось проверить файл модели."); }
        catch (UnauthorizedAccessException) { return new(label, "", false, "Нет доступа к файлу модели."); }
    }

    private static async Task<DependencyStatus> ProbeNetworkAsync(string? upstream, CancellationToken cancellationToken)
    {
        const string label = "Сеть (GitHub)";
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var proxy = GuardedMediaProxy.Start(upstream);
            using var client = proxy.CreateHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Head, ReleaseBase + ChecksumName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            var ready = (int)response.StatusCode is >= 200 and < 400;
            return new(label, "", ready, ready ? "Официальный сервер обновлений отвечает." : $"Сервер вернул HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(label, "", false, "Время ожидания сервера истекло.");
        }
        catch (HttpRequestException) { return new(label, "", false, "Нет соединения с официальным сервером обновлений."); }
        catch (ResolveException) { return new(label, "", false, "Проверьте параметры прокси."); }
    }

    public async Task<string> UpdateYtDlpAsync(ResolverOptions options, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new ResolveException(ResolveError.Unsupported, "Обновление yt-dlp.exe доступно в Windows.");
        var path = Path.Combine(ManagedDirectory, AssetName);
        var candidate = Path.Combine(ManagedDirectory, $"yt-dlp.{Guid.NewGuid():N}.exe");
        using var mutex = AcquireUpdateLock();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = timer.Token;
        try
        {
            using var proxy = GuardedMediaProxy.Start(options.Proxy);
            using var client = proxy.CreateHttpClient();
            using var checksums = await DownloadAssetAsync(client, ChecksumName, ct);
            var checksumFile = await ReadLimitedAsync(checksums, 64 * 1024, ct);
            var expected = ReadChecksum(checksumFile);
            using var download = await DownloadAssetAsync(client, AssetName, ct);
            if (download.Content.Headers.ContentLength > MaxExecutableSize)
                throw new ResolveException(ResolveError.Unsupported, "Размер файла обновления превышает допустимый.");
            await using (var content = await download.Content.ReadAsStreamAsync(ct))
            await using (var file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[64 * 1024];
                var length = 0;
                for (int read; (read = await content.ReadAsync(buffer, ct)) != 0;)
                {
                    length += read;
                    if (length > MaxExecutableSize)
                        throw new ResolveException(ResolveError.Unsupported, "Размер файла обновления превышает допустимый.");
                    sha.AppendData(buffer.AsSpan(0, read));
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new ResolveException(ResolveError.AccessDenied, "SHA-256 обновления отличается от официального.");
                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
            }

            var verified = await SafeProcess.RunAsync(candidate, ["--ignore-config", "--no-plugin-dirs", "--version"], null, 1024, ct);
            var version = verified.StandardOutput.Trim();
            if (verified.Code != 0 || !ReleaseVersion().IsMatch(version))
                throw new ResolveException(ResolveError.Unsupported, "Проверенный файл yt-dlp не запустился.");
            ct.ThrowIfCancellationRequested();
            var ejs = await SafeProcess.RunAsync(candidate, ExternalYtDlp.ProbeArguments(),
                "http://127.0.0.1:1", 64 * 1024, ct);
            if (!EjsVersion().IsMatch(ejs.StandardError))
                throw new ResolveException(ResolveError.Unsupported, "В загруженной сборке yt-dlp не подтверждён модуль EJS.");
            ct.ThrowIfCancellationRequested();
            ManagedExecutable.RecordVerifiedYtDlp(expected);
            if (File.Exists(path))
                File.Replace(candidate, path, Path.Combine(ManagedDirectory, BackupName));
            else
                File.Move(candidate, path);
            return version;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ResolveException(ResolveError.Timeout, "Время обновления yt-dlp истекло.");
        }
        catch (HttpRequestException)
        {
            throw new ResolveException(ResolveError.Network, "Сервер обновлений yt-dlp недоступен.");
        }
        catch (IOException)
        {
            throw new ResolveException(ResolveError.Unknown, "Не удалось сохранить обновление yt-dlp. Закройте текущий анализ и повторите попытку.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ResolveException(ResolveError.AccessDenied, "Нет доступа к каталогу обновления yt-dlp.");
        }
        finally
        {
            try { File.Delete(candidate); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void RollbackYtDlp()
    {
        var path = Path.Combine(ManagedDirectory, AssetName);
        var backup = Path.Combine(ManagedDirectory, BackupName);
        using var mutex = AcquireUpdateLock();
        try
        {
            if (File.Exists(backup))
            {
                if (File.Exists(path))
                    File.Replace(backup, path, null);
                else
                    File.Move(backup, path);
            }
            else if (File.Exists(path))
                File.Delete(path);
            else
                throw new ResolveException(ResolveError.Unsupported, "Управляемая копия yt-dlp отсутствует.");
        }
        catch (IOException)
        {
            throw new ResolveException(ResolveError.Unknown, "Не удалось откатить yt-dlp. Закройте текущий анализ и повторите попытку.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ResolveException(ResolveError.AccessDenied, "Нет доступа к каталогу обновления yt-dlp.");
        }
    }

    private static FileStream AcquireUpdateLock()
    {
        try
        {
            Directory.CreateDirectory(ManagedDirectory);
            return new FileStream(Path.Combine(ManagedDirectory, ".update-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new ResolveException(ResolveError.Unknown, "Каталог обновления занят другой операцией.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ResolveException(ResolveError.AccessDenied, "Нет доступа к каталогу обновления yt-dlp.");
        }
    }

    private static async Task<HttpResponseMessage> DownloadAssetAsync(HttpClient client, string asset, CancellationToken ct)
    {
        var uri = new Uri(ReleaseBase + asset);
        for (var i = 0; i <= 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("UltimateAIPlayer/0.2");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                    throw new ResolveException(ResolveError.Network, $"Сервер обновлений вернул HTTP {(int)response.StatusCode}.");
                uri = NetworkAddressPolicy.Parse(new Uri(uri, location).AbsoluteUri);
                if (uri.Scheme != "https" || uri.Port != 443 || !(uri.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" ||
                    uri.IdnHost == "github.com" && uri.AbsolutePath.StartsWith("/yt-dlp/yt-dlp/releases/", StringComparison.Ordinal)))
                    throw new ResolveException(ResolveError.AccessDenied, "Отклонено перенаправление за пределы официального источника.");
            }
        }
        throw new ResolveException(ResolveError.Network, "Слишком много перенаправлений при обновлении.");
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit)
            throw new ResolveException(ResolveError.Unsupported, "Размер файла контрольных сумм превышает допустимый.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[limit + 1];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (read > limit)
            throw new ResolveException(ResolveError.Unsupported, "Размер файла контрольных сумм превышает допустимый.");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
    }

    internal static string ReadChecksum(string text)
    {
        var matches = ChecksumLine().Matches(text).ToArray();
        if (matches.Length != 1)
            throw new ResolveException(ResolveError.Unsupported, "В официальном файле отсутствует однозначная SHA-256 для yt-dlp.exe.");
        return matches[0].Groups[1].Value;
    }

    [GeneratedRegex(@"^(\d{4}\.\d{1,2}\.\d{1,2})(\.\d+)?$")]
    private static partial Regex ReleaseVersion();
    [GeneratedRegex(@"(?<![.\d])v?(\d{1,4}\.\d{1,3}(?:\.\d{1,4}){0,2})(?![.\d])")]
    private static partial Regex VersionNumber();
    [GeneratedRegex(@"yt_dlp_ejs-(\d+\.\d+\.\d+)")]
    private static partial Regex EjsVersion();
    [GeneratedRegex(@"^([A-Za-z0-9 ()+._-]{1,100}),\s*(\d+\.\d+(?:\.\d+)?)$")]
    private static partial Regex GpuResult();
    [GeneratedRegex(@"(?m)^([a-fA-F0-9]{64})[ \t]+\*?yt-dlp\.exe\r?$")]
    private static partial Regex ChecksumLine();
}
