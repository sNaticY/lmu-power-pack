using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class GoalClaimingTests
{
    private static CareerState Fresh(string id = "c1") =>
        CareerState.Create(new CareerId(id), LicenseGrade.A, SyntheticFixture.FreeOwnership);

    [Fact]
    public void Claim_new_goal()
    {
        var result = GoalClaiming.Claim(Fresh(), SyntheticFixture.RookieWin);
        Assert.True(result.WasClaimed);
        Assert.Contains(SyntheticFixture.RookieWin, result.Career.ClaimedGoals);
    }

    [Fact]
    public void Claim_same_goal_dedupes()
    {
        var first = GoalClaiming.Claim(Fresh(), SyntheticFixture.RookieWin);
        var second = GoalClaiming.Claim(first.Career, SyntheticFixture.RookieWin);
        Assert.False(second.WasClaimed);
        Assert.Single(second.Career.ClaimedGoals);
        Assert.Equal(1, SyntheticFixture.BuildCatalog().GlobalStars(second.Career.ClaimedGoals));
    }

    [Fact]
    public void Dedupe_across_retries()
    {
        var career = Fresh();
        var catalog = SyntheticFixture.BuildCatalog();
        var rookie = catalog.TryGet(SyntheticFixture.Rookie)!;

        var claim = GoalClaiming.Claim(career, SyntheticFixture.RookieWin);
        var entry = AttemptGate.TryEnter(claim.Career, rookie, catalog);
        var entered = Assert.IsType<AttemptEntryResult.Entered>(entry);

        var again = GoalClaiming.Claim(entered.Career, SyntheticFixture.RookieWin);
        Assert.False(again.WasClaimed);
        Assert.Equal(1, catalog.GlobalStars(again.Career.ClaimedGoals));
    }

    [Fact]
    public void Dedupe_across_championship_editions()
    {
        var career = Fresh();
        var catalog = SyntheticFixture.BuildCatalog();
        var champ = catalog.TryGet(SyntheticFixture.Championship)!;

        // First edition.
        career = GoalClaiming.Claim(career, SyntheticFixture.RookieWin).Career;
        career = GoalClaiming.Claim(career, SyntheticFixture.MidWin).Career;
        career = GoalClaiming.Claim(career, SyntheticFixture.AdvancedPodium).Career;
        career = Assert.IsType<AttemptEntryResult.Entered>(
            AttemptGate.TryEnter(career, champ, catalog)).Career;

        foreach (var stageId in new[] { "championship-s1", "championship-s2", "championship-s3" })
            career = Assert.IsType<StageSettlementResult.Settled>(
                StageSettlement.Settle(career, champ, new StageId(stageId), ResultState.Finished)).Career;

        var overall = GoalClaiming.Claim(career, SyntheticFixture.ChampOverall);
        Assert.True(overall.WasClaimed);
        career = overall.Career;

        // Second edition: same overall goal must not re-claim.
        career = Assert.IsType<AttemptEntryResult.Entered>(
            AttemptGate.TryEnter(career, champ, catalog)).Career;
        var again = GoalClaiming.Claim(career, SyntheticFixture.ChampOverall);
        Assert.False(again.WasClaimed);
    }

    [Fact]
    public void Cross_slot_claims_are_isolated()
    {
        var c1 = Fresh("slot-1");
        var c2 = Fresh("slot-2");

        var r1 = GoalClaiming.Claim(c1, SyntheticFixture.RookieWin);
        Assert.True(r1.WasClaimed);
        Assert.Contains(SyntheticFixture.RookieWin, r1.Career.ClaimedGoals);
        Assert.Empty(c2.ClaimedGoals);

        var r2 = GoalClaiming.Claim(c2, SyntheticFixture.RookieWin);
        Assert.True(r2.WasClaimed);
        Assert.Contains(SyntheticFixture.RookieWin, r2.Career.ClaimedGoals);

        Assert.NotEqual(r1.Career.Id, r2.Career.Id);
        Assert.Equal(new ClaimedGoalKey(c1.Id, SyntheticFixture.RookieWin), r1.Career.ClaimedKeys.Single());
        Assert.Equal(new ClaimedGoalKey(c2.Id, SyntheticFixture.RookieWin), r2.Career.ClaimedKeys.Single());
    }
}
