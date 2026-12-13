using System.Text.Json;

namespace UltimateAiPlayer.Core;

public static class ManagedSetup
{
    public static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UltimateAIPlayer");
    public static string Tools => Path.Combine(Data, "SetupTools");
    public static string Player => Path.Combine(Tools, "player");
    public static string Tool(string component, string file) => Path.Combine(Tools, component, file);
    public const string DefaultsFile = "setup-defaults.json";

    public static PlayerSettings InitialSettings(string data)
    {
        var file = new FileInfo(Path.Combine(data, DefaultsFile));
        try
        {
            if (file.Exists && file.Length is > 0 and <= 8192 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var settings = JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(file.FullName));
                if (settings is not null && Path.IsPathFullyQualified(settings.PlayerRoot) &&
                    !settings.PlayerRoot.StartsWith(@"\\", StringComparison.Ordinal) &&
                    settings.Mode is PlaybackMode.Auto or PlaybackMode.Original)
                    return settings;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }

        return new PlayerSettings(@"F:\mpv-AnimeJaNai");
    }
}
