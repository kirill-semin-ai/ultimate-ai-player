using UltimateAiPlayer.Core;
using UltimateAiPlayer.Maintenance;

namespace UltimateAiPlayer.App;

public static class HardwareDiagnostics
{
    private static readonly SemaphoreSlim CalibrationGate = new(1);

    public static async Task<IReadOnlyList<DiagnosticItem>> DiagnoseAsync(string playerRoot, VideoRaster? display,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return [new("Оборудование", "Проверка выполняется в Windows.")];
        var facts = await HardwareProbe.DetectAsync(ct, display).ConfigureAwait(false);
        var results = new List<DiagnosticItem>
        {
            new("Windows", $"{Environment.OSVersion.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}"),
            new("ЦП и ОЗУ", $"{facts.Cpu} · {facts.Memory}"),
            new("Графика и драйвер", facts.Gpu),
            new("Выделенная видеопамять DXGI", facts.DedicatedMemory ?? "Объём не измерен."),
            new("Дисплей, физические пиксели", facts.Display),
            new("Драйвер CUDA", facts.Cuda switch
            {
                > 0 => $"Инициализация прошла. Доступно устройств CUDA: {facts.Cuda}.",
                0 => "Драйвер не обнаружил CUDA-устройств.",
                -1 => "Драйвер NVIDIA сообщил об ошибке инициализации CUDA.",
                _ => "Доступность CUDA не подтверждена."
            })
        };
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(playerRoot));
            if (!HardwareEvidence.SafePath(full))
            {
                results.Add(new("Проба AI", "Для проверки нужна локальная папка плеера."));
                return results;
            }
            var native = Path.Combine(full, "animejanai", "inference", "aji_cuda.dll");
            var nativePresent = HardwareEvidence.SafePath(native) && File.Exists(native);
            results.Add(new("Native CUDA", nativePresent ? "Библиотека установлена." : "Библиотека не найдена. Проверьте компоненты."));
            var directMl = Path.Combine(full, "animejanai", "inference", "aji_dml.dll");
            var dmlRuntime = Path.Combine(full, "animejanai", "inference", "DirectML.dll");
            var hasDmlFiles = HardwareEvidence.SafePath(directMl) && HardwareEvidence.SafePath(dmlRuntime) &&
                File.Exists(directMl) && File.Exists(dmlRuntime);
            results.Add(new("DirectML", hasDmlFiles ? "Библиотеки найдены. Выполнение моделей DirectML не измерялось." : "Библиотеки не обнаружены."));
            if (!nativePresent || (!facts.Nvidia && facts.Cuda is null) || facts.Cuda is <= 0)
            {
                results.Add(new("Проба AI", "Производительность CinemaBalanced не измерена."));
                return results;
            }

            await CalibrationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!string.Equals(full, ManagedSetup.Player, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new("Проба AI", "Для этой пользовательской установки нет актуального замера. Применённый тракт и фактические FPS доступны при воспроизведении."));
                    return results;
                }
                if (!await ComponentMaintenance.IsVerifiedToolsetAsync("span", full, ct).ConfigureAwait(false) ||
                    !await ComponentMaintenance.IsVerifiedToolsetAsync("rife", full, ct).ConfigureAwait(false))
                {
                    results.Add(new("Проба AI", "Для измерения нужны проверенные модели LiveActionV1 SPAN и RIFE 4.26 Heavy. Откройте восстановление компонентов."));
                    return results;
                }
                var shellRoot = Path.Combine(ManagedSetup.Tools, "powershell");
                var ffmpegRoot = Path.Combine(ManagedSetup.Tools, "ffmpeg");
                if (!await ComponentMaintenance.IsVerifiedToolsetAsync("player", full, ct).ConfigureAwait(false) ||
                    !await ComponentMaintenance.IsVerifiedToolsetAsync("ffmpeg", ffmpegRoot, ct).ConfigureAwait(false))
                {
                    results.Add(new("Проба AI", "Для замера требуется проверенная управляемая сборка mpv и FFmpeg. Запустите восстановление компонентов."));
                    return results;
                }
                var key = HardwareEvidence.Fingerprint(full, facts);
                var result = HardwareEvidence.Read(ManagedSetup.Data, key, DateTimeOffset.UtcNow);
                if (result is null)
                {
                    var shell = Path.Combine(shellRoot, "pwsh.exe");
                    if (!await ComponentMaintenance.IsVerifiedToolsetAsync("powershell", shellRoot, ct).ConfigureAwait(false))
                    {
                        // A standard system installation is ACL-protected, outside the user profile.
                        shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                            "PowerShell", "7", "pwsh.exe");
                        if (!HardwareEvidence.SafePath(shell) || !File.Exists(shell))
                        {
                            results.Add(new("Проба AI", "Для подготовки модели требуется установленная среда PowerShell 7.4+. Откройте восстановление компонентов."));
                            return results;
                        }
                    }
                    if (!HardwareEvidence.SafePath(Path.GetTempPath()))
                    {
                        results.Add(new("Проба AI", "Для измерения требуется локальная временная папка Windows."));
                        return results;
                    }
                    var stage = Directory.CreateTempSubdirectory("uai-calibration-");
                    try
                    {
                        result = await HardwareProbe.MeasureAsync(full, shell, Path.Combine(ffmpegRoot, "bin", "ffmpeg.exe"),
                            AppContext.BaseDirectory, stage.FullName, ct).ConfigureAwait(false);
                        HardwareEvidence.Store(ManagedSetup.Data, key, result, DateTimeOffset.UtcNow);
                    }
                    finally
                    {
                        try { stage.Delete(recursive: true); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
                results.Add(new("Проба CinemaBalanced", result.NativeVerified
                    ? $"SPAN и RIFE Heavy на Native CUDA подтверждены. SDR 1920×1080, 24 FPS, полный тракт 4K. Измерено {result.InputFps:F1} исходных кадров/с с учётом запуска."
                    : result.Status == CalibrationStatus.NativeUnconfirmed
                        ? "Проба не подтвердила работу SPAN и RIFE на Native CUDA. Проверьте драйвер и компоненты."
                        : "Замер не завершён. Проверьте модели, драйвер и среду выполнения."));
                if (result.Advice is { } advice)
                    results.Add(new("Рекомендуемый режим", advice));
            }
            finally { CalibrationGate.Release(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            results.Add(new("Проба AI", "Не удалось проверить локальные файлы модели и плеера."));
        }
        return results;
    }
}
