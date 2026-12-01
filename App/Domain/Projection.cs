using System;
using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Domain;

/// <summary>
/// Projected map node: the derived, read-only view the UI renders. Eligibility here comes from
/// the same <see cref="EligibilityEvaluator"/> as the attempt gate. Participation and result are
/// explicit facts copied from the career — never inferred from eligibility.
/// </summary>
public sealed record MapNode(
    EventDefinition Event,
    bool IsEnterable,
    IReadOnlyList<LockReason> LockReasons,
    ParticipationState Participation,
    ResultState Result,
    int ClaimedGoalCount,
    int TotalGoalCount);

/// <summary>
/// Projected stage view for the championship detail expansion: one map node, stages in detail.
/// </summary>
public sealed record StageNode(
    StageDefinition Stage,
    ParticipationState Participation,
    ResultState Result,
    bool IsCurrent,
    bool IsSettled,
    int ClaimedGoalCount,
    int TotalGoalCount);

public static class MapProjection
{
    public static IReadOnlyList<MapNode> Project(ContentCatalog catalog, CareerState career)
    {
        int globalStars = catalog.GlobalStars(career.ClaimedGoals);
        var starred = catalog.StarredEvents(career.ClaimedGoals);

        return catalog.Events
            .OrderBy(e => e.Id.Value, StringComparer.Ordinal)
            .Select(ev =>
            {
                var eligibility = EligibilityEvaluator.Evaluate(ev, career.Grade, globalStars, starred, career.Owned, career.OwnershipConfirmed);
                int total = catalog.Goals(ev).Count;
                int claimed = catalog.Goals(ev).Count(career.ClaimedGoals.Contains);
                var participation = career.Participation.GetValueOrDefault(ev.Id);
                var result = career.Results.GetValueOrDefault(ev.Id);
                return new MapNode(ev, eligibility.IsEligible, eligibility.Reasons, participation, result, claimed, total);
            })
            .ToList();
    }

    public static IReadOnlyList<StageNode> ProjectStages(ContentCatalog catalog, CareerState career, EventDefinition ev)
    {
        var attempt = career.ActiveAttempt;
        int currentIndex = attempt is not null && attempt.EventId == ev.Id ? attempt.NextStageIndex : -1;

        return ev.Stages.Select((stage, i) =>
        {
            var record = career.Stages.TryGetValue(stage.Id, out var r) ? r : null;
            int total = stage.Goals.Count;
            int claimed = stage.Goals.Count(g => career.ClaimedGoals.Contains(g.Id));
            return new StageNode(
                stage,
                record?.Participation ?? ParticipationState.NotEntered,
                record?.Result ?? ResultState.None,
                i == currentIndex,
                record?.IsSettled ?? false,
                claimed,
                total);
        }).ToList();
    }
}
