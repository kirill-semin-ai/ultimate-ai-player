namespace UltimateAiPlayer.Core;

public enum AiTargetResolution { Maximum, Auto, FullHd, Qhd, Uhd, Adaptive }

public sealed record VideoRaster(int Width, int Height)
{
    public override string ToString() => $"{Width}×{Height}";
}

public sealed record RenderPlan(PlaybackDecision Decision, VideoRaster? Target, VideoRaster? SpanOutput,
    VideoRaster? FilterOutput, double ResizePercent);

public static class AdaptiveRendering
{
    public static RenderPlan Plan(AiTargetResolution target, PlaybackDecision approved, VideoRaster? display)
    {
        var box = target switch
        {
            AiTargetResolution.Auto or AiTargetResolution.Adaptive when display is { Width: > 0, Height: > 0 } => display,
            AiTargetResolution.FullHd => new VideoRaster(1920, 1080),
            AiTargetResolution.Qhd => new VideoRaster(2560, 1440),
            AiTargetResolution.Uhd => new VideoRaster(3840, 2160),
            _ => null
        };
        var full = approved.Width is > 0 && approved.Height is > 0
            ? new VideoRaster(approved.Width.Value, approved.Height.Value) : null;
        var span = approved.Profile == ActiveProfile.CinemaBalanced ? full : null;
        var unchanged = new RenderPlan(approved, box, span, full, 100);
        if (span is null || box is null)
            return unchanged;

        // A resize after a final SR stage cannot reduce neural work. Only resize
        // when the approved source selected the interpolation chain, before RIFE.
        if (!approved.Interpolates)
            return unchanged;
        var factor = Math.Min((double)box.Width / span.Width, (double)box.Height / span.Height);
        if (factor >= 1)
            return unchanged;
        var percent = factor * 100;
        var output = new VideoRaster(LibajiDimension(span.Width * percent / 100), LibajiDimension(span.Height * percent / 100));
        if (output.Width < 2 || output.Height < 2 || output == span)
            return unchanged;
        return new(approved with { Width = output.Width, Height = output.Height }, box, span, output, percent);
    }

    // Native CUDA libaji v0.35.1 round_even() rounds to the nearest integer,
    // then clears the low bit for subsampled video. Keep the expected VF size identical.
    private static int LibajiDimension(double dimension) => (int)(dimension + 0.5) & ~1;
}
