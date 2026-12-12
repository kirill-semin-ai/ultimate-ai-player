using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;

if (args is ["--check-release-pin", var package])
{
    var expected = Environment.GetEnvironmentVariable("UAI_RELEASE_PUBLIC_KEY") ?? "";
    using var zip = ZipFile.OpenRead(package);
    using var entry = zip.Entries.Single(item =>
        item.FullName.EndsWith("/app/UltimateAiPlayer.Updates.dll", StringComparison.Ordinal)).Open();
    using var bytes = new MemoryStream();
    entry.CopyTo(bytes);
    var embedded = Assembly.Load(bytes.ToArray()).GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "ReleasePublicKey").Value ?? "";
    if (!string.Equals(expected, embedded, StringComparison.Ordinal))
        throw new InvalidOperationException("The package release pin differs from the configured public key.");
    Console.WriteLine(expected.Length == 0 ? "Package has no release pin." :
        $"Package release pin SHA-256: {Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(expected)))}");
    return;
}

if (args is not [_, _, _, _] and not [_, _, _, _, "403" or "429"])
    throw new ArgumentException("Pass the installed Updates assembly, its version, ZIP, expected version or 'reject', and optional HTTP 403 or 429.");
var (assembly, installed, archive, version) = (args[0], args[1], args[2], args[3]);

// Accept only the release-client assembly taken directly from an installed test package.
// This harness has no project reference that could silently substitute a different public key.
var library = Assembly.LoadFrom(Path.GetFullPath(assembly));
var serviceType = library.GetType("UltimateAiPlayer.Updates.UpdateService", throwOnError: true)!;
var service = Activator.CreateInstance(serviceType)!;
if (serviceType.GetProperty("CanVerify")!.GetValue(service) is not true ||
    !Equals(serviceType.GetProperty("CurrentVersion")!.GetValue(service), installed))
    throw new InvalidOperationException($"Expected the installed {installed} test-key-pinned release client.");

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
using var fixture = args.Length == 5 ? new ReleaseFallbackFixture(archive, version, args[4]) : null;
using var transport = fixture is null ? null : new HttpClient(fixture, disposeHandler: false);
Task operation;
if (fixture is null)
{
    operation = (Task)serviceType.GetMethod("VerifyLocalAsync")!.Invoke(service, [archive, timeout.Token])!;
}
else
{
    // Substitute transport and disable the disk cache inside this disposable test process only.
    const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    var discovery = serviceType.GetField("Discovery", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    var fields = discovery.GetType().GetFields(privateInstance);
    fields.Single(field => field.FieldType == typeof(HttpClient)).SetValue(discovery, transport);
    fields.Single(field => field.FieldType == typeof(string)).SetValue(discovery, null);

    var check = (Task)serviceType.GetMethod("CheckAsync")!.Invoke(service, [timeout.Token])!;
    await check;
    var catalog = check.GetType().GetProperty("Result")!.GetValue(check)!;
    var stable = catalog.GetType().GetProperty("LatestStable")!.GetValue(catalog);
    var status = (string?)catalog.GetType().GetProperty("StableStatus")!.GetValue(catalog);
    if (stable is null || !Equals(stable.GetType().GetProperty("Version")!.GetValue(stable), version) ||
        catalog.GetType().GetProperty("LatestTest")!.GetValue(catalog) is not null ||
        status?.Contains("GitHub API", StringComparison.Ordinal) is not true)
        throw new InvalidOperationException("The installed client did not discover the stable release through the fallback.");
    operation = (Task)serviceType.GetMethod("DownloadAsync")!.Invoke(service, [stable, null, timeout.Token])!;
}
try
{
    await operation;
}
catch (Exception error) when (error.GetType().FullName == "UltimateAiPlayer.Updates.UpdateException" && version == "reject")
{
    Console.WriteLine("rejected");
    return;
}

var result = operation.GetType().GetProperty("Result")!.GetValue(operation)!;
var preparedType = result.GetType();
var directory = (string)preparedType.GetProperty("Directory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(result)!;
if (!Equals(preparedType.GetProperty("Version")!.GetValue(result), version) ||
    !Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
{
    serviceType.GetMethod("Discard")!.Invoke(service, [result]);
    throw new InvalidOperationException("Expected the requested newer signed package in private staging.");
}

fixture?.AssertCompleted();
Console.WriteLine(id.ToString("N"));

sealed class ReleaseFallbackFixture(string archive, string version, string status) : HttpMessageHandler
{
    private const string Repo = "kirill-semin-ai/ultimate-ai-player";
    private const string Api = $"https://api.github.com/repos/{Repo}/releases?per_page=30";
    private const string Releases = $"https://github.com/{Repo}/releases";
    private const string Assets = "https://release-assets.githubusercontent.com/fixture/";
    private readonly string download = $"{Releases}/download/v{version}/{Path.GetFileName(archive)}";
    private int nextRequest;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Headers.Authorization is not null)
            throw new InvalidOperationException("Release discovery and downloads must be anonymous.");
        var response = (nextRequest++, request.Method.Method, request.RequestUri?.AbsoluteUri) switch
        {
            (0, "GET", Api) => RateLimit(),
            (1, "GET", Releases + "/latest") => Redirect($"{Releases}/tag/v{version}"),
            (2, "HEAD", var uri) when uri == download + ".release.json" => new(HttpStatusCode.OK),
            (3, "HEAD", var uri) when uri == download => new(HttpStatusCode.OK),
            (4, "GET", Releases + ".atom") => new(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <feed xmlns="http://www.w3.org/2005/Atom">
                      <entry><link rel="alternate" href="{Releases}/tag/v{version}" /></entry>
                    </feed>
                    """)
            },
            (5, "GET", var uri) when uri == download + ".release.json" => Redirect(Assets + "release.json"),
            (6, "GET", Assets + "release.json") => ReadFile(archive + ".release.json"),
            (7, "GET", var uri) when uri == download => Redirect(Assets + "package.zip"),
            (8, "GET", Assets + "package.zip") => ReadFile(archive),
            _ => throw new InvalidOperationException($"Unexpected release request: {request.Method} {request.RequestUri}.")
        };
        return Task.FromResult(response);
    }

    public void AssertCompleted()
    {
        if (nextRequest != 9)
            throw new InvalidOperationException("Expected both signed release assets to be downloaded through the fallback.");
    }

    private HttpResponseMessage RateLimit()
    {
        if (status == "403")
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("API rate limit exceeded")
            };
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
                .ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }
        var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
        return throttled;
    }

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url) } };

    private static HttpResponseMessage ReadFile(string path) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) };
}
