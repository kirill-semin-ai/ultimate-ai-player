using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

internal sealed record HistoryEntry(string Source, string Title, double PositionSeconds, DateTimeOffset PlayedAt,
    double? DurationSeconds = null, string? Episode = null)
{
    [JsonIgnore]
    public string Description
    {
        get
        {
            var date = PlayedAt.ToLocalTime().ToString("g", CultureInfo.GetCultureInfo("ru-RU"));
            var position = PositionSeconds >= 1 ? QueueEpisode.Clock(PositionSeconds) : null;
            return string.Join(" · ", new[] { Episode, date, position }.Where(value => !string.IsNullOrEmpty(value)));
        }
    }
}

internal sealed record LauncherState(
    PlayerSettings Settings, bool RememberModes, Dictionary<string, PlaybackMode> SiteModes, List<HistoryEntry> History,
    PlaybackQueue? Queue = null)
{
    public static LauncherState Default => new(new PlayerSettings(@"F:\mpv-AnimeJaNai"), false, [], []);
}

internal static partial class PrivateInputs
{
    public static string? Site(string source)
    {
        var host = WebAddress(source)?.IdnHost;
        if (host is null)
            return null;
        return host.ToLowerInvariant() switch
        {
            "m.youtube.com" or "www.youtube.com" or "youtu.be" => "youtube.com",
            "www.vimeo.com" or "player.vimeo.com" => "vimeo.com",
            "www.vk.com" => "vk.com",
            "www.vkvideo.ru" => "vkvideo.ru",
            "www.rutube.ru" => "rutube.ru",
            _ => host.ToLowerInvariant()
        };
    }

    public static bool TryProxy(string value, out string? proxy)
    {
        var uri = WebAddress(value.Trim());
        proxy = null;
        if (uri is null || uri.Scheme != Uri.UriSchemeHttp || uri.Port < 1 ||
            uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || value.Contains('?') || value.Contains('#'))
            return false;

        proxy = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    public static string? DurableSource(string source)
    {
        var uri = WebAddress(source);
        if (uri is null)
        {
            if (source.StartsWith(@"\\", StringComparison.Ordinal) || source.StartsWith("//", StringComparison.Ordinal))
                return null;
            return Path.IsPathFullyQualified(source) && !source.Any(char.IsControl) ? source : null;
        }

        if (!TryPublicParameters(uri, out var videoId))
            return null;

        // Durable entries are reconstructed from a provider's public identifier. Never write a
        // received URL, arbitrary query parameter, or metadata title to disk.
        var provider = Site(source);
        var path = uri.AbsolutePath.Trim('/');
        if (provider == "youtube.com")
        {
            if (uri.IdnHost.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
                videoId = path;
            else if (path.StartsWith("shorts/", StringComparison.Ordinal))
                videoId = path[7..];
            else if (!path.Equals("watch", StringComparison.Ordinal))
                return null;

            return videoId is not null && YouTubeId().IsMatch(videoId)
                ? $"https://www.youtube.com/watch?v={videoId}"
                : null;
        }

        if (uri.Query.Length != 0)
            return null;

        if (provider == "vimeo.com")
        {
            var number = path.StartsWith("video/", StringComparison.Ordinal) ? path[6..] : path;
            return VimeoId().IsMatch(number) ? $"https://vimeo.com/{number}" : null;
        }
        if (provider is "vk.com" or "vkvideo.ru" && VkId().IsMatch(path))
            return $"https://{provider}/{path}";
        if (provider == "rutube.ru" && RutubeId().IsMatch(path))
            return $"https://rutube.ru/{path}/";
        return null;
    }

    public static string DurableTitle(string source)
    {
        return WebAddress(source) is { } uri
            ? Site(source) == "youtube.com" ? $"YouTube · {uri.Query[3..]}" : $"{uri.IdnHost} · {uri.Segments.Last().TrimEnd('/')}"
            : Path.GetFileName(source);
    }

    public static string StoredTitle(string? title, string source)
    {
        // The raw extractor title can include input credentials or a URL. Store
        // only the sanitized caption and fall back to the canonical source label.
        return DiagnosticPrivacy.SafeText(title, DurableTitle(source));
    }

    public static string DisplayTitle(string? title, string source)
    {
        var text = string.IsNullOrWhiteSpace(title)
            ? WebAddress(source)?.IdnHost ?? Path.GetFileName(source)
            : title;
        return new string(text.Where(character => !char.IsControl(character)).Take(240).ToArray());
    }

    private static Uri? WebAddress(string source)
    {
        return Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
            uri.UserInfo.Length == 0 && !source.Any(char.IsControl)
            ? uri
            : null;
    }

    private static bool TryPublicParameters(Uri uri, out string? videoId)
    {
        videoId = null;
        if (!uri.IsDefaultPort || uri.Fragment.Length > 0)
            return false;

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = pair.Split('=', 2);
            if (fields.Length != 2)
                return false;
            switch (fields[0])
            {
                case "v" when videoId is null:
                    videoId = fields[1];
                    break;
                case "t":
                case "start":
                case "feature":
                case "si":
                case "pp":
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{11}\z", RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeId();

    [GeneratedRegex(@"\A[0-9]{1,12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VimeoId();

    [GeneratedRegex(@"\Avideo-?[0-9]{1,12}_[0-9]{1,12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VkId();

    [GeneratedRegex(@"\Avideo/[a-fA-F0-9]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RutubeId();
}

internal sealed class LocalStateStore(string directory)
{
    public const int HistoryLimit = 60;
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private string StatePath => Path.Combine(directory, "state.json");
    private string ConveniencePath => Path.Combine(directory, "convenience.json");

    private string RenderingPath => Path.Combine(directory, "rendering.json");

    public LauncherState LoadForStartup()
    {
        try
        {
            if (new[] { StatePath, ConveniencePath, RenderingPath }.Any(path =>
                !File.Exists(path) && File.Exists(path + ".recovery")))
                RepairConfiguration(CancellationToken.None, allowDefaults: false);
            return Load();
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            RepairConfiguration(CancellationToken.None, allowDefaults: false);
            return Load();
        }
    }

    public string RepairConfiguration(CancellationToken cancellationToken) =>
        RepairConfiguration(cancellationToken, allowDefaults: true);

    private string RepairConfiguration(CancellationToken cancellationToken, bool allowDefaults)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckDirectory();
        Directory.CreateDirectory(directory);
        using var writeLock = TakeLock();
        var restored = 0;
        var reset = 0;

        void Repair<T>(string path, Func<T> defaults) where T : class
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = path + ".recovery";
            CheckRegular(path);
            CheckRegular(snapshot);
            var damaged = false;
            try
            {
                if (ReadState<T>(path) is not null)
                {
                    if (allowDefaults)
                        SaveSnapshot(path, snapshot);
                    return;
                }
            }
            catch (Exception error) when (error is InvalidDataException or JsonException) { damaged = true; }
            if (!damaged && !File.Exists(snapshot))
                return;

            var previous = ReadSnapshot<T>(snapshot);
            if (previous is null && !allowDefaults)
                throw new InvalidDataException("Для повреждённой конфигурации нужна диагностика и восстановление.");
            // Keep unreadable user data locally. Never substitute defaults for an
            // access error or for healthy state in another part of the profile.
            var temp = Path.Combine(directory, $"repair-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (previous is not null)
                        file.Write(previous);
                    else
                        JsonSerializer.Serialize(file, defaults(), JsonOptions);
                    file.Flush(true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (damaged)
                    File.Replace(temp, path, Path.Combine(directory, $"damaged-{Guid.NewGuid():N}.json"));
                else
                    File.Move(temp, path);
                if (previous is null && File.Exists(snapshot))
                    File.Move(snapshot, Path.Combine(directory, $"damaged-{Guid.NewGuid():N}.recovery"));
                SaveSnapshot(path, snapshot);
                if (previous is null) reset++;
                else restored++;
            }
            finally { File.Delete(temp); }
        }

        Repair(StatePath, () => LauncherState.Default with { Settings = ManagedSetup.InitialSettings(directory) });
        Repair(ConveniencePath, () => new ConvenienceState(null, null, null, null));
        Repair(RenderingPath, () => new RenderingPreference(AiTargetResolution.Maximum));
        if (reset > 0)
            return $"Из локальной копии восстановлено файлов — {restored}. Для остальных повреждённых файлов ({reset}) применены исходные настройки. Повреждённые файлы сохранены локально.";
        return restored > 0 ? $"Конфигурация восстановлена из локальной копии ({restored})." : "Файлы конфигурации в порядке.";
    }

    private static void CheckRegular(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            Directory.Exists(path))
            throw new IOException("Файл конфигурации расположен по небезопасному пути.");
    }

    private void CheckDirectory()
    {
        // The OS can redirect LocalAppData. Validate the application-owned directory itself.
        var info = new DirectoryInfo(directory);
        if (info.LinkTarget is not null || info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Папка конфигурации содержит перенаправление.");
    }

    private static byte[]? ReadSnapshot<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        const int hashBytes = 32;
        if (stream.Length is <= hashBytes or > MaxBytes + hashBytes) return null;
        Span<byte> expected = stackalloc byte[hashBytes];
        stream.ReadExactly(expected);
        var json = new byte[(int)stream.Length - hashBytes];
        stream.ReadExactly(json);
        if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(json))) return null;
        try { return JsonSerializer.Deserialize<T>(json) is null ? null : json; }
        catch (JsonException) { return null; }
    }

    private void SaveSnapshot(string source, string target)
    {
        var temporary = Path.Combine(directory, $"backup-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (input.Length > MaxBytes) throw new InvalidDataException("Файл состояния слишком велик.");
                var json = new byte[(int)input.Length];
                input.ReadExactly(json);
                output.Write(SHA256.HashData(json));
                output.Write(json);
                output.Flush(true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public LauncherState Load()
    {
        CheckDirectory();
        var state = ReadState<LauncherState>(StatePath) ??
            LauncherState.Default with { Settings = ManagedSetup.InitialSettings(directory) };
        // 0.2.1 rewrites state.json without preserving new fields. Keep the
        // 0.3-only queue and track preferences independently across rollback.
        if (ReadState<ConvenienceState>(ConveniencePath) is { } convenience)
        {
            var settings = state.Settings ?? LauncherState.Default.Settings;
            state = state with
            {
                Queue = convenience.Queue,
                Settings = settings with
                {
                    PreferredAudioLanguage = convenience.AudioLanguage,
                    PreferredSubtitleLanguage = convenience.SubtitleLanguage,
                    SubtitlesEnabled = convenience.SubtitlesEnabled
                }
            };
        }
        // Older launchers rewrite both state.json and convenience.json. Keep the
        // opt-in rendering preference outside those files so it survives rollback.
        if (ReadState<RenderingPreference>(RenderingPath) is { } rendering)
            state = state with { Settings = (state.Settings ?? LauncherState.Default.Settings) with { AiTarget = rendering.AiTarget } };
        return Normalize(state);
    }

    private static T? ReadState<T>(string path) where T : class
    {
        try
        {
            CheckRegular(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxBytes)
                throw new InvalidDataException("Файл состояния слишком велик.");
            return JsonSerializer.Deserialize<T>(file) ?? throw new InvalidDataException("Файл состояния пуст.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public LauncherState SaveSettings(PlayerSettings settings, bool rememberModes) => Change(
        state => state with { Settings = settings, RememberModes = rememberModes }, saveConvenience: true);

    public LauncherState RememberMode(string host, PlaybackMode mode) => Change(state =>
    {
        if (state.RememberModes)
        {
            if (state.SiteModes.Count >= HistoryLimit && !state.SiteModes.ContainsKey(host))
                state.SiteModes.Remove(state.SiteModes.Keys.First());
            state.SiteModes[host] = mode;
        }
        return state;
    });

    public LauncherState AddHistory(string source, double seconds, DateTimeOffset playedAt, string? title = null,
        double? duration = null, string? episode = null)
    {
        var durable = PrivateInputs.DurableSource(source);
        if (durable is null)
            return Load();

        return Change(state =>
        {
            if (state.Settings.HistoryEnabled)
            {
                state.History.RemoveAll(item => item.Source == durable);
                state.History.Insert(0, new HistoryEntry(durable, PrivateInputs.StoredTitle(title, durable),
                    ClampPosition(seconds), playedAt, PlaybackQueue.SafeDuration(duration), DiagnosticPrivacy.SafeText(episode, "")));
            }
            return state;
        });
    }

    public LauncherState UpdatePosition(string durableSource, double seconds, DateTimeOffset playedAt, double? duration = null) => Change(state =>
    {
        var index = state.History.FindIndex(item => item.Source == durableSource && item.PlayedAt == playedAt);
        if (state.Settings.HistoryEnabled && index >= 0)
            state.History[index] = state.History[index] with
            {
                PositionSeconds = ClampPosition(seconds),
                DurationSeconds = PlaybackQueue.SafeDuration(duration) ?? state.History[index].DurationSeconds
            };
        return state;
    });

    public LauncherState SaveQueue(PlaybackQueue queue) =>
        Change(state => state with { Queue = queue.Durable(state.Queue, state.Settings.HistoryEnabled) },
            saveState: false, saveConvenience: true);

    public LauncherState SetTrackPreference(PlaybackTrackKind kind, string? language, bool enabled) => Change(state =>
        state with
        {
            Settings = kind == PlaybackTrackKind.Audio
                ? state.Settings with { PreferredAudioLanguage = language ?? state.Settings.PreferredAudioLanguage }
                : state.Settings with
                {
                    SubtitlesEnabled = enabled,
                    PreferredSubtitleLanguage = language ?? state.Settings.PreferredSubtitleLanguage
                }
        }, saveState: false, saveConvenience: true);

    public LauncherState RemoveHistory(string source) => Change(state =>
    {
        state.History.RemoveAll(item => item.Source == source);
        return state;
    });

    public LauncherState ClearHistory() => Change(state =>
    {
        state.History.Clear();
        return state;
    });

    public static double ClampPosition(double seconds) =>
        double.IsFinite(seconds) ? Math.Clamp(seconds, 0, TimeSpan.MaxValue.TotalSeconds - 1) : 0;

    private LauncherState Change(Func<LauncherState, LauncherState> change, bool saveState = true, bool saveConvenience = false)
    {
        CheckDirectory();
        Directory.CreateDirectory(directory);
        using var writeLock = TakeLock();
        var existing = Load();
        var state = Normalize(change(existing));
        var convenience = new ConvenienceState(state.Queue, state.Settings.PreferredAudioLanguage,
            state.Settings.PreferredSubtitleLanguage, state.Settings.SubtitlesEnabled);
        if (saveConvenience || !File.Exists(ConveniencePath) && convenience != new ConvenienceState(null, null, null, null))
            SaveState(ConveniencePath, convenience);
        if (state.Settings.AiTarget != existing.Settings.AiTarget)
            SaveState(RenderingPath, new RenderingPreference(state.Settings.AiTarget));
        if (saveState)
            SaveState(StatePath, state with
            {
                Queue = null,
                Settings = state.Settings with
                {
                    PreferredAudioLanguage = null,
                    PreferredSubtitleLanguage = null,
                    SubtitlesEnabled = null,
                    AiTarget = AiTargetResolution.Maximum
                }
            });
        return state;
    }

    private void SaveState<T>(string path, T state)
    {
        var temporary = Path.Combine(directory, $"state-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, state, JsonOptions);
                if (file.Length > MaxBytes)
                    throw new InvalidDataException("Файл состояния слишком велик.");
                file.Flush(flushToDisk: true);
            }
            // A cleared history or removed queue entry must not survive in an old snapshot.
            var snapshot = path + ".recovery";
            CheckRegular(path);
            CheckRegular(snapshot);
            File.Delete(snapshot);
            File.Move(temporary, path, overwrite: true);
            SaveSnapshot(path, snapshot);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record RenderingPreference(AiTargetResolution AiTarget);
    private sealed record ConvenienceState(PlaybackQueue? Queue, string? AudioLanguage, string? SubtitleLanguage, bool? SubtitlesEnabled);

    private FileStream TakeLock()
    {
        CheckDirectory();
        var lockPath = Path.Combine(directory, "state.lock");
        CheckRegular(lockPath);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 7)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    private static LauncherState Normalize(LauncherState state)
    {
        var settings = state.Settings ?? LauncherState.Default.Settings;
        settings = settings with
        {
            PlayerRoot = string.IsNullOrWhiteSpace(settings.PlayerRoot) ? LauncherState.Default.Settings.PlayerRoot : settings.PlayerRoot,
            AiTarget = Enum.IsDefined(settings.AiTarget) ? settings.AiTarget : AiTargetResolution.Maximum,
            Mode = Enum.IsDefined(settings.Mode) ? settings.Mode : PlaybackMode.Auto,
            Quality = Enum.IsDefined(settings.Quality) ? settings.Quality : VideoQuality.Auto,
            Proxy = settings.Proxy is not null && PrivateInputs.TryProxy(settings.Proxy, out var proxy) ? proxy : null
        };
        var modes = (state.SiteModes ?? []).Where(entry =>
            entry.Key.Length <= 253 && Uri.CheckHostName(entry.Key) != UriHostNameType.Unknown && Enum.IsDefined(entry.Value))
            .Take(HistoryLimit).ToDictionary();
        var history = (state.History ?? []).Where(item => item?.Source is { Length: > 0 and <= 8192 })
            .Select(item => (Entry: item, Source: PrivateInputs.DurableSource(item.Source)))
            .Where(item => item.Source is not null)
            .OrderByDescending(item => item.Entry.PlayedAt)
            .DistinctBy(item => item.Source)
            .Take(HistoryLimit)
            .Select(item => new HistoryEntry(item.Source!, PrivateInputs.StoredTitle(item.Entry.Title, item.Source!),
                ClampPosition(item.Entry.PositionSeconds), item.Entry.PlayedAt,
                PlaybackQueue.SafeDuration(item.Entry.DurationSeconds), DiagnosticPrivacy.SafeText(item.Entry.Episode, "")))
            .ToList();
        return new LauncherState(settings, state.RememberModes, modes, history, state.Queue?.Durable(null, recordProgress: true));
    }
}
