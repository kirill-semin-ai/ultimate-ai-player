using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.Playback.Tests;

// Explicit desktop experiment. Reuse the real player/session guards, models,
// renderer and VO trace. The loopback-only address policy lives in the test host.
internal static partial class NativeRelayBenchmark
{
    private const int WarmupSeconds = 10;
    private const int StartTimeoutSeconds = 95;

    [GeneratedRegex(@"^http://127\.0\.0\.1:[1-9][0-9]*/playback/[a-f0-9]{48}$", RegexOptions.CultureInvariant)]
    private static partial Regex RelayAddress();

    internal static async Task<int> RunAsync(string[] args, bool localControl = false, bool publisherControl = false)
    {
        if (args is not [var app, var testPlayer, var source, var profile, var secondsText, var evidence] ||
            !OperatingSystem.IsWindows() ||
            !int.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 2 or > 600 ||
            profile is not ("Cinema" or "Anime" or "Original") ||
            (!localControl && !publisherControl &&
             (!RelayAddress().IsMatch(source) || !Uri.TryCreate(source, UriKind.Absolute, out _))))
        {
            Console.Error.WriteLine("Usage: --native-relay|--native-local-control|--native-publisher-control <checked app folder> <isolated mpv root> <relay URL or verified local clip> <Cinema|Anime|Original> <steady seconds> <new evidence folder>");
            return 2;
        }

        try
        {
            RequireIsolatedAccount(testPlayer);
            if (localControl || publisherControl)
                source = CheckLocalControl(source);
            if (publisherControl && !Path.GetFileName(source).Equals("publisher-fixture.mp4", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Name the verified fixture publisher-fixture.mp4 in its own asset directory.");
            var data = Path.Combine(Path.GetFullPath(app), "Session");
            if (!File.Exists(Path.Combine(data, "ultimate_ai_session.lua")) || !File.Exists(Path.Combine(data, "Prepare-Cinema.ps1")))
                throw new InvalidOperationException("The checked package Session data is incomplete.");
            var output = Path.GetFullPath(evidence);
            if (Directory.Exists(output) || File.Exists(output))
                throw new InvalidOperationException("Use a new evidence folder for each trial.");
            Directory.CreateDirectory(output);
            return await MeasureAsync(data, testPlayer, source, profile, seconds, output, localControl, publisherControl);
        }
        catch (Exception error)
        {
            // Suppress URLs, one-time playback capabilities, and account paths in console logs.
            Console.Error.WriteLine($"Native relay setup failed ({error.GetType().Name}).");
            return 1;
        }
    }

    private static string CheckLocalControl(string source)
    {
        if (!Path.IsPathFullyQualified(source) || source.StartsWith('\\') || source.StartsWith('/'))
            throw new InvalidOperationException("An absolute local Windows path is required.");
        var file = new FileInfo(Path.GetFullPath(source));
        if (file.Length is <= 0 or > 400 * 1024 * 1024 ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Expected one of the two bounded test fixtures.");
        using var stream = file.OpenRead();
        var sha = Convert.ToHexString(SHA256.HashData(stream));
        if (sha is not ("78EE965DAA33CDA54627D3F24446330F96920AAB2F07D9AB243AC84431792EFD" or
                        "6E103D6AF1A044697D4B99F6B70FA3C60A89E1CA122FDCA0AA7F69DC51AD8985"))
            throw new InvalidOperationException("The local source does not match the approved fixture.");
        return file.FullName;
    }

    private static void RequireIsolatedAccount(string testPlayer)
    {
        var account = Environment.GetEnvironmentVariable("UAP_RELAY_BENCH_ACCOUNT");
        var registeredRoot = Environment.GetEnvironmentVariable("UAP_RELAY_TEST_PLAYER");
        if (string.IsNullOrEmpty(account) ||
            !account.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(registeredRoot) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(testPlayer)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(registeredRoot)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run under the declared isolated Windows account and approved test player path.");
    }

    private static async Task<int> MeasureAsync(string data, string player, string source, string profile, int seconds,
        string output, bool localControl, bool publisherControl)
    {
        var mode = Enum.Parse<PlaybackMode>(profile);
        var active = mode == PlaybackMode.Cinema ? ActiveProfile.CinemaBalanced : Enum.Parse<ActiveProfile>(profile);
        var settings = new PlayerSettings(Path.GetFullPath(player), mode, HistoryEnabled: false,
            AiTarget: AiTargetResolution.Uhd) { MeasureOutputFps = true };
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new Telemetry();
        using var origin = publisherControl
            ? new MediaFixtureServer(Path.GetDirectoryName(source)!, publisherTls: true)
            : null;
        var clockStartUtc = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(StartTimeoutSeconds + WarmupSeconds + seconds + 12));
        var token = deadline.Token;
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback,
            lookup: (_, _) => Task.FromResult(Array.Empty<IPAddress>()));
        using var proxy = localControl ? null : new GuardedMediaProxy(policy, testTrust: origin?.PublisherTrust);
        var candidate = new MediaCandidate(source, null, null, null, null, new Dictionary<string, string>());
        var media = new ResolvedMedia(source, "Native playback fixture", [candidate], IsLocal: localControl);
        if (origin is not null && proxy is not null)
        {
            var resolver = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
            media = await resolver.ResolveOnceAsync(origin.Address(MediaFixtureServer.PublisherPlan), settings.Quality,
                new ResolverOptions(settings.PlayerRoot), proxy, token);
            candidate = await proxy.PrepareAdaptiveAsync(media.Candidates.Single(), new(), token);
        }
        using var session = new PlayerSession(settings, new PlaybackTestOptions(DataDirectory: data, Connected: peer => connected.TrySetResult(peer)));
        var dependencies = new DependencyManager();
        await session.PrepareAsync(dependencies.FindExecutable("pwsh", settings.PlayerRoot), token);
        var httpFailures = new ConcurrentQueue<int>();
        var playback = session.RunAsync(media, candidate, proxy?.ProxyUrl, settings, 0, progress, token,
            onHttpFailure: proxy is null ? null : httpFailures.Enqueue);
        var samples = new List<Sample>();
        var trace = new FlipTrace();
        double? started = null;
        double? startMedia = null;
        double? measurementStart = null;
        string? failure = null;
        PlaybackResult? completion = null;
        var stoppedAtWindowBoundary = false;
        try
        {
            var connection = await Task.WhenAny(connected.Task, playback).WaitAsync(token);
            if (connection == playback)
                completion = await playback;
            else
            {
                var ipc = await connected.Task.WaitAsync(token);
                var firstAudio = await ipc.PropertyAsync("current-ao", token);
                while (!playback.IsCompleted)
                {
                    var mediaState = await MpvObservation.ReadAsync(ipc, token, adaptive: true);
                    if (firstAudio.ValueKind != JsonValueKind.String)
                        firstAudio = await ipc.PropertyAsync("current-ao", token);
                    var elapsed = clock.Elapsed.TotalSeconds;
                    var ready = mediaState.Profile == active && mediaState.Position is > 0 && !mediaState.PausedForCache &&
                        !mediaState.UserPaused && !mediaState.AiFailed && firstAudio.ValueKind == JsonValueKind.String &&
                        mediaState.Tracks?.Any(track => track is { Kind: PlaybackTrackKind.Audio, Selected: true }) == true &&
                        mediaState.OutputWidth == (mode == PlaybackMode.Original ? 1920 : 3840) &&
                        mediaState.OutputHeight == (mode == PlaybackMode.Original ? 1080 : 2160);
                    if (started is null && ready)
                    {
                        started = elapsed;
                        startMedia = mediaState.Position;
                    }
                    if (started is not null && measurementStart is null && elapsed - started.Value >= WarmupSeconds &&
                        mediaState.Position - startMedia >= WarmupSeconds * 0.9 && ready)
                    {
                        measurementStart = elapsed;
                        await trace.MarkStartAsync(ipc, token);
                    }
                    if (measurementStart is not null)
                    {
                        trace.Sample(token);
                        samples.Add(new(elapsed, mediaState.Position, mediaState.PausedForCache, ready, mediaState.Profile.ToString(),
                            mediaState.Source.Width, mediaState.Source.Height, mediaState.Source.Fps,
                            mediaState.OutputWidth, mediaState.OutputHeight, mediaState.OutputFps,
                            progress.Latest?.PresentedFps, mediaState.VideoOutput, firstAudio.GetString(),
                            mediaState.AudioVideoOffset * 1000, mediaState.DroppedByVo, mediaState.DroppedByDecoder,
                            trace.Seconds, trace.WindowFps, trace.NewMaximumGapMs));
                    }
                    if (elapsed >= StartTimeoutSeconds && measurementStart is null)
                    {
                        failure = "profile-or-warmup-unconfirmed";
                        break;
                    }
                    if (elapsed - measurementStart >= seconds)
                    {
                        stoppedAtWindowBoundary = true;
                        break;
                    }
                    await Task.Delay(400, token);
                }
                if (failure is null && !stoppedAtWindowBoundary)
                    completion = await playback;
            }
        }
        catch (Exception error) when (error is IOException or MpvCommandException or OperationCanceledException)
        {
            failure = error.GetType().Name;
        }
        finally
        {
            await deadline.CancelAsync();
            try { completion ??= await playback; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        failure ??= proxy?.PublisherStreamFailure?.Reason.ToString();
        var span = samples.Count > 1 ? samples[^1].WallSeconds - samples[0].WallSeconds : 0;
        var success = failure is null && (stoppedAtWindowBoundary || completion is { Failed: false }) && span >= seconds * .98 &&
            samples.Count > 1 && samples[^1].Position - samples[0].Position >= seconds * .9 &&
            samples.All(s => s.Ready);
        var av = samples.Select(s => s.AvMilliseconds).OfType<double>().Select(Math.Abs).Order().ToArray();
        var present = samples.Select(s => s.ObservedPresentationFps).OfType<double>().Order().ToArray();
        var summary = new
        {
            Success = success,
            Mode = publisherControl ? "publisher-control" : localControl ? "local-control" : "relay",
            Failure = failure ?? completion?.Failure?.Code ?? (success ? null : "window-incomplete"),
            Completion = completion?.EndKind.ToString(),
            CompletionPosition = completion?.Position,
            CompletionDuration = completion?.Duration,
            HttpFailures = httpFailures.ToArray(),
            LastNetworkFailure = proxy?.LastNetworkFailure?.Reason.ToString(),
            PublisherPartReads = origin?.RequestedFiles.Count(path => path.StartsWith("/publisher/part-", StringComparison.Ordinal)),
            Profile = active.ToString(),
            ClockStartUtc = clockStartUtc,
            StartSeconds = started,
            FirstNativeReadyUtc = started is { } firstReady ? clockStartUtc.AddSeconds(firstReady) : (DateTimeOffset?)null,
            FirstNativeReadyMediaPosition = startMedia,
            WarmupSeconds,
            WindowWallSeconds = span,
            PositionStart = samples.FirstOrDefault()?.Position,
            PositionEnd = samples.LastOrDefault()?.Position,
            VideoOut = samples.LastOrDefault()?.VideoOutput,
            AudioOut = samples.LastOrDefault()?.AudioOutput,
            OutputWidth = samples.LastOrDefault()?.OutputWidth,
            OutputHeight = samples.LastOrDefault()?.OutputHeight,
            FlipTrace = trace.Summary(),
            PresentedFpsMedian = Percentile(present, .5),
            CachePauses = samples.Count(s => s.Buffering),
            AvAbsoluteP95Milliseconds = Percentile(av, .95),
            AvAbsoluteMaximumMilliseconds = Percentile(av, 1),
            VoDrops = Difference(samples.FirstOrDefault()?.VoDrops, samples.LastOrDefault()?.VoDrops),
            DecoderDrops = Difference(samples.FirstOrDefault()?.DecoderDrops, samples.LastOrDefault()?.DecoderDrops),
            Warnings = progress.Warnings.Keys.ToArray(),
            RelativeFlipTimesMs = trace.RelativeTimes(),
            Samples = samples
        };
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(output, "native-relay.json"), json);
        Console.WriteLine($"Native relay {active}: {(success ? "measured" : "incomplete")} ({samples.Count} samples).");
        return success ? 0 : 1;
    }

    private static int? Difference(int? first, int? last) => last >= first ? last - first : null;
    private static double? Percentile(double[] values, double p) => values.Length > 0
        ? values[(int)Math.Ceiling(values.Length * p) - 1] : null;

    private sealed class Telemetry : IProgress<PlaybackUpdate>
    {
        private PlaybackUpdate? latest;
        public PlaybackUpdate? Latest => Volatile.Read(ref latest);
        public ConcurrentDictionary<string, byte> Warnings { get; } = new();

        public void Report(PlaybackUpdate value)
        {
            if (value.Notice is { } warning)
                Warnings.TryAdd(warning.Code, 0);
            Volatile.Write(ref latest, value);
        }
    }

    private sealed record Sample(double WallSeconds, double? Position, bool Buffering, bool Ready, string ActiveProfile,
        int InputWidth, int InputHeight, double? InputFps, int? OutputWidth, int? OutputHeight, double? FilterFps,
        double? ObservedPresentationFps, string? VideoOutput, string? AudioOutput, double? AvMilliseconds,
        int? VoDrops, int? DecoderDrops, double? TraceSeconds, double? TraceWindowFps, double? NewMaximumGapMs);

    // mpv rotates two trace files. The first/last relative stamps and count are
    // independent of the player's rolling FPS indicator or the IPC sampling cadence.
    private sealed class FlipTrace
    {
        private const int ReadLimit = 512 * 1024;
        private const int MaximumObservedFlips = 150_000;
        private readonly byte[] bytes = new byte[ReadLimit];
        private readonly Dictionary<string, (long Offset, long CreationTicks)> files = new(StringComparer.OrdinalIgnoreCase);
        private string? directory;
        private long first;
        private long last;
        private int observed;
        private readonly List<long> timestamps = [];
        private int windowStart;
        private bool incomplete;
        public double? Seconds => last > first ? (last - first) / 1e9 : null;
        public double? WindowFps => timestamps.Count - windowStart > 2 && last - timestamps[windowStart] >= 500_000_000
            ? (timestamps.Count - 1 - windowStart) * 1e9 / (last - timestamps[windowStart]) : null;
        public double? NewMaximumGapMs { get; private set; }
        public double[] RelativeTimes() => timestamps.Select(value => (value - first) / 1e6).ToArray();

        public async Task MarkStartAsync(MpvIpc ipc, CancellationToken token)
        {
            var property = await ipc.PropertyAsync("options/dump-stats", token);
            directory = property.ValueKind == JsonValueKind.String ? Path.GetDirectoryName(property.GetString()) : null;
            foreach (var path in Files())
            {
                var info = new FileInfo(path);
                if (info.Exists)
                    files[path] = (info.Length, info.CreationTimeUtc.Ticks);
            }
        }

        public void Sample(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            NewMaximumGapMs = null;
            var stamps = new List<long>();
            foreach (var path in Files())
                Read(path, stamps);
            foreach (var stamp in stamps.Distinct().Order())
            {
                if (stamp <= last)
                    continue;
                if (first == 0)
                    first = stamp;
                if (last != 0)
                    NewMaximumGapMs = Math.Max(NewMaximumGapMs ?? 0, (stamp - last) / 1e6);
                last = stamp;
                observed++;
                if (timestamps.Count == MaximumObservedFlips)
                    incomplete = true;
                else
                {
                    timestamps.Add(stamp);
                    while (stamp - timestamps[windowStart] > 2_000_000_000)
                        windowStart++;
                }
            }
        }

        private IEnumerable<string> Files() => directory is not null && Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "vo-*.trace") : [];

        private void Read(string path, List<long> stamps)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = stream.Length;
                var creation = File.GetCreationTimeUtc(path).Ticks;
                var previous = files.GetValueOrDefault(path);
                var position = previous.CreationTicks != creation || previous.Offset > length ? 0 : previous.Offset;
                if (length - position > ReadLimit)
                    incomplete = true;
                stream.Position = position;
                var n = stream.ReadAtLeast(bytes, (int)Math.Min(length - position, ReadLimit), false);
                var read = 0;
                while (read < n)
                {
                    var end = Array.IndexOf(bytes, (byte)'\n', read, n - read);
                    if (end < 0)
                        break;
                    if (PresentationRate.TryReadFlip(bytes.AsSpan(read, end - read), out var stamp))
                        stamps.Add(stamp);
                    read = end + 1;
                }
                files[path] = (position + read, creation);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        public object Summary() => new
        {
            Count = observed,
            TraceSeconds = (last - first) / 1e9,
            Fps = last > first && !incomplete ? (observed - 1) * 1e9 / (last - first) : (double?)null,
            Incomplete = incomplete
        };
    }
}
