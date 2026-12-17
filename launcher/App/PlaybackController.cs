using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

public sealed class PlaybackController
{
    private Func<PlaybackTrackKind, int?, bool, CancellationToken, Task<bool>>? selection;

    public Task<bool> SelectTrackAsync(PlaybackTrackKind kind, int? id, CancellationToken cancellationToken = default) =>
        SelectAsync(kind, id, false, cancellationToken);

    public Task<bool> SelectDeferredSubtitleAsync(int id, CancellationToken cancellationToken = default) =>
        SelectAsync(PlaybackTrackKind.Subtitle, id, true, cancellationToken);

    private Task<bool> SelectAsync(PlaybackTrackKind kind, int? id, bool deferred, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (kind is not (PlaybackTrackKind.Audio or PlaybackTrackKind.Subtitle) || id is <= 0 ||
            (id is null && kind == PlaybackTrackKind.Audio))
            return Task.FromResult(false);
        var callback = Volatile.Read(ref selection);
        return callback is null ? Task.FromResult(false) : callback(kind, id, deferred, cancellationToken);
    }

    internal IDisposable Attach(Func<PlaybackTrackKind, int?, bool, CancellationToken, Task<bool>> callback)
    {
        Interlocked.Exchange(ref selection, callback);
        return new TrackConnection(this, callback);
    }

    private sealed class TrackConnection(PlaybackController controller,
        Func<PlaybackTrackKind, int?, bool, CancellationToken, Task<bool>> callback) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref controller.selection, null, callback);
    }
}
