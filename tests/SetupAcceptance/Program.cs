using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Windows.Automation;

Console.OutputEncoding = Encoding.UTF8;
if (args is not [var archive, var evidence])
    throw new ArgumentException("Pass the built setup archive and evidence directory.");
Directory.CreateDirectory(evidence);
var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var disposableTemp = Directory.CreateDirectory(Path.Combine(local, "Temp")).FullName;
// A process started with explicit credentials may inherit the caller's TEMP.
Environment.SetEnvironmentVariable("TEMP", disposableTemp);
Environment.SetEnvironmentVariable("TMP", disposableTemp);
var workspace = Directory.CreateDirectory(Path.Combine(disposableTemp, "Ultimate AI Player — установка " + Guid.NewGuid().ToString("N"))).FullName;
ZipFile.ExtractToDirectory(archive, workspace);
var source = Directory.GetDirectories(workspace).Single();
var setup = Path.Combine(source, "UltimateAIPlayer.Setup.exe");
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
    SetValue(normal, "InstallFolder", appRoot);

    // Corrupt a completed partial file before the client validates it. The client must refuse it.
    Directory.CreateDirectory(downloads);
    using (var file = File.Create(deployed)) file.SetLength(600064);
    Click(normal, "Install");
    Wait(() => Status(normal).Contains("SHA-256 check", StringComparison.Ordinal), 45, () => Status(normal));
    Check(!File.Exists(deployed) && !File.Exists(executable), "Bad cached download was deleted and did not install the app");
    Close(normal);

    var nested = Path.Combine(source, "Ultimate-AI-Player-0.4.0-win-x64.zip");
    int firstByte;
    using (var modified = File.Open(nested, FileMode.Open, FileAccess.ReadWrite))
    {
        firstByte = modified.ReadByte();
        modified.Position = 0;
        modified.WriteByte((byte)(firstByte ^ 1));
    }
    try
    {
        using var invalid = OpenSetup(setup, appRoot, allowed);
        Click(invalid, "Install");
        Wait(() => Status(invalid).Contains("ZIP is damaged", StringComparison.Ordinal), 40, () => Status(invalid));
        Check(!File.Exists(executable), "Modified nested installer ZIP stopped before installation");
        Close(invalid);
    }
    finally
    {
        using var restored = File.Open(nested, FileMode.Open, FileAccess.Write);
        restored.WriteByte((byte)firstByte);
    }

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
    Check(File.Exists(executable), "Both real downloads and actual graphical installation completed");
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
        SetValue(player, "SourceInput", clip);
        Click(player, "WatchButton");
        Wait(() => Process.GetProcessesByName("mpvnet").Any() || Process.GetProcessesByName("mpv").Any(), 20,
            () => Status(player, "PlaybackStatus"));
        Wait(() => Status(player, "PlaybackStatus").StartsWith("Воспроизведение", StringComparison.OrdinalIgnoreCase),
            25, () => $"{Status(player, "PlaybackStatus")} {Status(player, "PlaybackIssueDetails")}");
        Check(true, "The GUI-installed app played a local clip on real mpv with no preconfigured player path");
    }
    finally { Close(player); }

    var settings = File.Exists(state) ? File.ReadAllBytes(state) : [];
    using var repeat = OpenSetup(setup, appRoot, allowed);
    Click(repeat, "Install");
    WaitReady(repeat, 110);
    Check(File.Exists(executable) && (settings.Length == 0 || File.ReadAllBytes(state).SequenceEqual(settings)),
        "Repeating graphical setup preserves existing launcher settings");
    Close(repeat);

    var installedSetup = Path.Combine(appRoot, "UltimateAIPlayer.Setup.exe");
    var deno = Path.Combine(tools, "deno", "deno.exe");
    File.Move(deno, Path.Combine(workspace, "deno-before-repair.exe"));
    using var maintenance = OpenSetup(installedSetup, appRoot, allowed);
    Click(maintenance, "Install");
    WaitReady(maintenance, 110);
    Check(File.Exists(deno), "Installed Setup restored a missing executable from the verified download");

    var requestRemoval = Task.Run(() => Click(maintenance, "Uninstall"));
    Wait(() =>
    {
        var dialog = AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, maintenance.Id),
            new PropertyCondition(AutomationElement.ClassNameProperty, "#32770")));
        var confirm = dialog?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Yes"));
        if (confirm is null) return false;
        ((InvokePattern)confirm.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        return true;
    }, 20, () => "Could not confirm graphical removal.");
    requestRemoval.GetAwaiter().GetResult();
    Wait(() => Status(maintenance).StartsWith("Application removed.", StringComparison.Ordinal),
        60, () => Status(maintenance));
    Check(!File.Exists(executable) && !File.Exists(appLink) && !File.Exists(setupLink) &&
        (settings.Length == 0 || File.ReadAllBytes(state).SequenceEqual(settings)),
        "Graphical removal removed the launcher and shortcuts while keeping the user data");
    Close(maintenance);
    Console.WriteLine("PASS Desktop setup acceptance.");
}
finally
{
    foreach (var process in Process.GetProcessesByName("UltimateAIPlayer.Setup"))
        Close(process);
}

Process OpenSetup(string name, string folder, string bypass)
{
    var configuration = new ProcessStartInfo(name) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(name)! };
    configuration.Environment["PATH"] = systemPath;
    configuration.Environment["HTTPS_PROXY"] = proxy.Url;
    configuration.Environment["HTTP_PROXY"] = proxy.Url;
    configuration.Environment["NO_PROXY"] = bypass;
    var process = Process.Start(configuration)!;
    Wait(() =>
    {
        process.Refresh();
        return process.MainWindowHandle != IntPtr.Zero && Find(process, "InstallFolder") is not null;
    }, 35, () => $"Setup process {process.Id} did not open a WPF window.");
    SetValue(process, "InstallFolder", folder);
    return process;
}

static void SelectLanguage(Process process, string title)
{
    var combo = Find(process, "SetupLanguage")!;
    var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    expand.Expand();
    var item = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, title));
    item ??= AutomationElement.FromHandle(process.MainWindowHandle).FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.NameProperty, title));
    ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    expand.Collapse();
    Thread.Sleep(550);
}

static void Capture(Process process, string path)
{
    var bounds = AutomationElement.FromHandle(process.MainWindowHandle).Current.BoundingRectangle;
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

static AutomationElement? Find(Process process, string id) => process.HasExited || process.MainWindowHandle == IntPtr.Zero
    ? null
    : AutomationElement.FromHandle(process.MainWindowHandle).FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, id));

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
                var stream = connection.GetStream();
                var buffer = new byte[4096];
                if (await stream.ReadAsync(buffer) == 0)
                    continue;
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or IOException) { }
    }

    public void Dispose() => listener.Stop();
}
