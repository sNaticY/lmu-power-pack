using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Settlement.Career;

public sealed record CareerResumeState(CareerId? CareerId, AttemptId? AttemptId, bool HasMatchedSave, string Reason)
{
    public string? MatchedSaveSha256 { get; init; }
    public CareerMatchedSave? MatchedSave { get; init; }
    public bool HasAmbiguousSaves { get; init; }
    public bool HasIncompleteSaves { get; init; }
    public bool CanRestartWithoutSave { get; init; }
    public bool FailedBeforeGeneration { get; init; }
    public static CareerResumeState Unchecked => new(null, null, false, "Save availability has not been checked.");
}

public sealed record CareerMatchedSave(SessionId SessionId, SessionKind Kind, DateTimeOffset SavedAtUtc,
    TimeSpan? RemainingTime, int? OverallPosition, int? ClassPosition, int? CompletedLaps, TimeSpan? BestLap, string? Car);

public sealed partial class OfficialCareerCoordinator
{
    internal static bool IsPreGenerationFailure(OfficialRunCheckpoint? checkpoint) =>
        checkpoint is { Status: LmuRunStatus.Failed, Sessions.IsEmpty: true, NativeSessionId: null };

    /// <summary>Read-only local projection using the execution's frozen baseline/mapping. This
    /// neither authorizes loading nor reconstructs a lifecycle proof; no finality mutation occurs.</summary>
    public async Task<CareerResumeState> GetResumeStateAsync(CareerId careerId, CancellationToken ct = default)
    {
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        var binding = snapshot?.ActiveBinding;
        var execution = snapshot?.ActiveExecution;
        if (snapshot is null || snapshot.SyntheticFixture || binding is null || execution?.Eligibility is null
            || execution.AttemptId != binding.AttemptId)
            return new(careerId, binding?.AttemptId, false, "No active execution with a frozen save baseline is available.");
        if (execution.NativeSessionId is not > 0)
        {
            var failedBeforeGeneration = IsPreGenerationFailure(execution.Checkpoint)
                && snapshot.Verified?.Receipts.Any(receipt => receipt.AttemptId == binding.AttemptId) != true
                && snapshot.Verified?.QualifyingEnds.Any(end => end.AttemptId == binding.AttemptId) != true;
            return new(careerId, binding.AttemptId, false, failedBeforeGeneration
                ? "The weekend failed before it was generated; start again."
                : "The weekend identity is unavailable; check the previous attempt.")
            { CanRestartWithoutSave = failedBeforeGeneration, FailedBeforeGeneration = failedBeforeGeneration };
        }
        var scan = await Task.Run(() => LmuSaveScanner.Scan(execution.Eligibility.SaveRoot), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var matches = OfficialFinalityService.BuildMatches(binding, execution, scan, snapshot.Finality);
        var matching = matches.Where(match => match.CanSaveProgress).ToArray();
        var valid = scan.IsComplete && matching.Length == 1
            && snapshot.Verified?.CompletedAttempts.Any(audit => audit.AttemptId == binding.AttemptId
                && audit.StageId == binding.StageId) != true
            && snapshot.Verified?.Receipts.Any(receipt => receipt.AttemptId == binding.AttemptId
                && receipt.SessionId == matching[0].SessionId) != true
            && snapshot.Verified?.QualifyingEnds.Any(end => end.AttemptId == binding.AttemptId
                && end.SessionId == matching[0].SessionId) != true
            && snapshot.Finality?.Finalities.Any(finality => finality.AttemptId == binding.AttemptId
                && finality.SessionId == matching[0].SessionId) != true;
        var noSave = scan.IsComplete && matches.All(match => match.Outcome == "NoMatch")
            && execution.Checkpoint?.Sessions.Any(session => session.Evidence is not null || session.Result is not null) != true
            && snapshot.Verified?.Receipts.Any(receipt => receipt.AttemptId == binding.AttemptId) != true
            && snapshot.Verified?.QualifyingEnds.Any(end => end.AttemptId == binding.AttemptId) != true;
        CareerMatchedSave? details = null;
        if (valid)
        {
            var match = matching[0];
            var entry = scan.Entries.Single(e => LmuSaveFingerprints.Entry(e) == match.MatchFingerprint);
            var save = entry.Save!;
            details = new(match.SessionId, match.Kind, entry.LastWriteTimeUtc, save.RemainingTime,
                save.OverallPosition, save.ClassPosition, save.CompletedLaps, save.BestLap, save.PlayerVehicleDisplay);
        }
        return new(careerId, binding.AttemptId, valid, valid
            ? "Saved progress is available. Continue this race from the event panel."
            : noSave ? "No saved race is available. Start a new weekend; previous recorded results are kept."
            : "Save availability could not be confirmed. " + string.Join("; ", matches.Select(match => match.Reason)))
        {
            CanRestartWithoutSave = noSave,
            MatchedSaveSha256 = valid ? matching[0].MatchedSha256 : null,
            MatchedSave = details,
            HasAmbiguousSaves = matches.Any(match => match.Outcome == "Ambiguous"),
            HasIncompleteSaves = !scan.IsComplete || matches.Any(match => match.Outcome == "Incomplete")
        };
    }
}
