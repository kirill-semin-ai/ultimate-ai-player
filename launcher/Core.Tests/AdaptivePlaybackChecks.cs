using UltimateAiPlayer.Core;

internal static class AdaptivePlaybackChecks
{
    private static readonly VideoRaster Display = new(2560, 1440);
    private static readonly PlaybackDecision Approved = PlaybackPolicy.Select(PlaybackMode.Cinema,
        new(1920, 1080, 24, VideoColor.Sdr), true, true);

    internal static void Verify()
    {
        var adaptive = new AdaptivePlayback();
        RenderPlan Plan() => AdaptiveRendering.Plan(AiTargetResolution.Adaptive, Approved, adaptive.Limit(Display));
        if (Plan().FilterOutput != Display) throw new Exception("Adaptive must start at monitor limits.");

        Simulate(adaptive, Plan(), 15000, 0, 48, 0.001); // Stable with native cadence.
        Simulate(adaptive, Plan(), 15000, 0, 48, 0.30);  // Drift alone cannot change a profile.
        Simulate(adaptive, Plan(), 15000, 40, 8, 0.30, decoderDropping: true);
        Simulate(adaptive, Plan(), 8000, 40, 8, 0.30);
        adaptive.ResetWindow(); // Seeking, pauses and cache waits break consecutive evidence.
        Simulate(adaptive, Plan(), 8000, 40, 8, 0.30);
        if (adaptive.Explanation is not null) throw new Exception("Unrelated or short-lived pressure lowered the AI target.");

        // Replay the category of sustained loss measured on the 5070 Ti at QHD,
        // then at Full HD. Values are synthetic observations, not a GPU benchmark.
        Simulate(adaptive, Plan(), 14500, 40, 7.1, 2.5);
        var next = Plan();
        if (adaptive.UseOriginal || next.FilterOutput != new VideoRaster(1920, 1080) ||
            next.SpanOutput != new VideoRaster(3840, 2160) || next.Decision.Fps != 48 ||
            !next.Decision.Interpolates)
            throw new Exception("Downshift must preserve SPAN and cadence while reducing the RIFE input.");
        Simulate(adaptive, next, 14500, 40, 8.1, 0.30);
        if (!adaptive.UseOriginal || string.IsNullOrEmpty(adaptive.Explanation))
            throw new Exception("Full HD overload did not choose and explain native playback.");
        Simulate(adaptive, next, 20000, 0, 48, 0);
        if (!adaptive.UseOriginal) throw new Exception("Adaptive playback oscillated after choosing Original.");
        var fourK = new AdaptivePlayback();
        var initial = AdaptiveRendering.Plan(AiTargetResolution.Maximum, Approved, null);
        Simulate(fourK, initial, 15000, 40, null, 0.30);
        if (fourK.Limit(null) != Display || fourK.UseOriginal)
            throw new Exception("4K must try QHD before further reduction.");
        var bypass = new AdaptivePlayback();
        var hdr = PlaybackPolicy.Select(PlaybackMode.Cinema, new(1920, 1080, 24, VideoColor.Hdr), true, true);
        Simulate(bypass, AdaptiveRendering.Plan(AiTargetResolution.Adaptive, hdr, Display), 15000, 40, 8, 1);
        if (bypass.Explanation is not null) throw new Exception("HDR must bypass adaptive AI decisions.");
        Console.WriteLine("PASS opt-in windowed AI pacing, staged RIFE changes, Original fallback and HDR bypass.");
    }

    private static void Simulate(AdaptivePlayback adaptive, RenderPlan plan, int durationMs, int voLossPerSec,
        double? fps, double drift, bool decoderDropping = false)
    {
        for (var now = 0; now <= durationMs; now += 500)
            adaptive.Observe(plan, new(now, now / 1000d, now * voLossPerSec / 1000,
                decoderDropping ? now / 500 : 0, fps, drift));
    }
}
