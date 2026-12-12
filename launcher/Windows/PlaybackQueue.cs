using System.Text.Json.Serialization;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

internal sealed record QueueEpisode(Guid Id, string Source, string Title, string? Series = null, int? SeasonNumber = null,
    int? EpisodeNumber = null, double? DurationSeconds = null, double PositionSeconds = 0, bool Watched = false)
{
    [JsonIgnore]
    public string Description => string.Join(" · ", new[]
    {
        EpisodeLabel(Series, SeasonNumber, EpisodeNumber),
        DurationSeconds is { } duration ? Clock(duration) : null,
        Watched ? "Просмотрено" : PositionSeconds >= 1 ? $"Продолжить с {Clock(PositionSeconds)}" : "К просмотру"
    }.Where(value => !string.IsNullOrEmpty(value)));

    public static string? EpisodeLabel(string? series, int? season, int? episode)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(series)) parts.Add(series);
        if (season is > 0) parts.Add($"Сезон {season}");
        if (episode is > 0) parts.Add($"Серия {episode}");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    public static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(LocalStateStore.ClampPosition(seconds));
        return $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
    }
}

internal sealed record PlaybackQueue(string? Title, List<QueueEpisode> Episodes, Guid? ActiveId, PlaybackMode Mode,
    VideoQuality Quality, bool AutoAdvance = true, bool SkipWatched = false)
{
    public const int Limit = 500;

    public static PlaybackQueue Empty(PlayerSettings settings) =>
        new(null, [], null, settings.Mode, settings.Quality);

    public QueueEpisode? ResumeEpisode()
    {
        var active = Episodes.Find(episode => episode.Id == ActiveId);
        if (active is { Watched: false })
            return active;
        return active is not null
            ? Adjacent(active.Id, 1, skipWatched: true) ?? Episodes.FirstOrDefault(episode => !episode.Watched)
            : Episodes.FirstOrDefault(episode => !episode.Watched);
    }

    public QueueEpisode? Adjacent(Guid start, int step, bool skipWatched)
    {
        var index = Episodes.FindIndex(item => item.Id == start);
        if (index < 0 || step is not (-1 or 1))
            return null;
        for (index += step; index >= 0 && index < Episodes.Count; index += step)
            if (!skipWatched || !Episodes[index].Watched)
                return Episodes[index];
        return null;
    }

    public QueueEpisode? AfterCompletion(Guid current, bool naturalEnd) =>
        naturalEnd && AutoAdvance ? Adjacent(current, 1, SkipWatched) : null;

    public PlaybackQueue Move(Guid id, int step)
    {
        var items = Episodes.ToList();
        var index = items.FindIndex(item => item.Id == id);
        var target = index + step;
        if (index < 0 || step is not (-1 or 1) || target < 0 || target >= items.Count)
            return this;
        (items[index], items[target]) = (items[target], items[index]);
        return this with { Episodes = items };
    }

    public PlaybackQueue Update(Guid id, double position, double? duration, bool naturalEnd) =>
        this with
        {
            Episodes = Episodes.Select(item => item.Id == id ? item with
            {
                PositionSeconds = naturalEnd ? 0 : LocalStateStore.ClampPosition(position),
                DurationSeconds = SafeDuration(duration) ?? item.DurationSeconds,
                Watched = naturalEnd || item.Watched
            } : item).ToList()
        };

    internal PlaybackQueue Durable(PlaybackQueue? previous, bool recordProgress)
    {
        var items = new List<QueueEpisode>();
        foreach (var item in (Episodes ?? []).Where(item => item?.Source is { Length: > 0 and <= 8192 })
            .Where(item => item.Id != Guid.Empty).DistinctBy(item => item.Id).Take(Limit))
        {
            if (PrivateInputs.DurableSource(item.Source) is not { } source)
                continue;
            var old = recordProgress ? item : previous?.Episodes.Find(entry => entry.Id == item.Id && entry.Source == source);
            items.Add(item with
            {
                Source = source,
                Title = PrivateInputs.StoredTitle(item.Title, source),
                Series = DiagnosticPrivacy.SafeText(item.Series, "") is { Length: > 0 } series ? series : null,
                SeasonNumber = item.SeasonNumber is > 0 ? item.SeasonNumber : null,
                EpisodeNumber = item.EpisodeNumber is > 0 ? item.EpisodeNumber : null,
                DurationSeconds = SafeDuration(item.DurationSeconds),
                PositionSeconds = LocalStateStore.ClampPosition(old?.PositionSeconds ?? 0),
                Watched = old?.Watched ?? false
            });
        }
        var title = DiagnosticPrivacy.SafeText(Title, "");
        return this with
        {
            Title = items.Count != 0 && title.Length > 0 ? title : null,
            Episodes = items,
            ActiveId = items.Exists(item => item.Id == ActiveId) ? ActiveId : null,
            Mode = Enum.IsDefined(Mode) ? Mode : PlaybackMode.Auto,
            Quality = Enum.IsDefined(Quality) ? Quality : VideoQuality.Auto
        };
    }

    public static double? SafeDuration(double? value) => value is > 0 && double.IsFinite(value.Value)
        ? LocalStateStore.ClampPosition(value.Value) : null;
}
