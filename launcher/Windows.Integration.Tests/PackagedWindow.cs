using System.Diagnostics;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UltimateAiPlayer.Core;
using static UltimateAiPlayer.Playback.Tests.Program;

namespace UltimateAiPlayer.Playback.Tests;

internal static class PackagedWindow
{
    private static readonly string ExpectedVersion = Environment.GetEnvironmentVariable("UAI_CI_VERSION") ?? "0.4.1";

    public static void VerifyExecutable(string executable)
    {
        var host = Path.Combine(Path.GetDirectoryName(executable)!, "UltimateAIPlayer.BrowserHost.exe");
        Check(!SendNativeMessageAsync(host, """{"url":"file:///C:/Windows/explorer.exe","args":"--wrong"}""")
            .GetAwaiter().GetResult(), "Published Native Messaging Host accepted a malformed or unsafe request.");
        using (var unexpected = RunningLauncher(executable))
            Check(unexpected is null, "An invalid Native Messaging request launched the player.");
        Check(SendNativeMessageAsync(host, """{"url":"https://example.com/cold-start"}""").GetAwaiter().GetResult(),
            "Published Native Messaging Host did not launch and reach a closed launcher.");
        using var process = RunningLauncher(executable)
            ?? throw new InvalidOperationException("The installed Windows executable did not launch through Native Messaging.");
        try
        {
            var timer = Stopwatch.StartNew();
            while (!process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(15))
            {
                process.Refresh();
                var handle = process.MainWindowHandle;
                if (handle != IntPtr.Zero)
                {
                    Check(AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(handle), new IntPtr(-4)),
                        "The installed EXE's actual window does not have PerMonitorV2 DPI awareness.");
                    Check(process.CloseMainWindow() && process.WaitForExit(10000),
                        "The installed EXE did not close normally.");
                    Console.WriteLine("PASS Native Messaging cold launch, installed EXE actual HWND with PerMonitorV2 and normal close.");
                    return;
                }
                Thread.Sleep(100);
            }
            throw new InvalidOperationException("The installed Windows EXE did not open a main window.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
    }

    private static Process? RunningLauncher(string executable)
    {
        Process? match = null;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            try
            {
                if (match is null && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                {
                    match = process;
                    continue;
                }
            }
            catch (System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        return match;
    }

    private static async Task<bool> SendNativeMessageAsync(string executable, string json)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(23));
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        }) ?? throw new InvalidOperationException("The packaged Native Messaging Host did not start.");
        try
        {
            var data = Encoding.UTF8.GetBytes(json);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
            await process.StandardInput.BaseStream.WriteAsync(header, timeout.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.WriteAsync(data, timeout.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(timeout.Token).ConfigureAwait(false);
            await process.StandardOutput.BaseStream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(header);
            Check(size is > 0 and <= 4096, "Invalid Native Messaging response framing.");
            var reply = new byte[size];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            using var response = JsonDocument.Parse(reply);
            return response.RootElement.GetProperty("accepted").GetBoolean();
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

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    public static void Verify(string launcherAssembly, string evidence, string playerRoot, string fixture)
    {
        var launcher = Assembly.LoadFrom(launcherAssembly);
        Check(launcher.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0] ==
              ExpectedVersion,
            $"The visual test must use the installed {ExpectedVersion} assembly.");
        var appType = launcher.GetType("UltimateAiPlayer.Windows.App", throwOnError: true)!;
        var app = (Application)Activator.CreateInstance(appType)!;
        appType.GetMethod("InitializeComponent")!.Invoke(app, null);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        WaitUntil(app.Dispatcher, () => app.MainWindow?.IsLoaded == true,
            "The installed WPF window did not open through its startup resource.");
        var window = app.MainWindow!;
        Check(window.GetType().Assembly == launcher, "The verified window must come from the installed app.");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            var loading = (Task)window.GetType().GetField("_stateWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            WaitUntil(window, () => window.IsLoaded && loading.IsCompleted,
                "The installed WPF window did not complete startup.");
            Check(app.Windows.Cast<Window>().All(item => AutomationProperties.GetAutomationId(item) != "WelcomeWindow"),
                "An installation without the graphically created first-run marker must not display a welcome.");
            var navigation = Find<TabControl>(window, "Navigation");
            var home = Find<TabItem>(window, "HomeTab");
            var nativeHost = Path.Combine(Path.GetDirectoryName(launcherAssembly)!, "UltimateAIPlayer.BrowserHost.exe");
            const string incoming = "https://example.com/already-open.mp4";
            var browser = SendNativeMessageAsync(nativeHost, JsonSerializer.Serialize(new { url = incoming }));
            WaitUntil(window, () => browser.IsCompleted &&
                Find<TextBox>(window, "SourceInput").Text == incoming,
                "Existing packaged WPF instance did not receive the Native Messaging URL.");
            Check(browser.GetAwaiter().GetResult() && Find<TextBlock>(window, "PlaybackStatus").Text == "Готов к воспроизведению",
                "Browser handoff either failed or started playback without user action.");
            Console.WriteLine("PASS packaged native host delivered its URL to the running launcher without autoplay.");
            VerifyChoices(window, "QualityInput", (VideoQuality.Auto, "Авто — лучшее доступное"), (VideoQuality.P480, "480p"),
                (VideoQuality.P720, "720p"), (VideoQuality.P1080, "1080p"),
                (VideoQuality.P1440, "1440p"), (VideoQuality.P2160, "2160p"));
            VerifyModes(window, "ModeInput");
            VerifyTargets(window, "AiTargetInput");
            Capture(window, Path.Combine(evidence, "wpf-home.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);

            navigation.SelectedItem = Find<TabItem>(window, "SettingsTab");
            Refresh(window);
            VerifyChoices(window, "DefaultQualityInput", (VideoQuality.Auto, "Авто — лучшее доступное"), (VideoQuality.P1080, "1080p"),
                (VideoQuality.P2160, "2160p"));
            VerifyModes(window, "DefaultModeInput");
            VerifyTargets(window, "DefaultAiTargetInput");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Refresh(window);
            VerifyScroll(window, "SettingsScroll");
            CheckContrast(Find<Button>(window, "SaveSettingsButton"));
            Capture(window, Path.Combine(evidence, "wpf-settings-150pct-render.png"), 144);

            navigation.SelectedItem = Find<TabItem>(window, "HelpTab");
            Refresh(window);
            var help = Find<ListBox>(window, "HelpCategories");
            var topics = help.Items.OfType<ListBoxItem>().ToArray();
            Check(topics.Length == 8 && topics.Select(AutomationProperties.GetAutomationId).Distinct().Count() == 8,
                "The installed help is missing a topic or has duplicate navigation IDs.");
            help.SelectedItem = topics.Single(topic => AutomationProperties.GetAutomationId(topic) == "HelpCategory-online");
            Refresh(window);
            Check(Find<TextBlock>(window, "HelpCategoryTitle").IsVisible && Find<Button>(window, "HelpShowWelcome").IsVisible,
                "Help content and Welcome control must stay usable at the minimum window size.");
            VerifyScroll(window, "HelpArticle");
            Find<ScrollViewer>(window, "HelpArticle").ScrollToTop();
            Refresh(window);
            Capture(window, Path.Combine(evidence, "wpf-help-150pct-render.png"), 144);
            Console.WriteLine("PASS offline Help has eight categories, scrolls at the minimum size and rendered at 150% DPI.");

            navigation.SelectedItem = home;
            Refresh(window);
            var source = Find<TextBox>(window, "SourceInput");
            var watch = Find<Button>(window, "WatchButton");
            var cancel = Find<Button>(window, "CancelButton");
            var status = Find<TextBlock>(window, "PlaybackStatus");
            var copy = Find<Button>(window, "CopyPlaybackIssueButton");
            source.Text = "ftp://example.invalid/synthetic-video";
            Refresh(window);
            Check(watch.IsEnabled, "Watch was not enabled after entering input.");
            CheckContrast(watch);
            Click(window, watch);
            WaitUntil(window, () => copy.IsVisible && watch.IsEnabled && !cancel.IsEnabled,
                "Playback error did not leave WPF in an actionable state.");
            Check(status.Text != "Готов к воспроизведению" &&
                !string.IsNullOrWhiteSpace(Find<TextBlock>(window, "IssueIdentity").Text) &&
                !string.IsNullOrWhiteSpace(Find<TextBlock>(window, "IssueRecommendation").Text),
                "WPF lost the error identity or next action.");
            CheckContrast(copy);
            VerifyScroll(window, "HomeScroll");
            Capture(window, Path.Combine(evidence, "wpf-playback-error-200pct-render.png"), 192);
            VerifyClipboard(window, copy);

            navigation.SelectedItem = Find<TabItem>(window, "DiagnosticsTab");
            Refresh(window);
            Check(Find<Button>(window, "CopyLastIssueButton").IsEnabled && Find<Button>(window, "ExportButton").IsEnabled,
                "Last error is unavailable for copying and export from diagnostics.");
            var details = Find<ListBox>(window, "DiagnosticList").Items.Cast<DiagnosticItem>().ToArray();
            Check(details.Any(item => item.Name == "Код ошибки") && details.Any(item => item.Name == "Этап")
                && details.Any(item => item.Name == "Тип исключения") && details.Any(item => item.Name == "Что сделать"),
                "Diagnostics view does not expose structured error fields.");
            Capture(window, Path.Combine(evidence, "wpf-diagnostics.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);

            window.Width = 870;
            window.Height = 690;
            navigation.SelectedItem = Find<TabItem>(window, "QueueTab");
            Find<TextBox>(window, "QueueInput").Text = incoming;
            Click(window, Find<Button>(window, "QueueAddButton"));
            WaitUntil(window, () => Find<ListBox>(window, "QueueList").Items.Count > 0 &&
                Find<Button>(window, "QueuePlayButton").IsEnabled,
                "The packaged queue did not accept the selected direct source.");
            Check(Find<CheckBox>(window, "AutoNextInput").IsChecked == true &&
                Find<Button>(window, "QueueContinueButton").IsEnabled, "Packaged queue controls are unavailable.");
            Capture(window, Path.Combine(evidence, "wpf-queue.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);

            VerifyQueuePlayback(window, launcher, evidence, playerRoot, fixture, nativeHost);
            VerifySourceChoice(window, launcher, fixture);
            VerifyAdaptiveChoice(window, launcher, fixture);

            navigation.SelectedItem = Find<TabItem>(window, "UpdatesTab");
            Refresh(window);
            Check(Find<TextBlock>(window, "UpdateVersions").Text.Contains(ExpectedVersion, StringComparison.Ordinal) &&
                !Find<Button>(window, "InstallUpdateButton").IsEnabled, "Packaged update tab does not show current, action-gated state.");
            Capture(window, Path.Combine(evidence, "wpf-updates.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        }
        finally
        {
            window.Dispatcher.InvokeAsync(window.Close, DispatcherPriority.Input);
            WaitUntil(window, () => closed, "The WPF window failed to close cleanly.");
            app.Shutdown();
        }
        Console.WriteLine("PASS installed WPF window: every selection box, scroll, contrast, playback failure, clipboard and close.");
    }

    private static void VerifyQueuePlayback(Window window, Assembly launcher, string evidence,
        string playerRoot, string fixture, string nativeHost)
    {
        var scratch = Directory.GetParent(evidence)!.FullName;
        var configuredRoot = Path.GetFullPath(playerRoot);
        Check(configuredRoot.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "The queue test may change only the isolated CI copy of the player.");
        var config = Path.Combine(configuredRoot, "portable_config", "mpv.conf");
        var originalConfig = File.ReadAllBytes(config);
        var clips = Enumerable.Range(1, 3).Select(index => Path.Combine(scratch, $"Эпизод {index}.mp4")).ToArray();
        foreach (var clip in clips) File.Copy(fixture, clip);

        try
        {
            File.AppendAllText(config, "\nvo=null\nao=null\nhwdec=no\npause=no\n");
            var navigation = Find<TabControl>(window, "Navigation");
            navigation.SelectedItem = Find<TabItem>(window, "SettingsTab");
            Refresh(window);
            Find<TextBox>(window, "PlayerRootInput").Text = configuredRoot;
            Find<CheckBox>(window, "HistoryEnabledInput").IsChecked = true;
            Click(window, Find<Button>(window, "SaveSettingsButton"));
            WaitUntil(window, () => Find<TextBlock>(window, "WindowStatus").Text == "Настройки сохранены.",
                "The packaged application did not save the controlled player path.");

            navigation.SelectedItem = Find<TabItem>(window, "QueueTab");
            Refresh(window);
            var mode = Find<ComboBox>(window, "QueueModeInput");
            window.Dispatcher.InvokeAsync(() => mode.SelectedValue = PlaybackMode.Original, DispatcherPriority.Input);
            WaitUntil(window, () => Equals(mode.SelectedValue, PlaybackMode.Original), "Queue mode selection did not apply.");
            var queue = Find<ListBox>(window, "QueueList");
            var input = Find<TextBox>(window, "QueueInput");
            var add = Find<Button>(window, "QueueAddButton");
            foreach (var clip in clips)
            {
                input.Text = clip;
                Click(window, add);
                WaitUntil(window, () => Episode(queue.Items.Cast<object>(), clip) is not null, "A controlled episode was not queued.");
            }
            queue.SelectedItem = Episode(queue.Items.Cast<object>(), clips[0]);
            Click(window, Find<Button>(window, "QueuePlayButton"));

            var source = Find<TextBox>(window, "SourceInput");
            var actual = Find<TextBlock>(window, "ActualText");
            var stop = Find<Button>(window, "CancelButton");
            WaitUntil(window, () => source.Text == clips[0] && actual.Text.Contains("1280×720", StringComparison.Ordinal),
                "The first WPF-selected episode did not decode.", seconds: 25);
            WaitUntil(window, () => source.Text == clips[1] && actual.Text.Contains("1280×720", StringComparison.Ordinal) &&
                EpisodeProperty<bool>(Episode(queue.Items.Cast<object>(), clips[0])!, "Watched"),
                "The WPF queue did not start episode two after the real natural EOF of episode one.", seconds: 25);

            const string staged = "https://example.com/while-playing.mp4";
            var received = SendNativeMessageAsync(nativeHost, JsonSerializer.Serialize(new { url = staged }));
            WaitUntil(window, () => received.IsCompleted && source.Text == staged,
                "The browser URL was not staged while the episode was playing.");
            Check(received.GetAwaiter().GetResult() && stop.IsEnabled && (string?)stop.Content == "Остановить",
                "Browser URL delivery interrupted the active episode.");
            var observation = Stopwatch.StartNew();
            WaitUntil(window, () => observation.Elapsed >= TimeSpan.FromSeconds(1.2),
                "The second episode did not have time to advance.");
            Click(window, stop);
            var playback = WindowTask(window, "_playbackWork");
            WaitUntil(window, () => playback.IsCompleted && source.Text == staged &&
                Find<TextBlock>(window, "PlaybackStatus").Text == "Остановлено",
                "The packaged player did not stay stopped after the user's button action.");
            var saving = WindowTask(window, "_stateWork");
            WaitUntil(window, () => saving.IsCompleted, "The queue checkpoint did not finish saving.");

            VerifyReloadedQueue(launcher, clips);
            navigation.SelectedItem = Find<TabItem>(window, "QueueTab");
            Refresh(window);
            Capture(window, Path.Combine(evidence, "wpf-queue-progress.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);
            navigation.SelectedItem = Find<TabItem>(window, "HomeTab");
            source.Clear();
            Refresh(window);
            var continueCard = Find<Border>(window, "ContinueCard");
            var continueProgress = Find<ProgressBar>(window, "ContinueProgress");
            Check(continueCard.IsVisible && continueProgress is { IsVisible: true, Value: > 0 and < 100 },
                "The real stopped episode does not show resumable progress on Home.");
            continueCard.BringIntoView();
            Refresh(window);
            Capture(window, Path.Combine(evidence, "wpf-continue.png"), VisualTreeHelper.GetDpi(window).PixelsPerInchX);
            Console.WriteLine("PASS packaged WPF queue: real EOF advances, browser handoff preserves playback, manual stop prevents next, and fresh load retains progress.");
        }
        finally
        {
            File.WriteAllBytes(config, originalConfig);
        }
    }

    private static void VerifySourceChoice(Window window, Assembly launcher, string fixture)
    {
        using var server = new MediaFixtureServer(Path.GetDirectoryName(fixture)!);
        var data = Path.Combine(Path.GetDirectoryName(launcher.Location)!, "Session");
        // Inject the existing loopback-only test route while keeping the installed WPF controls and playback coordinator.
        var appField = window.GetType().GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalApp = appField.GetValue(window);
        appField.SetValue(window, PlaybackConvenience.SourceFixtureApp(data));
        var stop = Find<Button>(window, "CancelButton");
        try
        {
            Find<TabControl>(window, "Navigation").SelectedItem = Find<TabItem>(window, "HomeTab");
            Find<ComboBox>(window, "ModeInput").SelectedValue = PlaybackMode.Original;
            Find<TextBox>(window, "SourceInput").Text = server.Address(MediaFixtureServer.SourceChoicePage);
            var panel = Find<StackPanel>(window, "SourceChoicePanel");
            var list = Find<ComboBox>(window, "SourceChoiceInput");
            var play = Find<Button>(window, "PlaySourceButton");
            Click(window, Find<Button>(window, "WatchButton"));
            WaitUntil(window, () => panel.IsVisible && list.Items.Count == 2,
                "The installed WPF window did not show both resolved HTML5 videos.");
            var labels = list.Items.Cast<object>().Select(item =>
                item.GetType().GetProperty(list.DisplayMemberPath)?.GetValue(item) as string).ToArray();
            Check(!play.IsEnabled && labels is [var first, var second] &&
                first?.Contains("720p", StringComparison.Ordinal) == true && second?.Contains("360p", StringComparison.Ordinal) == true,
                "The installed chooser must display both source qualities and wait for a selection.");
            window.Dispatcher.InvokeAsync(() => list.SelectedIndex = 1, DispatcherPriority.Input);
            WaitUntil(window, () => play.IsEnabled, "Selecting the second source did not enable the explicit play action.");
            Check(!server.WasRequested(MediaFixtureServer.FirstChoiceMedia) && !server.WasRequested(MediaFixtureServer.SecondChoiceMedia),
                "Opening or selecting a row in the installed chooser requested media before confirmation.");

            Click(window, play);
            var actual = Find<TextBlock>(window, "ActualText");
            WaitUntil(window, () => !panel.IsVisible && actual.Text.Contains("640×360", StringComparison.Ordinal),
                "Confirming the second source in the installed chooser did not start the selected video.", seconds: 25);
            WaitUntil(window, () => WindowTask(window, "_playbackWork").IsCompleted,
                "Playback from the installed chooser did not complete.");
            Check(server.Downloads(MediaFixtureServer.SecondChoiceMedia) > 0 &&
                !server.WasRequested(MediaFixtureServer.FirstChoiceMedia) &&
                Find<TextBlock>(window, "PlaybackStatus").Text == "Воспроизведение завершено",
                "Installed WPF did not play the selected source to completion without touching the first.");
            Console.WriteLine("PASS installed WPF displayed both HTML5 sources and played only the explicitly confirmed second video.");
        }
        finally
        {
            try
            {
                var playback = WindowTask(window, "_playbackWork");
                if (!playback.IsCompleted)
                {
                    Click(window, stop);
                    WaitUntil(window, () => playback.IsCompleted, "The source chooser test did not stop cleanly.");
                }
            }
            finally { appField.SetValue(window, originalApp); }
        }
    }

    private static void VerifyAdaptiveChoice(Window window, Assembly launcher, string fixture)
    {
        using var server = new MediaFixtureServer(Path.GetDirectoryName(fixture)!);
        var data = Path.Combine(Path.GetDirectoryName(launcher.Location)!, "Session");
        var appField = window.GetType().GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalApp = appField.GetValue(window);
        appField.SetValue(window, PlaybackConvenience.SourceFixtureApp(data));
        var quality = Find<ComboBox>(window, "AdaptiveQualityInput");
        var audio = Find<ComboBox>(window, "AdaptiveAudioInput");
        var panel = Find<StackPanel>(window, "AdaptiveChoicePanel");
        var play = Find<Button>(window, "PlayAdaptiveButton");
        var watch = Find<Button>(window, "WatchButton");
        var choose = Find<Button>(window, "WatchAdaptiveButton");
        var stop = Find<Button>(window, "CancelButton");

        static object GetRow(ComboBox box, string label) => box.Items.Cast<object>().Single(item =>
            item.GetType().GetProperty(box.DisplayMemberPath)?.GetValue(item) is string text &&
            text.Contains(label, StringComparison.Ordinal));
        try
        {
            Find<TabControl>(window, "Navigation").SelectedItem = Find<TabItem>(window, "HomeTab");
            Find<ComboBox>(window, "ModeInput").SelectedValue = PlaybackMode.Original;
            Find<ComboBox>(window, "QualityInput").SelectedValue = VideoQuality.Auto;
            var source = Find<TextBox>(window, "SourceInput");
            source.Text = server.Address("hls-adaptive/master.m3u8");
            Click(window, watch);
            WaitUntil(window, () => panel.IsVisible && quality.Items.Count == 3 && audio.Items.Count == 3,
                "Installed WPF did not offer Auto and two HLS resolutions and audio languages.");
            var low = GetRow(quality, "640×360");
            window.Dispatcher.InvokeAsync(() => quality.SelectedItem = low, DispatcherPriority.Input);
            WaitUntil(window, () => ReferenceEquals(quality.SelectedItem, low) && audio.Items.Count == 3,
                "Installed WPF did not update audio options for the selected quality.");
            var russian = GetRow(audio, "Russian");
            window.Dispatcher.InvokeAsync(() => audio.SelectedItem = russian, DispatcherPriority.Input);
            WaitUntil(window, () => ReferenceEquals(audio.SelectedItem, russian) && play.IsEnabled,
                "Installed WPF did not select the explicit second audio rendition.");
            Check(!server.RequestedFiles.Any(file => file.EndsWith(".ts", StringComparison.Ordinal)),
                "Installed WPF downloaded adaptive media before the explicit confirmation.");
            Click(window, play);
            var actual = Find<TextBlock>(window, "ActualText");
            WaitUntil(window, () => !panel.IsVisible && actual.Text.Contains("640×360", StringComparison.Ordinal),
                "Installed WPF did not start the explicit adaptive choice.", seconds: 25);
            WaitUntil(window, () => WindowTask(window, "_playbackWork").IsCompleted,
                "Playback from the adaptive chooser did not complete.");
            Check(server.RequestedFiles.Any(file => file.StartsWith("/hls-adaptive/audio-ru-", StringComparison.Ordinal)) &&
                !server.RequestedFiles.Any(file => file.StartsWith("/hls-adaptive/audio-en-", StringComparison.Ordinal)) &&
                Find<TextBlock>(window, "PlaybackStatus").Text == "Воспроизведение завершено",
                "Installed WPF did not play the explicit audio rendition to completion.");
            Console.WriteLine("PASS installed WPF selected exact HLS resolution and audio before real mpv playback.");

            source.Text = server.Address("hls-adaptive/master-single-audio.m3u8");
            Click(window, choose);
            WaitUntil(window, () => panel.IsVisible && quality.Items.Count == 3 && audio.Items.Count == 2,
                "Installed WPF did not offer the manual chooser for an otherwise automatic stream.");
            Check(!server.RequestedFiles.Any(file => file.StartsWith("/hls-adaptive/video-720-", StringComparison.Ordinal)),
                "The manual chooser requested the default video before confirmation.");
            Click(window, stop);
            WaitUntil(window, () => WindowTask(window, "_playbackWork").IsCompleted,
                "Cancelling the optional chooser did not end the pending playback.");
            Click(window, watch);
            WaitUntil(window, () => !panel.IsVisible && actual.Text.Contains("1280×720", StringComparison.Ordinal),
                "Installed WPF did not start the highest single-audio HLS variation from the primary action.", seconds: 25);
            WaitUntil(window, () => WindowTask(window, "_playbackWork").IsCompleted,
                "Automatic adaptive playback did not complete.");
            Check(server.RequestedFiles.Any(file => file.StartsWith("/hls-adaptive/video-720-", StringComparison.Ordinal)) &&
                server.RequestedFiles.Any(file => file.StartsWith("/hls-adaptive/audio-en-", StringComparison.Ordinal)) &&
                Find<TextBlock>(window, "PlaybackStatus").Text == "Воспроизведение завершено",
                "Automatic playback did not fetch the best available video and the only declared audio.");
            Console.WriteLine("PASS installed WPF quick-launched single-audio HLS and kept its manual chooser available.");
        }
        finally
        {
            try
            {
                var playback = WindowTask(window, "_playbackWork");
                if (!playback.IsCompleted)
                {
                    Click(window, stop);
                    WaitUntil(window, () => playback.IsCompleted, "The adaptive chooser test did not stop cleanly.");
                }
            }
            finally { appField.SetValue(window, originalApp); }
        }
    }

    private static void VerifyReloadedQueue(Assembly launcher, string[] clips)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UltimateAIPlayer");
        var storeType = launcher.GetType("UltimateAiPlayer.Windows.LocalStateStore", throwOnError: true)!;
        var store = Activator.CreateInstance(storeType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, args: [directory], culture: null);
        var state = storeType.GetMethod("Load")!.Invoke(store, null)!;
        var persisted = EpisodeProperty<object>(state, "Queue");
        var episodes = EpisodeProperty<System.Collections.IEnumerable>(persisted, "Episodes").Cast<object>().ToArray();
        var first = Episode(episodes, clips[0])!;
        var second = Episode(episodes, clips[1])!;
        var third = Episode(episodes, clips[2])!;
        Check(EpisodeProperty<bool>(first, "Watched") && !EpisodeProperty<bool>(second, "Watched") &&
            EpisodeProperty<double>(second, "PositionSeconds") >= 0.5 && !EpisodeProperty<bool>(third, "Watched") &&
            EpisodeProperty<double>(third, "PositionSeconds") == 0 &&
            EpisodeProperty<Guid?>(persisted, "ActiveId") == EpisodeProperty<Guid>(second, "Id") &&
            EpisodeProperty<PlaybackMode>(persisted, "Mode") == PlaybackMode.Original &&
            Array.IndexOf(episodes, first) < Array.IndexOf(episodes, second) &&
            Array.IndexOf(episodes, second) < Array.IndexOf(episodes, third),
            "Reload did not retain the ended episode, manual stop position, untouched next episode, order and profile.");
    }

    private static object? Episode(IEnumerable<object> items, string source) =>
        items.FirstOrDefault(item => EpisodeProperty<string>(item, "Source") == source);

    private static T EpisodeProperty<T>(object item, string property) => (T)item.GetType().GetProperty(property)!.GetValue(item)!;

    private static Task WindowTask(Window window, string field) =>
        (Task)window.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static void VerifyTargets(Window window, string name) =>
        VerifyChoices(window, name, (AiTargetResolution.Auto, "Авто — по монитору"),
            (AiTargetResolution.FullHd, "Full HD — 1920×1080"), (AiTargetResolution.Qhd, "QHD — 2560×1440"),
            (AiTargetResolution.Uhd, "4K — 3840×2160"), (AiTargetResolution.Maximum, "Максимальное качество"),
            (AiTargetResolution.Adaptive, "Адаптивно — по производительности"));

    private static void VerifyModes(Window window, string name) =>
        VerifyChoices(window, name, (PlaybackMode.Auto, "Автоматический"), (PlaybackMode.Cinema, "Кино AI"),
            (PlaybackMode.Anime, "Аниме AI"), (PlaybackMode.Original, "Оригинал"));

    private static void VerifyChoices<T>(Window window, string name, params (T Value, string Text)[] choices)
    {
        var combo = Find<ComboBox>(window, name);
        foreach (var (value, text) in choices)
        {
            combo.SelectedValue = value;
            Refresh(window);
            Check(Equals(combo.SelectedValue, value), $"{name} did not select enum value {value}.");
            var presenter = (ContentPresenter?)combo.Template.FindName("SelectedLabel", combo);
            Check(presenter is not null, $"{name} has no selected label presenter.");
            var actual = Children(presenter!).OfType<TextBlock>().FirstOrDefault(block => block.IsVisible)?.Text;
            Check(actual == text, $"{name} selected {value}: expected rendered «{text}», got «{actual}».");
        }
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Children(child))
                yield return descendant;
        }
    }

    private static T Find<T>(Window window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidOperationException($"Cannot find {name} in the installed window.");

    private static void VerifyScroll(Window window, string scrollName)
    {
        var scroll = Find<ScrollViewer>(window, scrollName);
        Check(scroll.ScrollableHeight > 0, $"{scrollName} cannot scroll at the minimum window size.");
        scroll.ScrollToBottom();
        Refresh(window);
        Check(Math.Abs(scroll.ScrollableHeight - scroll.VerticalOffset) < 1, $"{scrollName} could not reach the last control.");
    }

    private static void CheckContrast(Button button)
    {
        var visuals = Children(button).OfType<FrameworkElement>().Where(element => element.IsVisible).ToArray();
        var brush = visuals.OfType<TextBlock>().FirstOrDefault()?.Foreground ??
            visuals.OfType<AccessText>().FirstOrDefault()?.Foreground;
        Check(brush is SolidColorBrush && button.Background is SolidColorBrush,
            $"The rendered label colors for {button.Name} are unavailable.");
        var foreground = Luminance(((SolidColorBrush)brush!).Color);
        var background = Luminance(((SolidColorBrush)button.Background).Color);
        var ratio = (Math.Max(foreground, background) + 0.05) / (Math.Min(foreground, background) + 0.05);
        Check(ratio >= 4.5, $"{button.Name} contrast ratio is {ratio:F2}:1.");
    }

    private static double Luminance(Color color) =>
        0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

    private static double Linear(byte channel)
    {
        var value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static void Capture(Window window, string path, double dpi)
    {
        var width = (int)Math.Ceiling(window.ActualWidth * dpi / 96);
        var height = (int)Math.Ceiling(window.ActualHeight * dpi / 96);
        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
        Check(output.Length > 1000, "WPF capture produced an empty image.");
    }

    private static void VerifyClipboard(Window window, Button copy)
    {
        string? payload = null;
        WaitUntil(window, () =>
        {
            try
            {
                Click(window, copy);
                Refresh(window);
                payload = Clipboard.GetText();
                return payload.Contains("\"LastError\"", StringComparison.Ordinal);
            }
            catch (ExternalException)
            {
                return false;
            }
        }, "The clipboard did not receive the packaged UI's structured error.");
        using var json = JsonDocument.Parse(payload!);
        Check(json.RootElement.GetProperty("Version").GetString() == ExpectedVersion,
            "The packaged diagnostic clipboard report does not identify its own build version.");
        var error = json.RootElement.GetProperty("LastError");
        Check(error.GetProperty("Code").GetString()?.Length > 0 && error.GetProperty("Stage").GetString()?.Length > 0 &&
            error.GetProperty("ExceptionType").GetString()?.Length > 0 &&
            error.GetProperty("Recommendation").GetString()?.Length > 0 &&
            !payload!.Contains("example.invalid", StringComparison.Ordinal),
            "The copied failure is missing fields or exposed the supplied URL.");
    }

    private static void Refresh(Window window)
    {
        window.UpdateLayout();
        Pump(window.Dispatcher);
    }

    private static void Click(Window window, Button button) =>
        window.Dispatcher.InvokeAsync(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
            DispatcherPriority.Input);

    private static void Pump(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WaitUntil(Window window, Func<bool> condition, string error, int seconds = 12) =>
        WaitUntil(window.Dispatcher, () =>
        {
            window.UpdateLayout();
            return condition();
        }, error, seconds);

    private static void WaitUntil(Dispatcher dispatcher, Func<bool> condition, string error, int seconds = 12)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            Pump(dispatcher);
            if (condition())
                return;
            Thread.Sleep(25);
        } while (timer.Elapsed < TimeSpan.FromSeconds(seconds));
        throw new InvalidOperationException(error);
    }
}
