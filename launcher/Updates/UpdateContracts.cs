using System.Reflection;
using System.Text.RegularExpressions;

namespace UltimateAiPlayer.Updates;

public sealed record AvailableUpdate(string Version, string Notes)
{
    internal string? Tag { get; init; }
}

public sealed record UpdateCatalog(AvailableUpdate? LatestStable, AvailableUpdate? LatestTest)
{
    public string? StableStatus { get; init; }
    public string? TestStatus { get; init; }
}

public sealed record UpdateProgress(long Received, long Total);

public sealed class PreparedUpdate
{
    internal PreparedUpdate(string directory, string version)
    {
        Directory = directory;
        Version = version;
    }

    internal string Directory { get; }
    public string Version { get; }
}

public sealed class UpdateException(string message) : Exception(message);

internal static partial class ReleaseFormat
{
    public const string Repository = "kirill-semin-ai/ultimate-ai-player";
    public const string Platform = "win-x64";
    public const string Schema = "ultimate-ai-player-release-v1";
    public const long MaxArchive = 160L * 1024 * 1024;
    public const int MaxProof = 16 * 1024;

    public static string PublicKey => typeof(ReleaseFormat).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(pair => pair.Key == "ReleasePublicKey")?.Value ?? "";

    public static string Current => typeof(ReleaseFormat).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+', 2)[0] ?? throw new InvalidOperationException("Missing build version.");

    public static string Name(string version) => "Ultimate-AI-Player-" + version;
    public static string Archive(string version) => Name(version) + "-win-x64.zip";

    public static Version? Number(string value, bool allowTest) =>
        TagPattern().Match(value) is { Success: true } match &&
        (allowTest || !match.Groups[2].Success) &&
        Version.TryParse(match.Groups[1].Value, out var number) ? number : null;

    public static bool IsNewer(string candidate, string installed)
    {
        var proposed = Number(candidate, true);
        var current = Number(installed, true);
        return proposed is not null && current is not null && (proposed > current ||
            proposed == current && Preview(candidate) > Preview(installed));
    }

    internal static int Preview(string value)
    {
        var match = TagPattern().Match(value);
        return match.Groups[2].Success
            ? int.Parse(match.Groups[2].Value.AsSpan(6), System.Globalization.CultureInfo.InvariantCulture)
            : int.MaxValue;
    }

    [GeneratedRegex(@"\A((?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3}))(-test\.[1-9][0-9]{0,5})?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
