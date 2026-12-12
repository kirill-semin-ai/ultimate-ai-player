using System.IO.Compression;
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

if (args is not [var assembly, var archive, var version])
    throw new ArgumentException("Pass the installed Updates assembly, ZIP, and expected version or 'reject'.");

// Accept only the release-client assembly taken directly from an installed test package.
// This harness has no project reference that could silently substitute a different public key.
var library = Assembly.LoadFrom(Path.GetFullPath(assembly));
var serviceType = library.GetType("UltimateAiPlayer.Updates.UpdateService", throwOnError: true)!;
var service = Activator.CreateInstance(serviceType)!;
if (serviceType.GetProperty("CanVerify")!.GetValue(service) is not true ||
    !Equals(serviceType.GetProperty("CurrentVersion")!.GetValue(service), "0.3.1"))
    throw new InvalidOperationException("Expected the actual 0.3.1 test-key-pinned release client.");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var operation = (Task)serviceType.GetMethod("VerifyLocalAsync")!.Invoke(service, [archive, timeout.Token])!;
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

Console.WriteLine(id.ToString("N"));
