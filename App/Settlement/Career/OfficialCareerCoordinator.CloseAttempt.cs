using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Finality;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    private readonly ILmuAttemptActivity _activity;

    public async Task<CloseAttemptPreview> PreviewCloseAttemptAsync(CareerId careerId, AttemptId attemptId,
        CancellationToken ct = default)
    {
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.SyntheticFixture) return new("There is no matching formal attempt to close.");
        if (snapshot.ActiveBinding is not { } binding || binding.AttemptId != attemptId)
        {
            if (snapshot.Career.ActiveAttempt?.Id == attemptId && snapshot.ActiveExecution is null)
                return new("Abandon this series between rounds. Every already settled round, receipt and point is kept; "
                    + "no further round can be started from this attempt.", GapIntent(snapshot));
            return new("There is no matching active formal attempt to close.");
        }
        var activity = await _activity.ObserveAsync(snapshot.ActiveExecution?.NativeSessionId, snapshot.ActiveExecution?.Setup.ToRequest(), ct).ConfigureAwait(false);
        if (snapshot.ActiveExecution is not null && activity.ThisAttemptActive) return new(activity.Reason);
        return new("Keep this attempt's recorded results and any points already settled, but do not award anything more. "
            + "Closing releases the old reservation so another weekend can start. " + activity.Reason,
            CloseIntent(binding, snapshot.ActiveExecution));
    }

    public async Task<CareerOperationResult> CloseAttemptAsync(Guid requestId, CloseAttemptIntent intent,
        CancellationToken ct = default)
    {
        var context = "close-attempt|" + intent.CareerId.Value + "|" + intent.AttemptId.Value + "|" + intent.ConfirmationFingerprint;
        var initial = await _careers.LoadAsync(intent.CareerId, ct).ConfigureAwait(false);
        var prior = initial?.Verified?.ClosedAttempts?.SingleOrDefault(c => c.RequestId == requestId);
        if (prior is not null)
        {
            if (prior.AttemptId != intent.AttemptId || CloseIntent(prior.OriginalBinding, prior.OriginalExecution) != intent)
                return await ConflictAsync("The close confirmation belongs to another attempt.", requestId,
                    intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
            if (intent.RunId is { } priorRun) await _runs.ReleaseClosedAttemptAsync(priorRun, ct).ConfigureAwait(false);
            return new(CareerOperationStatus.Replayed, "This attempt is already preserved as closed without further settlement.",
                requestId, intent.CareerId, intent.AttemptId, null, await LoadAsync(intent.CareerId, ct).ConfigureAwait(false));
        }
        if (requestId == Guid.Empty || initial is null || initial.SyntheticFixture)
            return await BlockedAsync("The attempt changed; refresh before confirming closure.", requestId,
                intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
        var initialGap = initial.Career.ActiveAttempt?.Id == intent.AttemptId
            && initial.ActiveBinding is null && initial.ActiveExecution is null;
        if ((initial.ActiveBinding?.AttemptId != intent.AttemptId && !initialGap)
            || CurrentIntent(initial) != intent)
            return await BlockedAsync("The attempt changed; refresh before confirming closure.", requestId,
                intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
        var activity = await _activity.ObserveAsync(initial.ActiveExecution?.NativeSessionId, initial.ActiveExecution?.Setup.ToRequest(), ct).ConfigureAwait(false);
        if (initial.ActiveExecution is not null && activity.ThisAttemptActive)
            return await BlockedAsync(activity.Reason, requestId, intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);

        // Stop only app-side observation, never the game or the player's driving. The dispatch
        // owns the configuration gate while observing, so cancellation must precede waiting on it.
        if (intent.RunId is { } runId) await _runs.StopMonitoringForAttemptCloseAsync(runId, ct).ConfigureAwait(false);
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var replay = await TryReplayAsync(requestId, context, intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
            if (replay is not null) return replay;
            return await _runs.WithAttemptCloseLeaseAsync(async token =>
            {
                var latest = await _careers.LoadAsync(intent.CareerId, token).ConfigureAwait(false);
                var nowActivity = await _activity.ObserveAsync(latest?.ActiveExecution?.NativeSessionId, latest?.ActiveExecution?.Setup.ToRequest(), token).ConfigureAwait(false);
                if (latest?.ActiveExecution is not null && nowActivity.ThisAttemptActive)
                    return await BlockedAsync(nowActivity.Reason, requestId, intent.CareerId, intent.AttemptId, null, token).ConfigureAwait(false);
                await _careers.MutateAsync(intent.CareerId, null, (current, _) =>
                {
                    var verified = current.Verified ?? new OfficialVerifiedState(OfficialVerifiedVersions.Envelope, [], [], []);
                    var operation = BuildOperation(requestId, "CloseAttempt", context, intent.CareerId, intent.AttemptId);
                    if (current.ActiveBinding is { } binding && binding.AttemptId == intent.AttemptId)
                    {
                        if (CurrentIntent(current) != intent)
                            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict, "The attempt changed before closure.");
                        var closed = new OfficialClosedAttemptRecord(OfficialVerifiedVersions.ClosedAttempt, requestId, "",
                            intent.CareerId, binding.EventId, binding.AttemptId, binding.StageId,
                            "User preserved the results and closed this attempt without further settlement.",
                            binding, current.ActiveExecution, current.Finality ?? OfficialFinalityState.Empty, DateTime.UtcNow);
                        closed = closed with { AuditId = OfficialCareerStore.PayloadFingerprint(closed) };
                        var completed = verified.CompletedAttempts.LastOrDefault(a =>
                            a.EventId == binding.EventId && a.StageId == binding.StageId);
                        var outcome = completed?.Outcome ?? ResultState.None;
                        // Closing an active series round abandons the edition; a single event keeps
                        // its prior result marker exactly as before.
                        var results = binding.Content.Type == EventType.Championship
                            ? current.Career.Results.SetItem(binding.EventId, ResultState.EditionAbandoned)
                            : current.Career.Results;
                        var career = current.Career with
                        {
                            ActiveAttempt = null,
                            Participation = current.Career.Participation.SetItem(binding.EventId, ParticipationState.Participated),
                            Stages = current.Career.Stages.SetItem(binding.StageId, new StageRecord(ParticipationState.Participated, outcome)),
                            Results = results
                        };
                        return (current with { Career = career, ActiveBinding = null, ActiveExecution = null,
                            Finality = null, SeriesPlan = null,
                            Verified = verified with { ClosedAttempts = (verified.ClosedAttempts ?? []).Add(closed),
                                Operations = (verified.Operations ?? []).Add(operation) },
                            Revision = checked(current.Revision + 1) }, true);
                    }
                    if (current.Career.ActiveAttempt is { } attempt && attempt.Id == intent.AttemptId
                        && current.ActiveBinding is null && current.ActiveExecution is null
                        && CurrentIntent(current) == intent)
                    {
                        // Between-round closure: no live binding/execution exists to archive, but the
                        // whole edition is abandoned and every settled round/receipt/point is retained.
                        var career = current.Career with
                        {
                            ActiveAttempt = null,
                            Participation = current.Career.Participation.SetItem(attempt.EventId, ParticipationState.Participated),
                            Results = current.Career.Results.SetItem(attempt.EventId, ResultState.EditionAbandoned)
                        };
                        return (current with { Career = career, SeriesPlan = null, ActiveBinding = null,
                            ActiveExecution = null, Finality = null,
                            Verified = verified with
                            {
                                Operations = (verified.Operations ?? []).Add(operation)
                            },
                            Revision = checked(current.Revision + 1) }, true);
                    }
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict, "The attempt changed before closure.");
                }, token).ConfigureAwait(false);
                if (intent.RunId is { } closedRun) await _runs.ReleaseClosedAttemptAsync(closedRun, token).ConfigureAwait(false);
                return Remember(requestId, context, new CareerOperationResult(CareerOperationStatus.Succeeded,
                    "Previous attempt closed without further settlement. Its results and already settled points are preserved; you can start a new weekend.",
                    requestId, intent.CareerId, intent.AttemptId, null, await LoadAsync(intent.CareerId, token).ConfigureAwait(false)));
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OfficialPersistenceException or LmuAutomationPreAdmissionException)
        {
            return await BlockedAsync(ex.Message, requestId, intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }

    private static CloseAttemptIntent CurrentIntent(OfficialCareerSnapshot snapshot) =>
        snapshot.ActiveBinding is { } binding
            ? CloseIntent(binding, snapshot.ActiveExecution)
            : GapIntent(snapshot);

    private static CloseAttemptIntent GapIntent(OfficialCareerSnapshot snapshot) => new(
        snapshot.Career.Id, snapshot.Career.ActiveAttempt!.Id, null,
        OfficialCareerStore.PayloadFingerprint(new
        {
            snapshot.Career.Id, AttemptId = snapshot.Career.ActiveAttempt.Id,
            Gap = "series-between-rounds", Plan = snapshot.SeriesPlan?.Fingerprint
        }));

    private static CloseAttemptIntent CloseIntent(OfficialAttemptBinding binding, OfficialRunExecution? execution) => new(
        binding.CareerId, binding.AttemptId, execution?.RunId, OfficialCareerStore.PayloadFingerprint(new
        { binding.CareerId, binding.AttemptId, binding.ContentSha256, binding.BoundAtUtc,
            RunId = execution?.RunId, SetupSha256 = execution?.SetupSha256 }));
}
