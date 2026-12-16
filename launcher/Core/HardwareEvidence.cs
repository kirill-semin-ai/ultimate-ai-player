using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UltimateAiPlayer.Core;

// The cache contains numeric, local benchmark results. Its only consumer is a
// recommendation displayed to the user. It never authorizes code or changes a profile.
public static class HardwareEvidence
{
    private const string FileName = "cinema-calibration.json";
    private sealed record Entry(string Fingerprint, DateTimeOffset Time, CalibrationStatus Status, double? Fps);

    public static bool SafePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && (new DriveInfo(root).DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown ||
            path.AsSpan(root.Length).Contains(':')))
            return false;
        for (var name = Path.GetFullPath(path); name is not null; name = Path.GetDirectoryName(name))
        {
            try { if (File.GetAttributes(name).HasFlag(FileAttributes.ReparsePoint)) return false; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    public static string? Fingerprint(string player, HardwareInfo hardware)
    {
        if (!hardware.Nvidia || hardware.Gpu.Contains(" / ", StringComparison.Ordinal) ||
            !Version.TryParse(hardware.Gpu.Split(',')[^1].Trim(), out _))
            return null;
        try
        {
            var identity = new StringBuilder().AppendLine(typeof(HardwareProbe).Assembly.ManifestModule.ModuleVersionId.ToString())
                .AppendLine(Environment.OSVersion.VersionString).AppendLine(hardware.Gpu).AppendLine(hardware.Cpu)
                .AppendLine(hardware.Cuda.ToString()).AppendLine(hardware.Memory).AppendLine(Path.GetFullPath(player));
            foreach (var file in new[] { "mpv.exe", "animejanai/inference/aji_cuda.dll",
                "animejanai/onnx/2xLiveActionV1_SPAN_490000.onnx", "animejanai/rife/rife_v4.26_heavy.onnx",
                "animejanai/animejanai.conf" })
            {
                var item = new FileInfo(Path.Combine(player, file));
                if (!SafePath(item.FullName) || !item.Exists) return null;
                identity.Append(item.Length).Append('/').AppendLine(item.LastWriteTimeUtc.Ticks.ToString());
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public static CinemaCalibration? Read(string directory, string? fingerprint, DateTimeOffset now)
    {
        if (fingerprint is null) return null;
        try
        {
            var file = new FileInfo(Path.Combine(directory, FileName));
            if (!SafePath(file.FullName) || !file.Exists || file.Length is < 1 or > 1024) return null;
            using var stream = file.OpenRead();
            if (stream.Length is < 1 or > 1024) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var data = JsonSerializer.Deserialize<Entry>(bytes);
            if (data is null || data.Fingerprint != fingerprint || data.Time > now) return null;
            var result = new CinemaCalibration(data.Status, data.Fps);
            if (result.NativeVerified && now - data.Time <= TimeSpan.FromDays(7)) return result;
            if (data.Status == CalibrationStatus.NativeUnconfirmed && data.Fps is null &&
                now - data.Time <= TimeSpan.FromMinutes(15)) return result;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    public static void Store(string directory, string? fingerprint, CinemaCalibration value, DateTimeOffset now)
    {
        if (fingerprint is null || (!value.NativeVerified && value.Status != CalibrationStatus.NativeUnconfirmed)) return;
        var file = Path.Combine(directory, FileName);
        var temporary = Path.Combine(directory, $".cinema-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!SafePath(file)) return;
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, new Entry(fingerprint, now, value.Status, value.InputFps));
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        finally
        {
            try { if (SafePath(temporary)) File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }
}
