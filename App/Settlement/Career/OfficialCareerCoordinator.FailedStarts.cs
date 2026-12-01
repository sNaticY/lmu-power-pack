using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    public async Task<string?> CheckNewWeekendActivityAsync(CancellationToken ct = default)
    {
        var execution = (await _careers.LoadAllAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(snapshot => snapshot.ActiveExecution is not null)?.ActiveExecution;
        var activity = await _activity.ObserveAsync(execution?.NativeSessionId, execution?.Setup.ToRequest(), ct).ConfigureAwait(false);
        return activity.ThisAttemptActive || activity.OtherSessionActive ? activity.Reason : null;
    }

    // A failed setup is disposable state, regardless of its error wording or generated native ID.
    internal static bool CanDiscardFailedStart(OfficialCareerSnapshot snapshot, bool includeUnstarted = false)
    {
        if (snapshot.SyntheticFixture || snapshot.ActiveBinding is null || HasAttemptResults(snapshot)) return false;
        var checkpoint = snapshot.ActiveExecution?.Checkpoint;
        return checkpoint?.Status is LmuRunStatus.Failed or LmuRunStatus.Abandoned
            || checkpoint is null && (includeUnstarted || snapshot.ActiveExecution is not null)
            || checkpoint is { NativeLoadWindow: null, Status: LmuRunStatus.Created or LmuRunStatus.Launching
                or LmuRunStatus.SettingUp or LmuRunStatus.Interrupted };
    }

    private static bool HasAttemptResults(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.ActiveBinding is not { } binding) return false;
        var sessions = binding.Sessions.Select(session => session.SessionId).ToHashSet();
        return snapshot.ActiveExecution?.Checkpoint?.Sessions.Any(session => session.Evidence is not null || session.Result is not null) == true
            || snapshot.Reviews.Any(review => sessions.Contains(review.Context.SessionId))
            || snapshot.SafetyLedger.Any(entry => sessions.Contains(entry.SessionId))
            || snapshot.Verified?.Receipts.Any(receipt => sessions.Contains(receipt.SessionId)) == true
            || snapshot.Verified?.QualifyingEnds.Any(end => sessions.Contains(end.SessionId)) == true
            || snapshot.Finality?.Finalities.Any(finality => sessions.Contains(finality.SessionId)) == true;
    }

    /// <summary>Releases failed starts left by an older app or a crash. Never sends a game command.</summary>
    public async Task DiscardFailedStartsAsync(CancellationToken ct = default)
    {
        if (!await _configurationGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            foreach (var snapshot in await _careers.LoadAllAsync(ct).ConfigureAwait(false))
                if (snapshot.ActiveBinding is not null)
                    await RecoverInactiveStartCoreAsync(snapshot.Career.Id, ct).ConfigureAwait(false);
            await _runs.RecoverRunCopyAsync(ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }

    private async Task RecoverInactiveStartCoreAsync(CareerId careerId, CancellationToken ct)
    {
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.SyntheticFixture || snapshot.ActiveBinding is null) return;
        if (CanDiscardFailedStart(snapshot, includeUnstarted: true))
        {
            await DiscardFailedStartCoreAsync(careerId, ct).ConfigureAwait(false);
            return;
        }
        if (HasAttemptResults(snapshot)) return;
        var activity = await _activity.ObserveAsync(snapshot.ActiveExecution?.NativeSessionId,
            snapshot.ActiveExecution?.Setup.ToRequest(), ct).ConfigureAwait(false);
        if (activity.IsIdle && !(await GetResumeStateAsync(careerId, ct).ConfigureAwait(false)).HasMatchedSave)
            await DiscardFailedStartCoreAsync(careerId, ct, discardInactive: true).ConfigureAwait(false);
    }

    // Caller owns the configuration gate; the operation lease excludes a concurrent LMU writer.
    private async Task<bool> DiscardFailedStartCoreAsync(CareerId careerId, CancellationToken ct, bool discardInactive = false)
    {
        bool Disposable(OfficialCareerSnapshot value) => CanDiscardFailedStart(value, includeUnstarted: true)
            || discardInactive && !value.SyntheticFixture && value.ActiveBinding is not null && !HasAttemptResults(value);
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (snapshot is null || !Disposable(snapshot)) return false;
        try
        {
            return await _runs.WithAttemptCloseLeaseAsync(async token =>
            {
                var reconciled = await _runs.ReconcileSnapshotAsync(careerId, token).ConfigureAwait(false);
                if (reconciled.Run is { } latest && latest.RunId == reconciled.Career.ActiveExecution?.RunId
                    && latest.Sessions.Any(session => session.Evidence is not null || session.Result is not null)) return false;
                var discarded = await _careers.MutateAsync(careerId, null, (current, _) =>
                {
                    if (!Disposable(current)) return (current, (Discarded: false, RunId: (string?)null));
                    var binding = current.ActiveBinding!;
                    var attempt = current.Career.ActiveAttempt!;
                    var completed = current.Verified?.CompletedAttempts ?? [];
                    var keepSeries = current.SeriesPlan is not null && attempt.NextStageIndex > 0;
                    var stages = current.Career.Stages.Remove(binding.StageId);
                    var previous = completed.LastOrDefault(a => a.EventId == binding.EventId && a.StageId == binding.StageId);
                    if (previous is not null)
                        stages = stages.SetItem(binding.StageId, new StageRecord(ParticipationState.Participated, previous.Outcome));
                    var participation = current.Career.Participation.Remove(binding.EventId);
                    if (completed.Any(a => a.EventId == binding.EventId))
                        participation = participation.SetItem(binding.EventId, ParticipationState.Participated);
                    var plan = keepSeries ? current.SeriesPlan : null;
                    if (plan is not null)
                    {
                        var round = plan.Rounds[attempt.NextStageIndex];
                        plan = plan.BindRound(attempt.NextStageIndex, round with
                        { SelectedCarAssetId = null, BoundAtUtc = null, ContentSha256 = null });
                    }
                    var verified = current.Verified;
                    if (verified is not null)
                        verified = verified with
                        {
                            Admissions = verified.Admissions?.Where(a => a.AttemptId != binding.AttemptId
                                || a.StageId is { } stage && stage != binding.StageId
                                || a.StageId is null && completed.Any(done => done.AttemptId == binding.AttemptId
                                    && done.OriginalBinding.ContentSha256 == a.ContentSha256)).ToImmutableArray(),
                            Operations = keepSeries ? verified.Operations
                                : verified.Operations?.Where(o => o.AttemptId != binding.AttemptId).ToImmutableArray()
                        };
                    var career = current.Career with
                    { ActiveAttempt = keepSeries ? attempt : null, Participation = participation, Stages = stages };
                    return (current with
                    {
                        Career = career, ActiveBinding = null, ActiveExecution = null, Finality = null,
                        SeriesPlan = plan, Verified = verified, Revision = checked(current.Revision + 1)
                    }, (Discarded: true, RunId: current.ActiveExecution?.RunId));
                }, token).ConfigureAwait(false);
                if (!discarded.Discarded) return false;
                if (discarded.RunId is not null) await _runs.DiscardFailedRunAsync(discarded.RunId, token).ConfigureAwait(false);
                foreach (var key in _requests.Where(pair => pair.Value.Result.CareerId == careerId
                    && pair.Value.Result.AttemptId == snapshot.ActiveBinding!.AttemptId).Select(pair => pair.Key).ToArray())
                    _requests.Remove(key);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (LmuAutomationPreAdmissionException) { return false; }
    }
}
