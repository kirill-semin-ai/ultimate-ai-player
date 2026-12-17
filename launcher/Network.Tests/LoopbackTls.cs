using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

internal sealed class LoopbackTls(X509Certificate2 root, X509Certificate2 server) : IDisposable
{
    public X509Certificate2 Root { get; } = root;
    public X509Certificate2 Server { get; } = server;

    public static LoopbackTls Create()
    {
        var before = DateTimeOffset.UtcNow.AddMinutes(-5);
        var after = before.AddHours(2);
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Ultimate AI Player TLS fixture", rootKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var issuer = rootRequest.CreateSelfSigned(before, after);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alt = new SubjectAlternativeNameBuilder();
        alt.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(alt.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var signed = request.Create(issuer, before, after, RandomNumberGenerator.GetBytes(16));
        using var certificate = signed.CopyWithPrivateKey(key);
        // Schannel needs an importable private key. The fixture does not install a root certificate.
        var import = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12),
            (string?)null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
        return new(X509CertificateLoader.LoadCertificate(issuer.RawData), import);
    }

    public static X509ChainPolicy Chain(X509Certificate2 root) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { root },
        RevocationMode = X509RevocationMode.NoCheck
    };

    public void Dispose()
    {
        Server.Dispose();
        Root.Dispose();
    }
}
