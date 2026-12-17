using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Maintenance;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.App;

internal sealed partial class PlayerSession : IDisposable
{
    private readonly string root;
    private readonly string sessionRoot;
    private readonly string data;
    private readonly PlaybackTestOptions? test;
    private readonly List<string> journal = [];
    private PlaybackFailure? preparationWarning;
    private string? sessionConfiguration;
    private readonly string executable;
    private readonly string? alternateExecutable;
    private readonly string configDirectory;
    private readonly bool isMpvNet;
    private readonly bool managedPlayer;
    private readonly PlaybackMode mode;
    private readonly int? animeSlot;
    private bool cinemaAvailable;
    private bool checkedFailedAi;
    private AdaptiveCinemaSession? adaptiveCinema;
    private readonly AdaptivePlayback? adaptivePlayback;

    public PlayerSession(PlayerSettings settings) : this(settings, null) { }

    internal PlayerSession(PlayerSettings settings, PlaybackTestOptions? test)
    {
        this.test = test;
        if (settings.AiTarget == AiTargetResolution.Adaptive && settings.Mode is PlaybackMode.Auto or PlaybackMode.Cinema)
            adaptivePlayback = new();
        data = test?.DataDirectory ?? Path.Combine(AppContext.BaseDirectory, "Session");
        if (!OperatingSystem.IsWindows() && test?.AllowNativeUnix != true)
            throw FailureException("MPV_PLATFORM", "player.lookup", nameof(PlatformNotSupportedException),
                "Для запуска установленного плеера нужен Windows.", "Запустите пакет Windows x64.");
        root = PlayerRoot(settings.PlayerRoot);
        var version = Path.Combine(root, "version.txt");
        var cinema = Path.Combine(root, "portable_config", "mpv.conf");
        try
        {
            if (!File.Exists(version) || new FileInfo(version).Length > 128 || File.ReadAllText(version).Trim() != "3.13.0")
                throw FailureException("MPV_VERSION", "player.lookup", nameof(FileNotFoundException),
                    "Не обнаружена установка mpv-AnimeJaNai 3.13.0.", "Проверьте путь к уже установленному плееру.");
            // Keep the owner's mpv.net setup. The managed portable copy can use its
            // native executable directly, without a second UI frontend on first launch.
            var frontend = Path.Combine(root, "mpvnet.exe");
            var native = Path.Combine(root, OperatingSystem.IsWindows() ? "mpv.exe" : "mpv");
            managedPlayer = string.Equals(Path.TrimEndingDirectorySeparator(root), ManagedSetup.Player, StringComparison.OrdinalIgnoreCase);
            isMpvNet = OperatingSystem.IsWindows() && !managedPlayer && test?.PreferNative != true && File.Exists(frontend);
            executable = isMpvNet ? frontend : native;
            alternateExecutable = isMpvNet && File.Exists(native) ? native : null;
            if (!File.Exists(executable) || !File.Exists(cinema))
                throw FailureException("MPV_COMPONENTS", "player.lookup", nameof(FileNotFoundException),
                    "В папке установки отсутствует плеер или его конфигурация.", "Проверьте, что указан корень установленного mpv-AnimeJaNai.");
            mode = settings.Mode;
            animeSlot = mode == PlaybackMode.Anime ? GetAnimeSlot(root) : null;
            if (OperatingSystem.IsWindows())
            {
                sessionRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "UltimateAIPlayer", "Sessions", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(sessionRoot);
            }
            else
            {
                sessionRoot = Directory.CreateTempSubdirectory("ultimate-ai-player-").FullName;
            }
            configDirectory = Path.Combine(sessionRoot, "portable_config");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FailureException("MPV_CONFIGURATION_ACCESS", "player.lookup", ex.GetType().Name,
                "Не удалось прочитать конфигурацию или создать папку сеанса.", "Проверьте доступ к установке и папке локальных данных Windows.");
        }
    }

    private async Task StartPlayerAsync(Process player, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!managedPlayer)
        {
            player.Start();
            return;
        }
        FileStream? verified;
        try { verified = await ComponentMaintenance.OpenVerifiedExecutableAsync(player.StartInfo.FileName, cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FailureException("MPV_COMPONENTS", "player.integrity", ex.GetType().Name,
                "Не удалось проверить файл управляемого плеера.", "Запустите диагностику и восстановление компонентов.");
        }
        using (verified)
        {
            if (verified is null)
                throw FailureException("MPV_COMPONENTS", "player.integrity", nameof(InvalidDataException),
                    "Файл управляемого плеера отсутствует или отличается от проверенной версии.",
                    "Запустите диагностику и восстановление компонентов.");
            cancellationToken.ThrowIfCancellationRequested();
            // FileShare.Read keeps these verified bytes in place until Windows has created the process image.
            player.Start();
        }
    }

    public static string PlayerRoot(string path)
    {
        try
        {
            var root = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
                (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(root)!).DriveType == DriveType.Network))
                throw new ArgumentException();
            return root;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            throw new ResolveException(ResolveError.InvalidInput, "Укажите полный локальный путь к mpv-AnimeJaNai.");
        }
    }

    private static int? GetAnimeSlot(string playerRoot)
    {
        var path = Path.Combine(playerRoot, "animejanai", "animejanai.conf");
        if (!File.Exists(path))
            return null;
        var text = File.ReadAllText(path);
        var global = Regex.Matches(text, @"(?mi)^\[global\][ \t]*\r?$([\s\S]*?)(?=^\[|\z)");
        if (global.Count != 1)
            return null;
        var slots = Regex.Matches(global[0].Groups[1].Value, @"(?mi)^[ \t]*default_slot[ \t]*=[ \t]*([0-9]+)[ \t]*\r?$");
        return slots.Count == 1 && int.TryParse(slots[0].Groups[1].Value, out var slot) &&
            slot is (>= 1 and <= 9) or (>= 1001 and <= 1003) ? slot : null;
    }

    public async Task PrepareAsync(string? pwsh, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => CopyPlaybackConfiguration(cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FailureException("MPV_CONFIG_COPY_FAILED", "session.configuration", ex.GetType().Name,
                "Не удалось подготовить отдельную копию конфигурации.", "Проверьте доступ к папке плеера и свободное место.");
        }
        object? filter = null;
        if (mode is PlaybackMode.Auto or PlaybackMode.Cinema)
        {
            var (slot, warning) = await PrepareCinemaAsync(pwsh, cancellationToken);
            preparationWarning = warning;
            if (warning?.ExceptionType is nameof(FileNotFoundException) or "PowerShellProcessError")
                await CheckFailedManagedAiAsync(cancellationToken);
            if (slot is >= 1 and <= 9)
            {
                var aiRoot = Path.Combine(root, "animejanai");
                filter = new
                {
                    name = "animejanai", label = "ultimate-ai-cinema", enabled = true,
                    @params = new Dictionary<string, string>
                    {
                        ["lib"] = Path.Combine(aiRoot, "inference", "aji_cuda.dll"),
                        ["conf"] = Path.Combine(sessionRoot, "animejanai.conf"),
                        ["model-dir"] = Path.Combine(aiRoot, "onnx"),
                        ["rife-model-dir"] = Path.Combine(aiRoot, "rife"),
                        ["stats"] = Path.Combine(sessionRoot, "cinema.log"),
                        ["slot"] = slot.Value.ToString(CultureInfo.InvariantCulture)
                    }
                };
                adaptiveCinema = new AdaptiveCinemaSession(sessionRoot, slot.Value);
                cinemaAvailable = true;
            }
        }
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var policy = await File.ReadAllTextAsync(Path.Combine(data, "sdr_guard.lua"), cancellationToken);
            sessionConfiguration = JsonSerializer.Serialize(new
            {
                policySource = policy,
                cinemaFilter = filter,
                cinemaOptions = PlaybackPolicy.Cinema.CinemaSessionOptions,
                eligibility = PlaybackPolicy.Cinema.Eligibility,
                animeSlot,
                animeStats = Path.Combine(sessionRoot, "anime.log"),
                animeDirectory = Path.Combine(root, "animejanai")
            }, options);
            if (sessionConfiguration.Length > 28_000)
                throw FailureException("MPV_CONFIG_SIZE", "session.configuration", nameof(InvalidDataException),
                    "Параметры сеанса превышают допустимый размер.", "Проверьте путь к плееру и комплектность приложения.");
            Trace("config.prepared");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FailureException("MPV_CONFIG_WRITE_FAILED", "session.configuration", ex.GetType().Name,
                "Не удалось записать параметры сеанса.", "Проверьте доступ к папке локальных данных Windows.");
        }
    }

    private void CopyPlaybackConfiguration(CancellationToken cancellationToken)
    {
        var source = Path.Combine(root, "portable_config");
        Directory.CreateDirectory(configDirectory);
        foreach (var file in Directory.EnumerateFiles(source, "*.conf", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.GetFileName(file).Equals("input.conf", StringComparison.OrdinalIgnoreCase) &&
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                File.Copy(file, Path.Combine(configDirectory, Path.GetFileName(file)));
        }
        File.Copy(Path.Combine(data, "input.conf"), Path.Combine(configDirectory, "input.conf"), overwrite: true);
        foreach (var name in new[] { "shaders", "icc", "fonts" })
            CopyAssets(Path.Combine(source, name), Path.Combine(configDirectory, name), cancellationToken);
    }

    private static void CopyAssets(string source, string target, CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(source);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            return;
        Directory.CreateDirectory(target);
        foreach (var file in directory.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                file.CopyTo(Path.Combine(target, file.Name));
        }
        foreach (var child in directory.EnumerateDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();
            CopyAssets(child.FullName, Path.Combine(target, child.Name), cancellationToken);
        }
    }

    private async Task CheckFailedManagedAiAsync(CancellationToken token)
    {
        if (checkedFailedAi) return;
        checkedFailedAi = true;
        var damage = await UltimateAiPlayer.Maintenance.ManagedAiIntegrity.FindDamageAsync(root, token);
        if (damage is not null)
            throw FailureException("AI_MANAGED_COMPONENTS", "cinema.integrity", nameof(InvalidDataException),
                $"Не прошёл проверку установленный компонент {damage}.",
                "Восстановите управляемые компоненты или повторите просмотр в режиме «Оригинал».");
    }

    private async Task<(int? Slot, PlaybackFailure? Warning)> PrepareCinemaAsync(string? pwsh, CancellationToken cancellationToken)
    {
        (int?, PlaybackFailure) Unavailable(string type, string detail, string action, int? exit = null) =>
            (null, Failure("AI_PREPARE_FAILED", "cinema.preparation", type, detail, action, exit));
        const string Repair = "Проверьте CinemaBalanced и привязку моделей на вкладке «Диагностика».";
        const string Marked = "Проверьте SHA-256 архива, снимите блокировку с архива и переустановите этот пакет.";

        if (pwsh is null)
            return Unavailable(nameof(FileNotFoundException), "Для подготовки CinemaBalanced требуется PowerShell 7.4 или новее.",
                "Проверьте установленный PowerShell 7 и его доступность в PATH.");
        var script = Path.Combine(data, "Prepare-Cinema.ps1");
        if (OperatingSystem.IsWindows() && (HasInternetMark(script) ||
            HasInternetMark(Path.Combine(data, "Baseline", "scripts", "Config.psm1"))))
            return Unavailable(nameof(UnauthorizedAccessException), "Windows пометила сценарий CinemaBalanced как скачанный из Интернета.", Marked);

        using var process = new Process { StartInfo = new ProcessStartInfo(pwsh)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardOutput = true, RedirectStandardError = true
        } };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                     script, "-PlayerRoot", root, "-SessionRoot", sessionRoot })
            process.StartInfo.ArgumentList.Add(argument);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(limit.Token));
            if (process.ExitCode == 0 && int.TryParse((await output).Trim(), out var slot) && slot is >= 1 and <= 9)
            {
                Trace("cinema.prepared");
                return (slot, null);
            }
            var stderr = await error;
            if (stderr.Contains("PSSecurityException", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("PREPARE_CINEMA_POLICY", StringComparison.Ordinal))
                return Unavailable("PSSecurityException", "Политика PowerShell остановила подготовку CinemaBalanced.", Marked, process.ExitCode);
            if (stderr.Contains("PREPARE_CINEMA_ACCESS", StringComparison.Ordinal))
                return Unavailable(nameof(UnauthorizedAccessException), "PowerShell не получил доступ к локальной копии конфигурации.", Repair, process.ExitCode);
            return Unavailable("PowerShellProcessError", "PowerShell не подтвердил подготовку CinemaBalanced.", Repair, process.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable(nameof(TimeoutException), "Подготовка CinemaBalanced превысила лимит времени.", Repair);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Unavailable(nameof(System.ComponentModel.Win32Exception), "Не удалось запустить установленный PowerShell.", Repair);
        }
        catch (IOException)
        {
            return Unavailable(nameof(IOException), "Не удалось получить результат подготовки CinemaBalanced.", Repair);
        }
        finally { await Task.Run(() => Stop(process), CancellationToken.None); }
    }

    private static bool HasInternetMark(string path)
    {
        try
        {
            using var marker = new StreamReader(path + ":Zone.Identifier");
            var buffer = new char[1024];
            var length = marker.ReadBlock(buffer, 0, buffer.Length);
            return Regex.IsMatch(new string(buffer, 0, length), @"(?m)^ZoneId=[3-9][ \t]*\r?$");
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void Trace(string entry)
    {
        if (journal.Count == 24)
            journal.RemoveAt(0);
        journal.Add(entry);
        test?.ObserveEvent?.Invoke(entry);
    }

    private PlaybackFailure Failure(string code, string stage, string exceptionType, string detail,
        string recommendation, int? exit = null, string? command = null) =>
        new(code, stage, exceptionType, detail, recommendation, exit, command, journal.ToArray());

    private PlaybackFailureException FailureException(string code, string stage, string exceptionType,
        string detail, string recommendation, int? exit = null, string? command = null) =>
        new(Failure(code, stage, exceptionType, detail, recommendation, exit, command));

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        try { Directory.Delete(sessionRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed record PlaybackTestOptions(string? DataDirectory = null, bool Headless = false,
    bool AllowNativeUnix = false, Action<string>? ObserveEvent = null, bool PreferNative = false,
    Action<MpvIpc>? Connected = null, TimeSpan? DashSeekTimeout = null);
