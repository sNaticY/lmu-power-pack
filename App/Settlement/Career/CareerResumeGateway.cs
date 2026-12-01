using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Career;

public enum CareerResumeObservationStatus
{
    Unavailable,
    NoBinding,
    NoExecution,
    RunMissing,
    LatestRunReplaced,
    CandidateRetained,
    IdentityConflict,
    AwaitingResult,
    Interrupted,
    InProgress,
    Terminal
}

/// <summary>
/// Read-only resume observation. <see cref="LoadingSupported"/> is always false in this phase:
/// observing a run is not loading an LMU save (the confirmed loader is a separate service), and no lifecycle proof, receipt, finality or award
/// is reconstructed from it.
/// </summary>
public sealed record CareerResumeObservation(
    CareerId CareerId,
    AttemptId? AttemptId,
    string? RunId,
    LmuRunStatus? RunStatus,
    CareerResumeObservationStatus Status,
    bool CanObserveOnly,
    string Reason)
{
    public bool LoadingSupported => false;
}

public enum CareerResumeLoadStatus
{
    /// <summary>True saved-race loading is not implemented or verified; no bridge call is made.</summary>
    Unsupported
}

public sealed record CareerResumeLoadResult(
    CareerResumeLoadStatus Status,
    string Reason,
    CareerResumeObservation Observation);

/// <summary>
/// Safe resume boundary. Observation validates the latest run against the exact persisted
/// execution/binding and performs no mutation. Loading remains an explicit Unsupported result even
/// when a matching run or save exists; this class has no bridge dependency and cannot call LMU.
/// </summary>
public sealed class CareerResumeGateway
{
    private readonly OfficialRunService _officialRuns;

    public CareerResumeGateway(OfficialRunService officialRuns)
    {
        _officialRuns = officialRuns ?? throw new ArgumentNullException(nameof(officialRuns));
    }

    /// <summary>Inspects durable identities only; never probes, resumes monitoring or writes.
    /// The returned IDs and status are derived from the one career/run pair reconciliation read.</summary>
    public async Task<CareerResumeObservation> ObserveAsync(
        CareerId careerId, CancellationToken ct = default)
    {
        OfficialRunReconciliationSnapshot reconciled;
        try
        {
            reconciled = await _officialRuns.ReconcileSnapshotAsync(careerId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OfficialPersistenceException or LmuPersistenceException)
        {
            return Unavailable(careerId, "Resume identity could not be read: " + exception.Message);
        }

        var snapshot = reconciled.Career;
        var reconciliation = reconciled.Reconciliation;
        if (snapshot.SyntheticFixture)
            return Unavailable(careerId, "Synthetic fixture careers never enter the formal resume path.");
        if (snapshot.ActiveBinding is not { } binding)
            return new(careerId, null, null, null, CareerResumeObservationStatus.NoBinding, false,
                "No active formal pre-race binding exists.");
        if (snapshot.ActiveExecution is not { } execution)
            return new(careerId, binding.AttemptId, null, null,
                CareerResumeObservationStatus.NoExecution, false,
                "No dispatch execution is linked to the active binding.");
        if (execution.AttemptId != binding.AttemptId || string.IsNullOrWhiteSpace(execution.RunId)
            || reconciliation.Execution?.AttemptId != binding.AttemptId
            || reconciliation.Execution?.RunId != execution.RunId)
            return new(careerId, binding.AttemptId, execution.RunId, null,
                CareerResumeObservationStatus.IdentityConflict, false,
                "The execution is not bound to the active attempt/binding in the checked snapshot.");

        // Only a linked run is the exact execution's run. For replaced/conflicted identities,
        // never pair the bound RunId with an unrelated latest run's status.
        var exactRun = reconciliation.Status == OfficialReconciliationStatus.LinkedRunAvailable
            ? reconciled.Run
            : null;

        if (IsAlreadyTerminal(snapshot, binding))
            return new(careerId, binding.AttemptId, execution.RunId, exactRun?.Status,
                CareerResumeObservationStatus.Terminal, false,
                "The attempt already has a terminal audit, receipt, qualifying-end proof or finality; none is restored by observation.");

        var status = reconciliation.Status switch
        {
            OfficialReconciliationStatus.NoExecution => CareerResumeObservationStatus.NoExecution,
            OfficialReconciliationStatus.RunMissing => CareerResumeObservationStatus.RunMissing,
            OfficialReconciliationStatus.LatestRunReplaced => CareerResumeObservationStatus.LatestRunReplaced,
            OfficialReconciliationStatus.CandidateRetained => CareerResumeObservationStatus.CandidateRetained,
            OfficialReconciliationStatus.IdentityConflict => CareerResumeObservationStatus.IdentityConflict,
            OfficialReconciliationStatus.LinkedRunAvailable when exactRun is not null =>
                exactRun.Status switch
                {
                    LmuRunStatus.AwaitingResult => CareerResumeObservationStatus.AwaitingResult,
                    LmuRunStatus.Interrupted => CareerResumeObservationStatus.Interrupted,
                    LmuRunStatus.Created or LmuRunStatus.Launching or LmuRunStatus.SettingUp
                        => CareerResumeObservationStatus.InProgress,
                    _ => CareerResumeObservationStatus.Terminal
                },
            _ => CareerResumeObservationStatus.RunMissing
        };
        var reason = status switch
        {
            CareerResumeObservationStatus.AwaitingResult =>
                "The latest run matches the frozen execution exactly. Loading requires a separate guarded confirmation; observation restores no proof or award.",
            CareerResumeObservationStatus.Interrupted =>
                "The latest run matches the frozen execution exactly but is interrupted. Loading requires a separate guarded confirmation; observation restores no proof or award.",
            CareerResumeObservationStatus.InProgress =>
                "The latest run is still executing in another operation/process; it is not adopted by observation.",
            CareerResumeObservationStatus.Terminal =>
                "The latest run is terminal; observation does not recreate proof, finality or rewards.",
            CareerResumeObservationStatus.IdentityConflict =>
                "The latest run does not match the frozen execution/binding identity.",
            CareerResumeObservationStatus.LatestRunReplaced =>
                "A different latest run replaced the career's bound run; observed candidates are not adopted.",
            CareerResumeObservationStatus.CandidateRetained =>
                "The bound run is missing but prior candidates are retained; no reload or proof recovery is inferred.",
            _ => reconciliation.Status.ToString()
        };
        return new(careerId, binding.AttemptId, execution.RunId, exactRun?.Status, status,
            status is CareerResumeObservationStatus.AwaitingResult or CareerResumeObservationStatus.Interrupted,
            reason);
    }

    /// <summary>Always explicit Unsupported. It performs observation only and zero bridge calls.</summary>
    public async Task<CareerResumeLoadResult> LoadAsync(
        CareerId careerId, CancellationToken ct = default)
    {
        var observation = await ObserveAsync(careerId, ct).ConfigureAwait(false);
        return new(CareerResumeLoadStatus.Unsupported,
            "This read-only gateway cannot load a race. Use the separately confirmed OfficialSaveLoadService. No bridge call, setup, loadGame or proof restoration was performed.",
            observation);
    }

    private static bool IsAlreadyTerminal(OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding) =>
        snapshot.Verified?.CompletedAttempts.Any(audit => audit.AttemptId == binding.AttemptId
            && audit.StageId == binding.StageId) == true
        || snapshot.Verified?.Receipts.Any(receipt => receipt.AttemptId == binding.AttemptId
            && binding.Sessions.Any(session => session.SessionId == receipt.SessionId)) == true
        || snapshot.Verified?.QualifyingEnds.Any(end => end.AttemptId == binding.AttemptId
            && binding.Sessions.Any(session => session.SessionId == end.SessionId)) == true
        || snapshot.Finality?.Finalities.Any(finality => finality.AttemptId == binding.AttemptId
            && binding.Sessions.Any(session => session.SessionId == finality.SessionId)) == true;

    private static CareerResumeObservation Unavailable(CareerId careerId, string reason) =>
        new(careerId, null, null, null, CareerResumeObservationStatus.Unavailable, false, reason);
}
