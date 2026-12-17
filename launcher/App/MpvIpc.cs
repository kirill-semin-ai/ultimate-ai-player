using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace UltimateAiPlayer.App;

internal sealed partial class MpvIpc : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private const int MaxLine = 1024 * 1024;
    private readonly Stream pipe;
    private readonly StreamReader reader;
    private readonly SemaphoreSlim writeLock = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly Channel<JsonElement> events = Channel.CreateBounded<JsonElement>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task reading;
    private long lastId;
    private volatile bool closing;
    public bool Closing => closing;
    public Action<int>? OnHttpFailure { private get; set; }

    private MpvIpc(Stream pipe)
    {
        this.pipe = pipe;
        reader = new StreamReader(pipe, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        reading = ReadAsync();
    }

    public ChannelReader<JsonElement> Events => events.Reader;

    public static async Task<MpvIpc> ConnectAsync(string address, int processId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return await ConnectWindowsAsync(address, processId, timeout, cancellationToken);

        // Used by the internal native smoke harness. The socket is contained in
        // a directory created with UnixFileMode user read/write/execute.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var target = new UnixDomainSocketEndPoint(address);
            while (true)
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(target, deadline.Token);
                    return new MpvIpc(new NetworkStream(socket, ownsSocket: true));
                }
                catch (SocketException)
                {
                    socket.Dispose();
                    await Task.Delay(50, deadline.Token);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<MpvIpc> ConnectWindowsAsync(string address, int processId, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var stream = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            await stream.ConnectAsync(timeout, cancellationToken);

            // mpv grants access to and owns its pipe as TokenUser. The .NET
            // CurrentUserOnly flag compares against TokenOwner, which can be the
            // Administrators group when this very same user starts an elevated app.
            // Validate both the actual user SID and the process that we started
            // before allowing any bytes to be sent or read.
            if (!GetNamedPipeServerProcessId(stream.SafePipeHandle, out var serverProcessId) || serverProcessId != processId)
                throw new UnauthorizedAccessException();
            using var identity = WindowsIdentity.GetCurrent();
            var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (identity.User is not { } user || !user.Equals(owner))
                throw new UnauthorizedAccessException();

            return new MpvIpc(stream);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    public async Task<JsonElement> SendAsync(CancellationToken cancellationToken, params object?[] command)
    {
        var commandName = command[0] as string ?? "unknown";
        var id = Interlocked.Increment(ref lastId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, completion))
            throw new InvalidOperationException("Повтор идентификатора команды плеера.");

        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new { command, request_id = id });
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            deadline.CancelAfter(CommandTimeout);
            try
            {
                await writeLock.WaitAsync(deadline.Token);
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    Array.Resize(ref data, data.Length + 1);
                    data[^1] = (byte)'\n';
                    // Finish an admitted IPC frame even if the caller stops waiting.
                    using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    writeDeadline.CancelAfter(CommandTimeout);
                    await pipe.WriteAsync(data, writeDeadline.Token);
                    await pipe.FlushAsync(writeDeadline.Token);
                }
                finally { writeLock.Release(); }

                var reply = await completion.Task.WaitAsync(deadline.Token);
                var status = MpvObservation.String(reply, "error");
                if (status != "success")
                    throw new MpvCommandException(commandName, status is "property unavailable" or "property not found");
                return reply.TryGetProperty("data", out var value) ? value : default;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MpvLinkException(commandName, timedOut: true);
            }
            catch (IOException)
            {
                throw new MpvLinkException(commandName, timedOut: false);
            }
        }
        finally { pending.TryRemove(id, out _); }
    }

    public async Task<JsonElement> PropertyAsync(string name, CancellationToken cancellationToken)
    {
        try { return await SendAsync(cancellationToken, "get_property", name); }
        catch (MpvCommandException ex) when (ex.PropertyUnavailable) { return default; }
    }

    private async Task ReadAsync()
    {
        var line = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            for (int count; (count = await reader.ReadAsync(buffer, shutdown.Token)) != 0;)
            {
                var start = 0;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] != '\n')
                        continue;
                    ReadChunk(line, buffer, start, i - start);
                    Dispatch(line.ToString());
                    line.Clear();
                    start = i + 1;
                }
                ReadChunk(line, buffer, start, count - start);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or DecoderFallbackException or ObjectDisposedException)
        {
            // IPC messages are local, but can contain sensitive media metadata.
        }
        finally
        {
            foreach (var waiter in pending.Values)
                waiter.TrySetException(new IOException("Связь с плеером закрыта."));
            events.Writer.TryComplete();
        }
    }

    private static void ReadChunk(StringBuilder line, char[] buffer, int start, int count)
    {
        if (line.Length + count > MaxLine)
            throw new IOException("Неподдерживаемый размер сообщения IPC.");
        line.Append(buffer, start, count);
    }

    private void Dispatch(string line)
    {
        using var json = JsonDocument.Parse(line);
        var message = json.RootElement;
        if (MpvObservation.String(message, "event") == "log-message")
        {
            // FFmpeg sees the TLS response. Retain no log text, media URL or headers.
            if (MpvObservation.String(message, "prefix") is "ffmpeg" or "ffmpeg/demuxer" &&
                MpvObservation.String(message, "text") is { } lineText &&
                HttpFailureStatus(lineText) is { } status)
                OnHttpFailure?.Invoke(status);
            return;
        }
        var id = MpvObservation.Get(message, "request_id");
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && pending.TryGetValue(number, out var entry))
            entry.TrySetResult(message.Clone());
        else if (MpvObservation.String(message, "event") is "start-file" or "file-loaded" or "end-file" or "shutdown" or "seek")
        {
            // An outstanding property request can fail before the polling loop consumes these events.
            if (MpvObservation.String(message, "event") == "shutdown" ||
                MpvObservation.String(message, "reason") == "quit")
                closing = true;
            events.Writer.TryWrite(message.Clone());
        }
    }

    internal static int? HttpFailureStatus(string text)
    {
        ReadOnlySpan<char> message = text;
        if (message.StartsWith("https: ", StringComparison.OrdinalIgnoreCase))
            message = message[7..];
        else if (message.StartsWith("http: ", StringComparison.OrdinalIgnoreCase))
            message = message[6..];
        const string prefix = "HTTP error ";
        if (!message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var status = message[prefix.Length..].TrimEnd();
        if (status.Length < 3 || (status.Length > 3 && status[3] != ' ') ||
            !int.TryParse(status[..3], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var code))
            return null;
        return code is 401 or 403 or 404 or 408 or 410 or 429 or 451 or >= 500 and <= 599 ? code : null;
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        await pipe.DisposeAsync();
        await reading;
        reader.Dispose();
        writeLock.Dispose();
        shutdown.Dispose();
    }
}

internal sealed class MpvCommandException(string command, bool propertyUnavailable) : Exception
{
    public string Command { get; } = command;
    public bool PropertyUnavailable { get; } = propertyUnavailable;
}

internal sealed class MpvLinkException(string command, bool timedOut) : IOException
{
    public string Command { get; } = command;
    public bool TimedOut { get; } = timedOut;
}
