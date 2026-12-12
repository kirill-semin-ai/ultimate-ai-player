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
Console.WriteLine($"{checks} playback policy checks passed.");

void Check(VideoSource video, PlaybackMode mode, ActiveProfile profile, int? width, int? height, double? fps,
    bool cinemaReady = true, bool animeReady = true)
{
    var result = PlaybackPolicy.Select(mode, video, cinemaReady, animeReady);
    if (result.Profile != profile || result.Width != width || result.Height != height ||
        ((result.Fps is null || fps is null) ? result.Fps != fps : Math.Abs(result.Fps.Value - fps.Value) > 0.000001))
        throw new InvalidOperationException($"{mode} {video} -> {result}, expected {profile} {width}×{height} {fps}.");
    checks++;
}
