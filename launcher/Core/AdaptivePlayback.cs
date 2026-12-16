namespace UltimateAiPlayer.Core;

public sealed record PlaybackPacing(long Milliseconds, double Position, int VoDrops, int DecoderDrops,
    double? PresentedFps, double? AudioVideoOffsetSeconds);

// State for one opted-in video. Temporary pressure never changes preferences or owner slots.
public sealed class AdaptivePlayback
{
    private static readonly VideoRaster Qhd = new(2560, 1440);
    private static readonly VideoRaster FullHd = new(1920, 1080);
    private VideoRaster? cap;
    private PlaybackPacing? previous;
    private PlaybackPacing? baseline;
    private long warmSince;
    private int windowsUnderPressure;
    private int samples;
    private int slow;
    private int desynchronized;
    private RenderPlan? measuring;

    public bool UseOriginal { get; private set; }
    public string? Explanation { get; private set; }
    public VideoRaster? Limit(VideoRaster? display) => cap is not { } ceiling ? display :
        display is null ? ceiling : new(Math.Min(display.Width, ceiling.Width), Math.Min(display.Height, ceiling.Height));

    public void ResetWindow()
    {
        previous = baseline = null;
        measuring = null;
        windowsUnderPressure = 0;
        samples = slow = desynchronized = 0;
    }

    public void Observe(RenderPlan plan, PlaybackPacing point)
    {
        if (UseOriginal || plan.Decision.Profile != ActiveProfile.CinemaBalanced ||
            plan.Decision.Fps is not (> 0 and var expected) || plan.FilterOutput is not { } raster)
        {
            ResetWindow();
            return;
        }
        if (measuring != plan || previous is not { } last || point.Milliseconds <= last.Milliseconds ||
            point.Milliseconds - last.Milliseconds > 1800 || point.VoDrops < last.VoDrops ||
            point.DecoderDrops != last.DecoderDrops || point.Position < last.Position - 0.05 ||
            point.Position - last.Position > (point.Milliseconds - last.Milliseconds) / 1000d + 0.75)
        {
            ResetWindow();
            warmSince = point.Milliseconds;
            measuring = plan;
        }
        previous = point;
        if (point.Milliseconds - warmSince < 3500)
            return;
        if (baseline is not { } start)
        {
            baseline = point;
            return;
        }

        samples++;
        if (point.PresentedFps < expected * 0.80) slow++;
        if (point.AudioVideoOffsetSeconds is { } offset && Math.Abs(offset) > 0.125) desynchronized++;
        var seconds = (point.Milliseconds - start.Milliseconds) / 1000d;
        if (seconds < 4) return;
        var drops = point.VoDrops - start.VoDrops;
        var dropFraction = drops / (seconds * expected);
        var sustainedLowFps = slow * 4 >= samples * 3;
        var sustainedDrift = desynchronized * 4 >= samples * 3;
        var pressure = dropFraction >= 0.12 && (sustainedLowFps || sustainedDrift || dropFraction >= 0.25)
            || sustainedLowFps && sustainedDrift;
        windowsUnderPressure = samples >= 4 && point.Position > start.Position + 0.25 && pressure
            ? windowsUnderPressure + 1 : 0;
        samples = slow = desynchronized = 0;
        baseline = point;
        if (windowsUnderPressure < 2) return;

        // Lower only the RIFE input. SPAN keeps the original decode surface and the approved 2× model.
        // Flat or unsupported resize stages must not be retried in a loop.
        if (plan.Decision.Interpolates && cap is null && (raster.Width > Qhd.Width || raster.Height > Qhd.Height))
            cap = Qhd;
        else if (plan.Decision.Interpolates && cap != FullHd && (raster.Width > FullHd.Width || raster.Height > FullHd.Height))
            cap = FullHd;
        else
            UseOriginal = true;
        var next = UseOriginal ? "Original с исходной частотой видео" : $"границы RIFE {cap}";
        var rate = point.PresentedFps is { } measured ? $" · VO {measured:0.#}/{expected:0.#} FPS" : "";
        var sync = point.AudioVideoOffsetSeconds is { } av ? $" · A/V {av * 1000:0} мс" : "";
        Explanation = $"Автонастройка → {next}. Устойчивая перегрузка при {raster}{rate}{sync}. " +
            $"Пропуски за последние {seconds:0.#} с · вывод {drops}, декодер 0.";
        ResetWindow();
    }
}
