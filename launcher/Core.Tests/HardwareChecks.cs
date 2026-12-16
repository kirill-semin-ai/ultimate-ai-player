using UltimateAiPlayer.Core;

internal static class HardwareChecks
{
    public static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        var data = Directory.CreateTempSubdirectory("uai-hardware-");
        try
        {
            var gpu = new HardwareInfo("test CPU", "16 GiB", "Test GPU, 8192 MiB, 600.00", true, "2560×1440", 1);
            foreach (var file in new[] { "mpv.exe", "animejanai/inference/aji_cuda.dll",
                "animejanai/onnx/2xLiveActionV1_SPAN_490000.onnx", "animejanai/rife/rife_v4.26_heavy.onnx", "animejanai/animejanai.conf" })
            {
                var name = Path.Combine(data.FullName, file);
                Directory.CreateDirectory(Path.GetDirectoryName(name)!);
                File.WriteAllBytes(name, [1]);
            }
            var key = HardwareEvidence.Fingerprint(data.FullName, gpu);
            Require(key is { Length: 64 }, "recognized local inputs");
            const string nativeLog = """
                Original Video Resolution: 1920x1080;    Original Video FPS: 24.000
                1. Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: 3840x2160
                   native kernels: fp16
                2. Padded to 3840x2176, applied RIFE v4262 Interpolation 2.000x, cropped back to 3840x2160;    New Video FPS: 48.000
                   native kernels: 5 blocks
                """;
            var measured = HardwareProbe.EvaluateCinemaProbe(nativeLog, TimeSpan.FromSeconds(4));
            Require(measured.InputFps == 30, "numeric input FPS from the complete five-second sample");
            Require(!HardwareProbe.EvaluateCinemaProbe(nativeLog.Replace("native kernels: 5 blocks", "TensorRT"),
                TimeSpan.FromSeconds(1)).NativeVerified, "a nonnative RIFE stage cannot confirm CUDA performance");
            HardwareEvidence.Store(data.FullName, key, measured, now);
            Require(HardwareEvidence.Read(data.FullName, key, now.AddDays(1)) == measured, "survives restart");
            Require(HardwareEvidence.Read(data.FullName, key, now.AddDays(8)) is null, "expired measurement");
            Require(HardwareEvidence.Read(data.FullName, key, now.AddMinutes(-1)) is null, "future timestamp");
            Require(HardwareEvidence.Fingerprint(data.FullName, gpu with { Gpu = "new driver" }) != key, "driver change");
            File.AppendAllText(Path.Combine(data.FullName, "animejanai", "inference", "aji_cuda.dll"), "2");
            Require(HardwareEvidence.Fingerprint(data.FullName, gpu) != key, "backend changed");
            var failed = new CinemaCalibration(CalibrationStatus.NativeUnconfirmed);
            HardwareEvidence.Store(data.FullName, key, failed, now);
            Require(HardwareEvidence.Read(data.FullName, key, now.AddMinutes(3)) == failed && failed.Advice is null,
                "unconfirmed CUDA is never a performance measurement");
            Require(HardwareEvidence.Read(data.FullName, key, now.AddMinutes(16)) is null, "bounded retry for failed CUDA");
            var slow = new CinemaCalibration(CalibrationStatus.Measured, 11);
            Require(slow.NativeVerified && !slow.Headroom && slow.Advice?.Contains("Оригинал") == true,
                "verified slow GPU receives an explicit viewing suggestion");
            Require(measured.Headroom && measured.Advice?.Contains("Кино AI") == true, "verified headroom");
            Require(new CinemaCalibration(CalibrationStatus.Measured, double.NaN).Advice is null, "reject invalid FPS");
            Require(!File.ReadAllText(Path.Combine(data.FullName, "cinema-calibration.json")).Contains(data.FullName), "no path persisted");
            Console.WriteLine("PASS hardware calibration, stale evidence, native failure and explicit mode suggestions.");
        }
        finally { data.Delete(recursive: true); }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Hardware check failed: " + message);
    }
}
