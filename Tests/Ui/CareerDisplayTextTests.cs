using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Ui;
using Xunit;

namespace LMUPowerPack.Tests.Ui;

public sealed class CareerDisplayTextTests
{
    [Fact]
    public void Generated_goal_titles_are_translated_for_display_only()
    {
        var cases = new (GoalPredicate Predicate, string English)[]
        {
            (GoalPredicate.Finished(), "Finish the race"),
            (GoalPredicate.ClassPositionAtMost(3), "Finish in the GT3 top 3"),
            (GoalPredicate.ClassGridPositionAtMost(5), "Start in the GT3 top 5"),
            (GoalPredicate.ChampionshipPointsAtLeast(36), "Score at least 36 series points"),
            (GoalPredicate.ClassFastestSector(2), "Fastest GT3 sector S2"),
            (GoalPredicate.ClassAnyFastestSector(), "Fastest GT3 time in any sector"),
            (GoalPredicate.OvertakesAtLeast(4), "At least 4 same-class overtakes"),
            (GoalPredicate.ZeroIncidents(), "Finish without incidents"),
            (GoalPredicate.ZeroReceivedPenalties(), "Finish without receiving penalties"),
            (GoalPredicate.ZeroPitStops(), "Finish without pit stops"),
            (GoalPredicate.FinishFuelFractionBelow(.125), "Finish with less than 12.5% fuel"),
            (GoalPredicate.FinishVirtualEnergyFractionBelow(.1), "Finish with less than 10% virtual energy"),
            (GoalPredicate.ContinuousFollowing(1.5, 30), "Follow the same GT3 within 1.5 seconds for 30 seconds")
        };
        foreach (var (predicate, english) in cases)
        {
            var stored = CareerGoalDescription.Describe(predicate, "legacy");
            Assert.Equal(english, CareerDisplayText.GoalTitle(stored, UiLanguage.English));
            Assert.Equal(stored, CareerDisplayText.GoalTitle(stored, UiLanguage.Chinese));
            Assert.Equal(english, CareerDisplayText.GoalDescription(predicate, "legacy", UiLanguage.English));
            Assert.Equal(stored, CareerDisplayText.GoalDescription(predicate, "legacy", UiLanguage.Chinese));
        }
    }

    [Fact]
    public void Custom_and_non_canonical_titles_are_kept_in_both_languages()
    {
        const string custom = "Historic authored name";
        Assert.Equal(custom, CareerDisplayText.GoalTitle(custom, UiLanguage.English));
        Assert.Equal(custom, CareerDisplayText.GoalTitle(custom, UiLanguage.Chinese));

        // Similar text with authored precision was not produced by CareerGoalDescription.
        const string similar = "燃油低于 12.500% 完赛";
        Assert.Equal(similar, CareerDisplayText.GoalTitle(similar, UiLanguage.English));
        Assert.Equal(similar, CareerDisplayText.GoalTitle(similar, UiLanguage.Chinese));

        Assert.Equal("Finish the race", CareerDisplayText.GoalTitle("Finish the race", UiLanguage.English));
        Assert.Equal("完成比赛", CareerDisplayText.GoalTitle("Finish the race", UiLanguage.Chinese));
        Assert.Equal("Historic authored name", CareerDisplayText.GoalDescription(null, "Historic authored name", UiLanguage.English));
    }

    [Fact]
    public void Exact_production_event_goal_titles_are_translated_in_chinese()
    {
        // These are the authored titles in App/Settlement/Content/EventContent.cs.
        Assert.Equal("完成 GT3 比赛", CareerDisplayText.GoalTitle("Finish the GT3 race", UiLanguage.Chinese));
        Assert.Equal("GT3 组别前三", CareerDisplayText.GoalTitle("GT3 class podium", UiLanguage.Chinese));
        Assert.Equal("GT3 组别冠军", CareerDisplayText.GoalTitle("GT3 class win", UiLanguage.Chinese));

        Assert.Equal("Finish the GT3 race", CareerDisplayText.GoalTitle("Finish the GT3 race", UiLanguage.English));
        Assert.Equal("GT3 class podium", CareerDisplayText.GoalTitle("GT3 class podium", UiLanguage.English));
        Assert.Equal("GT3 class win", CareerDisplayText.GoalTitle("GT3 class win", UiLanguage.English));
    }

    [Fact]
    public void Switching_language_repeatedly_does_not_change_the_goal_objects()
    {
        var custom = new CareerContentGoal("custom", "Historic authored name", 3, GoalPredicate.Finished());
        var generated = new CareerContentGoal("generated", CareerGoalDescription.Describe(GoalPredicate.ClassPositionAtMost(3)), 1, GoalPredicate.ClassPositionAtMost(3));
        var before = (custom.Title, generated.Title);

        foreach (var language in new[] { UiLanguage.English, UiLanguage.Chinese, UiLanguage.English, UiLanguage.Chinese })
        {
            Assert.Equal("Historic authored name", CareerDisplayText.GoalTitle(custom.Title, language));
            _ = CareerDisplayText.GoalTitle(generated.Title, language);
        }

        Assert.Equal(before, (custom.Title, generated.Title));
        var english = CareerDisplayText.GoalTitle(generated.Title, UiLanguage.English);
        Assert.Equal(generated.Title, CareerDisplayText.GoalTitle(english, UiLanguage.Chinese));
    }

    [Fact]
    public void Result_status_and_star_explanations_share_display_mapping()
    {
        Assert.Equal("已完成", CareerDisplayText.ResultStatusLabel("Completed", UiLanguage.Chinese));
        Assert.Equal("Completed", CareerDisplayText.ResultStatusLabel("Completed", UiLanguage.English));
        Assert.Equal("custom status", CareerDisplayText.ResultStatusLabel("custom status", UiLanguage.Chinese));

        var awarded = Row(SessionKind.Race, "Completed", settled: true,
            [new ResultStarView("Win", 1, Achieved: true, Awarded: true, Status: ResultGoalStatus.Met)]);
        Assert.Equal("1 new star(s) claimed this weekend. Each target can be claimed once.",
            CareerDisplayText.StarsExplanation(awarded, UiLanguage.English));
        Assert.Equal("本赛事周末新获得 1 星。每个目标只能领取一次。",
            CareerDisplayText.StarsExplanation(awarded, UiLanguage.Chinese));

        var unknown = Row(SessionKind.Race, "Completed", settled: true,
            [new ResultStarView("Finish", 1, Achieved: false, Awarded: false, Status: ResultGoalStatus.Unknown)]);
        Assert.Equal("现有证据不足以确定部分目标。", CareerDisplayText.StarsExplanation(unknown, UiLanguage.Chinese));

        var practice = Row(SessionKind.Practice, "Practice recorded", settled: false, []);
        Assert.Equal("", CareerDisplayText.StarsExplanation(practice, UiLanguage.Chinese));
    }

    private static SessionResultRow Row(SessionKind kind, string status, bool settled,
        ImmutableArray<ResultStarView> goals) =>
        new("row", "Monza", kind, DateTime.UtcNow, status, 1, settled, false, "0.00", goals);
}
