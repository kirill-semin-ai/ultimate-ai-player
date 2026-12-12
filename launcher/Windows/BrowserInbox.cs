using System.IO;
using UltimateAiPlayer.Browser;

namespace UltimateAiPlayer.Windows;

internal sealed class BrowserInbox : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task listener;

    public BrowserInbox(Func<string, CancellationToken, Task<bool>> receive) =>
        listener = Task.Run(() => ListenAsync(receive, lifetime.Token));

    private static async Task ListenAsync(Func<string, CancellationToken, Task<bool>> receive,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = BrowserPipe.Server();
                await pipe.WaitForConnectionAsync(cancellationToken);
                if (!BrowserPipe.SameUserPeer(pipe, server: true))
                    continue;
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                exchange.CancelAfter(TimeSpan.FromSeconds(4));
                var token = exchange.Token;
                var message = await BrowserWire.ReadAsync(pipe, token);
                var accepted = message is not null && BrowserWire.ParseLink(message) is { } link &&
                    await receive(link, token);
                await BrowserWire.WriteAsync(pipe, new { accepted }, token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            catch (IOException)
            {
                // Another client may have disconnected before receiving the reply.
                try { await Task.Delay(100, cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
            catch (UnauthorizedAccessException) { return; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await listener;
        lifetime.Dispose();
    }
}
