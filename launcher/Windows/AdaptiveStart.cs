using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

internal static class AdaptiveStart
{
    internal static IOrderedEnumerable<AdaptiveVideoOption> Order(IReadOnlyList<AdaptiveVideoOption> video) =>
        video.OrderByDescending(Tier).ThenByDescending(option => (long)(option.Width ?? 0) * (option.Height ?? 0))
            .ThenByDescending(option => option.Bandwidth);

    private static int Tier(AdaptiveVideoOption option) => VideoQualityPolicy.ResolutionTier(option.Width, option.Height);

    internal static AdaptiveVideoOption? PreferredVideo(IReadOnlyList<AdaptiveVideoOption> video, VideoQuality quality) =>
        quality == VideoQuality.Auto ? null : Order(video).FirstOrDefault(option => Tier(option) is > 0 and var tier && tier <= (int)quality);

    internal static AdaptiveSelection? Automatic(AdaptiveMediaCatalog catalog, VideoQuality quality)
    {
        if (catalog.Video.Select(option => option.VideoRange).Distinct().Skip(1).Any())
            return null;

        var preferred = PreferredVideo(catalog.Video, quality);
        if (quality != VideoQuality.Auto && preferred is null)
            return null;

        // Let mpv load audio when every eligible variation describes the same
        // listening choice. An undeclared track can represent something else.
        IReadOnlyList<AdaptiveVideoOption> eligible = preferred is null ? catalog.Video : [preferred];
        if (catalog.RequiresSingleVideoStartup && preferred is not null)
            eligible = catalog.Video.Where(option => option.Width == preferred.Width && option.Height == preferred.Height).ToArray();
        if (eligible.Any(option => option.Audio.Count > 1))
            return null;
        var distinctAudio = eligible.Select(option => option.Audio.SingleOrDefault())
            .Select(track => track?.Language is { Length: > 0 } language
                ? (Language: (string?)language.ToLowerInvariant(), Name: (string?)track.Name, Unknown: (string?)null)
                : (Language: (string?)null, Name: (string?)null, Unknown: track?.Id));
        if (distinctAudio.Distinct().Skip(1).Any())
            return null;
        return catalog.RequiresSingleVideoStartup
            ? new AdaptiveSelection { KeepQualityPreference = true }
            : new AdaptiveSelection(preferred?.Id);
    }
}
