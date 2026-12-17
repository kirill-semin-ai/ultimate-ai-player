using UltimateAiPlayer.Core;
using UltimateAiPlayer.Windows;
using UltimateAiPlayer.Browser;
using System.Text;

var assertions = 0;
void Verify(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
    assertions++;
}

const string watch = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
Verify(PrivateInputs.DurableSource("https://youtu.be/dQw4w9WgXcQ?t=43") == watch, "Short YouTube URLs canonicalize.");
Verify(PrivateInputs.DurableSource(watch + "&si=tracking-value") == watch, "Tracking parameters are discarded.");
Verify(PrivateInputs.DurableSource(watch + "&token=synthetic-secret") is null, "Credentialed player URLs stay in memory.");
Verify(PrivateInputs.DurableSource(watch + "&v=AAAAAAAAAAA") is null, "Ambiguous video IDs do not persist.");
Verify(PrivateInputs.DurableSource("https://vimeo.com/123456/unlisted-hash") is null, "Private Vimeo routes do not persist.");
Verify(PrivateInputs.DurableSource("https://vkvideo.ru/video-1234_5678") == "https://vkvideo.ru/video-1234_5678",
    "Public VK video IDs persist.");
Verify(PrivateInputs.DurableSource("https://rutube.ru/video/0123456789abcdef0123456789abcdef/") is not null,
    "Public Rutube video IDs persist.");
Verify(PrivateInputs.DurableSource("https://media.example/video.mp4") is null, "Unclassified external URLs stay in memory.");
Verify(PrivateInputs.DurableSource("https://user:synthetic-secret@www.youtube.com/watch?v=dQw4w9WgXcQ") is null,
    "User info is never persisted.");
Verify(PrivateInputs.DurableSource(@"\\server\share\media.mkv") is null, "UNC locations do not persist.");
Verify(PrivateInputs.Site("https://m.youtube.com/watch?v=dQw4w9WgXcQ") == PrivateInputs.Site(watch),
    "Standard provider aliases share settings.");
Verify(PrivateInputs.TryProxy("http://127.0.0.1:3128/", out var proxy) && proxy == "http://127.0.0.1:3128",
    "Explicit proxy host and port are normalized.");
Verify(!PrivateInputs.TryProxy("https://localhost:3128", out _), "Unsupported TLS upstream proxy addresses are rejected.");
Verify(!PrivateInputs.TryProxy("http://user:synthetic-secret@localhost", out _), "Authenticated proxy URLs are rejected.");
Verify(!PrivateInputs.TryProxy("http://localhost/path", out _), "A proxy cannot carry arbitrary path tokens.");
Verify(!PrivateInputs.TryProxy("https://localhost/?token=synthetic-secret", out _), "A proxy cannot carry query tokens.");

var english = new AdaptiveAudioOption("en-1", "English", "en");
var englishLower = english with { Id = "en-2" };
var russian = new AdaptiveAudioOption("ru", "Russian", "ru");
var highVariant = new AdaptiveVideoOption("high", 1920, 1080, 2_000_000, "avc1", [english], "SDR");
var lowVariant = new AdaptiveVideoOption("low", 1280, 720, 1_000_000, "avc1", [englishLower], "SDR");
var adaptive = new AdaptiveMediaCatalog(AdaptiveManifestKind.Hls, [highVariant, lowVariant]);
Verify(AdaptiveStart.Automatic(adaptive, VideoQuality.Auto) is { VideoId: null, AudioId: null },
    "Quick launch keeps all resolutions when the only audio choice is equivalent across variants.");
Verify(AdaptiveStart.Automatic(adaptive, VideoQuality.P720) is { VideoId: "low", AudioId: null },
    "Quick launch honors the preferred resolution without forcing a different audio track.");
Verify(AdaptiveStart.Automatic(adaptive, VideoQuality.P480) is null,
    "The chooser is retained if no available resolution fits the selected limit.");
var indexedDash = adaptive with { Kind = AdaptiveManifestKind.Dash, RequiresSingleVideoStartup = true };
Verify(AdaptiveStart.Automatic(indexedDash, VideoQuality.P720) is { VideoId: null, KeepQualityPreference: true },
    "Indexed DASH quick launch keeps the limit and leaves compatible encodings available to the launcher.");
Verify(AdaptiveStart.Automatic(indexedDash with { Video = [highVariant, lowVariant,
        lowVariant with { Id = "low-alt", Audio = [russian] }] }, VideoQuality.P720) is null,
    "The indexed DASH chooser appears when alternate encodings can change the audio choice.");
Verify(AdaptiveStart.Automatic(adaptive with { Video = [highVariant with { VideoRange = "PQ" }, lowVariant] },
    VideoQuality.Auto) is null, "Mixed HDR and SDR require an explicit stream choice.");
Verify(AdaptiveStart.Automatic(adaptive with { Video = [highVariant with { Audio = [english, russian] }, lowVariant] },
    VideoQuality.Auto) is null, "Multiple audio tracks on an eligible variant require a chooser.");
Verify(AdaptiveStart.Automatic(adaptive with { Video = [highVariant with { Audio = [russian] }, lowVariant] },
    VideoQuality.Auto) is null, "Changing video could change the language, so quick launch does not guess.");
Verify(AdaptiveStart.Automatic(adaptive with { Video = [highVariant with { Audio = [] }, lowVariant] },
    VideoQuality.Auto) is null, "A mix of implicit and declared audio stays in the chooser.");
Verify(AdaptiveStart.Automatic(adaptive with { Video = [highVariant with { Audio = [] }, lowVariant with { Audio = [] }] },
    VideoQuality.Auto) is { VideoId: null, AudioId: null }, "Rendition sets with no alternate audio start directly.");

var directory = Path.Combine(Path.GetTempPath(), "ultimate-ai-ui-" + Guid.NewGuid().ToString("N"));
try
{
    var store = new LocalStateStore(directory);
    var settings = store.Load().Settings;
    Verify(settings.PlayerRoot == @"F:\mpv-AnimeJaNai" && settings.Quality == VideoQuality.Auto &&
        settings.AiTarget == AiTargetResolution.Maximum, "Clean install defaults preserve the full approved path.");
    var flags = settings with { Mode = PlaybackMode.Anime, Quality = VideoQuality.P1080, AiTarget = AiTargetResolution.Qhd, Proxy = proxy };
    Verify(store.SaveSettings(flags, rememberModes: true).Settings == flags, "Settings persist atomically.");
    Verify(store.RememberMode("youtube.com", PlaybackMode.Original).SiteModes["youtube.com"] == PlaybackMode.Original,
        "An explicit choice is remembered for a host.");
    Verify(store.Load().Settings is { Quality: VideoQuality.P1080, AiTarget: AiTargetResolution.Qhd },
        "Source quality and AI target persist independently.");
    var when = DateTimeOffset.Parse("2026-01-01T00:00:00.0000000Z");
    var localPath = Path.Combine(directory, "Фильм.mkv");
    store.AddHistory(localPath, 250, when);
    store.AddHistory(watch + "&si=tracking-value", 50, when.AddSeconds(1));
    store.AddHistory(watch + "&token=synthetic-secret", 1, when.AddSeconds(2));
    store.UpdatePosition(watch, 100, when.AddSeconds(1));
    Verify(store.Load().History is [var online, var local] && local.Source == localPath && online.PositionSeconds == 100,
        "Safe history entries survive a new load and preserve position.");
    var onDisk = File.ReadAllText(Path.Combine(directory, "state.json"));
    Verify(!onDisk.Contains("synthetic-secret", StringComparison.Ordinal)
        && !onDisk.Contains("tracking-value", StringComparison.Ordinal), "The state file omits both authorization and tracking data.");
    store.AddHistory(watch, 30, when.AddSeconds(3));
    store.UpdatePosition(watch, 110, when.AddSeconds(1));
    Verify(store.Load().History[0].PositionSeconds == 30, "An old session cannot overwrite a more recent visit.");
    store.RemoveHistory(watch);
    store.UpdatePosition(watch, 110, when.AddSeconds(3));
    Verify(store.Load().History.Count == 1, "A position checkpoint cannot recreate a removed entry.");
    await Task.WhenAll(
        Task.Run(() => store.RememberMode("vimeo.com", PlaybackMode.Cinema)),
        Task.Run(() => new LocalStateStore(directory).RememberMode("rutube.ru", PlaybackMode.Auto)));
    Verify(store.Load().SiteModes is { Count: 3 }, "Independent state writers preserve unrelated changes.");
    store.SaveSettings(flags with { HistoryEnabled = false }, rememberModes: false);
    store.AddHistory(watch, 42, when.AddSeconds(4));
    store.RememberMode("vk.com", PlaybackMode.Cinema);
    Verify(store.Load() is { History.Count: 1, SiteModes.Count: 3 }, "Opt-outs prevent new history and preference writes.");
    Verify(store.ClearHistory().History.Count == 0, "History clears independently of preferences.");
    Verify(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Updates do not leave temporary state files.");

    var first = new QueueEpisode(Guid.NewGuid(), localPath, "Оригинал", SeasonNumber: 1, EpisodeNumber: 1);
    var watched = new QueueEpisode(Guid.NewGuid(), watch, "Эпизод 2", SeasonNumber: 1, EpisodeNumber: 2, Watched: true);
    var third = new QueueEpisode(Guid.NewGuid(), "https://vimeo.com/123456", "Эпизод 3", SeasonNumber: 1, EpisodeNumber: 3);
    var volatileEpisode = new QueueEpisode(Guid.NewGuid(), "https://video.example/media?signature=fixture-secret", "Signed link");
    var queue = new PlaybackQueue("Первый сезон", [first, watched, third, volatileEpisode], first.Id,
        PlaybackMode.Cinema, VideoQuality.P1440, AutoAdvance: true, SkipWatched: true);
    Verify(queue.AfterCompletion(first.Id, naturalEnd: false) is null &&
        queue.AfterCompletion(first.Id, naturalEnd: true)?.Id == third.Id,
        "Only a natural finish advances and the queue can skip watched episodes.");
    Verify((queue with { AutoAdvance = false }).AfterCompletion(first.Id, naturalEnd: true) is null,
        "The automatic transition can be turned off.");
    Verify(queue.Move(third.Id, -1).Episodes[1].Id == third.Id &&
        queue.Move(first.Id, -1).Episodes[0].Id == first.Id, "Manual ordering is bounded.");
    var checkpoint = queue.Update(first.Id, 32, 60, naturalEnd: false);
    store.SaveQueue(checkpoint);
    Verify(store.Load().Queue?.Episodes[0].PositionSeconds == 0,
        "Opting out of history records no new persisted playback events even with a saved queue.");
    store.SaveSettings(flags, rememberModes: true);
    store.SaveQueue(checkpoint);
    var reloaded = new LocalStateStore(directory).Load().Queue;
    Verify(reloaded is { Title: "Первый сезон", Mode: PlaybackMode.Cinema, Quality: VideoQuality.P1440,
        Episodes.Count: 3, SkipWatched: true } && reloaded.ResumeEpisode() is { PositionSeconds: 32, DurationSeconds: 60, EpisodeNumber: 1 },
        "Reload keeps ordered eligible sources, episode progress and queue preferences.");
    var convenienceFile = Path.Combine(directory, "convenience.json");
    Verify(!File.ReadAllText(convenienceFile).Contains("fixture-secret", StringComparison.Ordinal),
        "The queue file omits unclassified signed sources.");
    var completedQueue = reloaded!.Update(first.Id, 60, 60, naturalEnd: true);
    Verify(completedQueue.Episodes[0] is { Watched: true, PositionSeconds: 0 } &&
        completedQueue.ResumeEpisode()?.Id == third.Id, "Watched episodes resume at the next unfinished entry.");
    Verify(store.SetTrackPreference(PlaybackTrackKind.Audio, "ja", enabled: true).Settings.PreferredAudioLanguage == "ja" &&
        store.SetTrackPreference(PlaybackTrackKind.Subtitle, null, enabled: false).Settings is
            { PreferredAudioLanguage: "ja", SubtitlesEnabled: false },
        "Track preferences update independently and subtitle disabling persists.");
    var legacy = Path.Combine(directory, "state.json");
    Verify(!File.ReadAllText(legacy).Contains("\"Queue\"", StringComparison.Ordinal) &&
        !File.ReadAllText(legacy).Contains("\"PreferredAudioLanguage\"", StringComparison.Ordinal),
        "New convenience fields are isolated from the file rewritten by 0.2.1.");
    var savedConvenience = File.ReadAllBytes(convenienceFile);
    File.WriteAllText(legacy, """
        {"Settings":{"PlayerRoot":"F:\\mpv-AnimeJaNai","Mode":3,"Quality":720,"HistoryEnabled":true},
         "RememberModes":false,"SiteModes":{},"History":[]}
        """);
    var afterRollbackUse = store.Load();
    Verify(afterRollbackUse.Settings.AiTarget == AiTargetResolution.Qhd, "AI target survives an old launcher writing settings.");
    var renderingFile = Path.Combine(directory, "rendering.json");
    File.WriteAllText(renderingFile, """{"AiTarget":999}""");
    Verify(store.Load().Settings.AiTarget == AiTargetResolution.Maximum, "Unknown AI target preserves the full approved path.");
    File.Delete(renderingFile);
    Verify(store.Load().Settings.AiTarget == AiTargetResolution.Maximum, "Existing installations without an AI target retain maximum quality.");
    Verify(afterRollbackUse.Settings is { Mode: PlaybackMode.Original, Quality: VideoQuality.P720, PreferredAudioLanguage: "ja" }
        && afterRollbackUse.Queue?.ResumeEpisode() is { PositionSeconds: 32, EpisodeNumber: 1 }
        && File.ReadAllBytes(convenienceFile).SequenceEqual(savedConvenience),
        "An older launcher's rewrite of settings and history preserves and merges the 0.3 queue and tracks.");
    store.SaveSettings(store.Load().Settings with { AiTarget = AiTargetResolution.Adaptive }, rememberModes: false);
    Verify(new LocalStateStore(directory).LoadForStartup().Settings.AiTarget == AiTargetResolution.Adaptive,
        "An explicit performance-adaptive preference survives restart.");
}
finally
{
    if (Directory.Exists(directory))
        Directory.Delete(directory, recursive: true);
}

var repairProfile = Directory.CreateTempSubdirectory("ultimate-ai-configuration-");
try
{
    var store = new LocalStateStore(repairProfile.FullName);
    var flags = LauncherState.Default.Settings with { AiTarget = AiTargetResolution.Qhd, Quality = VideoQuality.P720 };
    store.SaveSettings(flags, rememberModes: true);
    store.AddHistory(watch, 53, DateTimeOffset.UtcNow);
    var path = Path.Combine(repairProfile.FullName, "state.json");
    var original = File.ReadAllBytes(path);
    File.WriteAllText(path, "{incomplete");
    var loaded = new LocalStateStore(repairProfile.FullName).LoadForStartup();
    Verify(loaded.Settings == flags && loaded.History.Single().PositionSeconds == 53 &&
        File.ReadAllBytes(path).SequenceEqual(original), "Restart restores the last saved configuration byte for byte.");
    store.ClearHistory();
    Verify(!File.ReadAllText(path + ".recovery").Contains("dQw4w9WgXcQ"), "Removing private history also replaces the recovery copy.");
    var rendering = Path.Combine(repairProfile.FullName, "rendering.json");
    File.Delete(rendering);
    _ = store.RepairConfiguration(default);
    Verify(store.Load().Settings.AiTarget == AiTargetResolution.Qhd, "Explicit repair recovers a missing preference file.");
    File.WriteAllText(path, "broken-state");
    var invalidSnapshot = File.ReadAllBytes(path + ".recovery");
    invalidSnapshot[0] ^= 1;
    File.WriteAllBytes(path + ".recovery", invalidSnapshot);
    try { store.LoadForStartup(); throw new InvalidOperationException("Startup accepted a corrupt snapshot."); }
    catch (InvalidDataException) { }
    Verify(File.ReadAllText(path) == "broken-state", "A checksum mismatch blocks automatic configuration replacement.");
    try { store.RepairConfiguration(new CancellationToken(true)); throw new InvalidOperationException("Repair ignored cancellation."); }
    catch (OperationCanceledException) { }
    Verify(File.ReadAllText(path) == "broken-state", "Cancelled repair leaves user configuration intact.");
    var outcome = store.RepairConfiguration(default);
    Verify(outcome.Contains("Повреждённые файлы") && store.Load().Settings.AiTarget == AiTargetResolution.Qhd &&
        repairProfile.EnumerateFiles("damaged-*.json").Any(file => File.ReadAllText(file.FullName) == "broken-state"),
        "Repair preserves unreadable bytes, initializes only the damaged part and reports incomplete recovery.");
    Verify(store.RepairConfiguration(default) == "Файлы конфигурации в порядке.", "Repeated configuration repair is idempotent.");
    if (!OperatingSystem.IsWindows())
    {
        var victim = Path.Combine(repairProfile.FullName, "untouched.txt");
        File.WriteAllText(victim, "untouched");
        File.Delete(rendering);
        File.CreateSymbolicLink(rendering, victim);
        try { store.RepairConfiguration(default); throw new InvalidOperationException("Repair followed a symbolic link."); }
        catch (IOException) { }
        Verify(File.ReadAllText(victim) == "untouched", "Repair refuses redirected configuration without touching its target.");
    }
}
finally { repairProfile.Delete(recursive: true); }

var error = new PlaybackFailure("IPC_COMMAND_REJECTED", "Управление плеером", "MpvCommandException",
    "Плеер отклонил команду.", "Проверьте установленную версию плеера.", 17, "load-script",
    [.. Enumerable.Range(1, 20).Select(index => $"Событие {index:00}"),
        "Authorization: Bearer fake-token", "https://example.com/?signature=synthetic-secret"]);
var report = DiagnosticPrivacy.Report(
    [new DiagnosticItem("mpv", "3.13.0"),
     new DiagnosticItem("Внешний статус", @"Не удалось прочитать F:\Users\private-title.mkv"),
     new DiagnosticItem("Сеть", "https://example.com/?token=synthetic-secret"),
     new DiagnosticItem("Посторонний пользователь", "Имя: private-user@example.com")], error);
Verify(report.Contains("3.13.0", StringComparison.Ordinal) && !report.Contains("fake-token", StringComparison.Ordinal)
    && !report.Contains("private-title", StringComparison.Ordinal) && !report.Contains("synthetic-secret", StringComparison.Ordinal)
    && !report.Contains("private-user", StringComparison.Ordinal),
    "Diagnostic export retains a version and drops personal data, private paths, authentication, and signed URLs.");
using var reportJson = System.Text.Json.JsonDocument.Parse(report);
using var clipboardJson = System.Text.Json.JsonDocument.Parse(DiagnosticPrivacy.CopyText(error));
var build = typeof(PlayerSettings).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+')[0];
Verify(reportJson.RootElement.GetProperty("Version").GetString() == build &&
    clipboardJson.RootElement.GetProperty("Version").GetString() == build, "Diagnostic exports match the build version.");
var lastError = reportJson.RootElement.GetProperty("LastError");
Verify(lastError.GetProperty("Code").GetString() == "IPC_COMMAND_REJECTED"
    && lastError.GetProperty("Stage").GetString() == "Управление плеером"
    && lastError.GetProperty("ExceptionType").GetString() == "MpvCommandException"
    && lastError.GetProperty("ExitCode").GetInt32() == 17
    && lastError.GetProperty("IpcCommand").GetString() == "load-script"
    && lastError.GetProperty("Recommendation").GetString()!.Contains("версию плеера", StringComparison.Ordinal),
    "Structured diagnostics preserve code, stage, type, exit code, IPC command, and guidance.");
Verify(lastError.GetProperty("Events").GetArrayLength() == 14
    && lastError.GetProperty("Events")[0].GetString() == "Событие 07",
    "Diagnostics trim the journal to the last 16 entries and remove sensitive events.");
Verify(clipboardJson.RootElement.GetProperty("LastError").GetRawText() == lastError.GetRawText(),
    "Clipboard serializes the same redacted error as report export.");
Verify(DiagnosticPrivacy.Items([], error).Any(item => item == new DiagnosticItem("Команда IPC", "load-script")),
    "Diagnostics screen includes the failing IPC command.");
Verify(BrowserWire.ParseLink(Encoding.UTF8.GetBytes("""{"url":"https://example.com/play?q=one"}""")) ==
    "https://example.com/play?q=one", "Native Messaging accepts a URL-only request.");
foreach (var invalid in new[]
{
    """{"url":"file:///C:/Windows/system32/cmd.exe"}""", """{"url":"https://user:fixture@example.com/"}""",
    """{"url":"https://example.com/","args":"--script=unexpected"}""",
    """{"url":"https://example.com/","url":"https://other.example/"}""", """{"url":"https://example.com/\u000A--script=unexpected"}"""
})
    Verify(BrowserWire.ParseLink(Encoding.UTF8.GetBytes(invalid)) is null, "Native Messaging rejects invalid or injected requests.");
using var framed = new MemoryStream();
await BrowserWire.WriteAsync(framed, new { url = "https://example.com/" }, CancellationToken.None);
framed.Position = 0;
Verify(await BrowserWire.ReadAsync(framed, CancellationToken.None) is { } frame &&
    BrowserWire.ParseLink(frame) == "https://example.com/", "Native Messaging frames round-trip with the bounded protocol.");
Verify(await BrowserWire.ReadAsync(new MemoryStream([0, 0, 2, 0]), CancellationToken.None) is null,
    "Oversize frames are refused before allocating their body.");
Console.WriteLine($"UI state tests passed. Assertions: {assertions}.");
