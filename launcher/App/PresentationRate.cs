using System.Buffers.Text;
using System.Diagnostics;

namespace UltimateAiPlayer.App;

// mpv's --dump-stats writes to a file. Read only new bytes while it is open,
// and keep the traces in the private playback directory recycled at session end.
internal sealed class PresentationRate
{
    private const long TraceFileLimit = 16 * 1024 * 1024;
    private const int ReadLimit = 512 * 1024;
    private const long WindowNanoseconds = 2_000_000_000;
    private readonly Queue<long> timestamps = new();
    private readonly byte[] buffer = new byte[16384];
    private readonly byte[] line = new byte[48];
    private long position;
    private long lastArrival;
    private long lastFlip;
    private int lineLength;
    private bool rotationSupported = true;
    private string alternatePath;
    private long? rotationTimedOutAt;
    public string TracePath { get; private set; }

    public PresentationRate(string sessionRoot)
    {
        var prefix = Path.Combine(sessionRoot, $"vo-{Guid.NewGuid():N}");
        TracePath = prefix + "-1.trace";
        alternatePath = prefix + "-2.trace";
    }

    public async Task<double?> SampleAsync(Func<string, CancellationToken, Task> setTracePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A timed-out command can still have opened the new file. Wait for
        // evidence of the switch before touching either path again.
        if (rotationTimedOutAt is not null && File.Exists(alternatePath))
            await CompleteRotationAsync(cancellationToken);
        else
            await ReadTraceAsync(cancellationToken);
        if (position < TraceFileLimit || !rotationSupported ||
            rotationTimedOutAt is { } timeout && Stopwatch.GetElapsedTime(timeout).TotalSeconds < 5)
            return GetRate();

        if (rotationTimedOutAt is null)
        {
            // Only the alternate path can be deleted. mpv closes the active
            // file and opens the new path when the option is updated.
            try { File.Delete(alternatePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return GetRate(); }
        }
        try
        {
            await setTracePath(alternatePath, cancellationToken);
            await CompleteRotationAsync(cancellationToken);
        }
        catch (MpvCommandException) { rotationSupported = false; }
        catch (MpvLinkException ex) when (ex.TimedOut)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rotationTimedOutAt = Stopwatch.GetTimestamp();
        }
        return GetRate();
    }

    private async Task CompleteRotationAsync(CancellationToken cancellationToken)
    {
        // mpv can complete more flips between our first read and the IPC
        // switch. Drain the former file while its cursor still points there.
        await ReadTraceAsync(cancellationToken);
        (TracePath, alternatePath) = (alternatePath, TracePath);
        position = 0;
        lineLength = 0;
        rotationTimedOutAt = null;
        await ReadTraceAsync(cancellationToken);
    }

    private async Task ReadTraceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(TracePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.Asynchronous);
            var end = stream.Length;
            if (end < position)
            {
                position = 0;
                lineLength = 0;
                timestamps.Clear();
            }
            if (end - position > ReadLimit)
            {
                position = end - ReadLimit;
                lineLength = line.Length; // Discard the possibly partial first record.
                timestamps.Clear();
            }
            stream.Position = position;
            while (position < end)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - position)), cancellationToken);
                if (count == 0)
                    break;
                position += count;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        if (lineLength < line.Length)
                            Observe(line.AsSpan(0, lineLength));
                        lineLength = 0;
                    }
                    else if (lineLength < line.Length)
                        line[lineLength++] = buffer[i];
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private double? GetRate()
    {
        if (timestamps.Count < 3 || Stopwatch.GetElapsedTime(lastArrival).TotalSeconds > 2)
            return null;
        var interval = lastFlip - timestamps.Peek();
        return interval >= 500_000_000 ? (timestamps.Count - 1) * 1e9 / interval : null;
    }

    private void Observe(ReadOnlySpan<byte> line)
    {
        if (!TryReadFlip(line, out var stamp))
            return;
        if (stamp <= lastFlip || stamp - lastFlip > WindowNanoseconds)
            timestamps.Clear();
        while (timestamps.TryPeek(out var first) && (stamp - first > WindowNanoseconds || timestamps.Count >= 1024))
            timestamps.Dequeue();
        timestamps.Enqueue(stamp);
        lastFlip = stamp;
        lastArrival = Stopwatch.GetTimestamp();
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
}
