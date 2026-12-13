using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using UltimateAiPlayer.Updates;

const string Executable = "UltimateAIPlayer.exe";
if (!OperatingSystem.IsWindows() || args is not [var action, var root, var parentText] ||
    action is not ("install" or "rollback") || !int.TryParse(parentText, out var parentId) || parentId < 1)
    return 2;

var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
var workRoot = Path.GetDirectoryName(directory);
if (workRoot is null || !workRoot.Equals(WorkPaths.Root, StringComparison.OrdinalIgnoreCase) ||
    !Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
    return 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
var ct = timeout.Token;
var app = Path.Combine(root, "app", Executable);
var launcherClosed = false;
var startupAttempted = false;
var trustedDirectory = false;
try
{
    WorkPaths.ValidateLocalPath(directory);
    WorkPaths.ValidateLocalPath(root);
    trustedDirectory = true;
    using var workerLock = new FileStream(Path.Combine(workRoot, "update.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    if (!await WaitForLauncherAsync(parentId, app, ct))
        throw new UpdateException("Лаунчер не завершился. Установка отменена.");
    launcherClosed = true;

    var powerShell = FindPowerShell() ??
        throw new UpdateException("Для установки нужен доступный PowerShell 7.4 или новее.");
    var scripts = Path.Combine(directory, "installer");
    WriteInstaller(scripts);
    if (action == "rollback")
    {
        if (!await RunInstallerAsync(powerShell, scripts, "Rollback-Launcher.ps1", root, null, ct))
            throw new UpdateException("Откат остановился. Проверьте состояние установки и резервной копии.");
        startupAttempted = true;
        WriteStatus("Проверяется запуск предыдущей версии.");
        var restored = !File.Exists(app) || await CheckStartupAsync(app, ct);
        WriteStatus(restored ? "Предыдущая версия восстановлена." : "Откат выполнен. Запустите лаунчер вручную.");
        return restored ? 0 : 1;
    }

    var (proof, package) = await VerifiedPackage.ExtractAsync(directory, ReleaseFormat.PublicKey, ct);
    var current = FileVersionInfo.GetVersionInfo(Path.Combine(root, "app", "UltimateAIPlayer.dll"))
        .ProductVersion?.Split('+', 2)[0];
    if (current is null || !ReleaseFormat.IsNewer(proof.Version, current))
        throw new UpdateException("Установлена такая же или более новая версия.");

    if (!await RunInstallerAsync(powerShell, scripts, "Install-Launcher.ps1", root, package, ct))
        throw new UpdateException("Установщик остановил обновление. Доступен штатный откат.");
    startupAttempted = true;
    WriteStatus("Проверяется запуск версии " + proof.Version + ".");
    if (await CheckStartupAsync(app, CancellationToken.None))
    {
        WriteStatus("Версия " + proof.Version + " установлена и запущена.");
        return 0;
    }

    // A failed launch after our verified installation requires compensation.
    using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    if (await RunInstallerAsync(powerShell, scripts, "Rollback-Launcher.ps1", root, null, recovery.Token))
    {
        WriteStatus("Новая версия не запустилась. Предыдущая сборка восстановлена.");
        if (File.Exists(app))
            await CheckStartupAsync(app, recovery.Token);
        return 1;
    }

    throw new UpdateException("Новая версия не запустилась. Выполните штатный откат из установочного пакета.");
}
catch (UpdateException error)
{
    WriteStatus(error.Message);
    if (launcherClosed && !startupAttempted && File.Exists(app))
        await CheckStartupAsync(app, CancellationToken.None);
    return 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or
                              System.ComponentModel.Win32Exception or BadImageFormatException or
                              System.Text.Json.JsonException or InvalidDataException)
{
    WriteStatus("Операция обновления прервана. Доступная резервная копия сохраняется.");
    if (launcherClosed && !startupAttempted && File.Exists(app))
        await CheckStartupAsync(app, CancellationToken.None);
    return 1;
}
finally
{
    if (trustedDirectory)
    {
        try
        {
            foreach (var extracted in Directory.EnumerateDirectories(directory, "validated-*"))
                WorkPaths.TryDelete(extracted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        WorkPaths.TryDelete(Path.Combine(directory, "installer"));
        foreach (var name in new[] { "package.zip", "release.json" })
        {
            try { File.Delete(Path.Combine(directory, name)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

static async Task<bool> WaitForLauncherAsync(int id, string app, CancellationToken ct)
{
    try
    {
        using var process = Process.GetProcessById(id);
        if (!process.MainModule!.FileName.Equals(app, StringComparison.OrdinalIgnoreCase))
            return false;
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        return true;
    }
    catch (ArgumentException) { return true; }
    catch (InvalidOperationException) { return true; }
    catch (TimeoutException) { return false; }
}

static async Task<bool> CheckStartupAsync(string app, CancellationToken ct)
{
    using var process = new Process { StartInfo = new ProcessStartInfo(app)
    {
        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app)!
    } };
    var keep = false;
    try
    {
        if (!process.Start())
            return false;
        var timer = Stopwatch.StartNew();
        while (!process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(25))
        {
            process.Refresh();
            var window = process.MainWindowHandle;
            var className = new StringBuilder(256);
            if (window != IntPtr.Zero && Windows.GetClassNameW(window, className, className.Capacity) > 0 &&
                className.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal) && process.Responding)
            {
                await Task.Delay(350, ct);
                keep = !process.HasExited;
                return keep;
            }
            await Task.Delay(150, ct);
        }
        return false;
    }
    catch (System.ComponentModel.Win32Exception) { return false; }
    finally
    {
        if (!keep)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        }
    }
}

static string? FindPowerShell()
{
    var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");
    var portable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UltimateAIPlayer", "SetupTools", "powershell");
    var search = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
    return search.Prepend(portable).Prepend(standard).Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, "pwsh.exe"))
        .FirstOrDefault(file => !file.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(file));
}

static void WriteInstaller(string folder)
{
    var module = Path.Combine(folder, "launcher", "Installer");
    Directory.CreateDirectory(module);
    var browser = Path.Combine(folder, "browser");
    Directory.CreateDirectory(browser);
    foreach (var name in new[] { "Install-Launcher.ps1", "Rollback-Launcher.ps1", "Launcher.Install.psm1", "Register-BrowserHost.ps1" })
    {
        var target = name switch
        {
            "Launcher.Install.psm1" => module,
            "Register-BrowserHost.ps1" => browser,
            _ => folder
        };
        var path = Path.Combine(target, name);
        using var source = typeof(Program).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException();
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(file);
    }
}

static async Task<bool> RunInstallerAsync(string powerShell, string folder, string script, string installation,
    string? package, CancellationToken ct)
{
    var info = new ProcessStartInfo(powerShell) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder };
    foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                 Path.Combine(folder, script), "-InstallRoot", installation, "-Apply" })
        info.ArgumentList.Add(arg);
    if (package is not null)
    {
        info.ArgumentList.Add("-PackageRoot");
        info.ArgumentList.Add(package);
    }
    using var command = Process.Start(info) ?? throw new UpdateException("Не удалось запустить установщик.");
    try
    {
        await command.WaitForExitAsync(ct);
        return command.ExitCode == 0;
    }
    finally
    {
        // Let the transaction module handle normal failures. If the worker is interrupted,
        // its journal remains available to the next rollback.
        if (!command.HasExited)
            command.Kill(entireProcessTree: true);
    }
}

static void WriteStatus(string text)
{
    try
    {
        WorkPaths.ValidateLocalPath(WorkPaths.Root);
        var pending = Path.Combine(WorkPaths.Root, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(pending, text);
        File.Move(pending, Path.Combine(WorkPaths.Root, "status.txt"), overwrite: true);
    }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
    catch (UpdateException) { }
}

static class Windows
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int GetClassNameW(IntPtr window, StringBuilder name, int maximum);
}
