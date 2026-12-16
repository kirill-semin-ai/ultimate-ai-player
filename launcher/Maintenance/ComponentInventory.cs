using System.Globalization;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

internal sealed record ComponentFile(string Component, string Relative, long Bytes, string Hash, bool PreserveChanges)
{
    internal string In(string root) => SetupFiles.EnsureLocal(Path.Combine(root, Relative));
    internal async Task<bool> MatchesAsync(string root, CancellationToken ct, bool requireStock = false)
    {
        var file = new FileInfo(In(root));
        if (!file.Exists) return false;
        if (PreserveChanges && !requireStock) return true;
        return (Bytes < 0 || file.Length == Bytes) && await Downloads.MatchesAsync(file.FullName, Hash, ct);
    }
}

internal static class ComponentInventory
{
    internal static readonly IReadOnlyDictionary<string, List<ComponentFile>> Files = Read();
    internal static readonly Asset[] Assets = [SetupCatalog.Player, SetupCatalog.PowerShell, SetupCatalog.YtDlp,
        SetupCatalog.FFmpeg, SetupCatalog.Deno, SetupCatalog.Span, SetupCatalog.Rife];

    private static Dictionary<string, List<ComponentFile>> Read()
    {
        using var resource = typeof(ComponentInventory).Assembly.GetManifestResourceStream("ComponentFiles.tsv")!;
        using var reader = new StreamReader(resource);
        var result = new Dictionary<string, List<ComponentFile>>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            var parts = line.Split('\t');
            var id = parts[0];
            if (!result.TryGetValue(id, out var list)) result.Add(id, list = []);
            list.Add(new(id, parts[2], long.Parse(parts[3], CultureInfo.InvariantCulture), parts[4], parts[1] == "default"));
        }
        result.Add("span", [new("span", SetupCatalog.SpanFile, SetupCatalog.Span.Bytes, SetupCatalog.Span.Sha256, false)]);
        result.Add("rife", [new("rife", SetupCatalog.RifeFile, -1, SetupCatalog.RifeHash, false)]);
        return result;
    }

    internal static string DirectoryName(string component) => component is "span" or "rife" ? "player" : component;
    internal static async Task<bool> HealthyAsync(string component, string root, CancellationToken ct)
    {
        if (!Files.TryGetValue(component, out var files)) return false;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!await file.MatchesAsync(root, ct)) return false;
        }
        return true;
    }
}
