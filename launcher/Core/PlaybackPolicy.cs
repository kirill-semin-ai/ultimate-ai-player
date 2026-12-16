using System.Text.Json;

namespace UltimateAiPlayer.Core;

public enum VideoColor { Unknown, Sdr, Hdr }
public enum ActiveProfile { Original, CinemaBalanced, Anime }

public sealed record VideoSource(int Width, int Height, double? Fps, VideoColor Color, int Rotation = 0);
public sealed record PlaybackDecision(ActiveProfile Profile, int? Width, int? Height, double? Fps, bool Interpolates = false, string? BypassReason = null)
{
    public string Expected => Describe(Width, Height, Fps);

    public static string Describe(int? width, int? height, double? fps) =>
        $"{(width > 0 && height > 0 ? $"{width}×{height}" : "размер неизвестен")} · " +
        (fps > 0 ? $"{fps:0.###} FPS" : "FPS неизвестна");
}

public static class PlaybackPolicy
{
    public static CinemaDefinition Cinema { get; } = LoadCinema();

    public static PlaybackDecision Select(PlaybackMode mode, VideoSource video, bool cinemaAvailable, bool animeAvailable)
    {
        PlaybackDecision Original(string reason) => new(ActiveProfile.Original,
            Positive(video.Width), Positive(video.Height), video.Fps, BypassReason: reason);
        if (mode == PlaybackMode.Original)
            return Original("Выбран режим «Оригинал».");
        if (video.Color == VideoColor.Hdr)
            return Original("Сохраняется исходный HDR.");
        if (video.Color != VideoColor.Sdr || video.Width <= 0 || video.Height <= 0 ||
            video.Fps is not > 0 || !double.IsFinite(video.Fps.Value))
            return Original("Данные об SDR, размерах или частоте источника не подтверждены.");
        if (video.Rotation != 0)
            return Original("Источник содержит поворот кадра.");
        if (Math.Max(video.Width, video.Height) >= 3840 || Math.Min(video.Width, video.Height) >= 1440)
            return Original("Сохраняется исходное высокое разрешение.");
        if (mode == PlaybackMode.Anime)
            return animeAvailable ? new(ActiveProfile.Anime, null, null, null)
                : Original("Настроенный профиль аниме недоступен.");
        if (!cinemaAvailable)
            return Original("Компоненты CinemaBalanced недоступны.");
        if (!Cinema.Eligibility.Contains(video))
            return Original("Размер или частота кадра выходят за пределы CinemaBalanced.");

        var fps = video.Fps.Value;
        var interpolation = Cinema.Interpolation;
        var interpolates = fps >= interpolation.MinFps && fps <= interpolation.MaxFps;
        if (interpolates)
            fps = fps * interpolation.Numerator / interpolation.Denominator;
        return new(ActiveProfile.CinemaBalanced, video.Width * Cinema.ExpectedScale,
            video.Height * Cinema.ExpectedScale, fps, interpolates);
    }

    private static int? Positive(int value) => value > 0 ? value : null;

    private static CinemaDefinition LoadCinema()
    {
        using var catalog = typeof(PlaybackPolicy).Assembly.GetManifestResourceStream("CinemaCatalog.json")
            ?? throw new InvalidDataException("Отсутствует каталог профилей.");
        using var document = JsonDocument.Parse(catalog);
        return document.RootElement.GetProperty("CinemaBalanced").Deserialize<CinemaDefinition>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Отсутствует профиль CinemaBalanced.");
    }
}

public sealed record CinemaDefinition(CinemaEligibility Eligibility, CinemaInterpolation Interpolation,
    int ExpectedScale, IReadOnlyDictionary<string, string> CinemaSessionOptions);

public sealed record CinemaEligibility(int MinWidth, int MaxWidth, int MinHeight, int MaxHeight,
    int MinPixels, int MaxPixels, double MinFps, double MaxFps)
{
    public bool Contains(VideoSource source) =>
        source.Width >= MinWidth && source.Width <= MaxWidth &&
        source.Height >= MinHeight && source.Height <= MaxHeight &&
        source.Width % 2 == 0 && source.Height % 2 == 0 &&
        (long)source.Width * source.Height >= MinPixels && (long)source.Width * source.Height <= MaxPixels &&
        source.Fps >= MinFps && source.Fps <= MaxFps;
}

public sealed record CinemaInterpolation(double MinFps, double MaxFps, int Numerator, int Denominator);
