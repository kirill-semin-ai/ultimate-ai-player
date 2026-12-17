namespace UltimateAiPlayer.Core;

public static class VideoQualityPolicy
{
    // Wide cinema material is still in the corresponding UHD/QHD/HD tier after letterboxing.
    public static int ResolutionTier(int? width, int? height) => width switch
    {
        >= 3840 when height >= 900 => Math.Max(2160, height.Value),
        >= 2560 when height >= 750 => Math.Max(1440, height.Value),
        >= 1920 when height >= 600 => Math.Max(1080, height.Value),
        _ => height ?? 0
    };
}
