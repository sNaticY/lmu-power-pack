using System.Collections.Immutable;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;

namespace LMUPowerPack.Settlement;

public sealed partial class OfficialSettlementService
{
    // Read the reopened, verified archives, not the checkpoint's cached result. Prior qualifying
    // leases may also be held during race settlement; only this receipt's evidence is eligible.
    private static OfficialBestLapRecord? ReadBestLap(OfficialRunExecution execution,
        OfficialVerifiedSettlementReceipt receipt, IEnumerable<VerifiedArchiveLease> leases,
        OfficialResumeBranchRecord? branch)
    {
        var layout = execution.Eligibility?.Layout?.LayoutKey;
        if (string.IsNullOrWhiteSpace(layout)
            || string.IsNullOrWhiteSpace(execution.Setup.TrackAssetId)
            || string.IsNullOrWhiteSpace(execution.Setup.CarAssetId)) return null;

        var fastest = leases.Where(lease => receipt.Evidence.Any(e =>
                e.Sha256 == lease.Sha256 && e.Length == lease.Length))
            .Select(lease => new
            {
                Document = lease.Parsed,
                // A reload discards driving after its checkpoint. Never award a lap from
                // that abandoned suffix of a parent archive.
                Cutoff = branch?.Checkpoints.FirstOrDefault(checkpoint =>
                    checkpoint.ParentEvidenceSha256 == lease.Sha256)?.SessionElapsedTime
            })
            .Where(source => source.Document.SessionKind == receipt.Kind && source.Document.Player is not null
                && !string.IsNullOrWhiteSpace(source.Document.TrackVenue)
                && !string.IsNullOrWhiteSpace(source.Document.Player.VehName))
            .SelectMany(source => source.Document.Player!.Laps
                .Where(lap => lap.LapTime is { } time && time > TimeSpan.Zero
                    && (source.Cutoff is null || lap.ElapsedTime + time.TotalSeconds <= source.Cutoff.Value))
                .Select(lap => new { source.Document, Time = lap.LapTime!.Value }))
            .OrderBy(lap => lap.Time).FirstOrDefault();
        return fastest is null ? null : new OfficialBestLapRecord(receipt.CareerId, receipt.AttemptId,
            receipt.SessionId, receipt.Kind, execution.Setup.TrackAssetId, layout,
            fastest.Document.TrackVenue, execution.Setup.CarAssetId, fastest.Document.Player!.VehName,
            fastest.Time, receipt.SettledAtUtc);
    }

    internal static ImmutableArray<OfficialBestLapRecord>? MergeBestLap(
        ImmutableArray<OfficialBestLapRecord>? existing, OfficialBestLapRecord? candidate)
    {
        if (candidate is null) return existing;
        var records = existing ?? [];
        var previous = records.FirstOrDefault(record => record.TrackAssetId == candidate.TrackAssetId
            && record.LayoutKey == candidate.LayoutKey && record.CarAssetId == candidate.CarAssetId);
        if (previous is not null && previous.LapTime <= candidate.LapTime) return existing;
        return (previous is null ? records : records.Remove(previous)).Add(candidate);
    }
}
