using System.Security.Cryptography;
using System.Text.Json;
using UltimateAiPlayer.Setup;

namespace UltimateAiPlayer.Maintenance;

// The setup lock serializes planning, staging, activation and recovery across setup and the launcher.
internal sealed class ComponentTransaction(string toolsRoot)
{
    private sealed record Entry(string Relative, string? PreviousSha256);
    private sealed record Journal(string Component, List<Entry> Files);
    private string Working => SetupFiles.EnsureLocal(Path.Combine(toolsRoot, ".component-transaction"));

    internal async Task ApplyAsync(Asset asset, string source, CancellationToken ct)
    {
        var root = SetupFiles.EnsureLocal(Path.Combine(toolsRoot, ComponentInventory.DirectoryName(asset.Id)));
        var files = ComponentInventory.Files[asset.Id];
        if (!Directory.Exists(root) && asset != SetupCatalog.Rife && asset != SetupCatalog.Span)
        {
            // Verify the extracted image before the one-rename activation.
            foreach (var file in files)
                if (!await file.MatchesAsync(source, ct, requireStock: true)) throw BadSource();
            ct.ThrowIfCancellationRequested();
            Directory.Move(source, root);
            return;
        }

        var changes = new List<Entry>();
        Directory.CreateDirectory(Working);
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (await file.MatchesAsync(root, ct)) continue;
                if (!await file.MatchesAsync(source, ct, requireStock: true)) throw BadSource();
                var old = file.In(root);
                var i = changes.Count;
                string? prior = null;
                if (File.Exists(old))
                {
                    var backup = Slot(i, "old");
                    await CopyAsync(old, backup, ct);
                    prior = await DigestAsync(backup, ct);
                }
                await CopyAsync(file.In(source), Slot(i, "new"), ct);
                if (!await Downloads.MatchesAsync(Slot(i, "new"), file.Hash, ct)) throw BadSource();
                changes.Add(new(file.Relative, prior));
            }

            var journal = new Journal(asset.Id, changes);
            await using (var metadata = new FileStream(Slot(0, "pending"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(metadata, journal, cancellationToken: ct);
                metadata.Flush(true);
            }
            File.Move(Slot(0, "pending"), Slot(0, "journal"));
            for (var i = 0; i < changes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = changes[i];
                var target = files.First(file => file.Relative == item.Relative).In(root);
                if (item.PreviousSha256 is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(Slot(i, "new"), target);
                }
                else
                {
                    if (!await Downloads.MatchesAsync(target, item.PreviousSha256, ct)) throw Conflict();
                    File.Replace(Slot(i, "new"), target, null);
                }
            }
            ct.ThrowIfCancellationRequested();
            Finish();
        }
        catch
        {
            await RecoverAsync();
            throw;
        }
    }

    internal async Task RecoverAsync()
    {
        if (!Directory.Exists(Working)) return;
        var metadata = new FileInfo(Slot(0, "journal"));
        if (metadata.Exists)
        {
            if (metadata.Length > 1024 * 1024) throw Conflict();
            using var stream = File.OpenRead(metadata.FullName);
            var journal = JsonSerializer.Deserialize<Journal>(stream) ?? throw Conflict();
            stream.Close();
            if (journal.Component is null || !ComponentInventory.Files.TryGetValue(journal.Component, out var files) ||
                journal.Files is null || journal.Files.Count > files.Count) throw Conflict();
            var permitted = files.ToDictionary(file => file.Relative, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in journal.Files)
                if (entry?.Relative is not { } relative || !permitted.ContainsKey(relative) || !seen.Add(relative) ||
                    entry.PreviousSha256 is { } hash && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))
                    throw Conflict();
            var root = Path.Combine(toolsRoot, ComponentInventory.DirectoryName(journal.Component));
            for (var i = journal.Files.Count - 1; i >= 0; i--)
            {
                var item = journal.Files[i];
                var known = permitted[item.Relative];
                var target = known.In(root);
                // A still-staged copy means its atomic rename never happened.
                if (File.Exists(Slot(i, "new"))) continue;
                if (item.PreviousSha256 is null)
                {
                    if (!File.Exists(target)) continue;
                    if (!await Downloads.MatchesAsync(target, known.Hash, default)) throw Conflict();
                    File.Delete(target);
                }
                else if (File.Exists(target) && await Downloads.MatchesAsync(target, item.PreviousSha256, default)) continue;
                else
                {
                    var backup = Slot(i, "old");
                    if (item.PreviousSha256.Length != 64 || !File.Exists(backup) ||
                        !await Downloads.MatchesAsync(backup, item.PreviousSha256, default) ||
                        !File.Exists(target) || !await Downloads.MatchesAsync(target, known.Hash, default)) throw Conflict();
                    File.Replace(backup, target, null);
                }
            }
        }
        Finish();
    }

    private void Finish()
    {
        var done = Working + ".done-" + Guid.NewGuid().ToString("N");
        Directory.Move(Working, done);
        SetupFiles.DeleteTemporary(done);
    }

    private string Slot(int i, string kind) => SetupFiles.EnsureLocal(Path.Combine(Working, $"{i}.{kind}"));
    private static async Task CopyAsync(string source, string target, CancellationToken ct)
    {
        await using var input = File.OpenRead(source);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, ct);
        output.Flush(true);
    }
    private static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }
    private static IOException BadSource() => new SetupFailure("The extracted component failed SHA-256 verification.", "Не совпала контрольная сумма распакованного компонента.", ComponentRepairReason.Integrity);
    private static IOException Conflict() => new SetupFailure("A component changed during repair. Close other programs and retry.", "Компонент изменился во время восстановления. Закройте другие программы и повторите.", ComponentRepairReason.Conflict);
}
