namespace UltimateAiPlayer.Core;

public enum VideoQuality { Auto = 0, P480 = 480, P720 = 720, P1080 = 1080, P1440 = 1440, P2160 = 2160 }
public enum PlaybackMode { Auto, Cinema, Anime, Original }
public enum ResolveError
{
    InvalidInput, Unsupported, AccessDenied, RateLimited, Network, MissingDependency,
    Timeout, NoFormats, UnsafeAddress, Unknown,
    DnsNotFound, DnsTemporary, DnsTimeout, Offline, ServerUnreachable, Ipv4Unavailable, Ipv6Unavailable,
    SystemProxy, ManualProxy, Tls, NetworkChanged, HttpNotFound, HttpServer, ApplicationFault, StreamInterrupted
}

public sealed class ResolveException(ResolveError reason, string message) : Exception(message)
{
    public ResolveError Reason { get; } = reason;
    public DateTimeOffset? RetryAtUtc { get; init; }
}

public sealed record ResolverOptions(string PlayerRoot, string? Proxy = null);
public sealed record MediaSubtitle(string Url, string Language)
{
    public string? PlaybackUrl { get; init; }
}
public enum AdaptiveManifestKind { Hls, Dash, Mse }
public sealed record AdaptiveAudioOption(string Id, string Name, string? Language, bool IsDefault = false);
public sealed record AdaptiveVideoOption(string Id, int? Width, int? Height, long? Bandwidth, string? Codecs,
    IReadOnlyList<AdaptiveAudioOption> Audio, string? VideoRange = null);
public sealed record AdaptiveMediaCatalog(AdaptiveManifestKind Kind, IReadOnlyList<AdaptiveVideoOption> Video)
{
    public bool RequiresSingleVideoStartup { get; init; }
}
public sealed record AdaptiveSelection(string? VideoId = null, string? AudioId = null)
{
    public bool KeepQualityPreference { get; init; }
}
public sealed record MediaCandidate(
    string Video, string? Audio, int? Width, int? Height, double? Fps,
    IReadOnlyDictionary<string, string> Headers, DateTimeOffset? ExpiresAt = null,
    IReadOnlyList<MediaSubtitle>? Subtitles = null, IReadOnlyDictionary<string, string>? AudioHeaders = null)
{
    public AdaptiveMediaCatalog? Adaptive { get; init; }
    public IReadOnlyList<MediaSubtitle> DeferredSubtitles { get; init; } = [];
}
public sealed record MediaSourceChoice(string Document, int Number, IReadOnlyList<MediaCandidate> Candidates);
public sealed record ResolvedMedia(string Source, string Title, IReadOnlyList<MediaCandidate> Candidates,
    bool IsLocal)
{
    public IReadOnlyList<MediaSourceChoice> SourceChoices { get; init; } = [];
}

public sealed record PlayerSettings(string PlayerRoot, PlaybackMode Mode = PlaybackMode.Auto,
    VideoQuality Quality = VideoQuality.Auto, bool HistoryEnabled = true, string? Proxy = null,
    string? PreferredAudioLanguage = null, string? PreferredSubtitleLanguage = null, bool? SubtitlesEnabled = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    AiTargetResolution AiTarget = AiTargetResolution.Maximum)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MeasureOutputFps { get; init; }
}
public sealed record PlaybackRequest(string Source, PlayerSettings Settings, double ResumeSeconds = 0);
public sealed record PlaybackUpdate(string Status, string? Title = null, string? SelectedQuality = null,
    string? Actual = null, string? Expected = null, double? PositionSeconds = null,
    bool Started = false, PlaybackFailure? Notice = null, double? DurationSeconds = null,
    IReadOnlyList<PlaybackTrack>? Tracks = null, string? RenderingDetails = null, double? PresentedFps = null);

public enum PlaybackEndKind { NaturalEnd, Stopped }
public sealed record PlaybackCompletion(PlaybackEndKind Kind, double PositionSeconds, double? DurationSeconds);
public enum PlaybackTrackKind { Audio, Subtitle }
public sealed record PlaybackTrack(int Id, PlaybackTrackKind Kind, string? Language, string? Title, bool Selected)
{
    public bool Deferred { get; init; }
}

public sealed record PlaylistEpisode(string Source, string Title, string? Series = null, int? SeasonNumber = null,
    int? EpisodeNumber = null, double? DurationSeconds = null);
public sealed record PlaylistInfo(string Title, IReadOnlyList<PlaylistEpisode> Episodes, bool Truncated = false);

public sealed record PlaybackFailure(string Code, string Stage, string ExceptionType, string Detail,
    string Recommendation, int? ExitCode = null, string? IpcCommand = null,
    IReadOnlyList<string>? Events = null);

public sealed class PlaybackFailureException(PlaybackFailure failure) : Exception(failure.Detail)
{
    public PlaybackFailure Failure { get; } = failure;
}

public sealed record DiagnosticItem(string Name, string Status);
