using System.Diagnostics;
using System.Text;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

internal static class SafeProcess
{
    public static void SetProxy(ProcessStartInfo info, string proxy)
    {
        foreach (var key in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY" })
            info.Environment[key] = proxy;
        foreach (var key in new[] { "no_proxy", "NO_PROXY", "ALL_PROXY", "all_proxy" })
            info.Environment.Remove(key);
    }

    internal sealed record Result(int Code, string StandardOutput, string StandardError);

    public static async Task<Result> RunAsync(string executable, IEnumerable<string> args, string? proxy,
        int dataLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        if (proxy is not null)
            SetProxy(info, proxy);
        info.Environment["PYTHONUTF8"] = "1";

        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ResolveException(ResolveError.MissingDependency, "Исполняемый компонент недоступен.");
        }
        process.StandardInput.Close();
        using var registration = ct.Register(() => Stop(process));

        // Both streams are drained concurrently. An oversized stream stops
        // the child to avoid unbounded metadata or diagnostics.
        var output = ReadBoundedAsync(process.StandardOutput, dataLimit, process, ct);
        var error = ReadBoundedAsync(process.StandardError, 64 * 1024, process, ct);
        await Task.WhenAll(output, error, process.WaitForExitAsync(ct));
        return new Result(process.ExitCode, await output, await error);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, Process process, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        for (int count; (count = await reader.ReadAsync(buffer, ct)) != 0;)
        {
            if (text.Length + count > maxChars)
            {
                Stop(process);
                throw new ResolveException(ResolveError.Unsupported, "Источник вернул слишком много метаданных.");
            }
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
