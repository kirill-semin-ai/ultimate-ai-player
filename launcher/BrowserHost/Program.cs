using System.Diagnostics;
using System.Text.Json;
using UltimateAiPlayer.Browser;

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
try
{
    var message = await BrowserWire.ReadAsync(input, deadline.Token);
    if (message is null || BrowserWire.ParseLink(message) is not { } url)
    {
        await BrowserWire.WriteAsync(output, new { accepted = false, code = "invalid_url" }, deadline.Token);
        return 1;
    }

    var result = await ForwardAsync(url, TimeSpan.FromMilliseconds(250), deadline.Token);
    if (result is null)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "UltimateAIPlayer.exe");
        using var application = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        });
        result = await ForwardAsync(url, TimeSpan.FromSeconds(12), deadline.Token);
    }

    bool accepted = result == true;
    await BrowserWire.WriteAsync(output, new { accepted, code = accepted ? "received" : "player_unavailable" }, deadline.Token);
    return accepted ? 0 : 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException
    or OperationCanceledException or System.ComponentModel.Win32Exception or JsonException)
{
    try { await BrowserWire.WriteAsync(output, new { accepted = false, code = "player_unavailable" }, CancellationToken.None); }
    catch (IOException) { }
    return 1;
}

static async Task<bool?> ForwardAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
{
    await using var client = BrowserPipe.Client();
    try { await client.ConnectAsync(timeout, cancellationToken); }
    catch (TimeoutException) { return null; }
    if (!BrowserPipe.SameUserPeer(client, server: false))
        return false;
    await BrowserWire.WriteAsync(client, new { url }, cancellationToken);
    var reply = await BrowserWire.ReadAsync(client, cancellationToken);
    if (reply is null)
        return false;
    using var json = JsonDocument.Parse(reply);
    return json.RootElement.ValueKind == JsonValueKind.Object &&
        json.RootElement.TryGetProperty("accepted", out var value) && value.ValueKind == JsonValueKind.True;
}
