using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

// Derived configurations live in the private playback session. An active filter
// can re-read its own immutable file while mpv is moving to another display.
internal sealed class AdaptiveCinemaSession(string directory, int slot)
{
    private readonly Dictionary<double, int> variants = [];
    private bool unavailable;

    internal int Configuration(RenderPlan plan)
    {
        if (plan.ResizePercent == 100 || unavailable)
            return 0;
        if (variants.TryGetValue(plan.ResizePercent, out var known))
            return known;
        if (variants.Count >= 32)
            return 0;
        try
        {
            var original = Path.Combine(directory, "animejanai.conf");
            var source = File.ReadAllText(original).ReplaceLineEndings("\n");
            var header = Regex.Match(source, $@"(?m)^\[slot_{slot}\]\n");
            if (!header.Success)
                return 0;
            var factor = plan.ResizePercent.ToString("R", CultureInfo.InvariantCulture);
            // The parser retains unnamed model steps. The CUDA engine executes
            // their resize before skipping the empty model and allocating RIFE.
            var text = source.Insert(header.Index + header.Length,
                $"chain_1_model_2_resize_factor_before_upscale={factor}\n");
            var id = variants.Count + 1;
            using (var stream = new FileStream(original + "." + id.ToString(CultureInfo.InvariantCulture),
                       FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(text);
            variants.Add(plan.ResizePercent, id);
            return id;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            unavailable = true;
            return 0;
        }
    }
}
