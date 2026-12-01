using System.Text.Json;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

public partial class OfficialCareerStore
{
    /// <summary>Caller holds the shared live-operation lease as well as the configuration gate.</summary>
    internal Task<string> DeleteAsync(CareerId id, CareerId selected, long revision,
        LmuRunStore runs, LmuEvidenceStore evidence, CancellationToken ct) => UnderLockAsync(async () =>
    {
        var all = await ReadAllAsync(ct).ConfigureAwait(false);
        var target = all.SingleOrDefault(c => c.Career.Id == id)
            ?? throw Error(OfficialPersistenceError.Conflict, "Career no longer exists. Refresh profiles.");
        if (id == selected || all.Count(c => !c.SyntheticFixture) <= 1
            || target.SyntheticFixture || target.ActiveBinding is not null || target.ActiveExecution is not null
            || target.Career.ActiveAttempt is not null || target.Revision != revision)
            throw Error(OfficialPersistenceError.Conflict, "Cannot delete the current, last, active or changed career. Switch profiles and refresh first.");

        var root = Path.GetFullPath(evidence.EvidenceDirectory) + Path.DirectorySeparatorChar;
        var candidate = new EvidenceReferences();
        var keep = new EvidenceReferences();
        foreach (var snapshot in all)
        {
            var refs = snapshot.Career.Id == id ? candidate : keep;
            refs.Read(JsonSerializer.SerializeToElement(OfficialCareerFile.From(snapshot), Json));
            var backup = SnapshotPath(snapshot.Career.Id) + ".bak";
            if (File.Exists(backup))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(backup, ct).ConfigureAwait(false));
                refs.Read(doc.RootElement);
            }
        }
        // The global run and its backup are independent references, even after settlement.
        foreach (var path in new[] { runs.FilePath, runs.FilePath + ".bak" })
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
                keep.Read(doc.RootElement);
            }
        var liveRun = await runs.LoadAsync(ct).ConfigureAwait(false);
        if (liveRun is { IsUnresolved: true } && candidate.Runs.Contains(liveRun.RunId))
            throw Error(OfficialPersistenceError.Conflict, "This career still owns an unresolved LMU run.");

        var candidates = candidate.Paths.Concat(candidate.Runs.SelectMany(run => candidate.Hashes
            .Select(hash => evidence.ArchivePathFor(run, hash))))
            .Select(Path.GetFullPath).Where(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var retained = keep.Paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var run in keep.Runs)
            foreach (var hash in keep.Hashes) retained.Add(Path.GetFullPath(evidence.ArchivePathFor(run, hash)));
        ct.ThrowIfCancellationRequested();
        // Removing the backup first is safe on interruption: the authoritative snapshot remains.
        var snapshotPath = SnapshotPath(id);
        File.Delete(snapshotPath + ".bak");
        File.Delete(snapshotPath);
        var failed = 0;
        foreach (var path in candidates.Where(p => !retained.Contains(p)))
        {
            // Never follow directory reparse points out of the app archive.
            var parent = Path.GetDirectoryName(path)!;
            if (new[] { evidence.EvidenceDirectory, parent }.Any(p => Directory.Exists(p)
                && (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)) { failed++; continue; }
            try { File.Delete(path); }
            catch (IOException) { failed++; }
            catch (UnauthorizedAccessException) { failed++; }
        }
        return failed == 0 ? "Career deleted. Other profiles and LMU files were not changed."
            : $"Career deleted. {failed} unshared archive files could not be removed; other profiles and LMU files were not changed.";
    }, ct);

    private sealed class EvidenceReferences
    {
        public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Runs { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Hashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public void Read(JsonElement element, string? key = null)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var p in element.EnumerateObject()) Read(p.Value, p.Name);
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Read(item);
            else if (element.ValueKind == JsonValueKind.String && element.GetString() is { } text)
            {
                if (key == "archivedPath") Paths.Add(text);
                if (key == "runId" && text.Length > 0) Runs.Add(text);
                if (text.Length == 64 && text.All(Uri.IsHexDigit)) Hashes.Add(text);
            }
        }
    }
}
