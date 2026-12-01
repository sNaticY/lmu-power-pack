using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Career;

internal sealed class OfficialCareerProgress(OfficialCareerSnapshot snapshot, ContentCatalog catalog)
{
    private readonly ILookup<(EventId, StableGoalId), OfficialVerifiedGoalOutcome> metGoals =
        (snapshot.Verified?.Receipts ?? []).SelectMany(r => r.Goals
            .Where(g => g.Status == "Met").Select(g => (r.EventId, Goal: g)))
            .ToLookup(g => (g.EventId, g.Goal.GoalId), g => g.Goal);

    public int EarnedStars { get; } = snapshot.SyntheticFixture
        ? catalog.GlobalStars(snapshot.Career.ClaimedGoals)
        : OfficialStarAwards.Read(snapshot).Sum(award => award.Stars);

    public bool IsComplete(EventId eventId, GoalDefinition goal)
    {
        if (snapshot.SyntheticFixture) return snapshot.Career.ClaimedGoals.Contains(goal.Id);
        return metGoals[(eventId, goal.Id)].Any(previous => previous.Predicate == goal.Predicate
            || (goal.Predicate is { Kind: GoalPredicateKind.ClassPositionAtMost, ClassPosition: { } limit } current
                && previous.Predicate.Kind == current.Kind && previous.Predicate.Version == current.Version
                && previous.Predicate.ClassScope == current.ClassScope && previous.ClassPosition <= limit));
    }

    public IReadOnlySet<EventId> CompletedEvents() => catalog.Events
        .Where(ev => ev.AllGoals.Any(goal => IsComplete(ev.Id, goal))).Select(ev => ev.Id).ToHashSet();
}
