using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Setup;

internal sealed record SetupPlan(string? Player, bool ManagedPlayer, string? PowerShell, IReadOnlyList<Asset> Missing);
internal sealed record SetupProgress(string Phase, string Component = "", long Received = 0, long Total = 0);
internal sealed record SetupResult(string Executable, bool? FastEnough, double? Fps, bool MaintenanceReady);

internal sealed class Deployment : IDisposable
{
    private const string InstalledSetupName = "UltimateAIPlayer.Setup.exe";
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15),
        AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private Downloads Downloads => new(Path.Combine(ManagedSetup.Tools, "Downloads"), client);
    private static string ManagedPlayer => ManagedSetup.Player;
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "UltimateAIPlayer");
    public static string Version => typeof(Deployment).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
        .InformationalVersion.Split('+')[0];
    public string? MaintenanceRoot { get; } = FindMaintenanceRoot();
    public bool HasPayload => MaintenanceRoot is null && SetupPayload.Available;
    public bool CanRemove => MaintenanceRoot is not null && File.Exists(AppExecutable(MaintenanceRoot));
    public long Remaining(SetupPlan plan) => plan.Missing.Sum(Downloads.Remaining);

    public SetupPlan Plan(bool includeAi)
    {
        var existing = DetectPlayer();
        var ownPlayer = existing is null || string.Equals(existing, ManagedPlayer, StringComparison.OrdinalIgnoreCase);
        var shell = DetectShell();
        var missing = new List<Asset>();
        if (existing is null)
            missing.Add(SetupCatalog.Player);
        if (shell is null)
            missing.Add(SetupCatalog.PowerShell);
        if (!Present("yt-dlp", "yt-dlp.exe") && !File.Exists(Path.Combine(ManagedSetup.Data, "Dependencies", "yt-dlp.exe")) &&
            FindOnPath("yt-dlp.exe", existing) is null)
            missing.Add(SetupCatalog.YtDlp);
        if (!Present("ffmpeg", "bin/ffmpeg.exe") || !Present("ffmpeg", "bin/ffprobe.exe"))
        {
            var ffmpeg = FindOnPath("ffmpeg.exe", existing);
            if (ffmpeg is null || !File.Exists(Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe")))
                missing.Add(SetupCatalog.FFmpeg);
        }
        if (!Present("deno", "deno.exe") && !CompatibleRuntime(existing))
            missing.Add(SetupCatalog.Deno);
        if (includeAi && ownPlayer)
        {
            if (!File.Exists(Path.Combine(ManagedPlayer, SetupCatalog.SpanFile)))
                missing.Add(SetupCatalog.Span);
            if (!File.Exists(Path.Combine(ManagedPlayer, SetupCatalog.RifeFile)))
                missing.Add(SetupCatalog.Rife);
        }
        if (missing.Any(asset => asset == SetupCatalog.Player || asset == SetupCatalog.FFmpeg || asset == SetupCatalog.Rife))
            missing.Insert(0, SetupCatalog.Extractor);
        return new(existing, ownPlayer, shell, missing);
    }

    public async Task<SetupResult> InstallAsync(string target, bool includeAi, IProgress<SetupProgress> progress,
        CancellationToken ct)
    {
        target = SetupFiles.EnsureLocal(MaintenanceRoot ?? target);
        var executable = AppExecutable(target);
        var oldDll = Path.ChangeExtension(executable, ".dll");
        if (!HasPayload && (MaintenanceRoot is null || !File.Exists(executable)))
            throw new SetupFailure("Download and run the complete graphical installer.", "Скачайте и запустите полный графический установщик.");
        if (HasPayload && File.Exists(oldDll) &&
            System.Version.TryParse(FileVersionInfo.GetVersionInfo(oldDll).ProductVersion?.Split('+', '-')[0], out var installed) &&
            installed > System.Version.Parse(Version.Split('-')[0]))
            throw new SetupFailure("A newer version is already installed.", "Уже установлена более новая версия.");
        if (Process.GetProcessesByName("UltimateAIPlayer").Any(p => IsRunningAt(p, executable)))
            throw new SetupFailure("Close Ultimate AI Player before installing or repairing it.",
                "Закройте Ultimate AI Player перед установкой или восстановлением.");

        SetupFiles.EnsureLocal(ManagedSetup.Tools);
        Directory.CreateDirectory(ManagedSetup.Tools);
        using var mutex = new FileStream(SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, "setup.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var existingPreferences = new[] { "state.json", "convenience.json", ManagedSetup.DefaultsFile }
            .Any(name => File.Exists(Path.Combine(ManagedSetup.Data, name)));
        var isFirstInstallation = !existingPreferences && !File.Exists(executable) &&
            !Directory.Exists(Path.Combine(target, "transactions")) &&
            !File.Exists(Path.Combine(target, "welcome.seen"));
        var plan = Plan(includeAi);
        long downloadBytes = Remaining(plan);
        CheckSpace(target, downloadBytes, plan.Missing.Count > 0);

        var stage = Path.Combine(ManagedSetup.Tools, ".stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string? packageRoot = null;
            if (HasPayload)
            {
                progress.Report(new("verify"));
                packageRoot = await SetupPayload.ExtractAsync(Path.Combine(stage, "payload"), Version, ct);
            }

            string? extractor = null;
            foreach (var asset in plan.Missing)
            {
                ct.ThrowIfCancellationRequested();
                var reported = Stopwatch.StartNew();
                progress.Report(new("download", asset.Label, 0, asset.Bytes));
                var file = await Downloads.FetchAsync(asset, bytes =>
                {
                    if (bytes == asset.Bytes || reported.ElapsedMilliseconds >= 75)
                    {
                        progress.Report(new("download", asset.Label, bytes, asset.Bytes));
                        reported.Restart();
                    }
                }, ct);
                progress.Report(new("extract", asset.Label));
                if (asset == SetupCatalog.Extractor)
                    extractor = file;
                else
                    await InstallAssetAsync(asset, file, extractor, stage, ct);
            }

            var player = plan.Player ?? ManagedPlayer;
            if (!SetupFiles.ValidPlayer(player))
                throw new SetupFailure("The installed mpv-AnimeJaNai 3.13.0 files could not be verified.", "Не удалось проверить установленный mpv-AnimeJaNai 3.13.0.");
            var shell = plan.PowerShell ?? ManagedSetup.Tool("powershell", "pwsh.exe");
            MountInstallScripts(stage);
            ct.ThrowIfCancellationRequested();
            progress.Report(new("commit"));
            var maintenanceReady = true;
            if (packageRoot is not null)
            {
                using var transactionBudget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var (setupCopy, pending, replace) = await StageMaintenanceCopyAsync(target, transactionBudget.Token);
                try
                {
                    await RunInstallerAsync(shell, stage, target, packageRoot, "Install-Launcher.ps1", transactionBudget.Token);
                    try
                    {
                        if (pending is not null)
                            File.Move(pending, SetupFiles.EnsureLocal(setupCopy), overwrite: replace);
                        ShellShortcuts.Update(executable, setupCopy, remove: false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        maintenanceReady = false;
                    }
                }
                finally
                {
                    if (pending is not null)
                        File.Delete(pending);
                }
            }

            bool? fast = null;
            double? fps = null;
            if (!existingPreferences && !File.Exists(Path.Combine(ManagedSetup.Data, "state.json")) && plan.ManagedPlayer)
            {
                var mode = PlaybackMode.Original;
                // Write a safe default before the optional hardware assessment.
                WriteDefaults(player, mode);
                if (includeAi && !ct.IsCancellationRequested)
                {
                    progress.Report(new("benchmark"));
                    (fast, fps) = await Hardware.BenchmarkAsync(player, shell, target, stage, ct);
                    if (fast == true && !File.Exists(Path.Combine(ManagedSetup.Data, "state.json")))
                        WriteDefaults(player, PlaybackMode.Auto);
                }
            }
            else if (!existingPreferences && !File.Exists(Path.Combine(ManagedSetup.Data, "state.json")))
                WriteDefaults(player, PlaybackMode.Auto);

            if (isFirstInstallation && packageRoot is not null)
            {
                try { MarkWelcomePending(target); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

            return new(executable, fast, fps, maintenanceReady);
        }
        finally
        {
            SetupFiles.DeleteTemporary(stage);
        }
    }

    public async Task UninstallAsync()
    {
        var target = SetupFiles.EnsureLocal(MaintenanceRoot ??
            throw new SetupFailure("Open Ultimate AI Player Setup from the Start menu.", "Откройте Ultimate AI Player Setup из меню «Пуск»."));
        var executable = AppExecutable(target);
        if (Process.GetProcessesByName("UltimateAIPlayer").Any(p => IsRunningAt(p, executable)))
            throw new SetupFailure("Close the player before uninstalling.", "Закройте приложение перед удалением.");
        var shell = DetectShell() ??
            throw new SetupFailure("Restore PowerShell with Setup before uninstalling.", "Восстановите PowerShell в установщике перед удалением.");
        SetupFiles.EnsureLocal(ManagedSetup.Tools);
        Directory.CreateDirectory(ManagedSetup.Tools);
        using var mutex = new FileStream(SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, "setup.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var stage = Path.Combine(ManagedSetup.Tools, ".stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            MountInstallScripts(stage);
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await RunInstallerAsync(shell, stage, target, null, "Uninstall-Launcher.ps1", budget.Token);
            ShellShortcuts.Update(executable, Path.Combine(target, InstalledSetupName), remove: true);
        }
        finally { SetupFiles.DeleteTemporary(stage); }
    }

    private static string AppExecutable(string root) => Path.Combine(root, "app", "UltimateAIPlayer.exe");

    private static string? FindMaintenanceRoot()
    {
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), InstalledSetupName, StringComparison.OrdinalIgnoreCase))
            return null;
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return Directory.Exists(Path.Combine(directory, "transactions")) ? directory : null;
    }

    private static async Task<(string Destination, string? Pending, bool Replace)> StageMaintenanceCopyAsync(string root, CancellationToken ct)
    {
        var setup = SetupFiles.EnsureLocal(Path.Combine(root, InstalledSetupName));
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("The installer path is unavailable.");
        if (string.Equals(source, setup, StringComparison.OrdinalIgnoreCase))
            return (setup, null, false);
        var replace = File.Exists(setup);
        if (replace)
        {
            var current = FileVersionInfo.GetVersionInfo(setup);
            var product = FileVersionInfo.GetVersionInfo(source);
            if (string.IsNullOrEmpty(current.ProductName) || current.ProductName != product.ProductName)
                throw new SetupFailure("A different file occupies the application's maintenance path.",
                    "Место для средства обслуживания занято другим файлом.");
            await using var installed = File.OpenRead(setup);
            await using var running = File.OpenRead(source);
            if (installed.Length == running.Length &&
                (await SHA256.HashDataAsync(installed, ct)).SequenceEqual(await SHA256.HashDataAsync(running, ct)))
                return (setup, null, false);
        }
        Directory.CreateDirectory(root);
        var pending = Path.Combine(root, "setup-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, pending);
            return (setup, pending, replace);
        }
        catch
        {
            File.Delete(pending);
            throw;
        }
    }

    private static void MarkWelcomePending(string root)
    {
        var path = SetupFiles.EnsureLocal(Path.Combine(root, "welcome.pending"));
        if (!File.Exists(path))
            File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
    }

    public static long Free(string path) => new DriveInfo(Path.GetPathRoot(SetupFiles.EnsureLocal(path))!).AvailableFreeSpace;

    private static void CheckSpace(string target, long download, bool installTools)
    {
        const long AppReserve = 700L * 1024 * 1024;
        const long WorkReserve = 600L * 1024 * 1024;
        const long ToolsReserve = 2100L * 1024 * 1024;
        var need = WorkReserve + (installTools ? download + ToolsReserve : 0);
        var sameDrive = string.Equals(Path.GetPathRoot(target), Path.GetPathRoot(ManagedSetup.Tools), StringComparison.OrdinalIgnoreCase);
        if (Free(ManagedSetup.Tools) < need + (sameDrive ? AppReserve : 0) ||
            !sameDrive && Free(target) < AppReserve)
            throw new SetupFailure("There is not enough disk space for setup and temporary files.",
                "Недостаточно места для установки и временных файлов.");
    }

    private static async Task InstallAssetAsync(Asset asset, string file, string? extractor, string stage, CancellationToken ct)
    {
        if (asset == SetupCatalog.Span)
        {
            AddModel(file, SetupCatalog.SpanFile);
            return;
        }
        var expanded = Path.Combine(stage, asset.Id);
        Directory.CreateDirectory(expanded);
        if (asset == SetupCatalog.YtDlp)
            File.Copy(file, Path.Combine(expanded, asset.FileName));
        else if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ZipFile.ExtractToDirectory(file, expanded);
        else
        {
            var extraction = await SetupFiles.RunAsync(extractor!, expanded, ["x", file, "-y", "-bso0", "-bsp0"], ct);
            if (extraction.ExitCode != 0)
                throw new SetupFailure("The verified archive could not be extracted.", "Не удалось распаковать проверенный архив.");
        }
        _ = SetupFiles.Tree(expanded).Count();

        if (asset == SetupCatalog.Rife)
        {
            var model = Path.Combine(expanded, SetupCatalog.RifeFile);
            if (!await Downloads.MatchesAsync(model, SetupCatalog.RifeHash, ct))
                throw new SetupFailure("The RIFE model failed its SHA-256 check.", "Контрольная сумма SHA-256 модели RIFE не совпала.");
            AddModel(model, SetupCatalog.RifeFile);
            return;
        }

        var source = asset == SetupCatalog.Player ? Path.Combine(expanded, "mpv-upscale-2x_animejanai-v3.13.0") :
            asset == SetupCatalog.FFmpeg ? Path.Combine(expanded, "ffmpeg-8.1-essentials_build") : expanded;
        var required = asset == SetupCatalog.Player ? "mpv.exe" : asset == SetupCatalog.FFmpeg ? "bin/ffmpeg.exe" :
            asset == SetupCatalog.PowerShell ? "pwsh.exe" : asset == SetupCatalog.Deno ? "deno.exe" : "yt-dlp.exe";
        if (!File.Exists(Path.Combine(source, required)) || asset == SetupCatalog.Player && !SetupFiles.ValidPlayer(source) ||
            asset == SetupCatalog.FFmpeg && !File.Exists(Path.Combine(source, "bin", "ffprobe.exe")))
            throw new SetupFailure("The archive does not contain the expected component.", "В архиве отсутствует ожидаемый компонент.");

        ct.ThrowIfCancellationRequested();
        var destination = SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, asset.Id));
        if (Directory.Exists(destination) && asset == SetupCatalog.Player)
        {
            // Restore missing files in our portable directory without replacing configuration, models or user changes.
            foreach (var item in SetupFiles.Tree(source))
            {
                ct.ThrowIfCancellationRequested();
                var saved = SetupFiles.EnsureLocal(Path.Combine(destination, Path.GetRelativePath(source, item.FullName)));
                if (item is DirectoryInfo) Directory.CreateDirectory(saved);
                else if (!File.Exists(saved)) File.Copy(item.FullName, saved);
            }
            return;
        }
        if (!Directory.Exists(destination))
        {
            Directory.Move(source, destination);
            return;
        }
        // Only managed tools can reach this path. Move an incomplete copy aside before replacing it.
        var backup = destination + ".previous-" + Guid.NewGuid().ToString("N");
        Directory.Move(destination, backup);
        try { Directory.Move(source, destination); }
        catch { Directory.Move(backup, destination); throw; }
    }

    private static void AddModel(string file, string relative)
    {
        var target = SetupFiles.EnsureLocal(Path.Combine(ManagedPlayer, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!File.Exists(target))
        {
            var pending = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(file, pending);
                File.Move(pending, target, overwrite: false);
            }
            finally { File.Delete(pending); }
        }
    }

    private static void MountInstallScripts(string stage)
    {
        var module = Path.Combine(stage, "launcher", "Installer");
        Directory.CreateDirectory(module);
        foreach (var name in new[] { "Install-Launcher.ps1", "Rollback-Launcher.ps1", "Uninstall-Launcher.ps1", "Launcher.Install.psm1" })
        {
            var path = name.EndsWith(".psm1", StringComparison.Ordinal) ? Path.Combine(module, name) : Path.Combine(stage, name);
            using var source = typeof(Deployment).Assembly.GetManifestResourceStream(name)!;
            using var file = File.Open(path, FileMode.CreateNew);
            source.CopyTo(file);
        }
    }

    private static async Task RunInstallerAsync(string shell, string stage, string target, string? package, string script, CancellationToken ct)
    {
        var arguments = new List<string> { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(stage, script), "-InstallRoot", target, "-Apply" };
        if (package is not null)
            arguments.AddRange(["-PackageRoot", package]);
        var result = await SetupFiles.RunAsync(shell, stage, arguments, ct);
        if (script == "Install-Launcher.ps1" && result.ExitCode != 0 &&
            result.Error.Contains("Предыдущая операция прервана.", StringComparison.Ordinal))
        {
            // The existing rollback validates an interrupted transaction before changing its files.
            await RunInstallerAsync(shell, stage, target, null, "Rollback-Launcher.ps1", ct);
            result = await SetupFiles.RunAsync(shell, stage, arguments, ct);
        }
        if (result.ExitCode != 0)
        {
            var failed = new SetupFailure("Windows stopped the installation transaction. Check permissions, the disk and any changes to installed files.",
                "Операция установки остановлена. Проверьте права доступа, свободное место и изменения файлов установленной программы.");
            failed.Data["detail"] = result.Error.Contains("UAI-INSTALL-ZONE", StringComparison.Ordinal)
                ? "UAI-INSTALL-ZONE"
                : $"PowerShell exit code {result.ExitCode}";
            throw failed;
        }
    }

    private static void WriteDefaults(string player, PlaybackMode mode)
    {
        var path = SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Data, ManagedSetup.DefaultsFile));
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(new PlayerSettings(player, mode)));
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    private static bool IsRunningAt(Process process, string executable)
    {
        using (process)
        {
            try { return string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
    }

    private static bool Present(string folder, string file) => File.Exists(ManagedSetup.Tool(folder, file));

    private static string? DetectPlayer()
    {
        string? saved = null;
        var state = new FileInfo(Path.Combine(ManagedSetup.Data, "state.json"));
        try
        {
            if (state.Exists && state.Length <= 4 * 1024 * 1024 && !state.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(state.FullName));
                if (document.RootElement.TryGetProperty("Settings", out var settings) &&
                    settings.TryGetProperty("PlayerRoot", out var root))
                    saved = root.GetString();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var onPath = FindOnPath("mpv.exe", null);
        return new[] { saved, ManagedSetup.InitialSettings(ManagedSetup.Data).PlayerRoot,
            Path.Combine(local, "Programs", "mpv-AnimeJaNai"), Path.Combine(local, "mpv-AnimeJaNai"),
            ManagedPlayer, onPath is null ? null : Path.GetDirectoryName(onPath) }.FirstOrDefault(SetupFiles.ValidPlayer);
    }

    private static string? DetectShell()
    {
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");
        return Search("pwsh.exe", [standard, Path.Combine(ManagedSetup.Tools, "powershell")])
            .FirstOrDefault(file =>
            {
                var info = FileVersionInfo.GetVersionInfo(file);
                return info.ProductMajorPart > 7 || info.ProductMajorPart == 7 && info.ProductMinorPart >= 4;
            });
    }

    private static bool CompatibleRuntime(string? player)
    {
        foreach (var (executable, required) in new[] { ("deno.exe", new Version(2, 3)), ("node.exe", new Version(22, 0)) })
        {
            var path = FindOnPath(executable, player);
            if (path is null)
                continue;
            var info = FileVersionInfo.GetVersionInfo(path);
            if (new Version(info.ProductMajorPart, info.ProductMinorPart) >= required)
                return true;
        }
        return false;
    }

    private static string? FindOnPath(string name, string? player) => Search(name, player is null ? [] : [player]).FirstOrDefault();

    private static IEnumerable<string> Search(string name, IEnumerable<string> first)
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return first.Concat(path).Where(folder => Path.IsPathFullyQualified(folder) && !folder.StartsWith(@"\\", StringComparison.Ordinal))
            .Select(folder => Path.Combine(folder, name)).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public void Dispose() => client.Dispose();
}
