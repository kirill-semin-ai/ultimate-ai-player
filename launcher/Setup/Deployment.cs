using System.Diagnostics;
using System.IO;
using UltimateAiPlayer.Maintenance;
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
        if (!Present("yt-dlp", "yt-dlp.exe") && !VerifiedYtDlpOverride() &&
            FindOnPath("yt-dlp.exe", ownPlayer ? null : existing) is null)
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
        await new ComponentTransaction(ManagedSetup.Tools).RecoverAsync();
        var plan = Plan(includeAi);
        var expected = plan.Missing.Concat(ComponentInventory.Assets.Where(asset =>
            asset == SetupCatalog.Player ? plan.ManagedPlayer :
            asset == SetupCatalog.Span || asset == SetupCatalog.Rife ? plan.ManagedPlayer && includeAi :
            Directory.Exists(Path.Combine(ManagedSetup.Tools, asset.Id)))).ToList();
        if (!await ExternalYtDlp.HasCompatibleCopyAsync(plan.Player ?? ManagedPlayer, plan.ManagedPlayer, ct))
            expected.Add(SetupCatalog.YtDlp);
        plan = plan with { Missing = await ComponentMaintenance.NeededAsync(expected, ct) };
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
                    await ComponentMaintenance.InstallAssetAsync(asset, file, extractor, stage, ct);
            }

            if (plan.ManagedPlayer && includeAi) ComponentMaintenance.RecordAiSelection();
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
        await new ComponentTransaction(ManagedSetup.Tools).RecoverAsync();
        if (string.Equals(Path.GetDirectoryName(shell), Path.Combine(ManagedSetup.Tools, "powershell"), StringComparison.OrdinalIgnoreCase) &&
            !await ComponentMaintenance.IsVerifiedToolsetAsync("powershell", Path.GetDirectoryName(shell)!, CancellationToken.None))
            throw new SetupFailure("Restore PowerShell with Setup before uninstalling.", "Восстановите PowerShell в установщике перед удалением.");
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
            await using var installed = File.OpenRead(setup);
            await using var running = File.OpenRead(source);
            if (installed.Length == running.Length)
            {
                var installedDigest = await SHA256.HashDataAsync(installed, ct);
                var sourceDigest = await SHA256.HashDataAsync(running, ct);
                if (installedDigest.SequenceEqual(sourceDigest))
                    return (setup, null, false);
            }
            var current = FileVersionInfo.GetVersionInfo(setup);
            var product = FileVersionInfo.GetVersionInfo(source);
            if (string.IsNullOrEmpty(current.ProductName) || current.ProductName != product.ProductName)
                throw new SetupFailure("A different file occupies the application's maintenance path.",
                    "Место для средства обслуживания занято другим файлом.");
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
            arguments.AddRange(["-PackageRoot", package, "-RecoverInterrupted"]);
        var result = await SetupFiles.RunAsync(shell, stage, arguments, ct);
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

    private static bool VerifiedYtDlpOverride()
    {
        var file = Path.Combine(ManagedSetup.Data, "Dependencies", "yt-dlp.exe");
        return File.Exists(file) && ManagedExecutable.Available(file);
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
