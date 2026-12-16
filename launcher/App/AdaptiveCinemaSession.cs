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
    private DateTime activation = DateTime.UtcNow;
    private long nextSample;
    private (int Variant, VideoSource Source, RenderPlan Plan)? sampledContext;
    private string? sampledStages;
    private (long Start, double Position)? rasterMismatch;

    internal void InvalidateObservation()
    {
        activation = DateTime.UtcNow;
        sampledContext = null;
        sampledStages = null;
        nextSample = 0;
        rasterMismatch = null;
    }


    // An unsupported native step can leave the filter attached in passthrough.
    // Wait for both an advancing decoded stream and a persistent raster mismatch.
    internal bool RejectMismatchedOutput(MpvObservation observed, RenderPlan plan, long now)
    {
        if (plan.ResizePercent >= 100 || observed.Profile != ActiveProfile.CinemaBalanced ||
            observed.UserPaused || observed.PausedForCache || observed.Position is not { } position ||
            observed.OutputWidth is not > 0 || observed.OutputHeight is not > 0 ||
            (observed.OutputWidth == plan.Decision.Width && observed.OutputHeight == plan.Decision.Height))
        {
            rasterMismatch = null;
            return false;
        }
        rasterMismatch ??= (now, position);
        var (start, firstPosition) = rasterMismatch.Value;
        if (now - start < 8_000 || position - firstPosition < 2)
            return false;
        unavailable = true;
        return true;
    }

    internal string? ObservedStages(int variant, MpvObservation observation, RenderPlan plan)
    {
        if (plan.SpanOutput is null || plan.Decision.Profile != ActiveProfile.CinemaBalanced || !observation.Confirms(plan.Decision))
            return null;
        var context = (variant, observation.Source, plan);
        var now = Environment.TickCount64;
        if (now < nextSample)
            return sampledContext == context ? sampledStages : null;
        nextSample = now + 1000;
        sampledContext = context;
        sampledStages = null;
        var stats = Path.Combine(directory, "cinema.log") + (variant == 0 ? "" : "." + variant.ToString(CultureInfo.InvariantCulture));
        try
        {
            var file = new FileInfo(stats);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.LastWriteTimeUtc < activation)
                return null;
            using var stream = new FileStream(stats, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length is <= 0 or > 16_384)
                return null;
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            sampledStages = ParseStages(Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n"), observation.Source, plan);
            return sampledStages;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? ParseStages(string log, VideoSource source, RenderPlan plan)
    {
        var span = plan.SpanOutput;
        var output = plan.FilterOutput;
        if (span is null || output is null || !log.Contains($"Original Video Resolution: {source.Width}x{source.Height};", StringComparison.Ordinal))
            return null;
        var model = log.IndexOf($"Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: {span.Width}x{span.Height}\n",
            StringComparison.Ordinal);
        if (model < 0)
            return null;
        var result = $"Журнал libaji · SPAN {span}";
        if (!plan.Decision.Interpolates)
            return result;
        var steps = log[model..];
        if (plan.ResizePercent < 100)
        {
            var resize = Regex.Match(steps, $@"Applied Resize Factor Before Upscale:[^\n]*New Video Resolution: {output.Width}x{output.Height}\n");
            if (!resize.Success)
                return null;
            steps = steps[(resize.Index + resize.Length)..];
        }
        var rife = Regex.Match(steps, @"(?:Padded to (\d{1,5})x(\d{1,5}), )?[Aa]pplied RIFE v4262 Interpolation 2\.000x");
        if (!rife.Success)
            return null;
        result += $" → RIFE {output}";
        return rife.Groups[1].Success ? result + $" (тензор {rife.Groups[1].Value}×{rife.Groups[2].Value})" : result;
    }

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
