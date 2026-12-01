using System.Security.Cryptography;
using System.Xml;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Lmu;

/// <summary>Read-only game history. These summaries never authorize settlement or restore a run.</summary>
public sealed record LmuSessionHistoryEntry(string Sha256, LmuResultDocument Result);
public sealed record LmuSessionHistory(IReadOnlyList<LmuSessionHistoryEntry> Entries, string Warning);

public static class LmuSessionHistoryReader
{
    internal static async Task<LmuSessionHistory> AddArchivedAsync(LmuSessionHistory history, LmuEvidenceStore evidence,
        string runId, IEnumerable<(string Sha256, long Length)> archives, CancellationToken ct = default)
    {
        var entries = history.Entries.ToDictionary(entry => entry.Sha256, StringComparer.Ordinal);
        var skipped = 0;
        foreach (var (sha, length) in archives.Distinct())
        {
            if (entries.ContainsKey(sha)) continue;
            try
            {
                var candidate = new LmuArchivedEvidence(evidence.ArchivePathFor(runId, sha), "", sha, length, DateTime.MinValue);
                using var verified = await evidence.OpenVerifiedAsync(candidate, ct).ConfigureAwait(false);
                entries.Add(sha, new(sha, verified.Parsed));
            }
            catch (LmuPersistenceException) { skipped++; }
        }
        var warning = skipped == 0 ? history.Warning : (history.Warning + " Some archived result details could not be verified.").Trim();
        return new(entries.Values.OrderByDescending(entry => entry.Result.Timestamp).ToArray(), warning);
    }

    public static async Task<LmuSessionHistory> ReadAsync(string directory, CancellationToken ct = default)
    {
        var entries = new Dictionary<string, LmuSessionHistoryEntry>(StringComparer.Ordinal);
        var skipped = 0;
        try
        {
            if (!Directory.Exists(directory)) return new([], "");
            foreach (var path in Directory.EnumerateFiles(directory, "*.xml"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (new FileInfo(path).Length > 16 * 1024 * 1024) { skipped++; continue; }
                    var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                    var result = LmuResultParser.Parse(bytes);
                    if (result.Player is null || result.SessionKind is null) continue;
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    entries.TryAdd(hash, new(hash, result));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                    or FormatException or ArgumentException or OverflowException) { skipped++; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(entries.Values.ToArray(), "LMU history could not be fully read. Your saved results were not changed.");
        }
        return new(entries.Values.OrderByDescending(e => e.Result.Timestamp).ToArray(),
            skipped == 0 ? "" : $"{skipped} result file(s) could not be read. Your saved results were not changed.");
    }
}
