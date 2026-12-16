using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UltimateAiPlayer.Core;

public sealed record HardwareInfo(string Cpu, string Memory, string Gpu, bool Nvidia, string Display, int? Cuda = null, string? DedicatedMemory = null);
public enum CalibrationStatus { Unavailable, NativeUnconfirmed, Measured }
public sealed record CinemaCalibration(CalibrationStatus Status, double? InputFps = null)
{
    public bool NativeVerified => Status == CalibrationStatus.Measured && InputFps is > 0 and < 100000;
    public bool Headroom => NativeVerified && InputFps >= 28.8;
    public string? Advice => NativeVerified
        ? Headroom ? "Для SDR 1080p24 проба подтвердила запас CinemaBalanced. Можно выбрать «Кино AI»."
                   : "Проба CinemaBalanced не достигла запаса 20% для 24 FPS. Для устойчивого просмотра выберите «Оригинал». Меньший целевой растр AI можно проверить отдельно."
        : null;
}

public static partial class HardwareProbe
{
    public static async Task<HardwareInfo> DetectAsync(CancellationToken ct, VideoRaster? display = null)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var inbox = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        var driverTool = new[] { Path.Combine(system, "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe") }.FirstOrDefault(File.Exists);
        var facts = QueryAsync(inbox,
            ["-NoProfile", "-NonInteractive", "-Command",
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); (Get-CimInstance Win32_Processor | Select-Object -First 1).Name; " +
            "(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory; " +
            "Get-CimInstance Win32_VideoController | ForEach-Object { '{0} · {1}' -f $_.Name, $_.DriverVersion }"], ct);
        var nvidia = QueryAsync(driverTool, ["--query-gpu=name,memory.total,driver_version", "--format=csv,noheader"], ct);
        // A separate, time-limited process isolates a stuck display driver from the launcher.
        var cuda = !File.Exists(Path.Combine(system, "nvcuda.dll")) ? Task.FromResult("") : QueryAsync(inbox,
            ["-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference='Stop'
            Add-Type -TypeDefinition @'
            using System.Runtime.InteropServices;
            public static class UaiCuda {
                [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
                [DllImport("nvcuda.dll")] public static extern int cuInit(uint flags);
                [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
                [DllImport("nvcuda.dll")] public static extern int cuDeviceGetCount(out int count);
            }
            '@
            $rc = [UaiCuda]::cuInit(0)
            if ($rc -eq 100) { '0' } elseif ($rc -ne 0) { '-1' }
            else { $count = 0; if ([UaiCuda]::cuDeviceGetCount([ref]$count) -eq 0) { $count } }
            """], ct);
        var adapterMemory = Task.Run(AdapterMemory.Read, ct);
        await Task.WhenAll((Task)facts, nvidia, cuda, adapterMemory).ConfigureAwait(false);
        var lines = (await facts).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var gpu = string.Join(" / ", (await nvidia).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var hasNvidia = gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && gpu.Contains("MiB", StringComparison.Ordinal);
        var memory = lines.Length > 1 && long.TryParse(lines[1], out var bytes) ? $"{bytes / 1073741824.0:0.#} GiB" : "?";
        return new(lines.FirstOrDefault() ?? "?", memory,
            hasNvidia ? gpu : lines.Length > 2 ? string.Join(" / ", lines.Skip(2)) : "?",
            hasNvidia, display?.ToString() ?? "?", int.TryParse((await cuda).Trim(), out var count) ? count : null, await adapterMemory);
    }

    private static async Task<string> QueryAsync(string? program, string[] args, CancellationToken ct)
    {
        if (program is null || !File.Exists(program)) return "";
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var result = await LocalToolProcess.RunAsync(program, Path.GetDirectoryName(program)!, args, budget.Token);
            return result.ExitCode == 0 ? result.Output : "";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ""; }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { return ""; }
    }

    public static async Task<CinemaCalibration> MeasureAsync(string player, string powerShell, string ffmpeg, string appFolder,
        string stage, CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(45));
        var token = time.Token;
        if (!File.Exists(ffmpeg) || !File.Exists(powerShell))
            return new(CalibrationStatus.Unavailable);
        var session = Path.Combine(stage, "calibration");
        Directory.CreateDirectory(session);
        var clip = Path.Combine(session, "sample.mp4");
        var stats = Path.Combine(session, "model.log");
        try
        {
            var media = await LocalToolProcess.RunAsync(ffmpeg, session, ["-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=5", "-an", "-c:v", "libx264",
                "-threads", "2", "-preset", "ultrafast", "-color_primaries", "bt709", "-color_trc", "bt709",
                "-colorspace", "bt709", clip], token);
            if (media.ExitCode != 0)
                return new(CalibrationStatus.Unavailable);
            var prepare = await LocalToolProcess.RunAsync(powerShell, session, ["-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                Path.Combine(appFolder, "Session", "Prepare-Cinema.ps1"), "-PlayerRoot", player, "-SessionRoot", session], token);
            if (prepare.ExitCode != 0 || !int.TryParse(prepare.Output.Trim(), out var slot) || slot is < 1 or > 9)
                return new(CalibrationStatus.Unavailable);

            var lua = Path.Combine(session, "setup_probe.lua");
            await File.WriteAllTextAsync(lua, """
                local mp = require 'mp'
                local scaled = false
                local interpolated = false
                mp.observe_property("video-out-params/w", "number", function(_, width)
                    if width and width >= 3840 then scaled = true end
                end)
                mp.observe_property("estimated-vf-fps", "number", function(_, fps)
                    if fps and fps >= 46 and fps <= 50 then interpolated = true end
                end)
                mp.register_event("end-file", function(event)
                    if scaled and interpolated and event.reason == "eof" then mp.msg.info("UAI_AI_SAMPLE_EOF") end
                end)
                """, token);
            var anime = Path.Combine(player, "animejanai");
            var filter = "animejanai:lib=" + Quote(Path.Combine(anime, "inference", "aji_cuda.dll")) +
                ":conf=" + Quote(Path.Combine(session, "animejanai.conf")) + ":model-dir=" + Quote(Path.Combine(anime, "onnx")) +
                ":rife-model-dir=" + Quote(Path.Combine(anime, "rife")) + ":stats=" + Quote(stats) +
                ":slot=" + slot.ToString(CultureInfo.InvariantCulture) + ":passthrough=no";
            var watch = Stopwatch.StartNew();
            var test = await LocalToolProcess.RunAsync(Path.Combine(player, "mpv.exe"), session, ["--no-config", "--no-audio", "--untimed",
                "--vo=null", "--vo-null-accept-hwframes=yes", "--hwdec=nvdec", "--load-scripts=no", "--ytdl=no", "--framedrop=no", "--script=" + lua, "--vf=" + filter, "--", clip], token);
            watch.Stop();
            if (test.ExitCode != 0 || !test.Output.Contains("UAI_AI_SAMPLE_EOF", StringComparison.Ordinal) || !File.Exists(stats) || new FileInfo(stats).Length > 65536)
                return new(CalibrationStatus.NativeUnconfirmed);
            return EvaluateCinemaProbe(await File.ReadAllTextAsync(stats, token), watch.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(CalibrationStatus.Unavailable); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new(CalibrationStatus.Unavailable);
        }
    }

    // The generated clip is exactly 120 input frames. Elapsed includes process startup.
    public static CinemaCalibration EvaluateCinemaProbe(string log, TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero || !log.Contains("Original Video Resolution: 1920x1080;", StringComparison.Ordinal))
            return new(CalibrationStatus.NativeUnconfirmed);
        var steps = NativeKernel().Matches(log).Select(match => match.Groups["step"].Value).ToArray();
        if (steps.Length != 2 || !steps[0].Contains("Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: 3840x2160", StringComparison.Ordinal) ||
            !steps[1].Contains("applied RIFE v4262 Interpolation 2.000x", StringComparison.OrdinalIgnoreCase))
            return new(CalibrationStatus.NativeUnconfirmed);
        return new(CalibrationStatus.Measured, 120 / elapsed.TotalSeconds);
    }

    private static string Quote(string path) => "%" + Encoding.UTF8.GetByteCount(path).ToString(CultureInfo.InvariantCulture) + "%" + path;

    [GeneratedRegex(@"(?m)^[ \t]*\d+\.[ \t]+(?<step>[^\r\n]+)\r?\n[ \t]+native kernels:[ \t]+\S")]
    private static partial Regex NativeKernel();
}
