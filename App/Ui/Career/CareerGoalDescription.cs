using System.Globalization;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>One presentation and authoring vocabulary for executable star targets.</summary>
public static class CareerGoalDescription
{
    public static string Describe(GoalPredicate? predicate, string fallback = "")
    {
        if (predicate?.IsSupported != true) return fallback;
        return predicate.Kind switch
        {
            GoalPredicateKind.Finished => "完成比赛",
            GoalPredicateKind.PitStopsAtLeast => $"至少进站 {predicate.MinimumCount} 次并完赛",
            GoalPredicateKind.RefuellingStopsAtLeast => $"至少完成 {predicate.MinimumCount} 次进站加油并完赛",
            GoalPredicateKind.TyreChangesAtLeast => $"至少完成 {predicate.MinimumCount} 次整套换胎并完赛",
            GoalPredicateKind.WetTyreChangesAtLeast => $"正赛中至少 {predicate.MinimumCount} 次换上整套雨胎并完赛",
            GoalPredicateKind.DryTyreChangesAtLeast => $"正赛中至少 {predicate.MinimumCount} 次换上整套干胎并完赛",
            GoalPredicateKind.StartedOnWetTyres => "使用整套雨胎开始正赛并完赛",
            GoalPredicateKind.ClassPositionAtMost => $"GT3 前 {predicate.ClassPosition} 名完赛",
            GoalPredicateKind.ClassGridPositionAtMost => $"GT3 前 {predicate.ClassPosition} 名发车",
            GoalPredicateKind.ChampionshipPointsAtLeast => $"系列赛总积分至少 {predicate.MinimumPoints} 分",
            GoalPredicateKind.ClassFastestSector => $"S{predicate.Sector} 赛段 GT3 最快",
            GoalPredicateKind.ClassAnyFastestSector => "任一赛段 GT3 最快",
            GoalPredicateKind.OvertakesAtLeast => $"至少 {predicate.MinimumOvertakes} 次同组别超车",
            GoalPredicateKind.ZeroIncidents => "无任何事故记录完赛",
            GoalPredicateKind.ZeroReceivedPenalties => "未收到处罚完赛",
            GoalPredicateKind.ZeroPitStops => "不进站完赛",
            GoalPredicateKind.FinishFuelFractionBelow => $"燃油低于 {Number(predicate.MaximumRemainingFraction!.Value * 100)}% 完赛",
            GoalPredicateKind.FinishVirtualEnergyFractionBelow => $"虚拟能量低于 {Number(predicate.MaximumRemainingFraction!.Value * 100)}% 完赛",
            GoalPredicateKind.ContinuousFollowing => $"与同一 GT3 前车秒差不超过 {Number(predicate.MaximumGapSeconds!.Value)} 秒持续 {Number(predicate.MinimumDurationSeconds!.Value)} 秒",
            _ => fallback
        };
    }

    // Preserve all authored fields for an unchanged legacy target, including multi-star awards.
    public static CareerContentGoal WithPredicate(CareerContentGoal? original, string id, GoalPredicate predicate)
    {
        if (!predicate.IsSupported) throw new ArgumentException("Unsupported goal predicate.", nameof(predicate));
        return original is not null && original.Predicate == predicate
            ? original : new CareerContentGoal(id, Describe(predicate), 1, predicate);
    }

    private static string Number(double value) => value.ToString("G15", CultureInfo.InvariantCulture);
}
