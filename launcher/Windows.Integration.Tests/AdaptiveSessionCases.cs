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
            Console.WriteLine("PASS immutable QHD/FHD session slots contain only a pre-RIFE resize. Maximum and owner slots preserved.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
