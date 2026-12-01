using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Finality;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    internal async Task<LmuRun?> ReadRunForStatusCheckAsync(CareerId careerId, AttemptId attemptId, CancellationToken ct)
    {
        var reconciled = await _runs.ReconcileContinuationAsync(careerId, attemptId, ct).ConfigureAwait(false);
        return reconciled.Career is { SyntheticFixture: false, ActiveExecution.NativeSessionId: > 0 }
            && reconciled.Career.ActiveBinding?.AttemptId == attemptId
            && reconciled.Reconciliation.Status == OfficialReconciliationStatus.LinkedRunAvailable ? reconciled.Run : null;
    }

    /// <summary>Reattaches only the existing native-bound result watcher. Never loads a game,
    /// selects content, resumes a save or starts driving.</summary>
    public async Task<CareerOperationResult> ResumeWeekendObservationAsync(Guid requestId,
        CareerId careerId, AttemptId attemptId, CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
            if (snapshot?.ActiveBinding?.AttemptId != attemptId
                || snapshot.ActiveExecution?.NativeSessionId is not > 0)
                return await BlockedAsync("No persisted native-bound attempt is available to observe.", requestId,
                    careerId, attemptId, null, ct).ConfigureAwait(false);
            if (snapshot.ActiveExecution.ResumeLoad is { } load && _finality is not null
                && snapshot.Finality?.IsCurrentLoad(load) == true)
            {
                var resultNotReady = false;
                var continuation = await _runs.WithAttemptCloseLeaseAsync(async token =>
                {
                    while (true)
                    {
                        var current = await _careers.LoadAsync(careerId, token).ConfigureAwait(false);
                        if (current?.ActiveBinding?.AttemptId != attemptId || current.ActiveExecution?.ResumeLoad != load)
                            return "The active attempt or confirmed reload changed. Refresh before continuing.";
                        if (current.Finality?.Branches.Any(b => b.SessionId == load.SessionId && b.ObservationId == load.ObservationId) == true)
                        {
                            await _runs.RetainFirstResumeResultAsync(careerId, attemptId, load.SessionId,
                                _finality.EvidenceStore, token).ConfigureAwait(false);
                            return null;
                        }
                        var capture = await _finality.CaptureResumeEvidenceAsync(careerId, attemptId, load.SessionId,
                            Guid.NewGuid(), load.ObservationId, current.Revision, token).ConfigureAwait(false);
                        if (capture.Status != OfficialFinalityStatus.Blocked) continue;
                        if (!capture.Reason.StartsWith("No new or changed", StringComparison.Ordinal)
                            && !capture.Reason.StartsWith("No changed result XML", StringComparison.Ordinal)
                            && !capture.Reason.Contains("changed or could not be parsed", StringComparison.Ordinal))
                            return capture.Reason;
                        if (_runs.ManualResultChecks)
                        {
                            resultNotReady = true;
                            return "Results are not complete yet. Continue the weekend in LMU or check again later.";
                        }
                        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);
                if (continuation is not null)
                {
                    if (!resultNotReady) return await BlockedAsync(continuation, requestId, careerId, attemptId, load.SessionId, ct).ConfigureAwait(false);
                    return new(CareerOperationStatus.Succeeded, continuation, requestId,
                        careerId, attemptId, load.SessionId, await LoadAsync(careerId, ct).ConfigureAwait(false));
                }
                snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
            }
            if (snapshot?.ActiveExecution?.Checkpoint?.Status is LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview)
                return new(CareerOperationStatus.Replayed, "Results are already captured.", requestId,
                    careerId, attemptId, null, await LoadAsync(careerId, ct).ConfigureAwait(false));
            var run = await _runs.ResumeMonitoringAsync(careerId, attemptId, ct).ConfigureAwait(false);
            return new(run.Status is LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview or LmuRunStatus.AwaitingResult
                    ? CareerOperationStatus.Succeeded : CareerOperationStatus.Blocked,
                run.Status is LmuRunStatus.AwaitingResult or LmuRunStatus.Interrupted ? run.Detail ?? "Results are not complete yet. Continue the weekend in LMU or check again later."
                    : $"Existing weekend observation: {run.Status}. No session was loaded or started.",
                requestId, careerId, attemptId, null, await LoadAsync(careerId, ct).ConfigureAwait(false), Run: run);
        }
        catch (Exception ex) when (ex is OfficialPersistenceException or LmuAutomationException)
        {
            return await BlockedAsync(ex.Message, requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }
}
