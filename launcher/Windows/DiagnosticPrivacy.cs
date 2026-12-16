using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

internal static partial class DiagnosticPrivacy
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };

    public static string SafeText(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text) || SensitiveText().IsMatch(text))
            return fallback;

        var cleaned = new string(text.Where(character => !char.IsControl(character) &&
            char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format).Take(300).ToArray()).Trim();
        return cleaned.Length > 0 ? cleaned : fallback;
    }

    public static PlaybackFailure Clean(PlaybackFailure failure)
    {
        var events = (failure.Events ?? []).TakeLast(16)
            .Select(message => SafeText(message, ""))
            .Where(message => message.Length != 0)
            .ToArray();
        return new PlaybackFailure(
            Identifier(failure.Code) ?? "UNKNOWN_ERROR",
            SafeText(failure.Stage, "Неизвестный этап"),
            Identifier(failure.ExceptionType) ?? nameof(Exception),
            SafeText(failure.Detail, "Подробности скрыты"),
            SafeText(failure.Recommendation, "Запустите проверку компонентов и скопируйте сведения об ошибке."),
            failure.ExitCode, Identifier(failure.IpcCommand), events);
    }

    public static IReadOnlyList<DiagnosticItem> Items(IEnumerable<DiagnosticItem> items, PlaybackFailure? lastError)
    {
        var safe = CleanItems(items).ToList();
        if (lastError is not { } failure)
            return safe;

        var error = Clean(failure);
        safe.Add(new("Последняя ошибка", error.Detail));
        safe.Add(new("Код ошибки", error.Code));
        safe.Add(new("Этап", error.Stage));
        safe.Add(new("Тип исключения", error.ExceptionType));
        if (error.ExitCode is { } exitCode)
            safe.Add(new("Код завершения", exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (error.IpcCommand is { } command)
            safe.Add(new("Команда IPC", command));
        safe.Add(new("Что сделать", error.Recommendation));
        if (error.Events is { Count: > 0 } events)
            safe.Add(new("Журнал запуска", string.Join(Environment.NewLine, events)));
        return safe;
    }

    public static string Report(IEnumerable<DiagnosticItem> items, PlaybackFailure? lastError) =>
        JsonSerializer.Serialize(new
        {
            Version = Updates.UpdateService.BuildVersion,
            Components = CleanItems(items).ToArray(),
            LastError = lastError is null ? null : Clean(lastError)
        }, JsonOptions);

    public static string CopyText(PlaybackFailure failure) =>
        JsonSerializer.Serialize(new { Version = Updates.UpdateService.BuildVersion, LastError = Clean(failure) }, JsonOptions);

    private static IEnumerable<DiagnosticItem> CleanItems(IEnumerable<DiagnosticItem> items) =>
        items.Select(item => new DiagnosticItem(
            SafeText(item.Name, "Компонент"), SafeText(item.Status, "Подробности скрыты")));

    private static string? Identifier(string? value) => value is not null && TechnicalIdentifier().IsMatch(value)
        ? value : null;

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalIdentifier();

    [GeneratedRegex(
        @"(?:[a-z][a-z0-9+.-]*://|[a-z]:[\\/]|\\\\|(?:^|\s)/(?:home|Users|mnt|workspace|tmp)/|"
        + @"\b(?:cookie|authorization|x-api-key|password|secret|access[_-]?token|signature|token)\s*[:=]|"
        + @"\bbearer\s+[a-z0-9_.~+/-]+|\b[A-Za-z0-9._%-]+@[A-Za-z0-9.-]+\.[a-z]{2,}|"
        + @"\b(?:github_pat_|gh[pousr]_)[a-z0-9_]+|\beyJ[a-z0-9_-]{10,}\.[a-z0-9_-]{10,})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveText();
}
