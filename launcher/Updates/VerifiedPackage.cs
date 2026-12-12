using System.IO.Compression;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace UltimateAiPlayer.Updates;

internal static class VerifiedPackage
{
    private const long MaximumExtracted = 600L * 1024 * 1024;
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "CONIN$", "CONOUT$"
    };

    public static async Task<ReleaseProof> VerifyAsync(string directory, string publicKey, CancellationToken ct)
    {
        var proofPath = Path.Combine(directory, "release.json");
        if (new FileInfo(proofPath).Length > ReleaseFormat.MaxProof)
            throw new UpdateException("Описание релиза слишком велико.");
        var proof = ReleaseProof.Verify(await File.ReadAllTextAsync(proofPath, ct), publicKey);
        await using var archive = OpenArchive(directory);
        await VerifyDigestAsync(archive, proof, ct);
        return proof;
    }

    public static async Task<(ReleaseProof Proof, string Package)> ExtractAsync(
        string directory, string publicKey, CancellationToken ct)
    {
        var proofPath = Path.Combine(directory, "release.json");
        if (new FileInfo(proofPath).Length > ReleaseFormat.MaxProof)
            throw new UpdateException("Описание релиза слишком велико.");
        var proof = ReleaseProof.Verify(await File.ReadAllTextAsync(proofPath, ct), publicKey);
        await using var file = OpenArchive(directory);
        await VerifyDigestAsync(file, proof, ct);
        file.Position = 0;
        var extraction = Path.Combine(directory, "validated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extraction);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is 0 or > 3500)
            throw new UpdateException("В архиве недопустимое число файлов.");

        long size = 0;
        var packageName = ReleaseFormat.Name(proof.Version);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var normalized = EntryName(entry.FullName);
            if ((normalized != packageName && !normalized.StartsWith(packageName + "/", StringComparison.Ordinal)) ||
                !seen.Add(normalized) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new UpdateException("Архив содержит неожиданный путь, ссылку или повтор файла.");

            size = checked(size + entry.Length);
            if (size > MaximumExtracted)
                throw new UpdateException("Распакованные файлы превышают допустимый размер.");

            var target = Path.Combine(extraction, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous);
            await CopyBoundedAsync(input, output, entry.Length, null, ct);
        }

        var package = Path.Combine(extraction, packageName);
        await VerifyManifestAsync(package, proof, ct);
        return (proof, package);
    }

    internal static async Task VerifyManifestAsync(string package, ReleaseProof proof, CancellationToken ct)
    {
        var manifestPath = Path.Combine(package, "package-manifest.json");
        if (new FileInfo(manifestPath).Length > 4 * 1024 * 1024)
            throw new UpdateException("Манифест пакета слишком велик.");
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath, ct));
        var app = Path.Combine(package, "app");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in manifest.RootElement.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.String ||
                !expected.TryAdd(item.Name, item.Value.GetString()!) ||
                EntryName(item.Name) != item.Name.TrimEnd('/'))
                throw new UpdateException("Манифест пакета содержит недопустимую запись.");
        }
        foreach (var path in Directory.EnumerateFileSystemEntries(app, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UpdateException("Пакет содержит ссылки на файловую систему.");
            var key = Path.GetRelativePath(app, path).Replace('\\', '/');
            var directory = (attributes & FileAttributes.Directory) != 0;
            var digest = "";
            if (directory)
                key += '/';
            else
            {
                await using var input = File.OpenRead(path);
                digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
            }
            if (!expected.Remove(key, out var claimed) || digest != claimed)
                throw new UpdateException("Файлы пакета не совпадают с его манифестом.");
        }
        if (expected.Count != 0)
            throw new UpdateException("В пакете отсутствуют файлы из манифеста.");

        using var executable = File.OpenRead(Path.Combine(app, "UltimateAIPlayer.exe"));
        using var pe = new PEReader(executable);
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(app, "UltimateAIPlayer.dll"))
            .ProductVersion?.Split('+', 2)[0];
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || version != proof.Version)
            throw new UpdateException("Версия или архитектура программы не совпадает с подписанным релизом.");
    }

    internal static string EntryName(string path)
    {
        var name = path.TrimEnd('/');
        if (name.Length == 0 || name.Length > 360 || name.Contains('\\') ||
            name.Split('/').Any(part => part.Length == 0 || part is "." or ".." ||
                part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|') ||
                DeviceNames.Contains(part.Split('.', 2)[0])))
            throw new UpdateException("Архив содержит небезопасный путь.");
        return name;
    }

    private static FileStream OpenArchive(string directory) => new(Path.Combine(directory, "package.zip"), FileMode.Open,
        FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task VerifyDigestAsync(Stream archive, ReleaseProof proof, CancellationToken ct)
    {
        if (archive.Length is <= 0 or > ReleaseFormat.MaxArchive ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(archive, ct)) != proof.Sha256)
            throw new UpdateException("SHA-256 архива не соответствует подписанному описанию релиза.");
    }

    internal static async Task CopyBoundedAsync(Stream input, Stream output, long maximum, Action<long>? notify,
        CancellationToken ct)
    {
        var buffer = new byte[65536];
        long total = 0;
        for (var length = await input.ReadAsync(buffer, ct); length != 0; length = await input.ReadAsync(buffer, ct))
        {
            total += length;
            if (total > maximum)
                throw new UpdateException("Размер скачиваемого файла превышает установленный предел.");
            await output.WriteAsync(buffer.AsMemory(0, length), ct);
            notify?.Invoke(total);
        }
    }
}
