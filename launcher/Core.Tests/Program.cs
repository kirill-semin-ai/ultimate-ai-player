using UltimateAiPlayer.Core;

var checks = 0;
var cinema = ActiveProfile.CinemaBalanced;
var original = ActiveProfile.Original;
var fullHd = new VideoSource(1920, 1080, 24, VideoColor.Sdr);
Check(fullHd, PlaybackMode.Auto, cinema, 3840, 2160, 48);
Check(fullHd with { Fps = 24000d / 1001 }, PlaybackMode.Auto, cinema, 3840, 2160, 48000d / 1001);
Check(fullHd with { Fps = 23.976 }, PlaybackMode.Cinema, cinema, 3840, 2160, 47.952);
foreach (var fps in new[] { 23.975, 24.001, 25, 30, 60.01 })
    Check(fullHd with { Fps = fps }, PlaybackMode.Auto, cinema, 3840, 2160, fps);
Check(new(1280, 720, 24, VideoColor.Sdr), PlaybackMode.Auto, cinema, 2560, 1440, 48);
Check(new(1920, 800, 24, VideoColor.Sdr), PlaybackMode.Auto, cinema, 3840, 1600, 48);
Check(new(1920, 480, 24, VideoColor.Sdr), PlaybackMode.Auto, cinema, 3840, 960, 48);
foreach (var video in new[]
{
    new VideoSource(3840, 2160, 24, VideoColor.Sdr), new VideoSource(3840, 500, 24, VideoColor.Sdr),
    new VideoSource(2560, 1440, 24, VideoColor.Sdr), new VideoSource(854, 480, 24, VideoColor.Sdr),
    new VideoSource(1278, 720, 24, VideoColor.Sdr), new VideoSource(1920, 478, 24, VideoColor.Sdr),
    new VideoSource(1919, 1080, 24, VideoColor.Sdr), new VideoSource(1922, 1080, 24, VideoColor.Sdr),
    fullHd with { Fps = 60.011 }, fullHd with { Fps = .9 }, fullHd with { Fps = null },
    fullHd with { Rotation = 90 }, fullHd with { Color = VideoColor.Hdr },
    fullHd with { Color = VideoColor.Unknown }
})
    Check(video, PlaybackMode.Cinema, original, video.Width, video.Height, video.Fps);
Check(fullHd, PlaybackMode.Original, original, 1920, 1080, 24);
Check(fullHd, PlaybackMode.Cinema, original, 1920, 1080, 24, cinemaReady: false);
Check(fullHd, PlaybackMode.Anime, ActiveProfile.Anime, null, null, null);
Check(fullHd, PlaybackMode.Anime, original, 1920, 1080, 24, animeReady: false);
Check(fullHd with { Color = VideoColor.Hdr }, PlaybackMode.Anime, original, 1920, 1080, 24);
Check(new(3840, 2160, 24, VideoColor.Sdr), PlaybackMode.Anime, original, 3840, 2160, 24);
var fullChain = PlaybackPolicy.Select(PlaybackMode.Cinema, fullHd, true, true);
CheckPlan(fullChain, AiTargetResolution.Maximum, new(1920, 1080), 3840, 2160, false);
CheckPlan(fullChain, AiTargetResolution.FullHd, null, 1920, 1080, true);
CheckPlan(fullChain, AiTargetResolution.Qhd, null, 2560, 1440, true);
CheckPlan(fullChain, AiTargetResolution.Uhd, null, 3840, 2160, false);
CheckPlan(fullChain, AiTargetResolution.Auto, new(1920, 1080), 1920, 1080, true);
CheckPlan(fullChain, AiTargetResolution.Auto, new(2560, 1440), 2560, 1440, true);
CheckPlan(fullChain, AiTargetResolution.Auto, new(3440, 1440), 2560, 1440, true);
CheckPlan(fullChain, AiTargetResolution.Auto, new(3840, 2160), 3840, 2160, false);
CheckPlan(fullChain, AiTargetResolution.Auto, null, 3840, 2160, false);
CheckPlan(fullChain, AiTargetResolution.Auto, new(0, 1440), 3840, 2160, false);
var scope = PlaybackPolicy.Select(PlaybackMode.Cinema, fullHd with { Height = 800 }, true, true);
CheckPlan(scope, AiTargetResolution.Auto, new(3440, 1440), 3440, 1432, true);
var noRife = PlaybackPolicy.Select(PlaybackMode.Cinema, fullHd with { Fps = 30 }, true, true);
CheckPlan(noRife, AiTargetResolution.FullHd, null, 3840, 2160, false);
var native = PlaybackPolicy.Select(PlaybackMode.Auto, new(3840, 2160, 24, VideoColor.Hdr), true, true);
CheckPlan(native, AiTargetResolution.FullHd, null, 3840, 2160, false);
var anime = PlaybackPolicy.Select(PlaybackMode.Anime, fullHd, true, true);
CheckPlan(anime, AiTargetResolution.FullHd, null, null, null, false);
HardwareChecks.Run();
Console.WriteLine($"{checks} playback policy checks passed.");
await RecoveryCases.RunAsync();
AdaptivePlaybackChecks.Verify();

void Check(VideoSource video, PlaybackMode mode, ActiveProfile profile, int? width, int? height, double? fps,
    bool cinemaReady = true, bool animeReady = true)
{
    var result = PlaybackPolicy.Select(mode, video, cinemaReady, animeReady);
    if (result.Profile != profile || result.Width != width || result.Height != height ||
        ((result.Fps is null || fps is null) ? result.Fps != fps : Math.Abs(result.Fps.Value - fps.Value) > 0.000001))
        throw new InvalidOperationException($"{mode} {video} -> {result}, expected {profile} {width}×{height} {fps}.");
    checks++;
}


void CheckPlan(PlaybackDecision approved, AiTargetResolution target, VideoRaster? display,
    int? width, int? height, bool resized)
{
    var plan = AdaptiveRendering.Plan(target, approved, display);
    if (plan.Decision.Width != width || plan.Decision.Height != height ||
        plan.Decision.Fps != approved.Fps || plan.Decision.Profile != approved.Profile ||
        (plan.ResizePercent < 100) != resized || (approved.Profile == cinema &&
        (plan.SpanOutput?.Width != approved.Width || plan.SpanOutput?.Height != approved.Height)))
        throw new InvalidOperationException($"Render plan for {target}/{display} failed: {plan}.");
    checks++;
}
