using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

namespace UltimateAiPlayer.App;

internal sealed class PlaybackNetworkRoute(string source, VideoQuality quality, ResolverOptions options,
    UniversalLinkResolver resolver, Func<string?, GuardedMediaProxy> createProxy) : IDisposable
{
    private readonly bool remote = Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";
    public GuardedMediaProxy? Proxy { get; private set; }

    public Task<ResolvedMedia> ResolveAsync(CancellationToken token)
    {
        if (!remote)
            return resolver.ResolveAsync(source, quality, options, token);
        Proxy ??= createProxy(options.Proxy);
        return resolver.ResolveOnceAsync(source, quality, options, Proxy, token);
    }

    // Start a fresh listener, destination pins and system proxy evaluation on the next
    // attempt. Origin-specific server deadlines belong to the network policy itself.
    public void ResetTransport()
    {
        Proxy?.Dispose();
        Proxy = null;
    }

    public void Dispose() => ResetTransport();
}
