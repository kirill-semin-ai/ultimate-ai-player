using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.Playback.Tests;

internal static class PlaybackConvenience
{
    internal static void VerifyDeferredDashPolicy()
    {
        const string english = "https://public.example/en.vtt";
        const string russian = "https://public.example/ru.vtt";
        using var tracks = JsonDocument.Parse("""
            [
              {"type":"audio","id":1,"lang":"eng","selected":true},
              {"type":"sub","id":2,"lang":"deu","title":"Embedded"},
              {"type":"sub","id":3,"lang":"rus","selected":true,"external-filename":"https://public.example/ru.vtt"}
            ]
            """);
        var offered = PlaybackTracks.Parse(tracks.RootElement, [new MediaSubtitle(english, "eng"), new MediaSubtitle(russian, "rus")]);
        Program.Check(offered.Count == 4 && offered.Any(track => track is { Id: 2, Title: "Embedded", Deferred: false }) &&
            offered.Any(track => track is { Id: 1, Language: "en", Kind: PlaybackTrackKind.Subtitle, Deferred: true, Selected: false }) &&
            offered.Any(track => track is { Id: 2, Language: "ru", Kind: PlaybackTrackKind.Subtitle, Deferred: true, Selected: true }) &&
            offered.All(track => track.Kind != PlaybackTrackKind.Subtitle || track.Id != 3),
            "Deferred tracks must remain visible before download, preserve embedded tracks, and replace the loaded duplicate.");
        Program.Check(PlaybackTracks.Preferred(offered, PlaybackTrackKind.Subtitle, "ru-RU") is { Deferred: true, Selected: true } &&
            PlaybackTracks.Parse(tracks.RootElement).Count == 3,
            "Deferred subtitles honor language preferences and keep the existing in-band behavior.");

        var originalAudio = new AdaptiveAudioOption("en", "English", "en");
        var alternativeAudio = new AdaptiveAudioOption("ru", "Russian", "ru");
        var hd = new AdaptiveVideoOption("hd", 1920, 804, 2_200_000, "avc1", [originalAudio]);
        var sd = new AdaptiveVideoOption("sd", 1280, 546, 1_000_000, "avc1", [originalAudio, alternativeAudio]);
        var alternate = hd with { Id = "hd-alt", Codecs = "vp9", Bandwidth = 1_800_000 };
        var hdr = alternate with { Id = "hd-pq", VideoRange = "PQ" };
        var differentAudio = hd with { Id = "hd-another-audio", Audio = [alternativeAudio], Bandwidth = 900_000 };
        var mpd = new AdaptiveMediaCatalog(AdaptiveManifestKind.Dash, [sd, alternate, hd, hdr, differentAudio])
            { RequiresSingleVideoStartup = true };
        var explicitChoice = new AdaptiveSelection("sd", "ru");
        Program.Check(PlayerApplication.AdaptiveStartupSelections(mpd, new(), VideoQuality.Auto)
                .Select(selection => selection.VideoId).SequenceEqual(["hd", "hd-alt"]) &&
            PlayerApplication.AdaptiveStartupSelections(mpd, new(), VideoQuality.P720).Single().VideoId == "sd" &&
            PlayerApplication.AdaptiveStartupSelections(mpd, new(), VideoQuality.P480).Count == 0 &&
            PlayerApplication.AdaptiveStartupSelections(mpd, new(AudioId: "ru"), VideoQuality.P720).Single() == explicitChoice &&
            PlayerApplication.AdaptiveStartupSelections(mpd, explicitChoice, VideoQuality.Auto).Single() == explicitChoice &&
            PlayerApplication.AdaptiveStartupSelections(mpd with { RequiresSingleVideoStartup = false }, new(), VideoQuality.Auto)
                .Single().VideoId is null,
            "Indexed DASH startup should preserve the best eligible quality, selected audio, explicit choices, and ordinary adaptive playback.");
    }

    internal static async Task VerifyTracksAsync(string data, PlayerSettings settings, string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var app = TestApp(data);
        var controller = new PlaybackController();
        var updates = new ProgressLog();
        settings = settings with { PreferredAudioLanguage = "ru-RU", PreferredSubtitleLanguage = "en", SubtitlesEnabled = true };
        var playing = app.PlayAsync(new PlaybackRequest(fixture, settings), updates, deadline.Token, controller);
        var initial = await updates.WaitForAsync(update => update.PositionSeconds is >= 0.6 &&
            update.Tracks is { Count: >= 4 } && HasSelected(update, PlaybackTrackKind.Audio, "ru") &&
            HasSelected(update, PlaybackTrackKind.Subtitle, "en"), playing, deadline.Token);
        var englishAudio = initial.Tracks!.Single(track => track.Kind == PlaybackTrackKind.Audio && track.Language == "en");

        Program.Check(!await controller.SelectTrackAsync(PlaybackTrackKind.Audio, int.MaxValue, deadline.Token),
            "An absent audio ID must not be selected.");
        Program.Check(await controller.SelectTrackAsync(PlaybackTrackKind.Audio, englishAudio.Id, deadline.Token),
            "mpv rejected an available audio ID.");
        Program.Check(await controller.SelectTrackAsync(PlaybackTrackKind.Subtitle, null, deadline.Token),
            "mpv rejected disabling subtitles.");
        var afterSwitch = await updates.WaitForAsync(update => HasSelected(update, PlaybackTrackKind.Audio, "en") &&
            update.Tracks is { Count: >= 4 } && !update.Tracks.Any(track => track.Kind == PlaybackTrackKind.Subtitle && track.Selected),
            playing, deadline.Token);
        Program.Check(afterSwitch.PositionSeconds >= initial.PositionSeconds - 0.2,
            "Switching audio and disabling subtitles must retain the playback position.");
        var russianSubtitle = initial.Tracks!.Single(track => track.Kind == PlaybackTrackKind.Subtitle && track.Language == "ru");
        Program.Check(await controller.SelectTrackAsync(PlaybackTrackKind.Subtitle, russianSubtitle.Id, deadline.Token),
            "mpv rejected an available subtitle ID.");
        await updates.WaitForAsync(update => HasSelected(update, PlaybackTrackKind.Subtitle, "ru"), playing, deadline.Token);

        var complete = await playing;
        Program.Check(complete.Kind == PlaybackEndKind.NaturalEnd && complete.DurationSeconds is >= 5.5 &&
            complete.PositionSeconds >= 5.5, "Real end of the track fixture did not preserve duration and completion.");
        Program.Check(!await controller.SelectTrackAsync(PlaybackTrackKind.Audio, englishAudio.Id, deadline.Token),
            "The track controller received commands after its session closed.");
        Console.WriteLine("PASS preferred audio/subtitles, actual selection, subtitles off, duration, and natural end.");
    }

    internal static async Task VerifyQuitAsync(string data, PlayerSettings settings, string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = TestApp(data, connected: ipc => connected.TrySetResult(ipc));
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(fixture, settings), updates, deadline.Token);
        await updates.WaitForAsync(update => update.Started && update.PositionSeconds is >= 0.35, playing, deadline.Token);
        var peer = await connected.Task.WaitAsync(deadline.Token);
        try { await peer.SendAsync(deadline.Token, "quit"); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        var stopped = await playing;
        Program.Check(stopped.Kind == PlaybackEndKind.Stopped && stopped.PositionSeconds > 0 &&
            stopped.DurationSeconds > stopped.PositionSeconds,
            "Manual quit must retain position without recording natural completion.");
        Console.WriteLine("PASS actual mpv quit preserves the position without reporting natural completion.");
    }

    internal static async Task VerifyPresentationTraceAsync()
    {
        var directory = Directory.CreateTempSubdirectory("ultimate-ai-player-vo-test-");
        try
        {
            var rate = new PresentationRate(directory.FullName);
            Task UnexpectedRotation(string _, CancellationToken __) => throw new InvalidOperationException("The trace rotated before reaching its limit.");
            Program.Check(await rate.SampleAsync(UnexpectedRotation, default) is null,
                "A trace that mpv has not created must have no measurement.");
            const double expected = 24000.0 / 1001 * 1.5;
            static string Flip(int i) => string.Create(CultureInfo.InvariantCulture,
                $"{1_000_000_000 + (long)Math.Round(i * 1e9 / expected)} end video-flip");
            static bool FractionalRate(double? value) => value is { } measured && Math.Abs(measured - expected) < 0.001;
            var initialPath = rate.TracePath;
            await using var trace = new FileStream(initialPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            await trace.WriteAsync(Encoding.ASCII.GetBytes(string.Join("\r\n", Enumerable.Range(0, 19).Select(Flip))));
            await trace.FlushAsync();
            Program.Check(await rate.SampleAsync(UnexpectedRotation, default) is null,
                "An unterminated flip must remain pending until mpv writes its newline.");
            await trace.WriteAsync("\r\n"u8.ToArray());
            await trace.FlushAsync();
            Program.Check(FractionalRate(await rate.SampleAsync(UnexpectedRotation, default)),
                "The growing shared trace must report the fractional VO rate while the writer is still open.");
            var nextAttempt = new PresentationRate(directory.FullName);
            Program.Check(nextAttempt.TracePath != initialPath && await nextAttempt.SampleAsync(UnexpectedRotation, default) is null,
                "A new playback attempt must not read a predecessor's trace in the same session directory.");

            trace.SetLength(16 * 1024 * 1024);
            trace.Position = trace.Length;
            await trace.WriteAsync(Encoding.ASCII.GetBytes("\n" + string.Join("\n", Enumerable.Range(19, 31).Select(Flip)) + "\n"));
            await trace.FlushAsync();
            string? notifiedPath = null;
            await rate.SampleAsync(async (path, token) =>
            {
                notifiedPath = path;
                // mpv can complete a flip on the old file after the collector takes its length snapshot.
                await trace.WriteAsync(Encoding.ASCII.GetBytes(Flip(50) + "\n"), token);
                await trace.FlushAsync(token);
                await File.WriteAllLinesAsync(path, Enumerable.Range(51, 31).Select(Flip), token);
            }, default);
            Program.Check(notifiedPath == rate.TracePath && rate.TracePath != initialPath && File.Exists(initialPath),
                "The collector must switch paths without truncating the current writer.");
            Program.Check(FractionalRate(await rate.SampleAsync(UnexpectedRotation, default)),
                "Rotation lost a flip that the former writer completed during the IPC switch.");

            await trace.DisposeAsync();
            var currentPath = rate.TracePath;
            await using (var current = new FileStream(currentPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                current.SetLength(16 * 1024 * 1024);
                current.Position = current.Length;
                await current.WriteAsync(Encoding.ASCII.GetBytes("\n" + string.Join("\n", Enumerable.Range(82, 31).Select(Flip)) + "\n"));
            }
            try
            {
                await rate.SampleAsync((_, _) => throw new MpvLinkException("set_property", timedOut: false), default);
                throw new InvalidOperationException("A disconnected transport was hidden by the optional trace sampler.");
            }
            catch (MpvLinkException error) when (!error.TimedOut) { }

            string? latePath = null;
            Program.Check(FractionalRate(await rate.SampleAsync((path, _) =>
            {
                latePath = path;
                throw new MpvLinkException("set_property", timedOut: true);
            }, default)) && rate.TracePath == currentPath && latePath is not null,
                "An optional rotation timeout must leave playback and the current measurement active.");
            await File.AppendAllTextAsync(currentPath, Flip(113) + "\n");
            await File.WriteAllLinesAsync(latePath!, Enumerable.Range(114, 31).Select(Flip));
            Program.Check(FractionalRate(await rate.SampleAsync(UnexpectedRotation, default)) && rate.TracePath == latePath,
                "An acknowledged-late rotation lost the last pending flip on its former trace.");
            Console.WriteLine("PASS live shared VO trace, fractional 35.964 FPS, split record, attempt isolation and rotation recovery.");
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static async Task VerifyWindowOrProcessExitAsync(string data, PlayerSettings settings,
        string fixture, bool crash, Action<Process>? verifyDisplay = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new PlaybackTestOptions(DataDirectory: data, Headless: crash,
            Connected: ipc => connected.TrySetResult(ipc));
        var app = new PlayerApplication(new UniversalLinkResolver(), GuardedMediaProxy.Start, options);
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(fixture, settings with { MeasureOutputFps = !crash }), updates, deadline.Token);
        try
        {
            await updates.WaitForAsync(update => update.Started && update.PositionSeconds >= 0.35, playing, deadline.Token);
            var ipc = await connected.Task.WaitAsync(deadline.Token);
            var pid = (await ipc.PropertyAsync("pid", deadline.Token)).GetInt32();
            using var player = Process.GetProcessById(pid);
            Program.Check(string.Equals(player.MainModule?.FileName, Path.Combine(settings.PlayerRoot, "mpvnet.exe"),
                StringComparison.OrdinalIgnoreCase), "The connected process must be the isolated mpv.net test fixture.");
            if (crash)
            {
                player.Kill();
                try { await playing; }
                catch (PlaybackFailureException error) when (error.Failure.Code == "MPV_EXIT_ABNORMAL")
                {
                    Program.Check(error.Failure.ExitCode is not null and not 0,
                        "The launcher did not report the abnormal exit code of its own player process.");
                    Console.WriteLine("PASS unexpected player death reports a playback failure after the IPC connection closes.");
                    return;
                }
                throw new InvalidOperationException("Unexpected process death was treated as normal completion.");
            }

            var measured = await updates.WaitForAsync(update => update.PresentedFps is > 0 &&
                update.RenderingDetails?.Contains("Измеренная частота видеовывода (VO)", StringComparison.Ordinal) == true, playing, deadline.Token);
            Program.Check(measured.PresentedFps is <= 500,
                "No credible presentation interval was measured in the opted-in visible-output session.");
            var tracePath = (await ipc.PropertyAsync("options/dump-stats", deadline.Token)).GetString();
            var configPath = (await ipc.PropertyAsync("options/config-dir", deadline.Token)).GetString();
            Program.Check(tracePath is not null && configPath is not null && File.Exists(tracePath) &&
                string.Equals(Path.GetDirectoryName(tracePath), Path.GetDirectoryName(configPath), StringComparison.OrdinalIgnoreCase),
                "Real mpv must write VO statistics to a regular file under the isolated session directory.");
            var observation = await MpvObservation.ReadAsync(ipc, deadline.Token, adaptive: true);
            Program.Check(observation.CanMeasureLoad && observation.VideoOutput is "gpu" or "gpu-next" &&
                observation.Speed == 1 && observation.DroppedByVo >= 0 && observation.DroppedByDecoder >= 0,
                "Visible ordinary playback must expose the real VO, drop counters and false seeking/minimized flags via IPC.");
            Console.WriteLine($"PASS actual visible mpv observation: VO {observation.VideoOutput}, speed {observation.Speed}, " +
                $"VO/decoder drops {observation.DroppedByVo}/{observation.DroppedByDecoder}.");
            Console.WriteLine($"PASS opt-in video output statistics observed real D3D WARP flips at {measured.PresentedFps:F2} FPS.");
            player.Refresh();
            verifyDisplay?.Invoke(player);
            Program.Check(player.MainWindowHandle != IntPtr.Zero && player.CloseMainWindow(),
                "The real visible mpv.net window did not accept the Windows close request.");
            var stopped = await playing;
            Program.Check(stopped.Kind == PlaybackEndKind.Stopped && stopped.PositionSeconds > 0 &&
                stopped.DurationSeconds > stopped.PositionSeconds &&
                !updates.Snapshots().Any(update => update.Notice?.Code == "IPC_INTERRUPTED"),
                "Closing the real player window must preserve progress without reporting interrupted IPC.");
            Console.WriteLine("PASS normal close of the visible mpv.net HWND preserves progress without an IPC error.");
        }
        finally
        {
            await deadline.CancelAsync();
            if (!playing.IsCompleted)
                try { await playing; } catch (OperationCanceledException) { }
        }
    }

    internal static PlayerApplication SourceFixtureApp(string data)
    {
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        return TestApp(data, policy, resolver: new UniversalLinkResolver(policy, executableLookup: (_, _) => null));
    }

    internal static void VerifySourceIdentity()
    {
        MediaCandidate Candidate(string name) => new($"https://video.example/{name}.mp4", null, null, null, null,
            new Dictionary<string, string>());
        var first = Candidate("first");
        var second = Candidate("second");
        var source = new MediaSourceChoice("https://video.example/embedded.html", 2, [first, second]);
        var reordered = source with { Candidates = [second, first] };
        var differentDocument = source with { Document = "https://video.example/other.html" };
        var differentPosition = source with { Number = 1 };
        var differentUrl = source with { Candidates = [first, Candidate("third")] };

        Program.Check(ReferenceEquals(PlayerApplication.MatchSource(source,
                [differentDocument, differentPosition, differentUrl, reordered]), reordered),
            "Re-resolution must match the same HTML5 source even when its candidates are reordered.");
        Program.Check(PlayerApplication.MatchSource(source, [differentDocument, differentPosition, differentUrl]) is null,
            "Re-resolution must reject the selected source when its document, position or URLs change.");
        Console.WriteLine("PASS re-resolution retains HTML5 source identity across candidate order and rejects replacements.");
    }

    internal static async Task VerifySourceChoiceCancellationAsync(string data, PlayerSettings settings, MediaFixtureServer server)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var offered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selection = new TaskCompletionSource<MediaSourceChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Source selection and cancellation must work before the player directory is accessed.
        var withoutPlayer = settings with { PlayerRoot = Path.Combine(data, "source-choice-no-player") };
        var updates = new ProgressLog();
        var request = new PlaybackRequest(server.Address(MediaFixtureServer.SourceChoicePage), withoutPlayer);
        var playing = SourceFixtureApp(data).PlayAsync(request, updates, stop.Token, chooseSource: (choices, token) =>
        {
            offered.TrySetResult(choices.Count);
            return selection.Task.WaitAsync(token);
        });
        try
        {
            if (await Task.WhenAny(offered.Task, playing).WaitAsync(deadline.Token) == playing)
            {
                _ = await playing;
                throw new InvalidOperationException("Playback ended before offering the HTML5 sources.");
            }
            Program.Check(await offered.Task.WaitAsync(deadline.Token) == 2 && !playing.IsCompleted,
                "Playback did not wait for the user to choose between two HTML5 sources.");
        }
        finally
        {
            await stop.CancelAsync();
            try { _ = await playing.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (playing.IsCanceled) { }
        }
        Program.Check(playing.IsCanceled && !updates.Snapshots().Any(update => update.Started) &&
            !server.WasRequested(MediaFixtureServer.FirstChoiceMedia) && !server.WasRequested(MediaFixtureServer.SecondChoiceMedia),
            "Source choice must observe cancellation without starting playback or requesting either video.");
        Console.WriteLine("PASS cancelling HTML5 source choice stops before player preparation or media requests.");
    }

    internal static async Task VerifySourceChoiceAsync(string data, PlayerSettings settings, MediaFixtureServer server)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var updates = new ProgressLog();
        var offered = 0;
        var page = server.Address(MediaFixtureServer.SourceChoicePage);
        var completion = await SourceFixtureApp(data).PlayAsync(new PlaybackRequest(page, settings, ResumeSeconds: 4.5),
            updates, deadline.Token,
            chooseSource: (choices, _) =>
            {
                offered++;
                Program.Check(choices is [{ Number: 1 }, { Number: 2 }] && choices.All(choice => choice.Document == page) &&
                    choices[0].Candidates.Single().Video == server.Address(MediaFixtureServer.FirstChoiceMedia) &&
                    choices[1].Candidates.Single().Video == server.Address(MediaFixtureServer.SecondChoiceMedia),
                    "The two declarative HTML5 videos were not offered in document order.");
                return Task.FromResult(choices[1]);
            });
        var decoded = updates.Snapshots().Where(update => update.Started &&
            update.Actual?.Contains("640×360", StringComparison.Ordinal) == true).ToArray();
        Program.Check(offered == 1 && completion.Kind == PlaybackEndKind.NaturalEnd &&
            decoded.Any(update => update.PositionSeconds < 2) && decoded.Any(update => update.PositionSeconds > 0.25),
            "The selected second video must decode from the beginning rather than the page checkpoint and reach natural EOF.");
        Program.Check(server.Downloads(MediaFixtureServer.SecondChoiceMedia) > 0 &&
            !server.WasRequested(MediaFixtureServer.FirstChoiceMedia),
            "Playback must GET the selected video without requesting the first video, including HEAD probes.");
        Console.WriteLine("PASS real playback decoded the second HTML5 source and made no request to the first.");
    }

    internal static async Task VerifyAdaptiveChoiceAsync(string data, PlayerSettings settings, MediaFixtureServer server,
        AdaptiveManifestKind kind)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var app = TestApp(data, policy, connected: ipc => connected.TrySetResult(ipc),
            resolver: new UniversalLinkResolver(policy, executableLookup: (_, _) => null));
        var updates = new ProgressLog();
        var offered = 0;
        var hls = kind == AdaptiveManifestKind.Hls;
        var address = server.Address(hls ? "hls-adaptive/master.m3u8" : "dash-adaptive/stream.mpd");
        var playing = app.PlayAsync(new PlaybackRequest(address, settings with
            { Quality = VideoQuality.P720, PreferredAudioLanguage = "en" }),
            updates, token, chooseAdaptive: (catalog, _) =>
            {
                offered++;
                Program.Check(catalog.Kind == kind && catalog.Video.Select(option => option.Height).Order().SequenceEqual([360, 720]),
                    "Expected both resolutions of the explicit HLS or DASH video catalog.");
                var low = catalog.Video.Single(option => option.Height == 360);
                Program.Check(low.Audio.Select(option => PlaybackTracks.NormalizeLanguage(option.Language)).Order().SequenceEqual(["en", "ru"]),
                    "Expected both audio languages on the 360p rendition.");
                var russian = low.Audio.Single(option => PlaybackTracks.NormalizeLanguage(option.Language) == "ru");
                return Task.FromResult(new AdaptiveSelection(low.Id, russian.Id));
            });
        try
        {
            await updates.WaitForAsync(update => update.Started && update.PositionSeconds >= 0.3, playing, token);
            var ipc = await connected.Task.WaitAsync(token);
            await ipc.SendAsync(token, "set_property", "pause", true);
            await SeekToAsync(ipc, 5, token);
            var video = await ipc.PropertyAsync("video-params", token);
            var audio = await ipc.PropertyAsync("audio-params", token);
            var tracks = PlaybackTracks.Parse(await ipc.PropertyAsync("track-list", token));
            var activeAudio = tracks.SingleOrDefault(track => track is { Kind: PlaybackTrackKind.Audio, Selected: true });
            // The alternate audio uses a distinguishable rate even if the demuxer omits its language tag.
            Program.Check(offered == 1 && video.GetProperty("w").GetInt32() == 640 &&
                video.GetProperty("h").GetInt32() == 360 && audio.GetProperty("samplerate").GetInt32() == 44100 &&
                activeAudio is { Language: null or "ru" },
                "Real mpv did not preserve the explicitly selected raster and audio after a seek.");

            var expectedVideo = hls ? "/hls-adaptive/video-360-" : "/dash-adaptive/chunk-stream1-";
            var expectedAudio = hls ? "/hls-adaptive/audio-ru-" : "/dash-adaptive/chunk-stream3-";
            var excludedVideo = hls ? "/hls-adaptive/video-720-" : "/dash-adaptive/chunk-stream0-";
            var excludedAudio = hls ? "/hls-adaptive/audio-en-" : "/dash-adaptive/chunk-stream2-";
            var files = server.RequestedFiles.ToArray();
            bool Fetched(string prefix) => files.Any(file => file.StartsWith(prefix, StringComparison.Ordinal));
            Program.Check(Fetched(expectedVideo) && Fetched(expectedAudio) && !Fetched(excludedVideo) && !Fetched(excludedAudio),
                "mpv must fetch segments of the explicit choices without fetching the alternative video or audio segments.");

            await ipc.SendAsync(token, "set_property", "pause", false);
            Program.Check((await playing).Kind == PlaybackEndKind.NaturalEnd, "Adaptive playback failed to reach normal EOF after the seek.");
            Console.WriteLine($"PASS local {kind} 360p/Russian choice confirmed by real mpv properties, media requests, seek and EOF.");
        }
        catch (InvalidOperationException)
        {
            var actual = updates.Snapshots().LastOrDefault(update => update.Started);
            var languages = actual?.Tracks?.Where(track => track.Kind == PlaybackTrackKind.Audio)
                .Select(track => $"{track.Language ?? "?"}{(track.Selected ? "*" : "")}") ?? [];
            Console.Error.WriteLine($"Adaptive {kind} fixture: choices={offered}, raster={actual?.Actual}, audio={string.Join(",", languages)}.");
            Console.Error.WriteLine("Adaptive fixture GETs: " + string.Join(", ", server.RequestedFiles.Order()));
            throw;
        }
        finally
        {
            await deadline.CancelAsync();
            try { await playing; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static async Task VerifyDashSeekRecoveryAsync(string data, PlayerSettings settings, string assets)
    {
        const string held = "dash-adaptive/chunk-stream0-00006.m4s";
        using var server = new MediaFixtureServer(assets, dashSeekSegment: held);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var token = deadline.Token;
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        var test = new PlaybackTestOptions(DataDirectory: data, Headless: true, ObserveEvent: events.Enqueue,
            Connected: ipc => connected.TrySetResult(ipc), DashSeekTimeout: TimeSpan.FromSeconds(2.5));
        var app = new PlayerApplication(new UniversalLinkResolver(policy, executableLookup: (_, _) => null),
            _ => new GuardedMediaProxy(policy), test);
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(server.Address("dash-adaptive/stream.mpd"), settings),
            updates, token, chooseAdaptive: (catalog, _) =>
            {
                var preferred = catalog.Video.Single(video => video.Height == 720);
                return Task.FromResult(new AdaptiveSelection(preferred.Id, preferred.Audio[0].Id));
            });
        try
        {
            await updates.WaitForAsync(update => update.Started && update.PositionSeconds is > 0.3 and < 3, playing, token);
            var ipc = await connected.Task.WaitAsync(token);
            await ipc.SendAsync(token, "seek", 5.2, "absolute+exact");
            var recovery = await updates.WaitForAsync(update =>
                update.Status.StartsWith("Восстановление соединения", StringComparison.Ordinal), playing, token);
            Program.Check(events.Contains("media.dash-seek.stalled") && recovery.PositionSeconds is >= 5 and <= 6 &&
                server.WasRequested(held), "The DASH seek stall or its observed target was not retained.");
            server.ReleaseDashSegment();

            await updates.WaitForAsync(update => update.Started && update.PositionSeconds > 5.4, playing, token);
            Program.Check((await playing).Kind == PlaybackEndKind.NaturalEnd &&
                events.Count(item => item == "media.dash-seek.stalled") == 1 &&
                server.Downloads(held) >= 2 && !server.RequestedFiles.Any(path =>
                    path.StartsWith("/dash-adaptive/chunk-stream1-", StringComparison.Ordinal) ||
                    path.StartsWith("/dash-adaptive/chunk-stream3-", StringComparison.Ordinal)),
                "Recovery did not resume the same selected DASH video/audio or performed repeated retries.");
            Console.WriteLine("PASS stalled DASH seek recovered at the requested position using the selected video and audio.");
        }
        finally
        {
            server.ReleaseDashSegment();
            await deadline.CancelAsync();
            try { await playing; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static async Task VerifyDeferredSubtitlePlaybackAsync(string data, PlayerSettings settings, MediaFixtureServer server)
    {
        const string caption = MediaFixtureServer.DeferredCaption;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var app = TestApp(data, policy, ipc => connected.TrySetResult(ipc),
            new UniversalLinkResolver(policy, executableLookup: (_, _) => null));
        var controller = new PlaybackController();
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(server.Address("dash-adaptive/stream-with-subtitles.mpd"),
            settings with { SubtitlesEnabled = false }), updates, token, controller, chooseAdaptive: (catalog, _) =>
            {
                var video = catalog.Video.Single(option => option.Height == 360);
                return Task.FromResult(new AdaptiveSelection(video.Id, video.Audio[0].Id));
            });
        try
        {
            var started = await updates.WaitForAsync(update => update.PositionSeconds > 0.25 &&
                update.Tracks?.Any(track => track is { Deferred: true, Language: "fr" }) == true, playing, token);
            var pending = started.Tracks!.Single(track => track is { Deferred: true, Language: "fr" });
            Program.Check(!server.WasRequested(caption) && !pending.Selected,
                "The DASH video must start and offer a detached subtitle before requesting it.");
            var ipc = await connected.Task.WaitAsync(token);
            await ipc.SendAsync(token, "set_property", "pause", true);

            var superseded = controller.SelectDeferredSubtitleAsync(pending.Id, token);
            while (server.Downloads(caption) == 0)
                await Task.Delay(25, token);
            var off = controller.SelectTrackAsync(PlaybackTrackKind.Subtitle, null, token);
            var disabled = await off.WaitAsync(TimeSpan.FromSeconds(4), token);
            var obsoleteSelected = await superseded;
            Program.Check(disabled && !obsoleteSelected,
                $"Disabling subtitles must not wait for the outstanding network response (off={disabled}, obsolete={obsoleteSelected}).");
            server.ReleaseCaption();

            while (!Loaded(await ipc.PropertyAsync("track-list", token)))
                await Task.Delay(25, token);
            Program.Check(!PlaybackTracks.Parse(await ipc.PropertyAsync("track-list", token))
                    .Any(track => track is { Kind: PlaybackTrackKind.Subtitle, Selected: true }),
                "A late subtitle download must not override the user's disabled selection.");
            var downloads = server.Downloads(caption);
            Program.Check(await controller.SelectDeferredSubtitleAsync(pending.Id, token) &&
                IsLeasedCaption(await ipc.PropertyAsync("current-tracks/sub/external-filename", token)) &&
                server.Downloads(caption) == downloads, "Selecting an already loaded DASH subtitle must use the existing track.");
            Console.WriteLine("PASS DASH first frame, deferred subtitle, superseding a delayed response, and reuse.");

            bool Loaded(JsonElement tracks) => tracks.ValueKind == JsonValueKind.Array && tracks.EnumerateArray()
                .Any(track => track.TryGetProperty("external-filename", out var path) && IsLeasedCaption(path));
            static bool IsLeasedCaption(JsonElement path) => path.ValueKind == JsonValueKind.String &&
                Uri.TryCreate(path.GetString(), UriKind.Absolute, out var address) && GuardedMediaProxy.IsManifestHost(address) &&
                address.AbsolutePath.EndsWith(".vtt", StringComparison.Ordinal);
        }
        finally
        {
            server.ReleaseCaption();
            await deadline.CancelAsync();
            try { await playing; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static async Task VerifyPublisherMseAsync(string data, PlayerSettings settings, string assets)
    {
        using var server = new MediaFixtureServer(assets, publisherTls: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = PublisherFixtureApp(data, server, ipc => connected.TrySetResult(ipc));
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(server.Address(MediaFixtureServer.PublisherPlan), settings), updates, token);
        try
        {
            await updates.WaitForAsync(update => update.Started && update.PositionSeconds >= 0.35 &&
                update.Tracks?.Any(track => track is { Kind: PlaybackTrackKind.Audio, Selected: true }) == true, playing, token);
            var ipc = await connected.Task.WaitAsync(token);
            await ipc.SendAsync(token, "set_property", "pause", true);
            var position = (await ipc.PropertyAsync("time-pos", token)).GetDouble();
            await Task.Delay(400, token);
            var paused = (await ipc.PropertyAsync("time-pos", token)).GetDouble();
            Program.Check(Math.Abs(paused - position) < 0.08, "mpv did not stay paused on the authored stream.");

            await SeekToAsync(ipc, 8, token);
            var video = await ipc.PropertyAsync("video-params", token);
            var audio = await ipc.PropertyAsync("audio-params", token);
            Program.Check(video.GetProperty("w").GetInt32() == 640 && video.GetProperty("h").GetInt32() == 360 &&
                audio.GetProperty("samplerate").GetInt32() == 48000,
                "The publisher checkpoint seek did not retain the decoded video and audio.");
            await ipc.SendAsync(token, "set_property", "pause", false);
            var end = await playing;
            Program.Check(end.Kind == PlaybackEndKind.NaturalEnd && end.DurationSeconds >= 10.8 &&
                server.RequestedFiles.Contains("/" + MediaFixtureServer.PublisherPlan) &&
                server.RequestedFiles.Contains("/publisher/init.mp4") && server.RequestedFiles.Contains("/publisher/part-9.m4s"),
                "The authored plan did not fetch the expected fragments and complete after pause and seek.");
            Console.WriteLine("PASS real Windows mpv decoded authored MediaSource over an anonymous HTTPS origin, paused, sought and reached EOF.");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await playing; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static async Task VerifyPublisherMseCorruptionAsync(string data, PlayerSettings settings, string assets)
    {
        const int lastVideoPart = 11;
        using var server = new MediaFixtureServer(assets, publisherTls: true, corruptPublisherPart: lastVideoPart);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var updates = new ProgressLog();
        PlaybackFailure? failure = null;
        try
        {
            var request = new PlaybackRequest(server.Address(MediaFixtureServer.PublisherPlan), settings);
            _ = await PublisherFixtureApp(data, server).PlayAsync(request, updates, deadline.Token);
        }
        catch (PlaybackFailureException error) { failure = error.Failure; }
        var activity = updates.Snapshots();
        var began = activity.Any(update => update.Started && update.PositionSeconds > 0.35);
        var finished = activity.Any(update => update.Status == "Просмотр завершён");
        var requested = server.WasRequested($"publisher/part-{lastVideoPart}.m4s");
        Program.Check(failure?.Code == "RESOLVE_UNSUPPORTED" && requested && !finished,
            $"A damaged final publisher fragment must report the media-plan failure (code={failure?.Code}, began={began}, finished={finished}, requested={requested}).");
        Console.WriteLine("PASS a tampered final publisher fragment was reported as a playback failure without a successful EOF.");
    }

    private static PlayerApplication PublisherFixtureApp(string data, MediaFixtureServer server, Action<MpvIpc>? connected = null)
    {
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        return new PlayerApplication(new UniversalLinkResolver(policy, executableLookup: (_, _) => null),
            _ => new GuardedMediaProxy(policy, testTrust: server.PublisherTrust),
            new PlaybackTestOptions(DataDirectory: data, Headless: true, Connected: connected));
    }

    internal static async Task VerifyHttpSeeksAsync(string data, PlayerSettings settings, MediaFixtureServer server)
    {
        const string file = "seek-fixture.mp4";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var connected = new TaskCompletionSource<MpvIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = TestApp(data, new NetworkAddressPolicy(IPAddress.IsLoopback), connected: ipc =>
        {
            // Bound the real demuxer's cache so the final seek targets an uncached GOP.
            ipc.SendAsync(token, "set_property", "cache", "yes").GetAwaiter().GetResult();
            ipc.SendAsync(token, "set_property", "demuxer-max-bytes", "2MiB").GetAwaiter().GetResult();
            ipc.SendAsync(token, "set_property", "cache-secs", 4).GetAwaiter().GetResult();
            connected.TrySetResult(ipc);
        });
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(server.Address(file), settings), updates, token);
        try
        {
            await updates.WaitForAsync(update => update.Started && update.PositionSeconds >= 0.35, playing, token);
            var ipc = await connected.Task.WaitAsync(token);
            await ipc.SendAsync(token, "set_property", "pause", true);
            double cachedEnd;
            do
            {
                await Task.Delay(50, token);
                var state = await ipc.PropertyAsync("demuxer-cache-state", token);
                cachedEnd = state.TryGetProperty("seekable-ranges", out var ranges)
                    ? ranges.EnumerateArray().Where(range => range.GetProperty("start").GetDouble() <= 1)
                        .Select(range => range.GetProperty("end").GetDouble()).DefaultIfEmpty(0).Max() : 0;
            } while (cachedEnd < 2.2);
            Program.Check(cachedEnd < 35, "The long seek fixture unexpectedly fit in the demuxer cache.");

            var getsBefore = server.Downloads(file);
            await SeekToAsync(ipc, 2, token);
            Program.Check(server.Downloads(file) == getsBefore, "An in-cache seek made an extra upstream GET.");
            var rangesBefore = server.Downloads(file, rangesOnly: true);
            await SeekToAsync(ipc, 36, token);
            Program.Check(server.Downloads(file, rangesOnly: true) > rangesBefore,
                "An out-of-cache seek did not load the new HTTP byte range.");
            Console.WriteLine("PASS cached HTTP seek reused the demuxer buffer; uncached seek fetched the new range.");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await playing; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static async Task SeekToAsync(MpvIpc ipc, int seconds, CancellationToken ct)
    {
        await ipc.SendAsync(ct, "seek", seconds, "absolute+exact");
        while (true)
        {
            var position = await ipc.PropertyAsync("time-pos", ct);
            if (position.ValueKind == JsonValueKind.Number && Math.Abs(position.GetDouble() - seconds) < 0.2 &&
                (await ipc.PropertyAsync("seeking", ct)).ValueKind == JsonValueKind.False)
                return;
            await Task.Delay(50, ct);
        }
    }

    internal static async Task VerifyRecoveryAsync(string data, PlayerSettings settings, string fixture, bool cancelRecovery)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var server = new InterruptedStream(await File.ReadAllBytesAsync(fixture, deadline.Token));
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var routeCount = 0;
        GuardedMediaProxy? firstRoute = null;
        var options = new PlaybackTestOptions(DataDirectory: data, Headless: true, AllowNativeUnix: !OperatingSystem.IsWindows());
        var app = new PlayerApplication(new UniversalLinkResolver(policy), _ =>
        {
            routeCount++;
            var route = new GuardedMediaProxy(policy);
            firstRoute ??= route;
            return route;
        }, options);
        var updates = new ProgressLog();
        var playing = app.PlayAsync(new PlaybackRequest(server.Source, settings), updates, stop.Token);
        var first = await updates.WaitForAsync(update => update.Started && update.PositionSeconds is >= 0.5,
            playing, deadline.Token);
        // Trigger the same invalidation that follows Windows NetworkAddressChanged, then
        // interrupt the actual TCP stream without touching host adapters or DNS settings.
        firstRoute!.RefreshConnections();
        Program.Check(firstRoute.NetworkChangedSinceAttempt, "The original playback route was not invalidated.");
        server.DropConnection();
        var recovery = await updates.WaitForAsync(update => update.Status.Contains("Восстановление соединения", StringComparison.Ordinal),
            playing, deadline.Token);
        Program.Check(recovery.PositionSeconds >= first.PositionSeconds, "The last known seekable position was lost after the interruption.");
        if (cancelRecovery)
        {
            await stop.CancelAsync();
            try { _ = await playing; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
                Program.Check(server.HeadRequests == 1 && routeCount == 1,
                    "Cancellation still retried resolution or opened another proxy route.");
                Console.WriteLine("PASS cancellation stops recovery before requesting another source.");
                return;
            }
            throw new InvalidOperationException("Cancellation during network recovery did not cancel playback.");
        }

        var completion = await playing;
        Program.Check(server.HeadRequests == 2 && routeCount == 2 && completion.Kind == PlaybackEndKind.NaturalEnd &&
            completion.DurationSeconds is >= 5.5, "The initial interruption did not resolve a fresh stream and reach true EOF.");
        var snapshots = updates.Snapshots();
        var afterRecovery = snapshots.SkipWhile(item => item != recovery).Skip(1).FirstOrDefault(item => item.Started);
        Program.Check(afterRecovery?.PositionSeconds >= recovery.PositionSeconds - 0.5,
            "The new mpv process started at the beginning of the interrupted video.");
        Console.WriteLine("PASS truncated HTTP stream opens a new guarded connection, re-resolves once, resumes from observed position, and finishes naturally.");
    }

    internal static async Task VerifyMissingVariantFallbackAsync(string data, PlayerSettings settings, string assets)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var app = SourceFixtureApp(data);

        using (var missing = new MediaFixtureServer(assets))
        {
            var progress = new ProgressLog();
            var completion = await app.PlayAsync(new PlaybackRequest(missing.Address(MediaFixtureServer.MissingVariantPage),
                settings with { Quality = VideoQuality.Auto }), progress, deadline.Token);
            Program.Check(completion.Kind == PlaybackEndKind.NaturalEnd &&
                progress.Snapshots().Any(update => update.Started && update.PositionSeconds >= 0.3) &&
                missing.WasRequested(MediaFixtureServer.MissingVariant) &&
                missing.Downloads(MediaFixtureServer.SecondChoiceMedia) > 0 &&
                !missing.WasRequested(MediaFixtureServer.FirstChoiceMedia),
                "HTTP 404 must select the other declared encoding, not the other video.");
        }

        using var refused = new MediaFixtureServer(assets);
        try
        {
            _ = await app.PlayAsync(new PlaybackRequest(refused.Address(MediaFixtureServer.RefusedVariantPage),
                settings with { Quality = VideoQuality.Auto }), new ProgressLog(), deadline.Token);
            throw new InvalidOperationException("An HTTP 403 must not attempt an alternate encoding.");
        }
        catch (PlaybackFailureException error) when (error.Failure.Code == "RESOLVE_ACCESSDENIED")
        {
            Program.Check(error.Failure.Detail.Contains("HTTP 403", StringComparison.Ordinal) &&
                refused.WasRequested(MediaFixtureServer.RefusedVariant) &&
                !refused.WasRequested(MediaFixtureServer.SecondChoiceMedia) &&
                !refused.WasRequested(MediaFixtureServer.FirstChoiceMedia),
                "The refused media diagnostic or the access boundary was lost.");
        }
        Console.WriteLine("PASS the real player tries a public sibling encoding on 404 and stops at 403.");
    }

    internal static async Task VerifyTransferLimitAsync(string data, PlayerSettings settings, string fixture)
    {
        var file = Path.GetFileName(fixture);
        using var server = new MediaFixtureServer(Path.GetDirectoryName(fixture)!, rateLimitedMedia: file);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var app = TestApp(data, new NetworkAddressPolicy(IPAddress.IsLoopback));
        var progress = new ProgressLog();
        var complete = await app.PlayAsync(new PlaybackRequest(server.Address(file), settings), progress, timeout.Token);
        Program.Check(complete.Kind == PlaybackEndKind.NaturalEnd && server.ObservedRetryAfter && server.Downloads(file) > 0 &&
            progress.Snapshots().Any(snapshot => snapshot.Started && snapshot.PositionSeconds >= 0.5),
            "A native media GET failed to recover from HTTP 429 or repeated a request before Retry-After.");
        Console.WriteLine("PASS native mpv received a transfer-time HTTP 429 and playback recovered without early origin requests.");
    }

    internal static async Task VerifySignedRefreshAsync(string data, PlayerSettings settings, string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = new InterruptedStream(await File.ReadAllBytesAsync(fixture, deadline.Token), signedLease: true);
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "UltimateAiPlayer.Playback.Tests.exe" : "UltimateAiPlayer.Playback.Tests");
        Program.Check(File.Exists(executable), "The extracted media fixture requires the SDK app host.");
        var resolver = new UniversalLinkResolver(policy, executableLookup: (name, _) => name == "yt-dlp" ? executable : null);
        var app = TestApp(data, policy, resolver: resolver);
        var updates = new ProgressLog();
        var complete = await app.PlayAsync(new PlaybackRequest(server.Source, settings), updates, deadline.Token);
        Program.Check(server.Leases == 2 && server.ExpiredRequests == 0 && complete.Kind == PlaybackEndKind.NaturalEnd &&
            updates.Snapshots().Any(update => update.Status == "Обновление ссылки на видеопоток"),
            "An already-expired URL was attempted, or the new signed URL did not play.");
        Console.WriteLine("PASS expired extracted URL is skipped and renewed once before real playback.");
    }

    internal static async Task<int> RunSyntheticExtractorAsync(string[] args)
    {
        if (args.Length < 2 || args[^2] != "--" || !args.Contains("--no-playlist") || !args.Contains("--skip-download") ||
            !Uri.TryCreate(args[^1], UriKind.Absolute, out var source) || source.Scheme != "http" ||
            !IPAddress.TryParse(source.Host, out var address) || !IPAddress.IsLoopback(address) || source.AbsolutePath != "/signed-watch")
            return 2;
        var proxyIndex = Array.IndexOf(args, "--proxy");
        if (proxyIndex < 0 || proxyIndex + 1 >= args.Length)
            return 2;
        using var handler = new HttpClientHandler { Proxy = new WebProxy(args[proxyIndex + 1]), AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        Console.WriteLine(await client.GetStringAsync(source));
        return 0;
    }

    private static PlayerApplication TestApp(string data, NetworkAddressPolicy? policy = null,
        Action<MpvIpc>? connected = null, UniversalLinkResolver? resolver = null)
    {
        var options = new PlaybackTestOptions(DataDirectory: data, Headless: true,
            AllowNativeUnix: !OperatingSystem.IsWindows(), Connected: connected);
        return policy is null
            ? new PlayerApplication(resolver ?? new UniversalLinkResolver(), GuardedMediaProxy.Start, options)
            : new PlayerApplication(resolver ?? new UniversalLinkResolver(policy), _ => new GuardedMediaProxy(policy), options);
    }

    private static bool HasSelected(PlaybackUpdate update, PlaybackTrackKind kind, string language) =>
        update.Tracks?.Any(track => track.Kind == kind && track.Selected && track.Language == language) == true;

    private sealed class ProgressLog : IProgress<PlaybackUpdate>
    {
        private readonly ConcurrentQueue<PlaybackUpdate> updates = new();

        public PlaybackUpdate[] Snapshots() => updates.ToArray();
        public void Report(PlaybackUpdate value) => updates.Enqueue(value);

        public async Task<PlaybackUpdate> WaitForAsync(Func<PlaybackUpdate, bool> expect, Task<PlaybackCompletion> playback,
            CancellationToken ct)
        {
            while (true)
            {
                if (updates.FirstOrDefault(expect) is { } witnessed)
                    return witnessed;
                if (playback.IsCompleted)
                {
                    _ = await playback;
                    throw new InvalidOperationException("Playback ended before the required progress event was observed.");
                }
                await Task.Delay(25, ct);
            }
        }
    }

    private sealed class InterruptedStream : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new();
        private readonly TaskCompletionSource disconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly byte[] content;
        private readonly bool signedLease;
        private int headRequests;
        private int initialGet;
        private int leases;
        private int expiredRequests;

        public InterruptedStream(byte[] content, bool signedLease = false)
        {
            this.content = content;
            this.signedLease = signedLease;
            listener.Start();
            Source = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{(signedLease ? "signed-watch" : "interrupted.mp4")}";
            _ = RunAsync(lifetime.Token);
        }

        public string Source { get; }
        public int HeadRequests => Volatile.Read(ref headRequests);
        public int Leases => Volatile.Read(ref leases);
        public int ExpiredRequests => Volatile.Read(ref expiredRequests);
        public void DropConnection() => disconnect.TrySetResult();

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    _ = ServeAsync(client, ct);
                }
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or SocketException) { }
        }

        private async Task ServeAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) return;
                    var isHead = line.StartsWith("HEAD ", StringComparison.Ordinal);
                    int? range = null;
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(header[13..].Split('-', 2)[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
                            range = start;
                    }

                    if (signedLease && line.Split(' ', 3)[1].StartsWith("/signed-watch", StringComparison.Ordinal))
                    {
                        await ServeLeaseAsync(stream, isHead, ct);
                        return;
                    }
                    if (signedLease && line.Split(' ', 3)[1].StartsWith("/expired.mp4", StringComparison.Ordinal))
                        Interlocked.Increment(ref expiredRequests);
                    if (isHead)
                        Interlocked.Increment(ref headRequests);
                    var partial = !signedLease && !isHead && HeadRequests < 2 && Interlocked.CompareExchange(ref initialGet, 1, 0) == 0;
                    if (!signedLease && !isHead && HeadRequests < 2 && !partial)
                    {
                        await stream.WriteAsync("HTTP/1.1 503 Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                        return;
                    }

                    var offset = Math.Clamp(range ?? 0, 0, content.Length - 1);
                    var response = (range.HasValue ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK") +
                        $"\r\nContent-Type: video/mp4\r\nContent-Length: {content.Length - offset}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n" +
                        (range.HasValue ? $"Content-Range: bytes {offset}-{content.Length - 1}/{content.Length}\r\n" : "") + "\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
                    if (isHead) return;

                    var length = content.Length - offset;
                    if (partial)
                        length = Math.Min(length, content.Length / 2);
                    await stream.WriteAsync(content.AsMemory(offset, length), ct);
                    if (partial)
                        await disconnect.Task.WaitAsync(ct);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
            }
        }

        private async Task ServeLeaseAsync(NetworkStream stream, bool isHead, CancellationToken ct)
        {
            if (isHead)
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                return;
            }
            var expired = Interlocked.Increment(ref leases) == 1;
            var time = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 5).ToUnixTimeSeconds();
            var video = new Uri(new Uri(Source), $"{(expired ? "expired" : "renewed")}.mp4?expire={time}");
            var response = JsonSerializer.SerializeToUtf8Bytes(new
            {
                title = "Signed URL fixture",
                formats = new[] { new { url = video.AbsoluteUri, protocol = "http", width = 640, height = 360, vcodec = "h264", acodec = "aac" } }
            });
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {response.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(response, ct);
        }

        public void Dispose()
        {
            lifetime.Cancel();
            listener.Stop();
            lifetime.Dispose();
        }
    }
}
