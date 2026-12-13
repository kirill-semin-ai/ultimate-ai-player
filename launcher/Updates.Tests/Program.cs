using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using UltimateAiPlayer.Updates;

using var keys = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
var publicKey = Convert.ToBase64String(keys.ExportSubjectPublicKeyInfo());
var otherKey = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
var test = Directory.CreateTempSubdirectory("ultimate-ai-update-tests-");
var count = 0;
try
{
    var proof = CreateZip("authentic", entry: "Ultimate-AI-Player-0.3.1/readme.txt");
    Check((await VerifiedPackage.VerifyAsync(Path.Combine(test.FullName, "authentic"), publicKey, default)).Version == "0.3.1",
        "P-256 signature and archive hash verified");
    Throws(() => ReleaseProof.Verify(proof, ""), "updater without key fails closed");
    Throws(() => ReleaseProof.Verify(proof, otherKey), "foreign signature rejected");
    Check(!ReleaseProof.IsTrustedKey(Convert.ToBase64String(wrongCurve.ExportSubjectPublicKeyInfo())),
        "only the configured P-256 curve is accepted");
    if (TryOther256BitCurve() is { } nonNist)
    {
        using (nonNist)
            Check(nonNist.KeySize == 256 &&
                  !ReleaseProof.IsTrustedKey(Convert.ToBase64String(nonNist.ExportSubjectPublicKeyInfo())),
                "a different named 256-bit curve cannot serve as a release key");
    }
    Throws(() => ReleaseProof.Verify(proof.Replace("0.3.1", "0.3.2"), publicKey), "tampered release fields rejected");
    var signed = ReleaseProof.Verify(proof, publicKey);
    var wrongArchitecture = signed with { Architecture = "win-arm64" };
    Throws(() => ReleaseProof.Verify(Sign(wrongArchitecture), publicKey), "wrong architecture rejected even when signed");
    Throws(() => ReleaseProof.Verify(Sign(signed with { Repository = "someone/else" }), publicKey),
        "wrong signed source rejected");
    await File.AppendAllTextAsync(Path.Combine(test.FullName, "authentic", "package.zip"), "modified");
    await ThrowsAsync(() => VerifiedPackage.VerifyAsync(Path.Combine(test.FullName, "authentic"), publicKey, default),
        "modified archive rejected");

    foreach (var (folder, entry) in new[]
    {
        ("traversal", "Ultimate-AI-Player-0.3.1/../../outside.txt"),
        ("absolute", "C:/file.dll"),
        ("ads", "Ultimate-AI-Player-0.3.1/app/a.exe:stream"),
        ("device", "Ultimate-AI-Player-0.3.1/app/COM1.txt"),
        ("alternate-separator", @"Ultimate-AI-Player-0.3.1\..\file.dll")
    })
    {
        CreateZip(folder, entry);
        await ThrowsAsync(() => VerifiedPackage.ExtractAsync(Path.Combine(test.FullName, folder), publicKey, default),
            $"signed archive with {folder} rejected");
    }
    Check(!File.Exists(Path.Combine(test.FullName, "outside.txt")), "extraction remained confined");

    CreateZip("link", "Ultimate-AI-Player-0.3.1/app/link", unchecked((int)0xa1ff0000));
    await ThrowsAsync(() => VerifiedPackage.ExtractAsync(Path.Combine(test.FullName, "link"), publicKey, default),
        "archive symbolic link refused");
    var fakePackage = Path.Combine(test.FullName, "bad-manifest");
    var fakeApp = Directory.CreateDirectory(Path.Combine(fakePackage, "app"));
    await File.WriteAllTextAsync(Path.Combine(fakeApp.FullName, "real"), "unexpected");
    await File.WriteAllTextAsync(Path.Combine(fakePackage, "package-manifest.json"), """{"other":"0000"}""");
    await ThrowsAsync(() => VerifiedPackage.VerifyManifestAsync(fakePackage, signed, default), "tampered file manifest rejected");
    foreach (var url in new[]
    {
        "http://release-assets.githubusercontent.com/file",
        "https://release-assets.githubusercontent.com:444/file",
        "https://release-assets.githubusercontent.com.example.test/file",
        "https://user@release-assets.githubusercontent.com/file",
        "https://github.com/foreign/project/releases/download/v0.3.1/a.zip",
        "https://127.0.0.1/releases/download/v0.3.1/a.zip"
    })
        Check(!UpdateService.IsTrustedEndpoint(new Uri(url), false), "unexpected redirect host/scheme rejected");
    Check(UpdateService.IsTrustedEndpoint(new Uri("https://release-assets.githubusercontent.com/blob?sig=transient"), false),
        "official CDN allowed");
    Check(!UpdateService.IsTrustedEndpoint(new Uri("https://release-assets.githubusercontent.com/blob"), true),
        "public API uses its fixed endpoint");
    Check(UpdateService.IsTrustedEndpoint(new Uri("https://api.github.com/repos/kirill-semin-ai/ultimate-ai-player/releases"), true) &&
          UpdateService.IsTrustedEndpoint(new Uri("https://github.com/kirill-semin-ai/ultimate-ai-player/releases/download/v0.3.1/app.zip"), false),
        "the release API and archive paths are pinned to the new repository");
    Check(ReleaseFormat.Current == "0.4.1", "the build reports version 0.4.1");
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new[]
    {
        Release("0.4.0", false, true, true), Release("0.3.3", false, false, false),
        Release("0.3.2-test.1", true, false, true), Release("0.3.2-test.2", true, false, true),
        Release("0.3.1", false, false, true), Release("0.3.2", false, false, true)
    }));
    Check(UpdateService.SelectRelease(document.RootElement, "0.3.1", false)?.Version == "0.3.2" &&
          UpdateService.SelectRelease(document.RootElement, "0.3.2-test.1", false)?.Version == "0.3.2",
        "stable channel ignores drafts, previews, incomplete assets and downgrades");
    Check(UpdateService.SelectRelease(document.RootElement, null, false)?.Version == "0.3.2" &&
          UpdateService.SelectRelease(document.RootElement, "0.3.2", false) is null,
        "catalog shows the latest stable release even if it is already installed");
    Check(UpdateService.SelectRelease(document.RootElement, "0.3.0", true)?.Version == "0.3.2-test.2",
        "explicit test channel chooses latest test on same semantic version");
    Check(UpdateService.SelectRelease(document.RootElement, "0.3.2-test.1", true)?.Version == "0.3.2-test.2" &&
          ReleaseFormat.IsNewer("0.3.2", "0.3.2-test.2") && !ReleaseFormat.IsNewer("0.3.2-test.3", "0.3.2"),
        "preview advances to next preview or same-number stable, stable never downgrades");
    using var stablePointRelease = JsonDocument.Parse(JsonSerializer.Serialize(new[]
    {
        Release("0.4.0", false, false, true), Release("0.4.1", false, false, true)
    }));
    Check(UpdateService.SelectRelease(stablePointRelease.RootElement, "0.4.0", false)?.Version == "0.4.1",
        "the 0.4.1 stable point release is discoverable by 0.4.0");
    await ThrowsAsync(() => VerifiedPackage.CopyBoundedAsync(new MemoryStream(new byte[100]), Stream.Null, 25, null, default),
        "bound enforced independently of Content-Length");
    using var cancelled = new CancellationTokenSource();
    await cancelled.CancelAsync();
    try
    {
        await VerifiedPackage.CopyBoundedAsync(new MemoryStream(new byte[100]), Stream.Null, 100, null, cancelled.Token);
        throw new InvalidOperationException("Transfer ignored cancellation.");
    }
    catch (OperationCanceledException) { count++; }
    await ReleaseDiscoveryChecks.RunAsync(test.FullName, Check);
    Console.WriteLine($"{count} update reliability and security checks passed.");
}
finally { test.Delete(recursive: true); }

static ECDsa? TryOther256BitCurve()
{
    try { return ECDsa.Create(ECCurve.CreateFromValue("1.3.132.0.10")); }
    catch (Exception error) when (error is CryptographicException or PlatformNotSupportedException) { return null; }
}

string CreateZip(string folder, string entry, int attributes = 0)
{
    var directory = Directory.CreateDirectory(Path.Combine(test.FullName, folder));
    var archive = Path.Combine(directory.FullName, "package.zip");
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
    {
        var item = zip.CreateEntry(entry);
        item.ExternalAttributes = attributes;
        using var writer = new StreamWriter(item.Open());
        writer.Write("fixture");
    }
    var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive)));
    var proof = new ReleaseProof(ReleaseFormat.Schema, ReleaseFormat.Repository, "0.3.1", "win-x64",
        ReleaseFormat.Archive("0.3.1"), digest, new string('b', 40), "");
    var json = Sign(proof);
    File.WriteAllText(Path.Combine(directory.FullName, "release.json"), json);
    return json;
}

string Sign(ReleaseProof proof) => JsonSerializer.Serialize(proof with
{
    Signature = Convert.ToBase64String(keys.SignData(proof.SignedBytes(), HashAlgorithmName.SHA256,
        DSASignatureFormat.Rfc3279DerSequence))
}, ReleaseProof.Json);

static object Release(string label, bool prerelease, bool draft, bool complete)
{
    var tag = "v" + label;
    var url = $"https://github.com/{ReleaseFormat.Repository}/releases/download/{tag}/{ReleaseFormat.Archive(label)}";
    return new { tag_name = tag, prerelease, draft, body = "Changes", assets = complete
        ? new[] { new { browser_download_url = url }, new { browser_download_url = url + ".release.json" } }
        : [new { browser_download_url = url }] };
}

void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
    count++;
}

void Throws(Action testCase, string description)
{
    try { testCase(); }
    catch (UpdateException) { count++; return; }
    throw new InvalidOperationException(description);
}

async Task ThrowsAsync(Func<Task> testCase, string description)
{
    try { await testCase(); }
    catch (UpdateException) { count++; return; }
    throw new InvalidOperationException(description);
}
