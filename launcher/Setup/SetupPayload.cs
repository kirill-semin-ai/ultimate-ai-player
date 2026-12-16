using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace UltimateAiPlayer.Setup;

internal static class SetupPayload
{
    private const string Resource = "SetupPayload.zip";
    private const long MaximumCompressed = 160L * 1024 * 1024;
    private const long MaximumExtracted = 600L * 1024 * 1024;
    private static readonly Assembly Assembly = typeof(SetupPayload).Assembly;
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"
    };

    public static bool Available { get; } = Assembly.GetManifestResourceInfo(Resource) is not null;

    public static async Task<string> ExtractAsync(string directory, string version, CancellationToken ct)
    {
        using var stream = Assembly.GetManifestResourceStream(Resource) ??
            throw new SetupFailure("Download the complete graphical installer.", "Скачайте полный графический установщик.");
        var expected = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "SetupPayloadSHA256")?.Value;
        if (stream.Length is <= 0 or > MaximumCompressed)
            throw new SetupFailure("The installer ZIP has an unexpected size.", "Размер установочного ZIP отличается от ожидаемого.");

        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new SetupFailure("The installer ZIP is damaged or belongs to a different setup version.",
                "Установочный ZIP повреждён или относится к другой версии установщика.");
        stream.Position = 0;

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count is 0 or > 3500)
            throw new SetupFailure("The embedded package contains an invalid number of files.",
                "Недопустимое число файлов во встроенном пакете.");
        var package = "Ultimate-AI-Player-" + version;
        var extractionRoot = Directory.CreateDirectory(directory).FullName;
        var packageRoot = Path.Combine(extractionRoot, package);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[65536];
        long remaining = MaximumExtracted;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.TrimEnd('/');
            if ((name != package && !name.StartsWith(package + "/", StringComparison.Ordinal)) ||
                name.Length > 360 || !seen.Add(name) || name.Split('/').Any(UnsafeComponent) ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                entry.Length < 0 || entry.Length > remaining)
                throw new SetupFailure("The verified installer contains an invalid file or path.",
                    "Проверенный установщик содержит недопустимый файл или путь.");
            remaining -= entry.Length;
            var destination = Path.Combine(extractionRoot, name.Replace('/', Path.DirectorySeparatorChar));
            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, useAsync: true);
            var bytesLeft = entry.Length;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) != 0)
            {
                if (read > bytesLeft)
                    throw new SetupFailure("An embedded file has an unexpected size.", "Размер файла во встроенном пакете отличается от ожидаемого.");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                bytesLeft -= read;
            }
            if (bytesLeft != 0)
                throw new SetupFailure("An embedded file is incomplete.", "Файл во встроенном пакете неполный.");
        }
        return packageRoot;
    }

    private static bool UnsafeComponent(string part) => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
        part.Any(c => char.IsControl(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') ||
        DeviceNames.Contains(part.Split('.', 2)[0]);
}
