using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.Playback.Tests;

internal static class Program
{
    private const string FlowerUrl = "https://interactive-examples.mdn.mozilla.net/media/cc0-videos/flower.mp4";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--dump-single-json", StringComparer.Ordinal))
            return PlaybackConvenience.RunSyntheticExtractorAsync(args).GetAwaiter().GetResult();

        if (args is ["--native-relay", ..])
            return NativeRelayBenchmark.RunAsync(args[1..]).GetAwaiter().GetResult();
        if (args is ["--native-local-control", ..])
            return NativeRelayBenchmark.RunAsync(args[1..], localControl: true).GetAwaiter().GetResult();
        if (args is ["--native-publisher-control", ..])
            return NativeRelayBenchmark.RunAsync(args[1..], publisherControl: true).GetAwaiter().GetResult();

        var adaptiveOnly = args is ["--adaptive-playback-only", ..];
        var publisherOnly = args is ["--publisher-mse-playback-only", ..];
        if (adaptiveOnly || publisherOnly)
            args = args[1..];
        if (args is not [var installedApp, var playerRoot, var fixture, var evidence])
        {
            Console.Error.WriteLine("Usage: UltimateAiPlayer.Playback.Tests [--adaptive-playback-only | --publisher-mse-playback-only] <installed app folder> <mpv-AnimeJaNai root> <synthetic mp4> <evidence folder>");
            return 2;
        }

        try
        {
            installedApp = Path.GetFullPath(installedApp);
            playerRoot = Path.GetFullPath(playerRoot);
            fixture = Path.GetFullPath(fixture);
            evidence = Path.GetFullPath(evidence);
            Directory.CreateDirectory(evidence);
            Check(OperatingSystem.IsWindows(), "An actual Windows runner is required.");
            Check(File.ReadAllText(Path.Combine(playerRoot, "version.txt")).Trim() == "3.13.0",
                "Use the verified installed mpv-AnimeJaNai 3.13.0 distribution.");
            Console.WriteLine("Player distribution: mpv-AnimeJaNai 3.13.0.");
            if (publisherOnly)
            {
                var settings = new PlayerSettings(playerRoot, PlaybackMode.Original, HistoryEnabled: false);
                Task.Run(async () =>
                {
                    var data = Path.Combine(installedApp, "Session");
                    var assets = Path.GetDirectoryName(fixture)!;
                    await PlaybackConvenience.VerifyPublisherMseAsync(data, settings, assets);
                    await PlaybackConvenience.VerifyPublisherMseCorruptionAsync(data, settings, assets);
                }).GetAwaiter().GetResult();
                return 0;
            }
            if (adaptiveOnly)
            {
                Task.Run(async () =>
                {
                    using var server = new MediaFixtureServer(Path.GetDirectoryName(fixture)!);
                    var settings = new PlayerSettings(playerRoot, PlaybackMode.Original, HistoryEnabled: false);
                    await PlaybackConvenience.VerifyAdaptiveChoiceAsync(Path.Combine(installedApp, "Session"), settings, server, AdaptiveManifestKind.Hls);
                    await PlaybackConvenience.VerifyAdaptiveChoiceAsync(Path.Combine(installedApp, "Session"), settings, server, AdaptiveManifestKind.Dash);
                    await PlaybackConvenience.VerifyDeferredSubtitlePlaybackAsync(Path.Combine(installedApp, "Session"), settings, server);
                }).GetAwaiter().GetResult();
                return 0;
            }
            AdaptiveSessionCases.Verify();
            Check(MpvIpc.HttpFailureStatus("https: HTTP error 403 Forbidden") == 403 &&
                MpvIpc.HttpFailureStatus("HTTP error 404 Not Found") == 404 &&
                MpvIpc.HttpFailureStatus("http: HTTP error 429 Too Many Requests") == 429 &&
                MpvIpc.HttpFailureStatus("https: HTTP error 503 Service Unavailable") == 503 &&
                MpvIpc.HttpFailureStatus("media title: HTTP error 403 Forbidden") is null &&
                MpvIpc.HttpFailureStatus("https: HTTP error 4290") is null,
                "Native HTTP recovery must distinguish FFmpeg status codes without retaining raw messages.");
            Check(PresentationRate.TryReadFlip("123 end video-flip\r"u8, out var stamp) && stamp == 123 &&
                PresentationRate.TryReadFlip("123 end video-flip"u8, out _) &&
                !PresentationRate.TryReadFlip("123 start video-flip"u8, out _) &&
                !PresentationRate.TryReadFlip("12345678901234567890 end video-flip"u8, out _),
                "Presentation statistics must count valid completed flip timestamps only.");
            using var viewport = JsonDocument.Parse("""{"w":1920,"h":1080,"ml":0,"mr":0,"mt":140,"mb":140}""");
            Check(MpvObservation.ViewportRaster(viewport.RootElement) == new VideoRaster(1920, 800) &&
                MpvObservation.ViewportRaster(default) is null,
                "Visible output must exclude letterboxing and report unknown for a missing surface.");
            var executablePassed = VerifyUiCase("Packaged EXE", () =>
                PackagedWindow.VerifyExecutable(Path.Combine(installedApp, "UltimateAIPlayer.exe")));
            var visualPassed = VerifyUiCase("WPF", () => PackagedWindow.Verify(
                Path.Combine(installedApp, "UltimateAIPlayer.dll"), evidence, playerRoot, fixture));
            Task.Run(() => VerifyPlaybackAsync(Path.Combine(installedApp, "Session"), playerRoot, fixture)).GetAwaiter().GetResult();
            return executablePassed && visualPassed ? 0 : 1;
        }
        catch (PlaybackFailureException error)
        {
            Console.Error.WriteLine(
                $"Windows playback failed: {error.Failure.Code} ({error.Failure.Stage}), exit={error.Failure.ExitCode}, ipc={error.Failure.IpcCommand}");
            Console.Error.WriteLine($"Lifecycle: {string.Join(", ", error.Failure.Events ?? [])}");
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static bool VerifyUiCase(string name, Action verify)
    {
        try
        {
            verify();
            return true;
        }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            Console.Error.WriteLine($"{name} acceptance failed: {cause}");
            return false;
        }
    }

    private static async Task VerifyPlaybackAsync(string sessions, string playerRoot, string fixture)
    {
        var failures = 0;
        async Task RunCase(string name, Func<Task> verify)
        {
            try { await verify(); }
            catch (PlaybackFailureException error)
            {
                failures++;
                Console.Error.WriteLine(
                    $"FAIL {name}: {error.Failure.Code} ({error.Failure.Stage}), exit={error.Failure.ExitCode}, ipc={error.Failure.IpcCommand}");
                Console.Error.WriteLine($"Lifecycle: {string.Join(", ", error.Failure.Events ?? [])}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}");
            }
        }

        await RunCase("Wrong-PID named pipe", VerifyWrongProcessPipeAsync);
        await RunCase("Live process disconnects an active IPC command", VerifyDisconnectedPipeAsync);
        await RunCase("Live video-output statistics file", PlaybackConvenience.VerifyPresentationTraceAsync);
        await RunCase("Deferred DASH subtitles and indexed startup", () =>
        {
            PlaybackConvenience.VerifyDeferredDashPolicy();
            return Task.CompletedTask;
        });
        await RunCase("Source identity on re-resolution", () =>
        {
            PlaybackConvenience.VerifySourceIdentity();
            return Task.CompletedTask;
        });
        var settings = new PlayerSettings(playerRoot, PlaybackMode.Original, HistoryEnabled: false);
        var local = new MediaCandidate(fixture, null, null, null, null, new Dictionary<string, string>());
        var media = new ResolvedMedia(fixture, "SDR fixture", [local], true);
        await RunCase("Default mpv.net", () => VerifySessionAsync(media, local, sessions, settings, proxy: null,
            expectedRaster: "1280×720", "Local SDR with default mpv.net", cancelWhenPlaying: false));
        await RunCase("Auto", () => VerifySessionAsync(media, local, sessions, settings with { Mode = PlaybackMode.Auto }, proxy: null,
            expectedRaster: "1280×720", "Local SDR in Auto with CinemaBalanced unavailable", cancelWhenPlaying: true));
        if (File.Exists(Path.Combine(playerRoot, "mpv.exe")))
            await RunCase("Standalone native mpv", () => VerifySessionAsync(media, local, sessions, settings, proxy: null,
                expectedRaster: "1280×720", "Local SDR with native mpv", cancelWhenPlaying: true, preferNative: true));

        await RunCase("Original fallback", () => VerifyOriginalFallbackAsync(media, local, sessions, settings));
        using var server = new MediaFixtureServer(Path.GetDirectoryName(fixture)!);
        // This explicit loopback policy exists only in the Windows test assembly.
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        using var proxy = new GuardedMediaProxy(policy);
        var resolver = new UniversalLinkResolver(policy);
        await RunCase("Cancel while choosing an HTML5 source", () =>
            PlaybackConvenience.VerifySourceChoiceCancellationAsync(sessions, settings, server));
        await RunCase("Play the second HTML5 source", () =>
            PlaybackConvenience.VerifySourceChoiceAsync(sessions, settings, server));
        await RunCase("Nested public HTML5", async () =>
        {
            var htmlOnly = new UniversalLinkResolver(policy, executableLookup: (_, _) => null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var embedded = await htmlOnly.ResolveAsync(server.Address("watch.html"), VideoQuality.Auto,
                new ResolverOptions(settings.PlayerRoot), proxy, deadline.Token);
            Check(embedded.Candidates.FirstOrDefault()?.Video == server.Address("synthetic-sdr.mp4"),
                "The embedded HTML5 source did not resolve to the fixture video.");
            await VerifySessionAsync(embedded, embedded.Candidates[0], sessions, settings, proxy.ProxyUrl,
                expectedRaster: "1280×720", "Nested HTML5 via guarded HTTP", cancelWhenPlaying: true);
            Check(server.RequestedFiles.Contains("/watch.html") && server.RequestedFiles.Contains("/embed/player.html") &&
                server.RequestedFiles.Contains("/synthetic-sdr.mp4"), "Expected actual GETs of the two pages and video.");
        });
        await RunCase("Local HLS", () => VerifyManifestAsync(server, proxy, resolver, sessions, settings,
            "hls/stream.m3u8", ".ts", "Local HLS"));
        await RunCase("Local DASH", async () =>
        {
            await ProbeNativeDashAsync(playerRoot, fixture);
            try
            {
                await VerifyManifestAsync(server, proxy, resolver, sessions, settings,
                    "dash/stream.mpd", ".m4s", "Local DASH");
                Check(server.RequestedFiles.Contains("/dash/init-stream0.m4s") &&
                    server.RequestedFiles.Any(file => file.StartsWith("/dash/chunk-stream0-", StringComparison.Ordinal)),
                    "The DASH decoder must fetch both the initialization and media fragments.");
            }
            catch (PlaybackFailureException)
            {
                await ReportDashProbeAsync(playerRoot, server.Address("dash/stream.mpd"), proxy.ProxyUrl);
                throw;
            }
            finally
            {
                Console.WriteLine("DASH fixture GETs: " + string.Join(", ", server.RequestedFiles
                    .Where(file => file.StartsWith("/dash/", StringComparison.Ordinal)).Order()));
            }
        });
        await RunCase("Local HLS explicit quality and audio", () =>
            PlaybackConvenience.VerifyAdaptiveChoiceAsync(sessions, settings, server, AdaptiveManifestKind.Hls));
        await RunCase("Local DASH explicit quality and audio", () =>
            PlaybackConvenience.VerifyAdaptiveChoiceAsync(sessions, settings, server, AdaptiveManifestKind.Dash));
        await RunCase("Deferred DASH subtitles", () =>
            PlaybackConvenience.VerifyDeferredSubtitlePlaybackAsync(sessions, settings, server));
        await RunCase("Publisher MediaSource plan pause and seek", () =>
            PlaybackConvenience.VerifyPublisherMseAsync(sessions, settings, Path.GetDirectoryName(fixture)!));
        await RunCase("Publisher MediaSource final fragment fails playback", () =>
            PlaybackConvenience.VerifyPublisherMseCorruptionAsync(sessions, settings, Path.GetDirectoryName(fixture)!));
        await RunCase("Separate HTTP audio and video", () => VerifySplitAsync(server, proxy, sessions, settings));
        await RunCase("Direct HTTPS MP4 (MDN CC0)", () => VerifyPublicStreamAsync(sessions, playerRoot, settings));
        await RunCase("Track selection and natural completion", () => PlaybackConvenience.VerifyTracksAsync(sessions,
            settings, Path.Combine(Path.GetDirectoryName(fixture)!, "track-fixture.mkv")));
        await RunCase("Manual player quit", () => PlaybackConvenience.VerifyQuitAsync(sessions, settings, fixture));
        await RunCase("Close visible mpv.net window", () =>
            PlaybackConvenience.VerifyWindowOrProcessExitAsync(sessions, settings,
                Path.Combine(Path.GetDirectoryName(fixture)!, "seek-fixture.mp4"), crash: false, VerifyPlayerDisplay));
        await RunCase("Unexpected mpv process death", () =>
            PlaybackConvenience.VerifyWindowOrProcessExitAsync(sessions, settings, fixture, crash: true));
        await RunCase("Buffered and unbuffered HTTP seeks", () =>
            PlaybackConvenience.VerifyHttpSeeksAsync(sessions, settings, server));
        await RunCase("DASH seek stall resumes the selected tracks", () =>
            PlaybackConvenience.VerifyDashSeekRecoveryAsync(sessions, settings, Path.GetDirectoryName(fixture)!));
        var recoveryFixture = Path.Combine(Path.GetDirectoryName(fixture)!, "recovery-fixture.mp4");
        await RunCase("Native media variant fallback preserves HTTP access refusals", () =>
            PlaybackConvenience.VerifyMissingVariantFallbackAsync(sessions, settings, Path.GetDirectoryName(fixture)!));
        await RunCase("HTTP 429 during actual media GET", () =>
            PlaybackConvenience.VerifyTransferLimitAsync(sessions, settings, recoveryFixture));
        await RunCase("Recovery after network interruption", () =>
            PlaybackConvenience.VerifyRecoveryAsync(sessions, settings, recoveryFixture, cancelRecovery: false));
        await RunCase("Cancellation during network recovery", () =>
            PlaybackConvenience.VerifyRecoveryAsync(sessions, settings, recoveryFixture, cancelRecovery: true));
        await RunCase("Expired signed source", () => PlaybackConvenience.VerifySignedRefreshAsync(sessions, settings, recoveryFixture));
        Check(failures == 0, $"Windows playback acceptance failures: {failures}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public MonitorRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo result);

    private static void VerifyPlayerDisplay(Process player)
    {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        Check(previous != IntPtr.Zero, "The monitor check must run in a PerMonitorV2 DPI context.");
        try
        {
            var handle = player.MainWindowHandle;
            Check(handle != IntPtr.Zero, "The test player did not expose a visible HWND.");
            var monitor = MonitorFromWindow(handle, 0);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Check(monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info), "The playback monitor has no reported bounds.");
            var physical = PlaybackDisplay.ForProcess(player);
            var bounds = info.Monitor;
            Check(physical is { } raster && raster.Width == bounds.Right - bounds.Left &&
                raster.Height == bounds.Bottom - bounds.Top,
                "Physical raster detection did not match the actual playback window's device-pixel bounds.");
            Console.WriteLine($"PASS player HWND matched its monitor's physical {bounds.Right - bounds.Left}×{bounds.Bottom - bounds.Top} raster.");
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    private static async Task VerifyWrongProcessPipeAsync()
    {
        var name = "UltimateAIPlayer-Test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accepting = server.WaitForConnectionAsync(timeout.Token);
        var rejected = false;
        try
        {
            await using var unexpected = await MpvIpc.ConnectAsync(name, Environment.ProcessId + 1,
                TimeSpan.FromSeconds(5), timeout.Token);
        }
        catch (UnauthorizedAccessException) { rejected = true; }
        await accepting;
        Check(rejected, "The real Windows IPC client accepted a pipe from the wrong PID.");
        Console.WriteLine("PASS Windows IPC connects only to the expected process.");
    }

    private static async Task VerifyDisconnectedPipeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var name = "UltimateAIPlayer-Disconnect-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Missing Windows user SID.");
        var acl = new PipeSecurity();
        acl.SetOwner(user);
        acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl);
        var accepting = server.WaitForConnectionAsync(token);
        await using var ipc = await MpvIpc.ConnectAsync(name, Environment.ProcessId, TimeSpan.FromSeconds(5), token);
        await accepting;
        using var reader = new StreamReader(server, leaveOpen: true);
        var waiting = ipc.PropertyAsync("time-pos", token);
        Check(await reader.ReadLineAsync(token) is not null, "The server did not receive the pending IPC command.");
        server.Disconnect();
        try { await waiting; }
        catch (MpvLinkException ex) when (!ex.TimedOut)
        {
            Console.WriteLine("PASS loss of a real named pipe while its owning process is alive interrupts the outstanding command.");
            return;
        }
        throw new InvalidOperationException("A real IPC disconnect did not interrupt the pending property read.");
    }

    private static async Task VerifyOriginalFallbackAsync(ResolvedMedia media, MediaCandidate candidate,
        string sessions, PlayerSettings settings)
    {
        var broken = Directory.CreateTempSubdirectory("ultimate-ai-guard-test-").FullName;
        try
        {
            foreach (var source in Directory.EnumerateFiles(sessions, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(broken, Path.GetRelativePath(sessions, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }
            File.WriteAllText(Path.Combine(broken, "ultimate_ai_session.lua"), "-- Omit the primary readiness signal in this fixture.");
            var events = new ConcurrentQueue<string>();
            using var session = new PlayerSession(settings, new PlaybackTestOptions(
                DataDirectory: broken, Headless: true, ObserveEvent: events.Enqueue));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            await session.PrepareAsync(null, deadline.Token);
            var updates = new ConcurrentQueue<PlaybackUpdate>();
            var progress = new CallbackProgress<PlaybackUpdate>(updates.Enqueue);
            var primary = await session.RunAsync(media, candidate, null, settings, 0, progress, deadline.Token);
            Check(primary is { Failed: true, TryOriginal: true, Failure.Code: "LUA_READY_TIMEOUT" },
                "The broken test guard did not surface its distinct primary failure.");
            var recovered = await session.RunOriginalFallbackAsync(media, candidate, null, settings, primary,
                progress, deadline.Token);
            if (recovered.Failure is { } failure)
                throw new PlaybackFailureException(failure);
            Check(!recovered.Failed && updates.Any(update => update is
                { Started: true, PositionSeconds: >= 0.75, Actual: not null }
                && update.Actual.Contains("1280×720", StringComparison.Ordinal)),
                "The bounded Original fallback did not decode and advance after the primary guard failure.");
            Check(updates.Any(update => update.Notice?.Code == "LUA_READY_TIMEOUT") &&
                updates.Where(update => update.Started).All(update => update.Status.Contains("Original", StringComparison.Ordinal)
                    || update.Status == "Просмотр завершён"),
                "The Original fallback hid the cause or announced another mode.");
            VerifyOrder(events.ToArray(), ["process.started", "ipc.connected", "process.closed",
                "fallback.process.started", "fallback.media.file-loaded", "fallback.media.end-file", "fallback.process.closed"]);
            Console.WriteLine("PASS broken primary Lua: visible failure and real fallback playback in Original.");
        }
        finally
        {
            Directory.Delete(broken, recursive: true);
        }
    }

    private static async Task VerifyManifestAsync(MediaFixtureServer server, GuardedMediaProxy proxy,
        UniversalLinkResolver resolver, string sessions, PlayerSettings settings, string path, string segmentExtension,
        string label)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var manifest = await resolver.ResolveAsync(server.Address(path), VideoQuality.Auto,
            new ResolverOptions(settings.PlayerRoot), proxy, timeout.Token);
        Check(!manifest.IsLocal && manifest.Candidates.Count > 0, $"{label}: no remote candidate from the resolver.");
        await VerifySessionAsync(manifest, manifest.Candidates[0], sessions, settings, proxy.ProxyUrl,
            expectedRaster: "1280×720", label, cancelWhenPlaying: true);
        Check(server.RequestedFiles.Any(file => file.EndsWith(segmentExtension, StringComparison.Ordinal)),
            $"{label}: the decoder did not request a media segment.");
    }

    private static async Task ProbeNativeDashAsync(string playerRoot, string fixture)
    {
        var lines = await NativeProbeAsync(playerRoot,
            ["--demuxer=lavf", "--demuxer-lavf-format=help", "--", fixture]);
        if (!lines.Any(line => line.Contains("Available lavf input formats:", StringComparison.Ordinal)))
        {
            Console.WriteLine("The exact mpv.exe did not publish its lavf input list.");
            return;
        }
        var supported = lines.Any(line => line.Contains("dash :", StringComparison.Ordinal) &&
            line.Contains("Dynamic Adaptive Streaming over HTTP", StringComparison.Ordinal));
        Console.WriteLine($"Exact mpv.exe advertises the native DASH input demuxer: {supported}.");
    }

    private static async Task ReportDashProbeAsync(string playerRoot, string source, string proxy)
    {
        const string protocols = "http,https,tcp,tls,httpproxy,crypto";
        var output = await NativeProbeAsync(playerRoot,
            ["--msg-level=all=warn,lavf=debug,curl=debug", "--end=1", "--tls-verify=yes",
                "--http-proxy=" + proxy, $"--demuxer-lavf-o=protocol_whitelist=%{protocols.Length}%{protocols}",
                "--", source], proxy);
        foreach (var line in output.Where(line => line.Contains("dash", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("protocol", StringComparison.OrdinalIgnoreCase)).TakeLast(12))
        {
            Console.WriteLine("Synthetic DASH CLI: " + line.Trim()
                .Replace(source, "<fixture-mpd>", StringComparison.Ordinal)
                .Replace(proxy, "<fixture-proxy>", StringComparison.Ordinal));
        }
    }

    private static async Task<string[]> NativeProbeAsync(string playerRoot, string[] arguments, string? proxy = null)
    {
        var info = new ProcessStartInfo(Path.Combine(playerRoot, "mpv.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = playerRoot
        };
        foreach (var argument in new[] { "--no-config", "--terminal=yes", "--vo=null", "--ao=null" }.Concat(arguments))
            info.ArgumentList.Add(argument);
        if (proxy is not null)
        {
            foreach (var variable in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY" })
                info.Environment[variable] = proxy;
            foreach (var variable in new[] { "no_proxy", "NO_PROXY", "all_proxy", "ALL_PROXY" })
                info.Environment.Remove(variable);
        }

        using var process = Process.Start(info);
        if (process is null)
            return [];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return (await output + "\n" + await errors).Split('\n');
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("The exact mpv.exe diagnostic probe timed out.");
            return [];
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
    }

    private static async Task VerifySplitAsync(MediaFixtureServer server, GuardedMediaProxy proxy,
        string sessions, PlayerSettings settings)
    {
        var video = server.Address("synthetic-sdr.mp4");
        var audio = server.Address("external-audio.m4a");
        var split = new MediaCandidate(video, audio, 1280, 720, 24, new Dictionary<string, string>());
        var source = new ResolvedMedia(video, "Split A/V fixture", [split], false);
        await VerifySessionAsync(source, split, sessions, settings, proxy.ProxyUrl,
            expectedRaster: "1280×720", "Separate HTTP audio and video", cancelWhenPlaying: true);
        Check(server.RequestedFiles.Contains("/external-audio.m4a"),
            "The real split-stream player did not request the external audio file.");
    }

    private static async Task VerifyPublicStreamAsync(string sessions, string playerRoot, PlayerSettings settings)
    {
        using var probeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var proxy = GuardedMediaProxy.Start();
        var resolver = new UniversalLinkResolver();
        var direct = await resolver.ResolveAsync(FlowerUrl, VideoQuality.Auto, new ResolverOptions(playerRoot),
            proxy, probeDeadline.Token);
        Check(!direct.IsLocal && direct.Candidates.Count > 0, "Resolver did not return the direct HTTPS MP4.");
        await VerifySessionAsync(direct, direct.Candidates[0], sessions, settings, proxy.ProxyUrl,
            expectedRaster: null, "Direct HTTPS MP4 (MDN CC0)", cancelWhenPlaying: true);
    }

    private static async Task VerifySessionAsync(ResolvedMedia media, MediaCandidate candidate, string sessions,
        PlayerSettings settings, string? proxy, string? expectedRaster, string label, bool cancelWhenPlaying,
        bool preferNative = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var events = new ConcurrentQueue<string>();
        using var session = new PlayerSession(settings, new PlaybackTestOptions(
            DataDirectory: sessions, Headless: true, ObserveEvent: events.Enqueue, PreferNative: preferNative));
        await session.PrepareAsync(null, deadline.Token);
        var updates = new ConcurrentQueue<PlaybackUpdate>();
        var progress = new CallbackProgress<PlaybackUpdate>(update =>
        {
            updates.Enqueue(update);
            if (cancelWhenPlaying && update is { Started: true, PositionSeconds: >= 0.75 })
                stop.Cancel();
        });
        try
        {
            var result = await session.RunAsync(media, candidate, proxy, settings, 0, progress, stop.Token);
            if (result.Failure is { } failure)
                throw new PlaybackFailureException(failure);
            Check(!result.Failed, $"{label}: playback returned a failed result.");
        }
        catch (OperationCanceledException) when (cancelWhenPlaying && stop.IsCancellationRequested && !deadline.IsCancellationRequested)
        {
            Console.WriteLine($"{label}: stop requested after position advanced.");
        }

        var lifecycle = events.ToArray();
        Console.WriteLine($"{label} lifecycle: {string.Join(", ", lifecycle)}");
        List<string> expectedEvents = ["process.started", "ipc.connected", "lua.ready", "media.file-loaded"];
        if (candidate.Audio is not null)
            expectedEvents.Add("media.external-audio-selected");
        if (!cancelWhenPlaying)
            expectedEvents.Add("media.end-file");
        expectedEvents.Add("process.closed");
        VerifyOrder(lifecycle, expectedEvents.ToArray());
        var observed = updates.Where(update => update.Started).ToArray();
        Check(observed.Any(update => update.Actual is { } actual
                && (expectedRaster is null ? actual.Contains('×') : actual.Contains(expectedRaster, StringComparison.Ordinal))
                && !actual.Contains("FPS неизвестна", StringComparison.Ordinal)),
            $"{label}: no actual video raster and FPS from mpv IPC.");
        Check(observed.Select(update => update.PositionSeconds ?? 0).DefaultIfEmpty().Max() >= 0.75,
            $"{label}: playback position did not advance.");
        Check(observed.Any(update => update.RenderingDetails is { } details &&
            details.Contains("Исходное видео", StringComparison.Ordinal) &&
            details.Contains("После фильтров mpv", StringComparison.Ordinal) &&
            details.Contains("Видимое видео в окне вывода", StringComparison.Ordinal) &&
            details.Contains("Пропуски", StringComparison.Ordinal)),
            $"{label}: the player did not observe separate source, filtered output, viewport and drop telemetry.");
        if (settings.Mode == PlaybackMode.Auto)
            Check(updates.Any(update => update.Notice?.Code == "AI_PREPARE_FAILED") &&
                observed.Any(update => update.Status == "Воспроизведение в оригинале") &&
                !observed.Any(update => update.Status == "CinemaBalanced работает"),
                $"{label}: the Auto mode must report AI unavailability and confirm real Original playback.");
        Console.WriteLine($"PASS {label}: real decoder, IPC progress and observed process exit; headless software decoding.");
    }

    private static void VerifyOrder(string[] events, string[] expected)
    {
        var next = 0;
        foreach (var entry in events)
            if (next < expected.Length && entry == expected[next])
                next++;
        if (next < expected.Length)
            throw new InvalidOperationException($"Missing ordered playback lifecycle milestone: {expected[next]}.");
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
