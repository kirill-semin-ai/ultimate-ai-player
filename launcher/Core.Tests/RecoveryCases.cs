using UltimateAiPlayer.Core;

internal static class RecoveryCases
{
    public static async Task RunAsync()
    {
        foreach (var cause in new[] { ResolveError.DnsNotFound, ResolveError.Tls, ResolveError.ManualProxy,
            ResolveError.AccessDenied, ResolveError.HttpNotFound, ResolveError.UnsafeAddress, ResolveError.ApplicationFault })
        {
            if (await new RecoveryEngine().TryRecoverAsync(new(cause, "diagnostic"), default))
                throw new InvalidOperationException($"Unexpected retry after {cause}.");
            var report = RecoveryEngine.ToFailure(new(cause, "diagnostic"));
            if (report.Code != $"RESOLVE_{cause.ToString().ToUpperInvariant()}" || string.IsNullOrWhiteSpace(report.Recommendation))
                throw new InvalidOperationException($"Missing actionable cause for {cause}.");
        }

        var attempts = new List<RecoveryAttempt>();
        var renewals = 0;
        var budget = new RecoveryBudget();
        var playlistProbe = new RecoveryEngine(attempts.Add, () => renewals++, budget);
        var engine = new RecoveryEngine(attempts.Add, () => renewals++, budget);
        var probes = 0;
        var media = await playlistProbe.ExecuteAsync<int>(_ => ++probes == 1
            ? Task.FromException<int>(new ResolveException(ResolveError.DnsTemporary, "DNS"))
            : Task.FromResult(42), default);
        var connectionChanged = new ResolveException(ResolveError.NetworkChanged, "network change");
        if (media != 42 || !await engine.TryRecoverAsync(connectionChanged, default) ||
            await engine.TryRecoverAsync(connectionChanged, default) || renewals != 2 || probes != 2 ||
            attempts[0].Number != 1 || attempts[1].Number != 2 ||
            attempts[0].Delay >= attempts[1].Delay)
            throw new InvalidOperationException("Source resolution and playback did not share their bounded retry budget.");

        // A later user-initiated operation starts independently even after exhaustion.
        var fresh = new RecoveryEngine();
        if (!await fresh.TryRecoverAsync(connectionChanged, default))
            throw new InvalidOperationException("New playback inherited an exhausted recovery attempt.");

        var limited = new ResolveException(ResolveError.RateLimited, "HTTP 429") { RetryAtUtc = DateTimeOffset.UtcNow.AddMinutes(1) };
        if (await fresh.TryRecoverAsync(limited, default))
            throw new InvalidOperationException("Long server cooldown caused an early request.");

        using var cancel = new CancellationTokenSource();
        var earliest = DateTimeOffset.UtcNow.AddSeconds(4);
        var cancelledAttempts = 0;
        var cancelledRenewals = 0;
        var waiting = new RecoveryEngine(attempt =>
        {
            if (DateTimeOffset.UtcNow + attempt.Delay < earliest)
                throw new InvalidOperationException("Retry-After was shorter than the server deadline.");
            cancel.Cancel();
        }, () => cancelledRenewals++);
        try
        {
            await waiting.ExecuteAsync<int>(_ =>
            {
                cancelledAttempts++;
                throw new ResolveException(ResolveError.RateLimited, "HTTP 429") { RetryAtUtc = earliest };
            }, cancel.Token);
            throw new InvalidOperationException("Cancellation did not interrupt the recovery delay.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (cancelledAttempts != 1 || cancelledRenewals != 0)
            throw new InvalidOperationException("Cancellation opened another connection.");

        Console.WriteLine("PASS recovery classification, shared budget, new operation, Retry-After and cancellation.");
    }
}
