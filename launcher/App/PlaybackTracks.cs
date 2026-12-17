using System.Globalization;
using System.Text.Json;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal static class PlaybackTracks
{
    public static IReadOnlyList<PlaybackTrack> Parse(JsonElement tracks, IReadOnlyList<MediaSubtitle>? deferred = null)
    {
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        if (deferred is not null)
            for (var i = 0; i < deferred.Count; i++)
                pending.TryAdd(TrackAddress(deferred[i]), i + 1);

        var selected = new HashSet<int>();
        var result = new List<PlaybackTrack>();
        foreach (var track in EnumerateTracks(tracks))
        {
            var kind = MpvObservation.String(track, "type") switch
            {
                "audio" => PlaybackTrackKind.Audio,
                "sub" => PlaybackTrackKind.Subtitle,
                _ => (PlaybackTrackKind?)null
            };
            if (kind is null || MpvObservation.Int(track, "id") is not (> 0 and var id))
                continue;
            var isSelected = MpvObservation.Get(track, "selected").ValueKind == JsonValueKind.True;
            if (kind == PlaybackTrackKind.Subtitle &&
                MpvObservation.String(track, "external-filename") is { } source &&
                pending.TryGetValue(source, out var deferredId))
            {
                if (isSelected) selected.Add(deferredId);
                continue;
            }
            var language = NormalizeLanguage(MpvObservation.String(track, "lang"));
            var title = SafeTitle(MpvObservation.String(track, "title"));
            result.Add(new PlaybackTrack(id, kind.Value, language, title, isSelected));
            if (result.Count == 128)
                break;
        }
        if (deferred is not null)
            for (var i = 0; i < deferred.Count; i++)
            {
                var id = i + 1;
                var subtitle = deferred[i];
                if (pending[TrackAddress(subtitle)] == id)
                    result.Add(new PlaybackTrack(id, PlaybackTrackKind.Subtitle, NormalizeLanguage(subtitle.Language),
                        null, selected.Contains(id)) { Deferred = true });
            }
        return result;
    }

    public static async Task ApplyPreferencesAsync(MpvIpc ipc, PlayerSettings settings, CancellationToken ct,
        IReadOnlyList<MediaSubtitle>? deferred = null, Func<int, CancellationToken, Task<bool>>? selectDeferred = null)
    {
        if (settings.PreferredAudioLanguage is null && settings.PreferredSubtitleLanguage is null && settings.SubtitlesEnabled is null)
            return;

        var tracks = Parse(await ipc.PropertyAsync("track-list", ct), deferred);
        if (Preferred(tracks, PlaybackTrackKind.Audio, settings.PreferredAudioLanguage) is { Selected: false } audio)
            await TrySelectAsync(ipc, PlaybackTrackKind.Audio, audio.Id, ct);
        if (settings.SubtitlesEnabled == false)
        {
            await TrySelectAsync(ipc, PlaybackTrackKind.Subtitle, null, ct);
            return;
        }
        var subtitle = Preferred(tracks, PlaybackTrackKind.Subtitle, settings.PreferredSubtitleLanguage);
        if (subtitle is null && settings.SubtitlesEnabled == true && settings.PreferredSubtitleLanguage is null)
        {
            var subtitles = tracks.Where(track => track.Kind == PlaybackTrackKind.Subtitle);
            subtitle = subtitles.FirstOrDefault(track => track.Selected) ?? subtitles.FirstOrDefault();
        }
        if (subtitle is { Selected: false })
        {
            if (subtitle.Deferred && selectDeferred is not null)
                await selectDeferred(subtitle.Id, ct);
            else
                await TrySelectAsync(ipc, PlaybackTrackKind.Subtitle, subtitle.Id, ct);
        }
    }

    internal static PlaybackTrack? Preferred(IReadOnlyList<PlaybackTrack> tracks, PlaybackTrackKind kind, string? requested)
    {
        var normalized = NormalizeLanguage(requested);
        if (normalized is null)
            return null;
        var candidates = tracks.Where(t => t.Kind == kind && t.Language is not null);
        return candidates.FirstOrDefault(t => t.Language == normalized) ??
            candidates.FirstOrDefault(t => t.Language!.Split('-', 2)[0] == normalized.Split('-', 2)[0]);
    }

    public static async Task<bool> SelectExistingAsync(MpvIpc ipc, PlaybackTrackKind kind, int? id, CancellationToken ct)
    {
        try
        {
            if (id is not null && !Parse(await ipc.PropertyAsync("track-list", ct)).Any(t => t.Kind == kind && t.Id == id))
                return false;
            return await TrySelectAsync(ipc, kind, id, ct);
        }
        catch (Exception ex) when (ex is MpvCommandException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    public static async Task<int?> LoadDeferredAsync(MpvIpc ipc, MediaSubtitle subtitle,
        Func<string, CancellationToken, Task> prefetch, CancellationToken ct)
    {
        if (subtitle.PlaybackUrl is not { } address)
            return null;
        try
        {
            var nativeId = await FindDeferredAsync(ipc, address, ct);
            if (nativeId is not null)
                return nativeId;
            // mpv can block control commands while opening subtitles. Only
            // give it the guarded URL after the download has completed.
            await prefetch(address, ct);
            await ipc.SendAsync(ct, "sub-add", address, "auto", "", subtitle.Language);
            return await FindDeferredAsync(ipc, address, ct);
        }
        catch (Exception error) when (error is MpvCommandException or IOException or ObjectDisposedException or ResolveException)
        {
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    private static string TrackAddress(MediaSubtitle subtitle) => subtitle.PlaybackUrl ?? subtitle.Url;

    private static async Task<int?> FindDeferredAsync(MpvIpc ipc, string url, CancellationToken ct)
    {
        foreach (var track in EnumerateTracks(await ipc.PropertyAsync("track-list", ct)))
            if (MpvObservation.String(track, "type") == "sub" &&
                MpvObservation.String(track, "external-filename") == url &&
                MpvObservation.Int(track, "id") is > 0 and var id)
                return id;
        return null;
    }

    private static IEnumerable<JsonElement> EnumerateTracks(JsonElement tracks) =>
        tracks.ValueKind == JsonValueKind.Array ? tracks.EnumerateArray() : [];

    private static async Task<bool> TrySelectAsync(MpvIpc ipc, PlaybackTrackKind kind, int? id, CancellationToken ct)
    {
        try
        {
            await ipc.SendAsync(ct, "set_property", kind == PlaybackTrackKind.Audio ? "aid" : "sid", (object?)id ?? "no");
            return true;
        }
        catch (MpvCommandException) when (kind == PlaybackTrackKind.Subtitle && id is null)
        {
            // The sid property can be unavailable when the file has no loaded subtitle tracks.
            var tracks = Parse(await ipc.PropertyAsync("track-list", ct));
            return !tracks.Any(track => track is { Kind: PlaybackTrackKind.Subtitle, Selected: true });
        }
        catch (MpvCommandException) { return false; }
    }

    internal static string? NormalizeLanguage(string? language)
    {
        var tag = language?.Trim().ToLowerInvariant().Replace('_', '-');
        if (string.IsNullOrEmpty(tag) || tag.Length > 24 || tag.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            return null;
        var parts = tag.Split('-', 2);
        var baseLanguage = parts[0] switch
        {
            "eng" => "en", "rus" => "ru", "jpn" => "ja", "zho" or "chi" => "zh", "kor" => "ko",
            "spa" => "es", "fra" or "fre" => "fr", "deu" or "ger" => "de", "ita" => "it",
            "por" => "pt", "ukr" => "uk", "ara" => "ar", "tur" => "tr", "hin" => "hi",
            "und" or "mul" or "zxx" => null,
            _ => parts[0].Length is 2 or 3 && parts[0].All(char.IsAsciiLetter) ? parts[0] : null
        };
        return baseLanguage is null || parts.Length == 1 ? baseLanguage : $"{baseLanguage}-{parts[1]}";
    }

    private static string? SafeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.IndexOfAny(['/', '\\', '@', '?', '=']) >= 0 ||
            text.Contains("bearer ", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cookie", StringComparison.OrdinalIgnoreCase))
            return null;
        var title = new string(text.Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            .Take(96).ToArray()).Trim();
        return title.Length == 0 ? null : title;
    }
}
