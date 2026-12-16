using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

public static class ExternalYtDlp
{
    public static string[] ProbeArguments() =>
        ["--ignore-config", "--no-plugin-dirs", "--no-cache-dir", "--no-remote-components", "--verbose",
         "--simulate", "--proxy", "http://127.0.0.1:1", "--", "ejs-probe-invalid:"];

    // This is a preference for a verified managed fallback, never authority to execute a file.
    // A changed external installation becomes eligible for normal discovery again.
    public static bool NeedsFallback(string file)
    {
        try
        {
            var receipt = Receipt(file);
            return File.Exists(receipt) && new FileInfo(receipt).Length < 100 && File.ReadAllText(receipt) == Fingerprint(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static async Task<bool> HasCompatibleCopyAsync(string player, bool managedPlayer, CancellationToken ct)
    {
        var userUpdate = Path.Combine(ManagedSetup.Data, "Dependencies", "yt-dlp.exe");
        if (File.Exists(userUpdate) && ManagedExecutable.Available(userUpdate)) return true;
        if (managedPlayer) return false; // Provision the standalone EJS build alongside our player.
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var folders = new[] { player, Path.Combine(player, "portable_config"), Path.Combine(player, "bin") }.Concat(path);
        foreach (var folder in folders.Where(Path.IsPathFullyQualified))
        {
            if (folder.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            var candidate = Path.Combine(folder, "yt-dlp.exe");
            if (!File.Exists(candidate) || !ManagedExecutable.Available(candidate)) continue;
            if (NeedsFallback(candidate)) return false;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var probe = await SetupFiles.RunAsync(candidate, folder, ProbeArguments(), timer.Token);
                if (probe.Error.Contains("yt_dlp_ejs-", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException) { }
            ct.ThrowIfCancellationRequested();
            var receipt = Receipt(candidate);
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            File.WriteAllText(receipt, Fingerprint(candidate));
            return false;
        }
        return false;
    }

    private static string Fingerprint(string file)
    {
        var info = new FileInfo(file);
        return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
    }
    private static string Receipt(string file)
    {
        var normalized = Path.GetFullPath(file).ToUpperInvariant();
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, ".yt-dlp-compatibility", key));
    }
}
