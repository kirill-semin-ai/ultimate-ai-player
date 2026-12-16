using System.Buffers.Text;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UltimateAiPlayer.App;

// mpv emits one "end video-flip" record after a completed VO flip. Keep only
// numeric timestamps in memory. No trace files or per-frame IPC messages.
internal sealed class PresentationRate : IAsyncDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stop = new();
    private readonly Queue<long> timestamps = new();
    private long lastArrival;
    private long lastFlip;
    private Task reader = Task.CompletedTask;
    public string PipePath { get; }

    private PresentationRate(string name)
    {
        pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 65536, 0);
        PipePath = @"\\.\pipe\" + name;
    }

    public static PresentationRate? TryCreate(bool enabled)
    {
        if (!enabled || !OperatingSystem.IsWindows())
            return null;
        try { return new("UltimateAIPlayer-VO-" + Guid.NewGuid().ToString("N")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Start(int playerId) => reader = ReadAsync(playerId);

    public double? FramesPerSecond()
    {
        lock (timestamps)
        {
            if (timestamps.Count < 3 || Stopwatch.GetElapsedTime(lastArrival).TotalSeconds > 2)
                return null;
            var interval = lastFlip - timestamps.Peek();
            return interval >= 500_000_000 ? (timestamps.Count - 1) * 1e9 / interval : null;
        }
    }

    private async Task ReadAsync(int playerId)
    {
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(stop.Token);
                if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peerId) && peerId == playerId)
                    break;
                pipe.Disconnect();
            }
            var buffer = new byte[16384];
            var line = new byte[48];
            var length = 0;
            int count;
            while ((count = await pipe.ReadAsync(buffer, stop.Token)) > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        if (length < line.Length)
                            Observe(line.AsSpan(0, length));
                        length = 0;
                    }
                    else if (length < line.Length)
                        line[length++] = buffer[i];
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private void Observe(ReadOnlySpan<byte> line)
    {
        if (!TryReadFlip(line, out var stamp))
            return;
        lock (timestamps)
        {
            if (stamp <= lastFlip || stamp - lastFlip > 2_000_000_000)
                timestamps.Clear();
            while (timestamps.TryPeek(out var first) && (stamp - first > 2_000_000_000 || timestamps.Count >= 1024))
                timestamps.Dequeue();
            timestamps.Enqueue(stamp);
            lastFlip = stamp;
            lastArrival = Stopwatch.GetTimestamp();
        }
    }

    internal static bool TryReadFlip(ReadOnlySpan<byte> line, out long stamp)
    {
        stamp = 0;
        if (line.EndsWith("\r"u8))
            line = line[..^1];
        ReadOnlySpan<byte> suffix = " end video-flip"u8;
        return line.Length <= 19 + suffix.Length && line.EndsWith(suffix) &&
            Utf8Parser.TryParse(line[..^suffix.Length], out stamp, out var digits) &&
            digits == line.Length - suffix.Length && stamp > 0;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        pipe.Dispose();
        try { await reader; }
        finally { stop.Dispose(); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int processId);
}
