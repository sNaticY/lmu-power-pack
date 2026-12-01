using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

/// <summary>Display-only completed practice summary. Not a run, evidence, or restart recovery.</summary>
public sealed record PracticeResultSummary(int Version, string RunId, string? CareerId,
    DateTime StartedAtUtc, string Track, int Position, bool DidNotFinish, int TimedLaps, TimeSpan? BestLap);

public sealed class PracticeResultStore
{
    private readonly string _directory;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public PracticeResultStore(string? directory = null) => _directory = Path.Combine(directory
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LMUPowerPack"),
        "practice-results");

    // Only the explicit App practice completion path calls this; no game-log import path exists.
    public async Task RecordAsync(LmuRun run, CareerId? careerId, CancellationToken ct = default)
    {
        if (run.Status != LmuRunStatus.EvidenceCaptured || run.Request.Sessions.Count != 1
            || run.Request.Sessions[0].Kind != SessionKind.Practice
            || run.Sessions.SingleOrDefault(s => s.Kind == SessionKind.Practice)?.Result is not { } result)
            return;
        var summary = new PracticeResultSummary(1, run.RunId, careerId?.Value, run.CreatedAtUtc,
            run.ExpectedTrackNames.FirstOrDefault() ?? "Monza", result.FinishPosition, result.DidNotFinish,
            result.Laps.Count, result.Laps.Count == 0 ? null : result.Laps.Min(l => l.LapTime));
        Validate(summary);
        Directory.CreateDirectory(_directory);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(run.RunId)));
        var path = Path.Combine(_directory, name + ".json");
        if (File.Exists(path))
        {
            if (await ReadAsync(path, ct).ConfigureAwait(false) != summary)
                throw new InvalidDataException("The practice result already exists with different facts; it was not changed.");
            return;
        }
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(summary, Json), ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temp, path); }
            catch (IOException) when (File.Exists(path))
            {
                if (await ReadAsync(path, ct).ConfigureAwait(false) != summary) throw;
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task<IReadOnlyList<PracticeResultSummary>> LoadAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return [];
        var results = new List<PracticeResultSummary>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
            results.Add(await ReadAsync(path, ct).ConfigureAwait(false));
        return results.OrderByDescending(r => r.StartedAtUtc).ToArray();
    }

    private static async Task<PracticeResultSummary> ReadAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException("Practice summary is too large.");
        var summary = JsonSerializer.Deserialize<PracticeResultSummary>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Json)
            ?? throw new InvalidDataException("Practice summary is empty.");
        Validate(summary);
        return summary;
    }

    private static void Validate(PracticeResultSummary summary)
    {
        if (summary.Version != 1 || string.IsNullOrWhiteSpace(summary.RunId)
            || string.IsNullOrWhiteSpace(summary.Track) || summary.StartedAtUtc.Kind != DateTimeKind.Utc
            || summary.StartedAtUtc == default || summary.Position < 0 || summary.TimedLaps < 0
            || summary.BestLap < TimeSpan.Zero)
            throw new InvalidDataException("Practice summary is invalid; the file was not changed.");
    }
}
