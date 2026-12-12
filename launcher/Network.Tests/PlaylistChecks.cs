using System.Text.Json;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Network;

internal static class PlaylistChecks
{
    internal static IEnumerable<(string Name, Func<Task> Run)> Tests()
    {
        yield return ("Playlist metadata keeps available seasons, episodes and duration without temporary URLs", () =>
        {
            using var json = JsonDocument.Parse("""
            {"_type":"playlist","title":"Synthetic Season","series":"Series","season_number":2,"playlist_count":7,
                "entries":[
                    {"webpage_url":"https://example.test/ep/1","title":"First","episode_number":1,"duration":138.5},
                    {"webpage_url":"https://example.test/ep/2","episode_number":2,"availability":"private"},
                    {"url":"https://example.test/ep/3?authKey=secret","title":"unsafe"},
                    {"webpage_url":"https://example.test/ep/1","title":"Duplicate"},
                    {"_type":"playlist","url":"https://example.test/playlist/4","title":"Nested list"},
                    {"url":"https://169.254.169.254/ep/5","title":"Unsafe literal"},
                    {"original_url":"https://example.test/ep/6","episode":"Episode six","episode_number":6}
                ]}
            """);
            var result = PlaylistResolver.Parse(json.RootElement, new Uri("https://example.test/season/2"));
            Expect(result is { Title: "Synthetic Season", Episodes.Count: 2 } && !result.Truncated,
                "Missing valid episodes or unsupported entries were admitted.");
            Expect(result!.Episodes[0] is { Series: "Series", SeasonNumber: 2, EpisodeNumber: 1, DurationSeconds: 138.5 } &&
                result.Episodes[1] is { Title: "Episode six", EpisodeNumber: 6 }, "Season metadata was lost.");
            return Task.CompletedTask;
        });

        yield return ("Playlist positions fill missing episode numbers without displacing actual numbering", () =>
        {
            using var json = JsonDocument.Parse("""
            {"entries":[
                {"url":"https://example.test/blocked","availability":"private"},
                {"url":"https://example.test/actual","episode_number":21,"playlist_index":4,"index":9},
                {"url":"https://example.test/playlist-index","playlist_index":7,"index":3},
                {"url":"https://example.test/index","index":11},
                {"url":"https://example.test/ordinal"}
            ]}
            """);
            var result = PlaylistResolver.Parse(json.RootElement, new Uri("https://example.test/playlist/indexed"));
            Expect(result?.Episodes.Select(episode => episode.EpisodeNumber).SequenceEqual([21, 7, 11, 5]) == true,
                "Numbering precedence or original list position was lost.");
            return Task.CompletedTask;
        });

        yield return ("Large collections stay bounded without silently expanding nested lists", () =>
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                title = "Large",
                entries = Enumerable.Range(1, PlaylistResolver.MaxEpisodes + 50)
                    .Select(index => new { url = $"https://example.test/episodes/{index}", title = $"Episode {index}" })
            }));
            var result = PlaylistResolver.Parse(json.RootElement, new Uri("https://example.test/playlist/large"));
            Expect(result is { Truncated: true } && result.Episodes.Count == PlaylistResolver.MaxEpisodes,
                "The parser exceeded its source bound or omitted the truncation marker.");
            return Task.CompletedTask;
        });

        yield return ("Flat YouTube episode identifiers normalize to one standalone watch URL", () =>
        {
            using var json = JsonDocument.Parse("""
            {"entries":[
                {"ie_key":"Youtube","url":"dQw4w9WgXcQ","title":"A"},
                {"webpage_url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PLsynthetic","title":"A again"}
            ]}
            """);
            var episodes = PlaylistResolver.Parse(json.RootElement, new Uri("https://www.youtube.com/playlist?list=PLsynthetic"))!.Episodes;
            Expect(episodes.Count == 1 && episodes[0].Source == "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
                "The generated episode would trigger playlist probing again or lost its video ID.");
            Expect(PlaylistResolver.KnownSingle(new Uri(episodes[0].Source)), "A normal watch URL triggered a list lookup.");
            Expect(!PlaylistResolver.KnownSingle(new Uri("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PLsynthetic")),
                "An explicitly linked playlist was classified as standalone.");
            return Task.CompletedTask;
        });

        yield return ("Playlist metadata cannot bypass access restrictions", () =>
        {
            using var json = JsonDocument.Parse("""
            {"entries":[{"url":"https://example.test/pay","availability":"subscriber_only"},
                        {"url":"https://example.test/drm","has_drm":true}]}
            """);
            try { _ = PlaylistResolver.Parse(json.RootElement, new Uri("https://example.test/playlist/protected")); }
            catch (ResolveException error) when (error.Reason == ResolveError.AccessDenied) { return Task.CompletedTask; }
            throw new InvalidOperationException("All restricted entries must report an access failure.");
        });

        yield return ("Separate bounded playlist process retrieves flat metadata and respects cancellation", async () =>
        {
            var executable = Path.Combine(AppContext.BaseDirectory,
                OperatingSystem.IsWindows() ? "UltimateAiPlayer.Network.Tests.exe" : "UltimateAiPlayer.Network.Tests");
            Expect(File.Exists(executable), "The deterministic extractor fixture requires the SDK app host.");
            var resolver = new PlaylistResolver(new NetworkAddressPolicy(System.Net.IPAddress.IsLoopback),
                executableLookup: (name, _) => name == "yt-dlp" ? executable : null);
            var options = new ResolverOptions(Path.GetTempPath());
            var list = await resolver.InspectAsync("http://127.0.0.1/playlist/fixture", options, CancellationToken.None);
            Expect(list is { Title: "Fixture Collection", Episodes.Count: 1 } &&
                list.Episodes[0].Source == "https://example.test/episode/1", "The flat extraction result was not used.");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try { _ = await resolver.InspectAsync("http://127.0.0.1/playlist/slow", options, cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            throw new InvalidOperationException("The bounded playlist process ignored cancellation.");
        });

        yield return ("Single media sources do not invoke playlist extraction", async () =>
        {
            var resolver = new PlaylistResolver(new NetworkAddressPolicy(),
                executableLookup: (_, _) => throw new InvalidOperationException("Single media launched the extractor."));
            foreach (var source in new[] { "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
                         "https://example.test/clip.mp4", "https://example.test/live.m3u8", "movie.mkv" })
                Expect(await resolver.InspectAsync(source, new ResolverOptions(Path.GetTempPath()), default) is null,
                    "Expected the existing single-source playback route.");
        });
    }

    internal static async Task<int> RunExtractorAsync(string[] args)
    {
        var boundIndex = Array.IndexOf(args, "--playlist-end");
        if (boundIndex < 0 || args[boundIndex + 1] != (PlaylistResolver.MaxEpisodes + 1).ToString() ||
            !args.Contains("--yes-playlist") || !args.Contains("--skip-download") ||
            !args.Contains("--no-remote-components") || !args.Contains("--proxy") || args[^2] != "--" ||
            args.Contains("--cookies-from-browser"))
            return 1;
        if (args[^1].EndsWith("/slow", StringComparison.Ordinal))
            await Task.Delay(TimeSpan.FromSeconds(10));
        Console.WriteLine("""
        {"_type":"playlist","title":"Fixture Collection",
          "entries":[{"webpage_url":"https://example.test/episode/1","title":"First"}]}
        """);
        return 0;
    }

    private static void Expect(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }
}
