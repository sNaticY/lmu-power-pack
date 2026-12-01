using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>Creates a complete draft in one change; saving still uses the normal content protections.</summary>
public static class CareerContentTypeConversion
{
    public static CareerContentNode ToSeries(CareerContentNode node)
    {
        if (node.Type != EventType.Single || node.Goals.Length is not (3 or 5))
            throw new InvalidOperationException("自动转换需要三个或五个单场目标；请使用高级 JSON 编辑其他目标。 ");

        const int count = 2;
        var token = Guid.NewGuid().ToString("N");
        var thresholds = (node.Goals.Length == 5 ? new[] { 6, 10, 14, 18, 25 } : new[] { 10, 18, 25 })
            .Select(points => points * count).ToArray();
        var overall = node.Goals.Select((goal, index) => CareerGoalDescription.WithPredicate(
            goal, goal.Id, GoalPredicate.ChampionshipPointsAtLeast(thresholds[index]))).ToArray();
        var predicates = new[] { GoalPredicate.Finished(), GoalPredicate.ClassPositionAtMost(3), GoalPredicate.ClassPositionAtMost(1) };
        var rounds = Enumerable.Range(1, count).Select(index => new CareerContentRound(
            $"{node.Id}-round-{index}-{token}", $"Round {index}", node.Venue,
            Enumerable.Range(0, 3).Select(goal => CareerGoalDescription.WithPredicate(null,
                $"{node.Id}-round-{index}-{token}-goal-{goal + 1}", predicates[goal])).ToArray(), node.Execution, node.Dispatch)).ToArray();
        return node with { Type = EventType.Championship, Goals = overall, Rounds = rounds };
    }
}
