using UltimateAiPlayer.Maintenance;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace UltimateAiPlayer.Setup;

internal static class SetupFiles
{
    public static string EnsureLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new SetupFailure("Choose an absolute path on a local disk.", "Выберите полную папку на локальном диске.", ComponentRepairReason.UnsafePath);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        if (full.AsSpan(root.Length).Contains(':') || new DriveInfo(root).DriveType == DriveType.Network)
            throw new SetupFailure("Network drives and alternate streams are unsupported.", "Сетевые диски и альтернативные потоки не поддерживаются.", ComponentRepairReason.UnsafePath);
        for (var item = new DirectoryInfo(full); item is not null; item = item.Parent)
            if ((item.Exists || item.LinkTarget is not null || File.Exists(item.FullName)) &&
                item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SetupFailure("A symbolic link or junction was found in the selected path.",
                    "В выбранном пути обнаружена ссылка или точка подключения.", ComponentRepairReason.UnsafePath);
        return full;
    }

    public static IEnumerable<FileSystemInfo> Tree(string directory)
    {
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SetupFailure("The archive contains a file link.", "В архиве обнаружена файловая ссылка.", ComponentRepairReason.Archive);
            yield return item;
            if (item is DirectoryInfo folder)
                foreach (var child in Tree(folder.FullName))
                    yield return child;
        }
    }

    public static bool ValidPlayer(string? path)
    {
        if (path is null)
            return false;
        try
        {
            var full = EnsureLocal(path);
            var version = new FileInfo(Path.Combine(full, "version.txt"));
            return version.Exists && version.Length <= 32 && File.ReadAllText(version.FullName).Trim() == "3.13.0" &&
                File.Exists(Path.Combine(full, "portable_config", "mpv.conf")) && File.Exists(Path.Combine(full, "mpv.exe"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static Task<(int ExitCode, string Output, string Error)> RunAsync(string program, string directory,
        IEnumerable<string> arguments, CancellationToken ct) =>
        UltimateAiPlayer.Core.LocalToolProcess.RunAsync(program, directory, arguments, ct);

    public static void DeleteTemporary(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
