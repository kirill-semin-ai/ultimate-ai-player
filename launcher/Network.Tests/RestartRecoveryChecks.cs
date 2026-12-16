using System.Diagnostics;
using System.Net;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class RestartRecoveryChecks
{
    private const string Media = "/restart.mp4";

    internal static async Task RunAsync()
    {
        using var origin = new LocalFixture();
        var url = origin.BaseUrl + Media;
        var exhausted = await RunChildAsync(url);
        if (exhausted != 3 || origin.Requests[Media] != 3)
            throw new InvalidOperationException("First process did not stop after exactly two retries of HTTP 503.");
        var recovered = await RunChildAsync(url);
        if (recovered != 0 || origin.Requests[Media] != 5)
            throw new InvalidOperationException("A new process did not recover after the remaining transient HTTP 503.");
    }

    private static async Task<int> RunChildAsync(string url)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "UltimateAiPlayer.Network.Tests.exe" : "UltimateAiPlayer.Network.Tests");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.ArgumentList.Add("--resolve-restart-fixture");
        start.ArgumentList.Add(url);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start network test host.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        return process.ExitCode;
    }

    internal static async Task<int> ResolveInChildAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "http" ||
            target.Host != "127.0.0.1" || target.AbsolutePath != Media || target.UserInfo.Length != 0)
            return 2;
        var policy = new NetworkAddressPolicy(IPAddress.IsLoopback);
        using var proxy = new GuardedMediaProxy(policy);
        try
        {
            var media = await new UniversalLinkResolver(policy).ResolveAsync(url, VideoQuality.Auto,
                new ResolverOptions(Path.GetTempPath()), proxy, default);
            return media.Candidates.Count == 1 && media.Candidates[0].Video == url ? 0 : 1;
        }
        catch (ResolveException ex) when (ex.Reason == ResolveError.HttpServer) { return 3; }
    }
}
