using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

Console.OutputEncoding = Encoding.UTF8;
if (args is not [var installer, var corruptInstaller, var evidence])
    throw new ArgumentException("Pass the standalone setup, its corrupt test copy, and an evidence directory.");
Directory.CreateDirectory(evidence);
var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var disposableTemp = Directory.CreateDirectory(Path.Combine(local, "Temp")).FullName;
// A process started with explicit credentials may inherit the caller's TEMP.
Environment.SetEnvironmentVariable("TEMP", disposableTemp);
Environment.SetEnvironmentVariable("TMP", disposableTemp);
var workspace = Directory.CreateDirectory(Path.Combine(disposableTemp, "Ultimate AI Player — установка " + Guid.NewGuid().ToString("N"))).FullName;
var setup = CopyStandalone(installer, Path.Combine(workspace, "Установщик"));
var damagedSetup = CopyStandalone(corruptInstaller, Path.Combine(workspace, "Damaged setup"));
var appRoot = Path.Combine(workspace, "Установленный плеер");
var executable = Path.Combine(appRoot, "app", "UltimateAIPlayer.exe");
var data = Path.Combine(local, "UltimateAIPlayer");
var tools = Path.Combine(data, "SetupTools");
var downloads = Path.Combine(tools, "Downloads");
Check(!Directory.Exists(data) && !File.Exists(executable), "Start with a clean app and managed dependency directory");
var systemPath = string.Join(';', Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
using var proxy = new RefusingProxy();
var allowed = "github.com,objects.githubusercontent.com,release-assets.githubusercontent.com,raw.githubusercontent.com";
var deployed = Path.Combine(downloads, "7zip.e80db2dad715a6c5adabe292d31ed54e11f4e9b99ca349827b50573b175891bc.part");
var state = Path.Combine(data, "state.json");
var helpLanguage = Path.Combine(data, "help-language.txt");
var welcomeSeen = Path.Combine(data, "welcome.seen");
var setupProcesses = new List<int>();
using var identity = WindowsIdentity.GetCurrent();
Check(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
    "Run the whole graphical test under a standard Windows account");
try
{
    using var normal = OpenSetup(setup, appRoot, allowed);
    SetValue(normal, "InstallFolder", @"C:\Users\Public\Documents\Ultimate AI Player");
    SelectLanguage(normal, "Русский");
    Capture(normal, Path.Combine(evidence, "setup-ru.png"));
    SelectLanguage(normal, "English");
    Capture(normal, Path.Combine(evidence, "setup-en.png"));
    AssertPerMonitorDpi(normal, "Setup");
    VerifySetupRejectsJunction(normal);
    SetValue(normal, "InstallFolder", appRoot);

    // Corrupt a completed partial file before the client validates it. The client must refuse it.
    Directory.CreateDirectory(downloads);
    using (var file = File.Create(deployed)) file.SetLength(600064);
    Click(normal, "Install");
    Wait(() => Status(normal).Contains("SHA-256 check", StringComparison.Ordinal), 45, () => Status(normal));
    Check(!File.Exists(deployed) && !File.Exists(executable), "Bad cached download was deleted and did not install the app");
    Close(normal);

    using var invalid = OpenSetup(damagedSetup, appRoot, allowed);
    Click(invalid, "Install");
    Wait(() => Status(invalid).Contains("ZIP is damaged", StringComparison.Ordinal), 40, () => Status(invalid));
    Check(!File.Exists(executable), "The copy with a one-byte change inside the embedded ZIP started and refused its payload");
    Close(invalid);

    using var offline = OpenSetup(setup, appRoot, bypass: "");
    Click(offline, "Install");
    Wait(() => Status(offline).Contains("Could not reach", StringComparison.Ordinal), 50, () => Status(offline));
    Check(proxy.Connections > 0 && !File.Exists(executable), "A real proxy failure stopped the installation cleanly");
    Close(offline);

    var connections = proxy.Connections;
    using var clean = OpenSetup(setup, appRoot, allowed);
    Click(clean, "Install");
    Wait(() => File.Exists(deployed) || Directory.EnumerateFiles(downloads, "player.*.part").Any() ||
        Status(clean).StartsWith("Installing mpv-", StringComparison.Ordinal), 60, () => Status(clean));
    Click(clean, "Cancel");
    Wait(() => Status(clean).StartsWith("Cancelled.", StringComparison.Ordinal), 80, () => Status(clean));
    Check(!File.Exists(executable), "Cancelling before commit left the application uninstalled");

    Click(clean, "Install");
    WaitReady(clean, 460);
    Check(File.Exists(executable) && File.Exists(Path.Combine(appRoot, "welcome.pending")),
        "The EXE installed the application from its embedded payload after real dependency downloads");
    Check(proxy.Connections == connections, "Setup never contacted a GitHub API host while the proxy blocked it");
    var startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    var appLink = Path.Combine(startMenu, "Ultimate AI Player.lnk");
    var setupLink = Path.Combine(startMenu, "Ultimate AI Player Setup.lnk");
    Check(File.Exists(appLink) && File.Exists(setupLink), "Setup created both Start menu shortcuts for the standard user");
    Check(Directory.Exists(Path.Combine(tools, "player")) && File.Exists(Path.Combine(tools, "yt-dlp", "yt-dlp.exe")) &&
        File.Exists(Path.Combine(tools, "ffmpeg", "bin", "ffprobe.exe")) && File.Exists(Path.Combine(tools, "deno", "deno.exe")),
        "Official portable playback, extraction tools and the YouTube runtime are present");
    Capture(clean, Path.Combine(evidence, "setup-ready.png"));

    var ffmpeg = Path.Combine(tools, "ffmpeg", "bin", "ffmpeg.exe");
    var clip = Path.Combine(workspace, "Проверка видео.mp4");
    using (var media = Process.Start(new ProcessStartInfo(ffmpeg)
    {
        UseShellExecute = false,
        ArgumentList = { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=10",
            "-c:v", "libx264", "-threads", "2", "-pix_fmt", "yuv420p", "-color_primaries", "bt709",
            "-color_trc", "bt709", "-colorspace", "bt709", clip }
    })!)
    {
        Check(media.WaitForExit(30000) && media.ExitCode == 0, "The newly installed FFmpeg generated a local video");
    }

    Click(clean, "Launch");
    Process? launched = null;
    Wait(() =>
    {
        launched = Process.GetProcessesByName("UltimateAIPlayer").FirstOrDefault(p =>
            string.Equals(p.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase));
        return launched?.MainWindowHandle != IntPtr.Zero && launched is not null;
    }, 35, () => "The player did not open from the Setup button.");
    using var player = launched!;
    try
    {
        var welcome = FindWithWait(player, "WelcomeWindow");
        Check(Find(player, "WelcomeStart") is not null && Find(player, "WelcomeSkip") is not null,
            "The first launch displayed the actionable welcome window");
        CaptureElement(welcome, Path.Combine(evidence, "welcome-first-run.png"));
        Click(player, "WelcomeOpenHelp");
        Wait(() => Find(player, "WelcomeWindow") is null && Find(player, "HelpCategoryTitle") is not null,
            12, () => "Welcome did not open Help inside the installed app.");
        Check(File.Exists(welcomeSeen) && !File.Exists(Path.Combine(appRoot, "welcome.pending")),
            "Showing the welcome consumed the first-run marker and persisted the choice");
    }
    finally { Close(player); }

    using var offlinePlayer = Process.Start(WithNetwork(executable, bypass: ""))!;
    try
    {
        AssertNoWelcome(offlinePlayer);
        AssertPerMonitorDpi(offlinePlayer, "Installed launcher");
        SelectItem(offlinePlayer, "HelpTab");
        FindWithWait(offlinePlayer, "HelpCategory-quick-start");
        SelectItem(offlinePlayer, "HelpCategory-quick-start");
        SelectLanguage(offlinePlayer, "Русский", "HelpLanguages");
        WaitTitle(offlinePlayer, "Быстрый старт");
        var technical = FindWithWait(offlinePlayer, "HelpDetails-0");
        var expand = (ExpandCollapsePattern)technical.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        Wait(() => expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded, 10,
            () => "The Russian technical detail did not expand.");
        Capture(offlinePlayer, Path.Combine(evidence, "help-offline-ru.png"));

        SelectLanguage(offlinePlayer, "English", "HelpLanguages");
        WaitTitle(offlinePlayer, "Quick start");
        Capture(offlinePlayer, Path.Combine(evidence, "help-offline-en.png"));
        SelectItem(offlinePlayer, "HelpCategory-updates");
        WaitTitle(offlinePlayer, "Updates");
        Check(File.ReadAllText(helpLanguage) == "en", "Help changed categories and persisted its language with the network denied");

        Click(offlinePlayer, "HelpShowWelcome");
        FindWithWait(offlinePlayer, "WelcomeWindow");
        Click(offlinePlayer, "WelcomeStart");
        Wait(() => Find(offlinePlayer, "WelcomeWindow") is null &&
            Find(offlinePlayer, "SourceInput") is { } input && !input.Current.IsOffscreen,
            15, () => "Opening welcome again did not return the user to playback.");
        Check(true, "Help reopened the welcome and Start returned to the actual playback tab");

        SetValue(offlinePlayer, "SourceInput", clip);
        Click(offlinePlayer, "WatchButton");
        Wait(() => Process.GetProcessesByName("mpvnet").Any() || Process.GetProcessesByName("mpv").Any(), 20,
            () => Status(offlinePlayer, "PlaybackStatus"));
        Wait(() => Status(offlinePlayer, "PlaybackStatus").StartsWith("Воспроизведение", StringComparison.OrdinalIgnoreCase),
            25, () => $"{Status(offlinePlayer, "PlaybackStatus")} {Status(offlinePlayer, "IssueIdentity")}");
        Check(true, "The GUI-installed app played a local clip on real mpv with no preconfigured player path");
        Wait(() => HistoryHasClip(state, clip), 12, () => "Playback did not write its local history entry.");
    }
    finally { Close(offlinePlayer); }

    VerifyApplicationMaintenance();
    VerifyAutomaticPlayerRepair(clip);

    var settings = File.ReadAllBytes(state);
    using var repeat = OpenSetup(setup, appRoot, allowed);
    Click(repeat, "Install");
    WaitReady(repeat, 110);
    Check(File.Exists(executable) && File.ReadAllBytes(state).SequenceEqual(settings),
        "Repeating graphical setup preserves existing launcher settings");
    Close(repeat);

    var installedSetup = Path.Combine(appRoot, "UltimateAIPlayer.Setup.exe");
    var deno = Path.Combine(tools, "deno", "deno.exe");
    File.Move(deno, Path.Combine(workspace, "deno-before-repair.exe"));
    using var maintenance = OpenSetup(installedSetup, appRoot, allowed);
    Click(maintenance, "Install");
    WaitReady(maintenance, 110);
    Check(File.Exists(deno), "Installed Setup restored a missing executable from the verified download");

    Click(maintenance, "Uninstall");
    Wait(() => Find(maintenance, "ConfirmUninstall") is not null, 10, () => "The confirmation did not open.");
    Click(maintenance, "ConfirmUninstall");
    Wait(() => Status(maintenance).StartsWith("Application removed.", StringComparison.Ordinal),
        60, () => Status(maintenance));
    Check(!File.Exists(executable) && !File.Exists(appLink) && !File.Exists(setupLink) &&
        File.ReadAllBytes(state).SequenceEqual(settings) && File.Exists(welcomeSeen) && File.ReadAllText(helpLanguage) == "en",
        "Graphical removal removed the launcher and shortcuts while keeping the user data");
    Close(maintenance);

    // A stale or untrusted sidecar must not override the only verified embedded payload.
    var obsoleteSidecar = Path.Combine(Path.GetDirectoryName(setup)!,
        Path.GetFileName(setup).Replace("-Setup-win-x64.exe", "-win-x64.zip", StringComparison.Ordinal));
    File.WriteAllText(obsoleteSidecar, "This file is deliberately not a ZIP.");
    using var reinstall = OpenSetup(setup, appRoot, allowed);
    Click(reinstall, "Install");
    WaitReady(reinstall, 110);
    Check(File.Exists(executable) && File.ReadAllBytes(state).SequenceEqual(settings),
        "The standalone EXE ignored a bogus adjacent ZIP and reinstalled without erasing prior state");
    Close(reinstall);
    using var installedAgain = Process.Start(WithNetwork(executable, bypass: ""))!;
    try { AssertNoWelcome(installedAgain); }
    finally { Close(installedAgain); }
    Console.WriteLine("PASS Desktop setup acceptance.");
}
finally
{
    foreach (var id in setupProcesses)
        try { using var process = Process.GetProcessById(id); Close(process); }
        catch (ArgumentException) { }
}

void VerifyApplicationMaintenance()
{
    var denoFile = Path.Combine(tools, "deno", "deno.exe");
    var probeFile = Path.Combine(tools, "ffmpeg", "bin", "ffprobe.exe");
    var untouched = new FileInfo(Path.Combine(tools, "yt-dlp", "yt-dlp.exe"));
    var originalTime = untouched.LastWriteTimeUtc;
    var expectedDeno = Hash(denoFile);
    var expectedProbe = Hash(probeFile);
    var settingsBefore = File.ReadAllBytes(state);
    File.Move(denoFile, Path.Combine(workspace, "removed-deno.exe"));
    CorruptLastByte(probeFile);

    // Hold the official Deno fetch at our own proxy, then cancel in the app and
    // start a fresh process. The verified original archive is returned for the actual repair.
    var cached = Directory.GetDirectories(downloads, "deno.*").Single();
    var relocated = Path.Combine(workspace, "deno-cache-held");
    Directory.Move(cached, relocated);
    try
    {
        var connectionCount = proxy.Connections;
        proxy.Hold();
        using var interrupted = Process.Start(WithNetwork(executable, bypass: ""))!;
        try
        {
            AssertNoWelcome(interrupted);
            SelectItem(interrupted, "DiagnosticsTab");
            Click(interrupted, "DiagnoseButton");
            Wait(() => proxy.Connections > connectionCount &&
                Find(interrupted, "CancelDiagnosticsButton")?.Current.IsEnabled == true, 120,
                () => Status(interrupted, "DiagnosticsStatus"));
            Click(interrupted, "CancelDiagnosticsButton");
            Wait(() => Find(interrupted, "DiagnoseButton")?.Current.IsEnabled == true, 45,
                () => Status(interrupted, "DiagnosticsStatus"));
            Check(!File.Exists(denoFile), "Cancelling a blocked maintenance download left the missing tool untouched");
        }
        finally { proxy.Release(); Close(interrupted); }
    }
    finally { Directory.Move(relocated, cached); }

    using var repairing = Process.Start(WithNetwork(executable, allowed))!;
    try
    {
        AssertNoWelcome(repairing);
        SelectItem(repairing, "DiagnosticsTab");
        Click(repairing, "DiagnoseButton");
        Wait(() => File.Exists(denoFile) && Find(repairing, "DiagnoseButton")?.Current.IsEnabled == true,
            160, () => Status(repairing, "DiagnosticsStatus"));
        Check(Hash(denoFile) == expectedDeno && Hash(probeFile) == expectedProbe,
            "After restarting the launcher, one-click maintenance repaired missing Deno and same-size damaged FFprobe");
        untouched.Refresh();
        Check(untouched.LastWriteTimeUtc == originalTime && File.ReadAllBytes(state).SequenceEqual(settingsBefore),
            "Maintenance preserved a healthy managed tool and existing player settings and history");
        Capture(repairing, Path.Combine(evidence, "component-recovery.png"));

        SelectItem(repairing, "HomeTab");
        SetValue(repairing, "SourceInput", "http://127.0.0.1/private-fixture");
        Click(repairing, "WatchButton");
        Wait(() => Status(repairing, "IssueIdentity").Contains("RESOLVE_UNSAFEADDRESS", StringComparison.Ordinal),
            25, () => Status(repairing, "PlaybackStatus"));
        Click(repairing, "RecoverPlaybackButton");
        Wait(() => Find(repairing, "DiagnoseButton")?.Current.IsEnabled == true &&
            Status(repairing, "DiagnosticsStatus").Contains("запрещены", StringComparison.OrdinalIgnoreCase),
            120, () => Status(repairing, "DiagnosticsStatus"));
        Check(!Status(repairing, "DiagnosticsStatus").Contains("private-fixture", StringComparison.Ordinal),
            "One-click diagnosis retains the blocked-source cause without exposing its URL or claiming successful repair");
    }
    finally { Close(repairing); }
}

void VerifyAutomaticPlayerRepair(string source)
{
    var mpv = Path.Combine(tools, "player", "mpv.exe");
    var digest = Hash(mpv);
    CorruptLastByte(mpv);
    var video = Path.Combine(workspace, "Видео после восстановления.mp4");
    File.Copy(source, video);
    using var launcher = Process.Start(WithNetwork(executable, allowed))!;
    try
    {
        AssertNoWelcome(launcher);
        SetValue(launcher, "SourceInput", video);
        Click(launcher, "WatchButton");
        Wait(() => File.Exists(mpv) && HistoryHasClip(state, video), 220,
            () => $"{Status(launcher, "PlaybackStatus")} {Status(launcher, "IssueIdentity")}");
        Check(Hash(mpv) == digest, "Watch restored the exact managed mpv after same-size damage and played the requested video");
    }
    finally { Close(launcher); }
}

// A damaged executable may still start. Existence and size cannot establish integrity.
static void CorruptLastByte(string path)
{
    using var edit = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    edit.Seek(-1, SeekOrigin.End);
    var last = edit.ReadByte();
    edit.Seek(-1, SeekOrigin.End);
    edit.WriteByte((byte)(last ^ 1));
}

static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

ProcessStartInfo WithNetwork(string name, string bypass)
{
    var configuration = new ProcessStartInfo(name) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(name)! };
    configuration.Environment["PATH"] = systemPath;
    configuration.Environment["HTTPS_PROXY"] = proxy.Url;
    configuration.Environment["HTTP_PROXY"] = proxy.Url;
    configuration.Environment["NO_PROXY"] = bypass;
    return configuration;
}

Process OpenSetup(string name, string folder, string bypass)
{
    var process = Process.Start(WithNetwork(name, bypass))!;
    setupProcesses.Add(process.Id);
    Wait(() =>
    {
        process.Refresh();
        return process.MainWindowHandle != IntPtr.Zero && Find(process, "InstallFolder") is not null;
    }, 35, () => $"Setup process {process.Id} did not open a WPF window.");
    if (!Path.GetFileName(name).Equals("UltimateAIPlayer.Setup.exe", StringComparison.OrdinalIgnoreCase))
        SetValue(process, "InstallFolder", folder);
    return process;
}

void VerifySetupRejectsJunction(Process process)
{
    var target = Directory.CreateDirectory(Path.Combine(workspace, "Junction target")).FullName;
    var junction = Path.Combine(workspace, "Redirected install");
    var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
    {
        UseShellExecute = false,
        ArgumentList = { "/d", "/c", "mklink", "/J", junction, target }
    };
    using var maker = Process.Start(command)!;
    Check(maker.WaitForExit(10000) && maker.ExitCode == 0, "The standard account created the junction fixture");
    SetValue(process, "InstallFolder", junction);
    Wait(() => Find(process, "Install") is { } install && !install.Current.IsEnabled, 10,
        () => "The install button was not disabled for a junction destination.");
    Check(!Directory.EnumerateFileSystemEntries(target).Any(), "Setup refused a junction without touching the redirected directory");
    Directory.Delete(junction);
}

static string CopyStandalone(string source, string directory)
{
    Directory.CreateDirectory(directory);
    var target = Path.Combine(directory, Path.GetFileName(source));
    File.Copy(source, target);
    Check(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([target]), "The test directory contains only the standalone EXE");
    return target;
}

static void SelectLanguage(Process process, string title, string id = "SetupLanguage")
{
    var combo = FindWithWait(process, id);
    var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    expand.Expand();
    var condition = new PropertyCondition(AutomationElement.NameProperty, title);
    AutomationElement? item = null;
    Wait(() => (item = combo.FindFirst(TreeScope.Descendants, condition) ?? FindMatching(process, condition)) is not null,
        10, () => $"The language picker did not offer {title}.");
    ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    if (expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
        expand.Collapse();
}

static void Capture(Process process, string path) => CaptureElement(AutomationElement.FromHandle(process.MainWindowHandle), path);

static void CaptureElement(AutomationElement element, string path)
{
    var bounds = element.Current.BoundingRectangle;
    Check(bounds.Width > 0 && bounds.Height > 0, $"The captured window for {Path.GetFileName(path)} is visible");
    using var bitmap = new Bitmap((int)bounds.Width, (int)bounds.Height);
    using var graphics = Graphics.FromImage(bitmap);
    graphics.CopyFromScreen((int)bounds.X, (int)bounds.Y, 0, 0, bitmap.Size);
    bitmap.Save(path, ImageFormat.Png);
}

static void SetValue(Process process, string id, string text)
{
    var element = Find(process, id) ?? throw new InvalidOperationException($"Cannot find {id}.");
    ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
}

static void Click(Process process, string id)
{
    var element = Find(process, id) ?? throw new InvalidOperationException($"Cannot find {id}.");
    ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static void SelectItem(Process process, string id)
{
    var element = FindWithWait(process, id);
    ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
}

static string Status(Process process, string id = "SetupStatus") => Find(process, id)?.Current.Name ?? "";

static void WaitReady(Process process, int seconds)
{
    var prior = "";
    Wait(() =>
    {
        if (process.HasExited)
            throw new InvalidOperationException($"Setup exited during installation with code {process.ExitCode}.");
        var status = Find(process, "SetupStatus")?.Current;
        var message = status?.Name ?? "";
        if (message != prior && !message.StartsWith("Downloading ", StringComparison.Ordinal))
        {
            Console.WriteLine("Setup status: " + message);
            prior = message;
        }
        if (!string.IsNullOrEmpty(status?.HelpText))
            throw new InvalidOperationException($"{message} ({status?.HelpText})");
        return message.StartsWith("Ready.", StringComparison.Ordinal);
    }, seconds, () => Status(process));
}

static AutomationElement? Find(Process process, string id) =>
    FindMatching(process, new PropertyCondition(AutomationElement.AutomationIdProperty, id));

static AutomationElement? FindMatching(Process process, Condition condition)
{
    if (process.HasExited)
        return null;
    // WPF opens the welcome in an owned top-level window. The main window's
    // process handle may keep pointing at its owner while the dialog is visible.
    foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children,
        new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id)))
    {
        if (window.FindFirst(TreeScope.Subtree, condition) is { } match)
            return match;
    }
    return null;
}

static AutomationElement FindWithWait(Process process, string id)
{
    AutomationElement? element = null;
    Wait(() => (element = Find(process, id)) is not null, 20, () => $"Cannot find {id} in process {process.Id}.");
    return element!;
}

static void AssertNoWelcome(Process player)
{
    FindWithWait(player, "SourceInput");
    // Allow the launcher to load its settings and finish its startup callback.
    for (var index = 0; index < 15; index++)
    {
        if (Find(player, "WelcomeWindow") is not null)
            throw new InvalidOperationException("First-run welcome returned on an existing installation.");
        Thread.Sleep(100);
    }
    Check(true, "Existing user opened the installed launcher without the first-run welcome");
}

static void AssertPerMonitorDpi(Process window, string name) => Check(
    Desktop.AreDpiAwarenessContextsEqual(Desktop.GetWindowDpiAwarenessContext(window.MainWindowHandle), -4),
    $"{name} uses PerMonitorV2 in its real Windows window");

static void WaitTitle(Process player, string title) => Wait(
    () => Status(player, "HelpCategoryTitle").Equals(title, StringComparison.OrdinalIgnoreCase), 12,
    () => $"Expected localized help title {title}, got {Status(player, "HelpCategoryTitle")}.");

static bool HistoryHasClip(string state, string clip)
{
    if (!File.Exists(state))
        return false;
    using var json = JsonDocument.Parse(File.ReadAllText(state));
    return json.RootElement.GetProperty("History").EnumerateArray().Any(entry =>
        string.Equals(entry.GetProperty("Source").GetString(), clip, StringComparison.OrdinalIgnoreCase));
}

static void Wait(Func<bool> done, int seconds, Func<string> details)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed.TotalSeconds < seconds)
    {
        try { if (done()) return; }
        catch (ElementNotAvailableException) { }
        catch (System.ComponentModel.Win32Exception) { }
        Thread.Sleep(90);
    }
    throw new TimeoutException(details());
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

static void Close(Process process)
{
    if (process.HasExited) return;
    if (!process.CloseMainWindow() || !process.WaitForExit(15000))
    {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
    }
}

sealed class RefusingProxy : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private int connections;
    public int Connections => Volatile.Read(ref connections);
    public string Url { get; }
    private TaskCompletionSource? hold;
    public void Hold() => Interlocked.Exchange(ref hold, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    public void Release() => Interlocked.Exchange(ref hold, null)?.TrySetResult();

    public RefusingProxy()
    {
        listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        _ = ServeAsync();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref connections);
                try
                {
                    var stream = connection.GetStream();
                    var buffer = new byte[4096];
                    if (await stream.ReadAsync(buffer) == 0) continue;
                    if (Volatile.Read(ref hold) is { } paused)
                        await paused.Task;
                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
                catch (IOException) { } // A cancelled client can close the held request.
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or IOException) { }
    }

    public void Dispose() { Release(); listener.Stop(); }
}

static class Desktop
{
    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern nint GetWindowDpiAwarenessContext(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
}
