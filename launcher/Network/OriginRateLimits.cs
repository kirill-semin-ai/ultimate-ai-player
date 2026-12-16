using System.Globalization;
using System.Net.Http.Headers;

namespace UltimateAiPlayer.Network;

// Authorities only. Never retain request paths, query strings or response bodies.
internal sealed class OriginRateLimits
{
    private readonly Dictionary<string, DateTimeOffset> deadlines = new(StringComparer.OrdinalIgnoreCase);

    internal DateTimeOffset? Get(Uri target)
    {
        var key = target.GetLeftPart(UriPartial.Authority);
        lock (deadlines)
        {
            if (deadlines.TryGetValue(key, out var until) && until > DateTimeOffset.UtcNow)
                return until;
            deadlines.Remove(key);
            return null;
        }
    }

    internal DateTimeOffset Record(Uri target, string? retryAfter, TimeSpan minimum)
    {
        var now = DateTimeOffset.UtcNow;
        var until = now + minimum;
        if (RetryConditionHeaderValue.TryParse(retryAfter, out var header))
        {
            var proposed = header.Date ?? (header.Delta > DateTimeOffset.MaxValue - now
                ? DateTimeOffset.MaxValue : now + header.Delta!.Value);
            if (proposed > until)
                until = proposed;
        }
        var key = target.GetLeftPart(UriPartial.Authority);
        lock (deadlines)
        {
            if (deadlines.TryGetValue(key, out var existing) && existing >= until)
                return existing;
            foreach (var expired in deadlines.Where(item => item.Value <= now).Select(item => item.Key).ToArray())
                deadlines.Remove(expired);
            if (deadlines.Count < 1024 || deadlines.ContainsKey(key))
                deadlines[key] = until;
        }
        return until;
    }

    internal static string SecondsRemaining(DateTimeOffset until) =>
        Math.Max(1, Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}
