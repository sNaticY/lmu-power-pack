using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;
using Xunit;

namespace LMUPowerPack.Tests.Ui;

public sealed class CareerGoalDescriptionTests
{
    [Fact]
    public void Supported_goals_use_clear_predicate_descriptions()
    {
        var cases = new (GoalPredicate Predicate, string Description)[]
        {
            (GoalPredicate.Finished(), "完成比赛"),
            (GoalPredicate.ClassPositionAtMost(3), "GT3 前 3 名完赛"),
            (GoalPredicate.ClassGridPositionAtMost(5), "GT3 前 5 名发车"),
            (GoalPredicate.ChampionshipPointsAtLeast(36), "系列赛总积分至少 36 分"),
            (GoalPredicate.ClassFastestSector(2), "S2 赛段 GT3 最快"),
            (GoalPredicate.ClassAnyFastestSector(), "任一赛段 GT3 最快"),
            (GoalPredicate.OvertakesAtLeast(4), "至少 4 次同组别超车"),
            (GoalPredicate.ZeroIncidents(), "无任何事故记录完赛"),
            (GoalPredicate.ZeroReceivedPenalties(), "未收到处罚完赛"),
            (GoalPredicate.ZeroPitStops(), "不进站完赛"),
            (GoalPredicate.FinishFuelFractionBelow(.125), "燃油低于 12.5% 完赛"),
            (GoalPredicate.FinishVirtualEnergyFractionBelow(.1), "虚拟能量低于 10% 完赛"),
            (GoalPredicate.ContinuousFollowing(1.5, 30), "与同一 GT3 前车秒差不超过 1.5 秒持续 30 秒")
        };
        foreach (var (predicate, description) in cases)
            Assert.Equal(description, CareerGoalDescription.Describe(predicate, "legacy"));
        Assert.Equal("legacy", CareerGoalDescription.Describe(null, "legacy"));
        Assert.Equal("legacy", CareerGoalDescription.Describe(GoalPredicate.ContinuousFollowing(double.NaN, 2), "legacy"));
    }

    [Fact]
    public void Unchanged_goal_keeps_legacy_storage_new_or_changed_goal_has_one_star_and_description()
    {
        var old = new CareerContentGoal("old", "Historic authored name", 3, GoalPredicate.ClassPositionAtMost(3));
        Assert.Same(old, CareerGoalDescription.WithPredicate(old, old.Id, GoalPredicate.ClassPositionAtMost(3)));
        var changed = CareerGoalDescription.WithPredicate(old, old.Id, GoalPredicate.ClassPositionAtMost(2));
        Assert.Equal("old", changed.Id);
        Assert.Equal(1, changed.Stars);
        Assert.Equal("GT3 前 2 名完赛", changed.Title);
        Assert.Equal("Historic authored name", old.Title);
        Assert.Equal(3, old.Stars);
        var added = CareerGoalDescription.WithPredicate(null, "new", GoalPredicate.Finished());
        Assert.Equal(("new", "完成比赛", 1), (added.Id, added.Title, added.Stars));
    }
}
