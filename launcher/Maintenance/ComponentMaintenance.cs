using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

public sealed record ComponentRepairResult(bool Changed, string Detail);

public static class ComponentMaintenance
{
    public static Task<ComponentRepairResult> RepairAsync(PlayerSettings settings, bool includeAi, IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => RepairCoreAsync(settings, includeAi, progress, ct), ct);

    public static Task<bool> IsVerifiedToolsetAsync(string component, string root, CancellationToken ct) =>
        ComponentInventory.HealthyAsync(component, root, ct);

    public static async Task<bool> IsVerifiedExecutableAsync(string file, CancellationToken ct)
    {
        using var verified = await OpenVerifiedExecutableAsync(file, ct).ConfigureAwait(false);
        return verified is not null;
    }

    public static async Task<FileStream?> OpenVerifiedExecutableAsync(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = SetupFiles.EnsureLocal(file);
        if (!File.Exists(path)) return null;
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        bool verified = false;
        try
        {
            var name = Path.GetFileName(path);
            var size = input.Length;
            var expected = ComponentInventory.Files.Values.SelectMany(files => files)
                .Where(entry => !entry.PreserveChanges && entry.Bytes == size &&
                    Path.GetFileName(entry.Relative).Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Hash).ToHashSet(StringComparer.Ordinal);
            if (expected.Count == 0) return null;
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
            verified = expected.Contains(digest);
            return verified ? input : null;
        }
        finally
        {
            if (!verified) input.Dispose();
        }
    }

    internal static async Task<IReadOnlyList<Asset>> NeededAsync(IEnumerable<Asset> expected, CancellationToken ct)
    {
        var assets = new List<Asset>();
        foreach (var asset in expected.Where(a => a != SetupCatalog.Extractor).Distinct())
        {
            var root = Path.Combine(ManagedSetup.Tools, ComponentInventory.DirectoryName(asset.Id));
            if (!await ComponentInventory.HealthyAsync(asset.Id, root, ct)) assets.Add(asset);
        }
        if (assets.Any(a => a == SetupCatalog.Player || a == SetupCatalog.FFmpeg || a == SetupCatalog.Rife))
            assets.Insert(0, SetupCatalog.Extractor);
        return assets;
    }

    // Called under the same lock by the standalone installer and in-process repair.
    internal static async Task InstallAssetAsync(Asset asset, string file, string? extractor, string stage, CancellationToken ct)
    {
        var expanded = Path.Combine(stage, asset.Id);
        Directory.CreateDirectory(expanded);
        if (asset == SetupCatalog.Span)
        {
            var model = Path.Combine(expanded, SetupCatalog.SpanFile);
            Directory.CreateDirectory(Path.GetDirectoryName(model)!);
            File.Copy(file, model);
        }
        else if (asset == SetupCatalog.YtDlp) File.Copy(file, Path.Combine(expanded, asset.FileName));
        else if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(file);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var target = SetupFiles.EnsureLocal(Path.Combine(expanded, entry.FullName));
                if (!target.StartsWith(expanded + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid component archive path.");
                if (entry.Name.Length == 0) Directory.CreateDirectory(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await using var input = entry.Open();
                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await input.CopyToAsync(output, ct);
                }
            }
        }
        else
        {
            if (extractor is null || !await Downloads.MatchesAsync(extractor, SetupCatalog.Extractor.Sha256, ct))
                throw new SetupFailure("The official archive extractor failed verification.", "Не совпала контрольная сумма распаковщика.", ComponentRepairReason.Integrity);
            var result = await SetupFiles.RunAsync(extractor, expanded, ["x", file, "-y", "-bso0", "-bsp0"], ct);
            if (result.ExitCode != 0)
                throw new SetupFailure("The verified archive could not be extracted.", "Не удалось распаковать проверенный архив.");
        }
        _ = SetupFiles.Tree(expanded).Count();
        var source = asset == SetupCatalog.Player ? Path.Combine(expanded, "mpv-upscale-2x_animejanai-v3.13.0") :
            asset == SetupCatalog.FFmpeg ? Path.Combine(expanded, "ffmpeg-8.1-essentials_build") : expanded;
        await new ComponentTransaction(ManagedSetup.Tools).ApplyAsync(asset, source, ct);
    }

    private static async Task<ComponentRepairResult> RepairCoreAsync(PlayerSettings settings, bool includeAi,
        IProgress<string>? progress, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(SetupFiles.EnsureLocal(ManagedSetup.Tools));
            using var maintenanceLock = new FileStream(SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, "setup.lock")),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            await new ComponentTransaction(ManagedSetup.Tools).RecoverAsync();
            progress?.Report("Проверяем компоненты и контрольные суммы…");
            var managed = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.PlayerRoot)),
                Path.TrimEndingDirectorySeparator(ManagedSetup.Player), StringComparison.OrdinalIgnoreCase);
            var expected = new List<Asset>();
            if (managed) expected.Add(SetupCatalog.Player);

            if (!await ExternalYtDlp.HasCompatibleCopyAsync(settings.PlayerRoot, managed, ct) ||
                Directory.Exists(Path.Combine(ManagedSetup.Tools, SetupCatalog.YtDlp.Id))) expected.Add(SetupCatalog.YtDlp);
            foreach (var asset in new[] { SetupCatalog.PowerShell, SetupCatalog.FFmpeg, SetupCatalog.Deno })
                if (Directory.Exists(Path.Combine(ManagedSetup.Tools, asset.Id)) || !ExternalAvailable(asset, settings.PlayerRoot))
                    expected.Add(asset);

            // A portable Original-only installation has no AI downloads to maintain. Either model or
            // the installer's durable opt-in identifies a previously provisioned AI installation.
            if (managed && (File.Exists(AiMarker) || includeAi && (File.Exists(Path.Combine(ManagedSetup.Player, SetupCatalog.SpanFile)) ||
                    File.Exists(Path.Combine(ManagedSetup.Player, SetupCatalog.RifeFile)))))
                expected.AddRange([SetupCatalog.Span, SetupCatalog.Rife]);

            var missing = await NeededAsync(expected, ct);
            if (missing.Count == 0) return Summary(false, managed);
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = DecompressionMethods.None };
            if (!string.IsNullOrWhiteSpace(settings.Proxy))
            {
                if (!Uri.TryCreate(settings.Proxy, UriKind.Absolute, out var proxy) || proxy.Scheme != "http" ||
                    proxy.UserInfo.Length != 0 || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
                    throw new SetupFailure("Invalid proxy address.", "Проверьте адрес прокси.", ComponentRepairReason.Proxy);
                handler.Proxy = new WebProxy(proxy);
            }
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var downloads = new Downloads(Path.Combine(ManagedSetup.Tools, "Downloads"), client);
            var stage = Path.Combine(ManagedSetup.Tools, ".repair-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                string? extractor = null;
                foreach (var asset in missing)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Восстанавливаем {asset.Label}…");
                    var file = await downloads.FetchAsync(asset, _ => { }, ct);
                    if (asset == SetupCatalog.Extractor) extractor = file;
                    else await InstallAssetAsync(asset, file, extractor, stage, ct);
                }
                return Summary(true, managed);
            }
            finally { SetupFiles.DeleteTemporary(stage); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException or System.Security.Authentication.AuthenticationException)
        {
            throw ComponentRepairException.Classify(error);
        }
    }

    private static ComponentRepairResult Summary(bool changed, bool managed) => new(changed,
        (changed ? "Проверенные компоненты восстановлены." : "Управляемые компоненты прошли проверку SHA-256.") +
        (managed ? "" : " Внешняя папка плеера управляется владельцем."));

    private static string AiMarker => SetupFiles.EnsureLocal(Path.Combine(ManagedSetup.Tools, ".ai-installed"));
    internal static void RecordAiSelection() { using var file = File.Open(AiMarker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }

    private static bool ExternalAvailable(Asset asset, string player)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        if (!string.Equals(Path.TrimEndingDirectorySeparator(player), ManagedSetup.Player, StringComparison.OrdinalIgnoreCase))
            folders = new[] { player, Path.Combine(player, "bin"), Path.Combine(player, "portable_config") }.Concat(folders);
        if (asset == SetupCatalog.PowerShell)
            folders = folders.Prepend(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"));
        foreach (var folder in folders)
        {
            if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            bool Exists(string name) => File.Exists(Path.Combine(folder, name));
            bool AtLeast(string name, Version minimum)
            {
                if (!Exists(name)) return false;
                var version = FileVersionInfo.GetVersionInfo(Path.Combine(folder, name));
                return new Version(version.ProductMajorPart, version.ProductMinorPart) >= minimum;
            }
            if (asset == SetupCatalog.PowerShell && AtLeast("pwsh.exe", new(7, 4)) ||
                asset == SetupCatalog.FFmpeg && Exists("ffmpeg.exe") && Exists("ffprobe.exe") ||
                asset == SetupCatalog.Deno && (AtLeast("deno.exe", new(2, 3)) || AtLeast("node.exe", new(22, 0)))) return true;
        }
        return false;
    }
}
