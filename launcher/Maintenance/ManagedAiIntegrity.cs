using UltimateAiPlayer.Core;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

public static class ManagedAiIntegrity
{
    // Automatic playback recovery is restricted to a managed installation whose
    // installer previously recorded the owner's AI selection. Legacy installations
    // with surviving model files are handled by the explicit diagnostics action.
    public static Task<string?> FindDamageAsync(string playerRoot, CancellationToken token) =>
        FindDamageAsync(playerRoot, ManagedSetup.Tools, token);

    internal static async Task<string?> FindDamageAsync(string playerRoot, string toolsRoot, CancellationToken token)
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(playerRoot)),
                Path.Combine(toolsRoot, "player"), StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            if (!File.Exists(SetupFiles.EnsureLocal(Path.Combine(toolsRoot, ".ai-installed"))))
                return null;
            foreach (var asset in new[] { SetupCatalog.Span, SetupCatalog.Rife, SetupCatalog.Player })
            {
                token.ThrowIfCancellationRequested();
                if (!await ComponentMaintenance.IsVerifiedToolsetAsync(asset.Id, playerRoot, token).ConfigureAwait(false))
                    return asset.Label;
            }
        }
        catch (Exception error) when (error is SetupFailure or IOException or UnauthorizedAccessException)
        {
            // An inaccessible file is not proof that replacing it would repair AI.
            return null;
        }
        return null;
    }
}
