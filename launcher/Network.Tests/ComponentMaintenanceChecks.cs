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
            var root = Directory.CreateDirectory(Path.Combine(tools, "player")).FullName;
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
    }
}
