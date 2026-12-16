using System.Globalization;
using System.IO;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

internal sealed record HelpContent(string Title, string LanguageLabel, string DetailsLabel, HelpWelcome Welcome,
    HelpCategory[] Categories, HelpTooltips Tooltips)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static HelpContent Load(string language)
    {
        var name = $"UltimateAiPlayer.Help.{language}.json";
        using var resource = typeof(HelpContent).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing built-in help resource {name}.");
        return JsonSerializer.Deserialize<HelpContent>(resource, Options)
            ?? throw new InvalidDataException($"Empty built-in help resource {name}.");
    }
}

internal sealed record HelpCategory(string Id, string Title, string Summary, HelpSection[] Sections);
internal sealed record HelpSection(string Title, string[] Paragraphs, string[] Details);
internal sealed record HelpWelcome(string Title, string Description, string[] Steps, string Start, string OpenHelp,
    string Skip, string Reopen);
internal sealed record HelpTooltips(string SourceQuality, string ViewingMode, string Automatic, string Interpolation,
    string Hdr, string Diagnostics, string AiTarget);

internal static class HelpPreferences
{
    private const string LanguageFile = "help-language.txt";
    private const string SeenFile = "welcome.seen";
    private const string PendingFile = "welcome.pending";

    public static string ReadLanguage()
    {
        try
        {
            var file = new FileInfo(Path.Combine(ManagedSetup.Data, LanguageFile));
            if (file.Exists && file.Length == 2 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var language = File.ReadAllText(file.FullName);
                if (language is "ru" or "en")
                    return language;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru" : "en";
    }

    public static void SetLanguage(string language)
    {
        var temporary = Path.Combine(ManagedSetup.Data, $"help-language-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(ManagedSetup.Data);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.WriteByte((byte)language[0]);
                file.WriteByte((byte)language[1]);
            }
            File.Move(temporary, Path.Combine(ManagedSetup.Data, LanguageFile), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool TryConsumeWelcome()
    {
        // Only the successful fresh GUI installer creates the positive marker next to app/.
        // Neither an older profile without state.json nor a signed update implies first use.
        var application = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (!application.Name.Equals("app", StringComparison.OrdinalIgnoreCase) || application.Parent is not { } install)
            return false;
        try
        {
            var pending = new FileInfo(Path.Combine(install.FullName, PendingFile));
            if (!pending.Exists || pending.Length != 0 || pending.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;

            File.Move(pending.FullName, Path.Combine(install.FullName, SeenFile));
            Directory.CreateDirectory(ManagedSetup.Data);
            using var firstWelcome = new FileStream(Path.Combine(ManagedSetup.Data, SeenFile),
                FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
