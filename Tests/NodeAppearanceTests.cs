using LMUPowerPack.App.Ui;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Tests;

public class NodeAppearanceTests
{
    private static MapNode Node(params LockReason[] reasons) => new(
        SyntheticFixture.BuildCatalog().Events.First(), reasons.Length == 0, reasons,
        ParticipationState.NotEntered, ResultState.None, 0, 1);

    [Fact]
    public void Available_requires_actual_eligibility()
    {
        Assert.Equal("is-available", NodeAppearance.For(Node()).CssClass);
        Assert.Equal("is-unconfirmed", NodeAppearance.For(Node(LockReason.Unconfirmed)).CssClass);
        Assert.Equal("is-unconfirmed", NodeAppearance.For(Node() with { IsEnterable = false }).CssClass);
    }

    [Theory]
    [InlineData(LockReason.Grade)]
    [InlineData(LockReason.Stars)]
    [InlineData(LockReason.Prerequisite)]
    [InlineData(LockReason.Car)]
    [InlineData(LockReason.Track)]
    [InlineData(LockReason.Season)]
    [InlineData(LockReason.ContentLicense)]
    public void Unmet_conditions_remain_visible_when_ownership_is_unknown(LockReason reason)
    {
        Assert.Equal("is-rules-locked", NodeAppearance.For(Node(reason, LockReason.Unconfirmed)).CssClass);
    }

    [Fact]
    public void Missing_dlc_takes_priority_over_other_unmet_conditions()
    {
        var appearance = NodeAppearance.For(Node(LockReason.Grade, LockReason.Dlc));
        Assert.Equal("is-dlc-missing", appearance.CssClass);
        Assert.Equal("DLC MISSING", appearance.Label);
    }

    [Theory]
    [InlineData(ResultState.Finished, "is-completed")]
    [InlineData(ResultState.EditionCompleted, "is-completed")]
    [InlineData(ResultState.Dnf, "is-ended")]
    [InlineData(ResultState.EditionAbandoned, "is-ended")]
    public void Recorded_outcomes_take_priority_without_calling_dnf_completed(ResultState result, string expected)
    {
        Assert.Equal(expected, NodeAppearance.For(Node(LockReason.Dlc) with { Result = result }).CssClass);
    }

    [Theory]
    [InlineData(ResultState.None)]
    [InlineData(ResultState.PendingVerification)]
    [InlineData(ResultState.PendingAdjudication)]
    public void Claims_and_participation_do_not_imply_completion(ResultState result)
    {
        var node = Node() with { Result = result, Participation = ParticipationState.Participated, ClaimedGoalCount = 1 };
        Assert.Equal("is-available", NodeAppearance.For(node).CssClass);
    }

    [Fact]
    public void Neutral_sample_never_claims_a_real_career_state()
    {
        Assert.Equal("is-sample", NodeAppearance.For(Node(LockReason.Dlc) with { Result = ResultState.Finished }, sample: true).CssClass);
    }
}
