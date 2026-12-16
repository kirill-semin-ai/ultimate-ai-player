using System.Security.Cryptography;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

// Resolution is synchronous in the existing external-tool adapter. Only managed executables need
// a checksum here; system/owner installations retain their normal discovery order and ownership.
public static class ManagedExecutable
{
    public static bool Available(string file)
    {
        try
        {
            var full = Path.GetFullPath(file);
            var dynamic = Path.Combine(ManagedSetup.Data, "Dependencies", "yt-dlp.exe");
            var setup = Path.GetFullPath(ManagedSetup.Tools) + Path.DirectorySeparatorChar;
            var userUpdate = full.Equals(dynamic, StringComparison.OrdinalIgnoreCase);
            if (!userUpdate && !full.StartsWith(setup, StringComparison.OrdinalIgnoreCase)) return true;
            SetupFiles.EnsureLocal(full);
            var info = new FileInfo(full);
            if (!info.Exists) return false;
            if (userUpdate)
            {
                if (info.Length > 100L * 1024 * 1024) return false;
                using var input = File.OpenRead(full);
                var hash = Convert.ToHexStringLower(SHA256.HashData(input));
                return hash == SetupCatalog.YtDlp.Sha256 || File.Exists(Receipt(hash));
            }
            var parts = Path.GetRelativePath(ManagedSetup.Tools, full).Replace('\\', '/').Split('/', 2);
            if (parts.Length != 2 || !ComponentInventory.Files.TryGetValue(parts[0].ToLowerInvariant(), out var files)) return false;
            var entry = files.Find(item => item.Relative.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.PreserveChanges || info.Length != entry.Bytes) return false;
            using var stream = File.OpenRead(full);
            return Convert.ToHexStringLower(SHA256.HashData(stream)) == entry.Hash;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Written only after verifying the official yt-dlp checksum file, before the atomic exe swap.
    // Receipts keyed by digest stay valid for the previous version when the user rolls back.
    public static void RecordVerifiedYtDlp(string officialSha256)
    {
        if (officialSha256.Length != 64 || !officialSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid yt-dlp digest.");
        var path = Receipt(officialSha256.ToLowerInvariant());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var receipt = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private static string Receipt(string hash) => SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Data, "Dependencies",
        "verified-checksums", hash + ".sha256"));
}
