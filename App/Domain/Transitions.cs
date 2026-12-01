using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LMUPowerPack.Domain;

/// <summary>Result of a claim attempt. WasClaimed=false means it was already claimed (dedupe).</summary>
public sealed record ClaimResult(CareerState Career, bool WasClaimed)
{
    public bool WasAlreadyClaimed => !WasClaimed;
}

public static class GoalClaiming
{
    /// <summary>
    /// Pure local transition. Claims a goal exactly once per career (key CareerId + StableGoalId),
    /// across retries and editions. Never touches LMU.
    /// </summary>
    public static ClaimResult Claim(CareerState career, StableGoalId goalId)
    {
        if (career.ClaimedGoals.Contains(goalId))
            return new ClaimResult(career, WasClaimed: false);
        return new ClaimResult(career with { ClaimedGoals = career.ClaimedGoals.Add(goalId) }, WasClaimed: true);
    }
}

public abstract record AttemptEntryResult
{
    private AttemptEntryResult() { }

    /// <summary>Entered a new attempt (local state only; does not start any live event).</summary>
    public sealed record Entered(CareerState Career, ActiveAttempt Attempt) : AttemptEntryResult;

    /// <summary>Not eligible; carries the same distinct lock reasons the UI shows.</summary>
    public sealed record Locked(IReadOnlyList<LockReason> Reasons) : AttemptEntryResult;

    /// <summary>Another attempt is already active; only one formal event/edition at a time.</summary>
    public sealed record Busy(CareerState Career, ActiveAttempt Existing) : AttemptEntryResult;
}

/// <summary>
/// Result of the app-global cross-slot entry gate (<see cref="AttemptGate.TryEnterAcrossCareers"/>).
/// </summary>
public abstract record CrossSlotEntryResult
{
    private CrossSlotEntryResult() { }

    /// <summary>Entered a new official attempt in the target career (local state only).</summary>
    public sealed record Entered(CareerState Career, ActiveAttempt Attempt) : CrossSlotEntryResult;

    /// <summary>Target not eligible; carries the same distinct lock reasons the UI shows (including Unconfirmed).</summary>
    public sealed record Locked(IReadOnlyList<LockReason> Reasons) : CrossSlotEntryResult;

    /// <summary>
    /// The app-global single-official-attempt invariant is already held by some career — the target
    /// or another slot. <see cref="OwnerCareerId"/> identifies the owning slot and <see cref="Existing"/>
    /// the active attempt, for diagnosis.
    /// </summary>
    public sealed record Busy(CareerId OwnerCareerId, ActiveAttempt Existing) : CrossSlotEntryResult;

    /// <summary>Invalid arguments: the target must appear exactly once in the career collection.</summary>
    public sealed record Invalid(string Reason) : CrossSlotEntryResult;
}

public static class AttemptGate
{
    /// <summary>
    /// SINGLE-CAREER / TEST-ONLY isolated entry gate. Checks only the given career's own active
    /// attempt; it does NOT enforce the app-global "one official attempt" invariant across slots.
    /// Retained for offline rules tests and the UI preview; production official entry must use
    /// <see cref="TryEnterAcrossCareers"/>, which is the app-global gate.
    /// </summary>
    public static AttemptEntryResult TryEnter(CareerState career, EventDefinition ev, ContentCatalog catalog)
    {
        int globalStars = catalog.GlobalStars(career.ClaimedGoals);
        var starred = catalog.StarredEvents(career.ClaimedGoals);
        var eligibility = EligibilityEvaluator.Evaluate(ev, career.Grade, globalStars, starred, career.Owned, career.OwnershipConfirmed);
        if (!eligibility.IsEligible)
            return new AttemptEntryResult.Locked(eligibility.Reasons);

        if (career.ActiveAttempt is { } existing)
            return new AttemptEntryResult.Busy(career, existing);

        var (next, attempt) = BuildEntered(career, ev);
        return new AttemptEntryResult.Entered(next, attempt);
    }

    /// <summary>
    /// APP-GLOBAL official entry gate (pure, cross-slot). Enforces at most one official active
    /// attempt across ALL careers: refuses when ANY career — the target or any other slot — holds an
    /// active attempt, returning the owning <see cref="CareerId"/> and attempt for diagnosis. The
    /// target must appear exactly once in <paramref name="allCareers"/>, so a caller cannot omit the
    /// target or silently ignore other slots. Uses the same <see cref="EligibilityEvaluator"/> as the
    /// UI projection (unknown ownership stays blocked as Unconfirmed). Pure local transition; never
    /// touches LMU or persistence.
    /// </summary>
    public static CrossSlotEntryResult TryEnterAcrossCareers(
        CareerState target,
        IReadOnlyCollection<CareerState> allCareers,
        EventDefinition ev,
        ContentCatalog catalog) => TryEnterAcrossCareers(target, allCareers, ev,
            catalog.GlobalStars(target.ClaimedGoals), catalog.StarredEvents(target.ClaimedGoals));

    internal static CrossSlotEntryResult TryEnterAcrossCareers(
        CareerState target,
        IReadOnlyCollection<CareerState> allCareers,
        EventDefinition ev,
        int globalStars,
        IReadOnlySet<EventId> starred)
    {
        if (allCareers is null)
            return new CrossSlotEntryResult.Invalid("The career collection is required; it cannot be omitted.");

        int matchCount = allCareers.Count(c => c.Id == target.Id);
        if (matchCount == 0)
            return new CrossSlotEntryResult.Invalid($"Target career '{target.Id.Value}' is not present in the career collection.");
        if (matchCount > 1)
            return new CrossSlotEntryResult.Invalid($"Target career '{target.Id.Value}' appears {matchCount} times; it must appear exactly once.");

        // App-global invariant: at most one official active attempt across every slot.
        foreach (var c in allCareers)
        {
            if (c.ActiveAttempt is { } existing)
                return new CrossSlotEntryResult.Busy(c.Id, existing);
        }

        var eligibility = EligibilityEvaluator.Evaluate(ev, target.Grade, globalStars, starred, target.Owned, target.OwnershipConfirmed);
        if (!eligibility.IsEligible)
            return new CrossSlotEntryResult.Locked(eligibility.Reasons);

        var (next, attempt) = BuildEntered(target, ev);
        return new CrossSlotEntryResult.Entered(next, attempt);
    }

    /// <summary>
    /// Shared transition: create the new attempt, reset the event's stage records, and mark the first
    /// stage entered. Assumes the caller has already validated eligibility and the app-global busy
    /// invariant; the event must have at least one stage.
    /// </summary>
    private static (CareerState Career, ActiveAttempt Attempt) BuildEntered(CareerState career, EventDefinition ev)
    {
        var attempt = new ActiveAttempt(AttemptId.New(), ev.Id, 0);

        // Reset this event's stage records for the new attempt; the first stage becomes current/entered.
        var stages = career.Stages;
        foreach (var s in ev.Stages)
            stages = stages.Remove(s.Id);
        stages = stages.SetItem(ev.Stages[0].Id, new StageRecord(ParticipationState.Entered, ResultState.None));

        var next = career with
        {
            ActiveAttempt = attempt,
            Participation = career.Participation.SetItem(ev.Id, ParticipationState.Entered),
            Stages = stages
        };
        return (next, attempt);
    }
}

public abstract record StageSettlementResult
{
    private StageSettlementResult() { }

    public sealed record Settled(CareerState Career) : StageSettlementResult;
    public sealed record InvalidResult(CareerState Career) : StageSettlementResult;
    public sealed record NoActiveAttempt(CareerState Career) : StageSettlementResult;
    public sealed record WrongEvent(CareerState Career, EventId AttemptEventId) : StageSettlementResult;
    public sealed record AlreadySettled(CareerState Career) : StageSettlementResult;
    public sealed record NotCurrentStage(CareerState Career, StageId CurrentStageId) : StageSettlementResult;
}

public static class StageSettlement
{
    /// <summary>
    /// Pure local transition marking one stage settled (Finished or Dnf). A settled stage is
    /// locked and cannot be replayed. Settlement here is a local state change for rules tests;
    /// it does NOT verify an LMU result or claim a verified settlement.
    /// </summary>
    public static StageSettlementResult Settle(CareerState career, EventDefinition ev, StageId stageId, ResultState result)
    {
        if (result is not (ResultState.Finished or ResultState.Dnf))
            return new StageSettlementResult.InvalidResult(career);

        var attempt = career.ActiveAttempt;
        if (attempt is null)
            return new StageSettlementResult.NoActiveAttempt(career);
        if (attempt.EventId != ev.Id)
            return new StageSettlementResult.WrongEvent(career, attempt.EventId);

        if (career.Stages.TryGetValue(stageId, out var existing) && existing.IsSettled)
            return new StageSettlementResult.AlreadySettled(career);

        if (attempt.NextStageIndex >= ev.Stages.Count)
            return new StageSettlementResult.NoActiveAttempt(career);

        var currentStage = ev.Stages[attempt.NextStageIndex];
        if (currentStage.Id != stageId)
            return new StageSettlementResult.NotCurrentStage(career, currentStage.Id);

        int nextIndex = attempt.NextStageIndex + 1;
        bool lastStage = nextIndex >= ev.Stages.Count;

        var stages = career.Stages.SetItem(stageId, new StageRecord(ParticipationState.Participated, result));
        var participation = career.Participation.SetItem(ev.Id, ParticipationState.Participated);

        CareerState next;
        if (lastStage)
        {
            var eventResult = ev.Type == EventType.Championship ? ResultState.EditionCompleted : result;
            next = career with
            {
                ActiveAttempt = null,
                Stages = stages,
                Participation = participation,
                Results = career.Results.SetItem(ev.Id, eventResult)
            };
        }
        else
        {
            next = career with
            {
                ActiveAttempt = attempt with { NextStageIndex = nextIndex },
                Stages = stages,
                Participation = participation
            };
        }

        return new StageSettlementResult.Settled(next);
    }
}

public static class AttemptFlow
{
    /// <summary>
    /// Pure local transition: abandon the current edition. Previously-claimed goals and settled
    /// stage history remain; only the in-progress attempt is cleared and the event marked abandoned.
    /// </summary>
    public static CareerState AbandonEdition(CareerState career, EventDefinition ev)
    {
        if (career.ActiveAttempt is { } attempt && attempt.EventId == ev.Id)
        {
            return career with
            {
                ActiveAttempt = null,
                Results = career.Results.SetItem(ev.Id, ResultState.EditionAbandoned)
            };
        }
        return career;
    }
}
