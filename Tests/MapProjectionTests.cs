using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class MapProjectionTests
{
    private static CareerState ClaimedRookieStarCareer()
    {
        var career = CareerState.Create(new CareerId("c1"), LicenseGrade.A, SyntheticFixture.FreeOwnership);
        return GoalClaiming.Claim(career, SyntheticFixture.RookieWin).Career;
    }

    [Fact]
    public void Projection_and_gate_use_the_same_evaluator()
    {
        var career = ClaimedRookieStarCareer();
        var catalog = SyntheticFixture.BuildCatalog();
        var nodes = MapProjection.Project(catalog, career);

        foreach (var node in nodes)
        {
            var gate = AttemptGate.TryEnter(career, node.Event, catalog);
            switch (gate)
            {
                case AttemptEntryResult.Entered:
                    Assert.True(node.IsEnterable);
                    Assert.Empty(node.LockReasons);
                    break;
                case AttemptEntryResult.Locked locked:
                    Assert.False(node.IsEnterable);
                    Assert.True(locked.Reasons.SequenceEqual(node.LockReasons));
                    break;
                case AttemptEntryResult.Busy:
                    Assert.Fail("Unexpected busy result when no attempt is active.");
                    break;
            }
        }
    }

    [Fact]
    public void Participation_and_result_are_explicit_not_inferred()
    {
        var career = ClaimedRookieStarCareer();
        var catalog = SyntheticFixture.BuildCatalog();
        var node = MapProjection.Project(catalog, career)
            .Single(n => n.Event.Id == SyntheticFixture.Rookie);

        // Eligible (R grade, 0 stars, no prereq, free content) but never entered.
        Assert.True(node.IsEnterable);
        Assert.Equal(ParticipationState.NotEntered, node.Participation);
        Assert.Equal(ResultState.None, node.Result);

        // Enter it: participation becomes Entered, result still None.
        var entered = Assert.IsType<AttemptEntryResult.Entered>(
            AttemptGate.TryEnter(career, node.Event, catalog)).Career;
        var enteredNode = MapProjection.Project(catalog, entered)
            .Single(n => n.Event.Id == SyntheticFixture.Rookie);
        Assert.Equal(ParticipationState.Entered, enteredNode.Participation);
        Assert.Equal(ResultState.None, enteredNode.Result);
    }

    [Fact]
    public void Node_reports_goal_progress()
    {
        var career = ClaimedRookieStarCareer();
        var catalog = SyntheticFixture.BuildCatalog();
        var node = MapProjection.Project(catalog, career)
            .Single(n => n.Event.Id == SyntheticFixture.Rookie);
        Assert.Equal(1, node.TotalGoalCount);
        Assert.Equal(1, node.ClaimedGoalCount);
    }
}
