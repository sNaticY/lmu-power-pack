using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class ChampionshipTests
{
    private static readonly StageId S1 = new("championship-s1");
    private static readonly StageId S2 = new("championship-s2");
    private static readonly StageId S3 = new("championship-s3");

    private static (CareerState Career, EventDefinition Champ) EnterChampionship()
    {
        var career = CareerState.Create(new CareerId("c1"), LicenseGrade.A, SyntheticFixture.FreeOwnership);
        var catalog = SyntheticFixture.BuildCatalog();
        var champ = catalog.TryGet(SyntheticFixture.Championship)!;

        career = GoalClaiming.Claim(career, SyntheticFixture.RookieWin).Career;
        career = GoalClaiming.Claim(career, SyntheticFixture.MidWin).Career;
        career = GoalClaiming.Claim(career, SyntheticFixture.AdvancedPodium).Career;

        var entry = AttemptGate.TryEnter(career, champ, catalog);
        return (Assert.IsType<AttemptEntryResult.Entered>(entry).Career, champ);
    }

    [Fact]
    public void Enter_marks_entered_and_first_stage_current()
    {
        var (career, _) = EnterChampionship();
        Assert.NotNull(career.ActiveAttempt);
        Assert.Equal(0, career.ActiveAttempt!.NextStageIndex);
        Assert.Equal(ParticipationState.Entered, career.Participation[SyntheticFixture.Championship]);
        Assert.Equal(ParticipationState.Entered, career.Stages[S1].Participation);
    }

    [Fact]
    public void Settle_first_stage_advances_to_second()
    {
        var (career, champ) = EnterChampionship();
        var result = StageSettlement.Settle(career, champ, S1, ResultState.Finished);
        var settled = Assert.IsType<StageSettlementResult.Settled>(result);
        Assert.Equal(1, settled.Career.ActiveAttempt!.NextStageIndex);
        Assert.True(settled.Career.Stages[S1].IsSettled);
        Assert.Equal(ResultState.Finished, settled.Career.Stages[S1].Result);
    }

    [Fact]
    public void Settled_stage_cannot_be_replayed()
    {
        var (career, champ) = EnterChampionship();
        var s1 = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S1, ResultState.Finished)).Career;
        var replay = StageSettlement.Settle(s1, champ, S1, ResultState.Finished);
        Assert.IsType<StageSettlementResult.AlreadySettled>(replay);
    }

    [Fact]
    public void Settling_out_of_order_stage_is_refused()
    {
        var (career, champ) = EnterChampionship();
        var result = StageSettlement.Settle(career, champ, S2, ResultState.Finished);
        var refused = Assert.IsType<StageSettlementResult.NotCurrentStage>(result);
        Assert.Equal(S1, refused.CurrentStageId);
    }

    [Fact]
    public void Dnf_settles_and_locks_stage()
    {
        var (career, champ) = EnterChampionship();
        var result = StageSettlement.Settle(career, champ, S1, ResultState.Dnf);
        var settled = Assert.IsType<StageSettlementResult.Settled>(result);
        Assert.Equal(ResultState.Dnf, settled.Career.Stages[S1].Result);
        Assert.True(settled.Career.Stages[S1].IsSettled);
    }

    [Fact]
    public void Settling_all_stages_completes_edition()
    {
        var (career, champ) = EnterChampionship();
        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S1, ResultState.Finished)).Career;
        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S2, ResultState.Finished)).Career;
        var last = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S3, ResultState.Finished)).Career;

        Assert.Null(last.ActiveAttempt);
        Assert.Equal(ResultState.EditionCompleted, last.Results[SyntheticFixture.Championship]);
    }

    [Fact]
    public void Settle_after_edition_complete_refused()
    {
        var (career, champ) = EnterChampionship();
        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S1, ResultState.Finished)).Career;
        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S2, ResultState.Finished)).Career;
        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S3, ResultState.Finished)).Career;

        var result = StageSettlement.Settle(career, champ, S1, ResultState.Finished);
        Assert.IsType<StageSettlementResult.NoActiveAttempt>(result);
    }

    [Fact]
    public void Single_event_settle_completes_attempt()
    {
        var career = CareerState.Create(new CareerId("c1"), LicenseGrade.A, SyntheticFixture.FreeOwnership);
        var catalog = SyntheticFixture.BuildCatalog();
        var rookie = catalog.TryGet(SyntheticFixture.Rookie)!;
        var entry = Assert.IsType<AttemptEntryResult.Entered>(
            AttemptGate.TryEnter(career, rookie, catalog)).Career;

        var singleStage = new StageId("rookie-s1");
        var settled = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(entry, rookie, singleStage, ResultState.Finished)).Career;

        Assert.Null(settled.ActiveAttempt);
        Assert.Equal(ResultState.Finished, settled.Results[SyntheticFixture.Rookie]);
        Assert.Equal(ParticipationState.Participated, settled.Participation[SyntheticFixture.Rookie]);
    }

    [Fact]
    public void Only_one_active_attempt_at_a_time()
    {
        var (career, _) = EnterChampionship();
        var catalog = SyntheticFixture.BuildCatalog();
        var rookie = catalog.TryGet(SyntheticFixture.Rookie)!;
        var second = AttemptGate.TryEnter(career, rookie, catalog);
        Assert.IsType<AttemptEntryResult.Busy>(second);
    }

    [Fact]
    public void Abandon_edition_clears_attempt_and_keeps_claims()
    {
        var (career, champ) = EnterChampionship();
        var starsBefore = SyntheticFixture.BuildCatalog().GlobalStars(career.ClaimedGoals);

        var abandoned = AttemptFlow.AbandonEdition(career, champ);
        Assert.Null(abandoned.ActiveAttempt);
        Assert.Equal(ResultState.EditionAbandoned, abandoned.Results[SyntheticFixture.Championship]);
        Assert.Equal(starsBefore, SyntheticFixture.BuildCatalog().GlobalStars(abandoned.ClaimedGoals));
    }

    [Fact]
    public void Stage_projection_shows_current_and_settled()
    {
        var (career, champ) = EnterChampionship();
        var stages = MapProjection.ProjectStages(SyntheticFixture.BuildCatalog(), career, champ);
        Assert.Equal(3, stages.Count);
        Assert.True(stages[0].IsCurrent);
        Assert.Equal(ParticipationState.Entered, stages[0].Participation);
        Assert.False(stages[0].IsSettled);

        career = Assert.IsType<StageSettlementResult.Settled>(
            StageSettlement.Settle(career, champ, S1, ResultState.Finished)).Career;
        stages = MapProjection.ProjectStages(SyntheticFixture.BuildCatalog(), career, champ);
        Assert.True(stages[0].IsSettled);
        Assert.False(stages[0].IsCurrent);
        Assert.True(stages[1].IsCurrent);
    }
}
