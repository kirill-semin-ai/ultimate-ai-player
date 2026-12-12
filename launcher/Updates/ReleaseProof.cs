using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UltimateAiPlayer.Updates;

internal sealed partial record ReleaseProof(string Schema, string Repository, string Version,
    string Architecture, string Archive, string Sha256, string Revision, string Signature)
{
    private const string NistP256 = "1.2.840.10045.3.1.7";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal byte[] SignedBytes() => Encoding.UTF8.GetBytes(string.Join('\n',
        Schema, Repository, Version, Architecture, Archive, Sha256, Revision) + "\n");

    public static bool IsTrustedKey(string key)
    {
        try
        {
            using var verifier = ReadKey(key);
            return true;
        }
        catch (Exception error) when (error is FormatException or CryptographicException) { return false; }
    }

    public static ReleaseProof Verify(string json, string publicKey)
    {
        if (!IsTrustedKey(publicKey))
            throw new UpdateException("Ключ подписи релизов ещё не настроен. Установка из приложения недоступна.");

        try
        {
            var proof = JsonSerializer.Deserialize<ReleaseProof>(json, Json);
            if (proof is null || proof.Schema != ReleaseFormat.Schema || proof.Repository != ReleaseFormat.Repository ||
                proof.Architecture != ReleaseFormat.Platform || proof.Version is null ||
                ReleaseFormat.Number(proof.Version, true) is null || proof.Archive != ReleaseFormat.Archive(proof.Version) ||
                proof.Sha256 is null || !Sha().IsMatch(proof.Sha256) ||
                proof.Revision is null || !Commit().IsMatch(proof.Revision) || proof.Signature is null || proof.Signature.Length > 128)
                throw new UpdateException("Описание релиза содержит неверные поля.");

            using var verifier = ReadKey(publicKey);
            if (!verifier.VerifyData(proof.SignedBytes(), Convert.FromBase64String(proof.Signature),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new UpdateException("Подпись пакета не подтверждена доверенным ключом.");
            return proof;
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            throw new UpdateException("Подпись или описание релиза содержит неверные данные.");
        }
    }

    private static ECDsa ReadKey(string key)
    {
        var data = Convert.FromBase64String(key);
        var verifier = ECDsa.Create();
        try
        {
            verifier.ImportSubjectPublicKeyInfo(data, out var read);
            if (read != data.Length || verifier.ExportParameters(false).Curve.Oid.Value != NistP256)
                throw new CryptographicException();
            return verifier;
        }
        catch
        {
            verifier.Dispose();
            throw;
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Commit();
}
