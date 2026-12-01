using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

internal sealed record OfficialStarAward(StableGoalId GoalId, int Stars);

internal static class OfficialStarAwards
{
    // Older careers already contain the original reward in their archived attempt content.
    // Receipts are kept in commit order, so the first award for a goal supplies its value.
    internal static ImmutableArray<OfficialStarAward> Read(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.StarAwards is { } stored) return stored;
        if (snapshot.Verified is not { } verified) return [];

        var awards = new Dictionary<StableGoalId, OfficialStarAward>();
        foreach (var receipt in verified.Receipts.Where(r => !r.GoalsMet.IsEmpty))
        {
            if (FindBinding(snapshot, receipt) is not { } binding) continue;
            foreach (var goal in Goals(binding.Content).Where(g => receipt.GoalsMet.Contains(g.Id)))
                awards.TryAdd(goal.Id, new(goal.Id, goal.Stars));
        }
        return [.. awards.Values];
    }

    internal static ImmutableArray<OfficialStarAward> Append(OfficialCareerSnapshot snapshot,
        FrozenOfficialEvent content, ImmutableArray<StableGoalId> met)
    {
        var awards = Read(snapshot);
        var known = snapshot.Career.ClaimedGoals.Union(awards.Select(a => a.GoalId));
        return awards.AddRange(Goals(content).Where(g => met.Contains(g.Id) && !known.Contains(g.Id))
            .Select(g => new OfficialStarAward(g.Id, g.Stars)));
    }

    internal static OfficialAttemptBinding? FindBinding(OfficialCareerSnapshot snapshot,
        OfficialVerifiedSettlementReceipt receipt)
    {
        if (snapshot.ActiveBinding is { } active
            && active.AttemptId == receipt.AttemptId && active.StageId == receipt.StageId)
            return active;

        return snapshot.Verified?.CompletedAttempts.FirstOrDefault(a =>
                a.AttemptId == receipt.AttemptId && a.StageId == receipt.StageId)?.OriginalBinding
            ?? snapshot.Verified?.ClosedAttempts?.FirstOrDefault(a =>
                a.AttemptId == receipt.AttemptId && a.StageId == receipt.StageId)?.OriginalBinding;
    }

    private static IEnumerable<GoalDefinition> Goals(FrozenOfficialEvent content) =>
        content.Stages.SelectMany(stage => stage.Goals).Concat(content.OverallGoals);
}
