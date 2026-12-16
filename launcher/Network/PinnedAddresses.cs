using System.Net;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Network;

// A short-lived DNS snapshot shared by preflight, HTTP and native proxy clients of one operation.
// Failed lookups are never cached. The next healing attempt may acquire a different checked set.
internal sealed class PinnedAddresses(NetworkAddressPolicy policy, CancellationToken lifetime)
{
    private sealed record Entry(Task<IPAddress[]> Addresses, DateTimeOffset Expires);
    private readonly Dictionary<string, Entry> hosts = new(StringComparer.OrdinalIgnoreCase);
    private int generation;
    public int Generation => Volatile.Read(ref generation);

    public void Refresh()
    {
        lock (hosts)
        {
            hosts.Clear();
            Interlocked.Increment(ref generation);
        }
    }

    public async Task<IPAddress[]> GetAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = uri.IdnHost.TrimEnd('.');
        Entry entry;
        int snapshot;
        lock (hosts)
        {
            var now = DateTimeOffset.UtcNow;
            snapshot = generation;
            if (!hosts.TryGetValue(host, out var existing) || existing.Expires <= now ||
                existing.Addresses.IsFaulted || existing.Addresses.IsCanceled)
            {
                if (hosts.Count >= 256)
                    hosts.Remove(hosts.MinBy(pair => pair.Value.Expires).Key);
                entry = new(policy.GetPublicAddressesAsync(uri, lifetime), now.AddSeconds(45));
                hosts[host] = entry;
            }
            else entry = existing;
        }
        try
        {
            var result = await entry.Addresses.WaitAsync(ct);
            if (snapshot != Generation) throw NetworkFault.Error(ResolveError.NetworkChanged);
            return result;
        }
        catch (Exception ex)
        {
            lock (hosts)
                if (entry.Addresses.IsCompleted && !entry.Addresses.IsCompletedSuccessfully &&
                    hosts.TryGetValue(host, out var current) && ReferenceEquals(current, entry))
                    hosts.Remove(host);
            if (!ct.IsCancellationRequested && !lifetime.IsCancellationRequested && snapshot != Generation &&
                ex is ResolveException { Reason: ResolveError.DnsNotFound or ResolveError.DnsTimeout or ResolveError.DnsTemporary or ResolveError.Offline })
                throw NetworkFault.Error(ResolveError.NetworkChanged);
            throw;
        }
    }
}
