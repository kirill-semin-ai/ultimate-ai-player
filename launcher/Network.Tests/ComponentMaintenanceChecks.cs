using System.Net;
using UltimateAiPlayer.Setup;
using System.Security.Cryptography;
using System.Text.Json;
using UltimateAiPlayer.Maintenance;

internal static class ComponentMaintenanceChecks
{
    // Make a real on-disk interrupted transaction for a small upstream file. No network or
    // third-party executable is needed, and the production component directory is never touched.
    internal static async Task RunAsync()
    {
        var tools = Directory.CreateTempSubdirectory("uai repair Кириллица ").FullName;
        try
        {
            await CheckDownloadDeadlinesAsync(tools);
            var root = Directory.CreateDirectory(Path.Combine(tools, "player")).FullName;
            var receipt = Path.Combine(tools, ".ai-installed");
            if (await ManagedAiIntegrity.FindDamageAsync(root, tools, default) is not null)
                throw new Exception("An Original-only install was marked for automatic model downloads.");
            File.WriteAllText(receipt, "");
            if (await ManagedAiIntegrity.FindDamageAsync(tools, tools, default) is not null)
                throw new Exception("An external player was considered eligible for automatic AI repair.");
            if (await ManagedAiIntegrity.FindDamageAsync(root, tools, default) is null)
                throw new Exception("A recorded AI installation with a missing pinned model was not detected.");
            var target = Path.Combine(root, "version.txt");
            var custom = Path.Combine(root, "portable_config", "mpv.conf");
            Directory.CreateDirectory(Path.GetDirectoryName(custom)!);
            File.WriteAllText(custom, "owner settings");
            var version = ComponentInventory.Files["player"].Single(entry => entry.Relative == "version.txt");
            var previous = "prior!";
            var priorHash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(previous)));
            var transaction = new ComponentTransaction(tools);
            string SimulateCrash(string? previousHash)
            {
                var directory = Directory.CreateDirectory(Path.Combine(tools, ".component-transaction")).FullName;
                if (previousHash is not null) File.WriteAllText(Path.Combine(directory, "0.old"), previous);
                var journal = new { Component = "player", Files = new[] { new { Relative = "version.txt", PreviousSha256 = previousHash } } };
                File.WriteAllText(Path.Combine(directory, "0.journal"), JsonSerializer.Serialize(journal));
                return directory;
            }

            File.WriteAllText(target, "3.13.0");
            if (!await version.MatchesAsync(root, default)) throw new Exception("Pinned stock version did not match.");
            var pending = SimulateCrash(priorHash);
            await transaction.RecoverAsync();
            await transaction.RecoverAsync();
            if (File.ReadAllText(target) != previous || Directory.Exists(pending) ||
                File.ReadAllText(custom) != "owner settings") throw new Exception("Rollback lost pre-activation state.");

            SimulateCrash(priorHash);
            File.WriteAllText(target, "edit after crash");
            try { await transaction.RecoverAsync(); throw new Exception("Recovery overwrote a newer edit."); }
            catch (IOException) when (File.ReadAllText(target) == "edit after crash") { }
            File.WriteAllText(target, "3.13.0");
            await transaction.RecoverAsync();
            SimulateCrash(null);
            File.WriteAllText(target, "3.13.0");
            await transaction.RecoverAsync();
            if (File.Exists(target)) throw new Exception("A newly activated file survived rollback.");

            var config = ComponentInventory.Files["player"].Single(entry => entry.Relative == "portable_config/mpv.conf");
            if (!await config.MatchesAsync(root, default) || await config.MatchesAsync(root, default, requireStock: true))
                throw new Exception("Stock and mutable configuration policy are not distinguished.");
        }
        finally { Directory.Delete(tools, true); }
        CheckReasons();
    }
    private sealed class Replies(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static async Task CheckDownloadDeadlinesAsync(string folder)
    {
        foreach (var (code, redirected) in new[] { (HttpStatusCode.ServiceUnavailable, true),
            (HttpStatusCode.TooManyRequests, true), (HttpStatusCode.TooManyRequests, false) })
        {
            var requests = 0;
            using var client = new HttpClient(new Replies(request =>
            {
                requests++;
                if (redirected && request.RequestUri!.Host == "github.com")
                    return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/file?private=fixture") } };
                if (request.RequestUri!.Host == "raw.githubusercontent.com") return new(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(code);
                if (code == HttpStatusCode.TooManyRequests) response.Headers.TryAddWithoutValidation("Retry-After", "120");
                return response;
            }));
            var limits = new DownloadHolds();
            var cache = Path.Combine(folder, "download-" + code);
            var expected = code == HttpStatusCode.TooManyRequests ? ComponentRepairReason.RateLimited : ComponentRepairReason.Server;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var downloads = new Downloads(cache, client, limits);
                try { await downloads.FetchAsync(SetupCatalog.Deno, _ => { }, default); throw new Exception("Expected a hold."); }
                catch (SetupFailure error)
                {
                    var exposed = ComponentRepairException.Classify(error);
                    if (exposed.Reason != expected || exposed.RetryAtUtc is not { } until || until <= DateTimeOffset.UtcNow ||
                        exposed.Recommendation.Contains("private") || requests != (redirected ? 2 : 1))
                        throw new Exception("Repeated request before a scoped download deadline.");
                    if (code == HttpStatusCode.TooManyRequests && until < DateTimeOffset.UtcNow.AddSeconds(110))
                        throw new Exception("Server Retry-After was shortened.");
                }
            }
            try { await new Downloads(cache, client, limits).FetchAsync(SetupCatalog.Span, _ => { }, default); }
            catch (SetupFailure error) when (error.Reason == ComponentRepairReason.Server && error.RetryAtUtc is null) { }
            if (requests != (redirected ? 3 : 2)) throw new Exception("An independent official origin inherited another host's hold.");
        }
    }

    private static void CheckReasons()
    {
        const string sensitive = "https://private.example/?token=secret";
        (Exception Error, ComponentRepairReason Reason)[] cases =
        [
            (new HttpRequestException(sensitive), ComponentRepairReason.Network),
            (new HttpRequestException(HttpRequestError.SecureConnectionError, sensitive), ComponentRepairReason.Tls),
            (new HttpRequestException(HttpRequestError.ProxyTunnelError, sensitive), ComponentRepairReason.Proxy),
            (new UnauthorizedAccessException(sensitive), ComponentRepairReason.Access),
            (new IOException(sensitive, unchecked((int)0x80070020)), ComponentRepairReason.Busy),
            (new OperationCanceledException(sensitive), ComponentRepairReason.Timeout),
            (new UltimateAiPlayer.Setup.SetupFailure(sensitive, sensitive, ComponentRepairReason.Integrity), ComponentRepairReason.Integrity)
        ];
        foreach (var (error, reason) in cases)
        {
            var failure = ComponentRepairException.Classify(error);
            if (failure.Reason != reason || failure.Detail.Contains("private") || failure.Recommendation.Contains("private"))
                throw new Exception("Repair error classification or redaction failed: " + reason);
        }
    }

}
