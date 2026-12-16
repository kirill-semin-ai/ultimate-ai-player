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
        if (!string.IsNullOrEmpty(retryAfter) && retryAfter.All(char.IsAsciiDigit))
        {
            // Retry-After delta-seconds has no upper bound in HTTP.
            var latest = DateTimeOffset.MaxValue - now;
            if (!long.TryParse(retryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
                seconds >= latest.TotalSeconds)
                until = DateTimeOffset.MaxValue;
            else if (seconds > minimum.TotalSeconds)
                until = now.AddSeconds(seconds);
        }
        else if (RetryConditionHeaderValue.TryParse(retryAfter, out var header) && header.Date > until)
            until = header.Date.Value;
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
