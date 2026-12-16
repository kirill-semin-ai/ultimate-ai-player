using System.IO;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Setup;

internal static class Hardware
{
    public static Task<HardwareInfo> DetectAsync(CancellationToken ct, nint window) =>
        HardwareProbe.DetectAsync(ct, PhysicalDisplay.ForWindow(window));

    public static async Task<(bool? Passed, double? Fps)> BenchmarkAsync(string player, string powerShell, string target,
        string stage, CancellationToken ct)
    {
        var ffmpeg = ManagedSetup.Tool("ffmpeg", "bin/ffmpeg.exe");
        if (!File.Exists(ffmpeg))
            return (null, null);
        // The application transaction has already committed; cancelling its optional
        // calibration leaves the installation ready and its first-run marker intact.
        try
        {
            var facts = await HardwareProbe.DetectAsync(ct);
            var key = HardwareEvidence.Fingerprint(player, facts);
            var result = await HardwareProbe.MeasureAsync(player, powerShell, ffmpeg, Path.Combine(target, "app"), stage, ct);
            HardwareEvidence.Store(ManagedSetup.Data, key, result, DateTimeOffset.UtcNow);
            return (result.Status == CalibrationStatus.Unavailable ? null : result.Headroom, result.InputFps);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, null); }
    }
}
