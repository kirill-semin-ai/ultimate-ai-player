using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Setup;

internal sealed record HardwareInfo(string Cpu, string Memory, string Gpu, bool Nvidia, string Display);

internal static partial class Hardware
{
    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    public static async Task<HardwareInfo> DetectAsync(CancellationToken ct)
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
        await Task.WhenAll(facts, nvidia);
        var lines = (await facts).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var gpu = (await nvidia).Trim();
        var hasNvidia = gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && gpu.Contains("MiB", StringComparison.Ordinal);
        var memory = lines.Length > 1 && long.TryParse(lines[1], out var bytes) ? $"{bytes / 1073741824.0:0.#} GiB" : "?";
        return new(lines.FirstOrDefault() ?? "?", memory,
            hasNvidia ? gpu : lines.Length > 2 ? string.Join(" / ", lines.Skip(2)) : "?",
            hasNvidia, $"{GetSystemMetrics(0)} × {GetSystemMetrics(1)}");
    }

    private static async Task<string> QueryAsync(string? program, string[] args, CancellationToken ct)
    {
        if (program is null || !File.Exists(program)) return "";
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var result = await SetupFiles.RunAsync(program, Path.GetDirectoryName(program)!, args, budget.Token);
            return result.ExitCode == 0 ? result.Output : "";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ""; }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { return ""; }
    }

    public static async Task<(bool? Passed, double? Fps)> BenchmarkAsync(string player, string powerShell, string target,
        string stage, CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(45));
        var token = time.Token;
        var ffmpeg = ManagedSetup.Tool("ffmpeg", "bin/ffmpeg.exe");
        if (!File.Exists(ffmpeg))
            ffmpeg = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, "ffmpeg.exe")).FirstOrDefault(File.Exists) ?? "";
        if (!File.Exists(ffmpeg))
            return (null, null);

        var session = Path.Combine(stage, "calibration");
        Directory.CreateDirectory(session);
        var clip = Path.Combine(session, "sample.mp4");
        var stats = Path.Combine(session, "model.log");
        try
        {
            var media = await SetupFiles.RunAsync(ffmpeg, session, ["-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=5", "-an", "-c:v", "libx264",
                "-threads", "2", "-preset", "ultrafast", "-color_primaries", "bt709", "-color_trc", "bt709",
                "-colorspace", "bt709", clip], token);
            if (media.ExitCode != 0)
                return (null, null);
            var prepare = await SetupFiles.RunAsync(powerShell, session, ["-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                Path.Combine(target, "app", "Session", "Prepare-Cinema.ps1"), "-PlayerRoot", player, "-SessionRoot", session], token);
            if (prepare.ExitCode != 0 || !int.TryParse(prepare.Output.Trim(), out var slot) || slot is < 1 or > 9)
                return (null, null);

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
            var test = await SetupFiles.RunAsync(Path.Combine(player, "mpv.exe"), session, ["--no-config", "--no-audio", "--untimed",
                "--vo=null", "--vo-null-accept-hwframes=yes", "--framedrop=no", "--script=" + lua, "--vf=" + filter, "--", clip], token);
            if (test.ExitCode != 0 || !test.Output.Contains("UAI_AI_SAMPLE_EOF", StringComparison.Ordinal) || !File.Exists(stats))
                return (false, null);
            var nativeSteps = NativeKernel().Matches(await File.ReadAllTextAsync(stats, token))
                .Select(match => match.Groups["step"].Value).ToArray();
            if (!nativeSteps.Any(step => step.StartsWith("Applied Model: 2xLiveActionV1_SPAN_490000", StringComparison.Ordinal)) ||
                !nativeSteps.Any(step => step.Contains("applied RIFE v4262 Interpolation", StringComparison.OrdinalIgnoreCase)))
                return (false, null);

            var fps = 120 / watch.Elapsed.TotalSeconds;
            // Input frames per wall second, including process startup. Allow 20% headroom over 24 fps.
            return (fps >= 28.8, fps);
        }
        catch (OperationCanceledException) { return (null, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return (null, null);
        }
    }

    private static string Quote(string path) => "%" + Encoding.UTF8.GetByteCount(path).ToString(CultureInfo.InvariantCulture) + "%" + path;

    [GeneratedRegex(@"(?m)^[ \t]*\d+\.[ \t]+(?<step>[^\r\n]+)\r?\n[ \t]+native kernels:[ \t]+\S")]
    private static partial Regex NativeKernel();
}
