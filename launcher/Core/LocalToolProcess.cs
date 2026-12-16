using System.Diagnostics;
using System.Text;

namespace UltimateAiPlayer.Core;

public static class LocalToolProcess
{
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(string program, string directory,
        IEnumerable<string> arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Process did not start.");
        try
        {
            var output = ReadOutputAsync(process.StandardOutput, ct);
            var error = ReadOutputAsync(process.StandardError, ct);
            await Task.WhenAll(output, error, process.WaitForExitAsync(ct));
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    // Keep draining after the bound so a noisy GPU tool cannot stall on a full pipe.
    private static async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 1024 * 1024;
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            text.Append(buffer, 0, Math.Min(limit - text.Length, count));
        return text.ToString();
    }
}
