using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace UltimateAiPlayer.Browser;

internal static class BrowserWire
{
    public const int InputLimit = 8192;
    private const int MessageLimit = 64 * 1024;

    public static string? Validate(string? value)
    {
        if (value is null || value.Length is 0 or > InputLimit || value.Contains('\\') ||
            value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            new[] { "%00", "%0a", "%0d" }.Any(escape => value.Contains(escape, StringComparison.OrdinalIgnoreCase)) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Port is < 1 or > 65535 ||
            uri.AbsoluteUri.Length > InputLimit)
            return null;
        return uri.AbsoluteUri;
    }

    public static string? ParseLink(byte[] data)
    {
        try
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var properties = json.RootElement.EnumerateObject();
            if (!properties.MoveNext() || !properties.Current.NameEquals("url") ||
                properties.Current.Value.ValueKind != JsonValueKind.String)
                return null;
            var url = properties.Current.Value.GetString();
            return properties.MoveNext() ? null : Validate(url);
        }
        catch (JsonException) { return null; }
    }

    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken) != header.Length)
            return null;
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 1 or > MessageLimit)
            return null;
        var body = new byte[size];
        return await stream.ReadAtLeastAsync(body, size, false, cancellationToken) == size ? body : null;
    }

    public static async Task WriteAsync(Stream stream, object payload, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (body.Length > MessageLimit)
            throw new InvalidDataException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
