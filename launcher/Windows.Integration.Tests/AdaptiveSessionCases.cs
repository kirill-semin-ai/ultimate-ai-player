using System.Globalization;
using System.IO;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Playback.Tests;

internal static class AdaptiveSessionCases
{
    public static void Verify()
    {
        var directory = Directory.CreateTempSubdirectory("uai-render-");
        try
        {
            var baseline = Path.Combine(directory.FullName, "animejanai.conf");
            const string contents = "[global]\r\nconfig_version=3\r\n[slot_3]\r\nprofile_name=Owner\r\n" +
                "[slot_9]\r\nprofile_name=CinemaBalanced\r\nchain_1_model_1_name=2xLiveActionV1_SPAN_490000\r\n";
            File.WriteAllText(baseline, contents);
            var session = new AdaptiveCinemaSession(directory.FullName, 9);
            var approved = PlaybackPolicy.Select(PlaybackMode.Cinema, new(1920, 1080, 24, VideoColor.Sdr), true, false);
            var qhd = AdaptiveRendering.Plan(AiTargetResolution.Qhd, approved, null);
            var fullHd = AdaptiveRendering.Plan(AiTargetResolution.FullHd, approved, null);
            if (session.Configuration(qhd) != 1 || session.Configuration(fullHd) != 2 || session.Configuration(qhd) != 1 ||
                File.ReadAllText(baseline) != contents)
                throw new InvalidDataException("Adaptive rendering modified the base slot or failed to reuse its immutable variants.");
            foreach (var (suffix, factor) in new[] { ("1", qhd.ResizePercent), ("2", fullHd.ResizePercent) })
            {
                var text = File.ReadAllText(baseline + "." + suffix);
                var selector = $"[slot_9]\nchain_1_model_2_resize_factor_before_upscale={factor.ToString("R", CultureInfo.InvariantCulture)}\n";
                if (text.Replace(selector, "[slot_9]\n", StringComparison.Ordinal) != contents.ReplaceLineEndings("\n"))
                    throw new InvalidDataException("The interstage resize must be the only configuration change.");
            }
            if (session.Configuration(AdaptiveRendering.Plan(AiTargetResolution.Maximum, approved, null)) != 0)
                throw new InvalidDataException("Maximum quality must use the complete approved profile.");
            const string stats = "Original Video Resolution: 1920x1080;    Original Video FPS: 24.000\n" +
                "1. Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: 3840x2160\n" +
                "2. Applied Resize Factor Before Upscale: 66.6667%;    New Video Resolution: 2560x1440\n" +
                "3. Padded to 2560x1472, applied RIFE v4262 Interpolation 2.000x, cropped back to 2560x1440;    New Video FPS: 48.000\n";
            var source = new VideoSource(1920, 1080, 24, VideoColor.Sdr);
            VerifyAdaptiveMeasurements(source, approved);
            var observed = AdaptiveCinemaSession.ParseStages(stats, source, qhd);
            if (observed is null || !observed.Contains("2560×1472", StringComparison.Ordinal) ||
                AdaptiveCinemaSession.ParseStages(stats, source, fullHd) is not null ||
                AdaptiveCinemaSession.ParseStages(stats, source with { Width = 1280 }, qhd) is not null)
                throw new InvalidDataException("libaji evidence must agree with the active source and configured stages.");
            var mismatched = new MpvObservation(source, 3840, 2160, 48, 1, ActiveProfile.CinemaBalanced);
            if (session.RejectMismatchedOutput(mismatched, qhd, 1000) ||
                session.RejectMismatchedOutput(mismatched, qhd, 10000) ||
                session.RejectMismatchedOutput(mismatched with { UserPaused = true }, qhd, 11000) ||
                session.RejectMismatchedOutput(mismatched with { Position = 3 }, qhd, 12000) ||
                !session.RejectMismatchedOutput(mismatched with { Position = 6 }, qhd, 20100) ||
                session.Configuration(qhd) != 0)
                throw new InvalidDataException("Only persistent mismatched output on advancing frames should disable the adaptive configuration.");
            Console.WriteLine("PASS immutable QHD/FHD session slots contain only a pre-RIFE resize. Maximum and owner slots preserved.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void VerifyAdaptiveMeasurements(VideoSource source, PlaybackDecision decision)
    {
        var active = new MpvObservation(source, 3840, 2160, 48, 3, ActiveProfile.CinemaBalanced)
        {
            CanMeasureLoad = true, Speed = 1, VideoOutput = "gpu-next", DisplayHz = 60,
            DroppedByVo = 4, DroppedByDecoder = 0, AudioVideoOffset = 0
        };
        if (!active.MeasuringActiveCinema(decision))
            throw new InvalidDataException("A paced, confirmed, visible cinema session should admit observations.");
        MpvObservation[] excluded = [
            active with { CanMeasureLoad = false }, active with { Speed = null }, active with { Speed = 1.5 },
            active with { VideoOutput = null }, active with { VideoOutput = "null" }, active with { DisplayHz = 30 },
            active with { UserPaused = true }, active with { PausedForCache = true },
            active with { OutputFps = 24 }, active with { OutputWidth = 1920 }, active with { Profile = ActiveProfile.Original }
        ];
        if (excluded.Any(sample => sample.MeasuringActiveCinema(decision)))
            throw new InvalidDataException("An ineligible playback observation entered the performance window.");
        Console.WriteLine("PASS adaptive measurement eligibility with synthetic mpv observations.");
    }
}
