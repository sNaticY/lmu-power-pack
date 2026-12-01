using System.Globalization;
using LMUPowerPack.Domain;
using LMUPowerPack.Ui;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>
/// Display-only text for career goals. Translations are derived from the predicate or from the
/// stored title text itself; no career data is written or mutated and authored custom titles are
/// never replaced by a generated description.
/// </summary>
public static class CareerDisplayText
{
    /// <summary>Describes a supported predicate in the selected language; unsupported goals keep their stored title.</summary>
    public static string GoalDescription(GoalPredicate? predicate, string fallback, UiLanguage language)
    {
        if (predicate?.IsSupported != true) return fallback;
        return language == UiLanguage.Chinese ? CareerGoalDescription.Describe(predicate, fallback) : EnglishGoalDescription(predicate, fallback);
    }

    /// <summary>
    /// Translates a historical goal title for display. Only text that is provably a generated
    /// <see cref="CareerGoalDescription"/> description (exact templates with canonical numbers) or
    /// an exact built-in title is translated; any other stored title is returned unchanged.
    /// </summary>
    public static string GoalTitle(string? title, UiLanguage language)
    {
        if (string.IsNullOrEmpty(title)) return title ?? "";
        return language == UiLanguage.Chinese
            ? TryEnglishBuiltIn(title, out var chinese) ? chinese : title
            : TryChineseGenerated(title, out var english) ? english : title;
    }

    /// <summary>Display-only label for a stored session or safety status; unknown values pass through.</summary>
    public static string ResultStatusLabel(string value, UiLanguage language) => value switch
    {
        "Completed" => Localized(language, "Completed", "已完成"),
        "DNF" => Localized(language, "DNF", "未完成"),
        "DNF reported" => Localized(language, "DNF reported", "报告为 DNF"),
        "Save detected" => Localized(language, "Save detected", "已检测到存档"),
        "Closed · not settled" => Localized(language, "Closed · not settled", "已关闭 · 未结算"),
        "Not settled" => Localized(language, "Not settled", "未结算"),
        "Result recorded" => Localized(language, "Result recorded", "成绩已记录"),
        "Stopped" => Localized(language, "Stopped", "已停止"),
        "Awaiting result" => Localized(language, "Awaiting result", "等待成绩"),
        "Awaiting settlement" => Localized(language, "Awaiting settlement", "等待结算"),
        "Practice recorded" => Localized(language, "Practice recorded", "练习已记录"),
        _ => value
    };

    public static string SaveClock(TimeSpan remaining) => remaining.TotalHours >= 1
        ? FormattableString.Invariant($"{(long)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}")
        : remaining.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Display-only translation of a settled race row's star explanation. English returns the
    /// projection's stored explanation verbatim; the Chinese category is derived from
    /// <see cref="SessionResultRow.AwardedStars"/> and <see cref="ResultGoalStatus"/>, never by
    /// matching the English text.
    /// </summary>
    public static string StarsExplanation(SessionResultRow row, UiLanguage language)
    {
        if (!row.Settled || row.Kind != SessionKind.Race) return row.StarsExplanation;
        if (language != UiLanguage.Chinese) return row.StarsExplanation;
        if (row.AwardedStars > 0)
            return $"本赛事周末新获得 {row.AwardedStars} 星。每个目标只能领取一次。";
        if (row.Goals.IsDefaultOrEmpty)
            return row.GoalsAvailable
                ? "没有新星数：本赛事周末未达成星级目标。"
                : "此成绩的星级目标详情不可用。";
        if (row.Goals.Any(goal => goal.Achieved)
            && row.Goals.Any(goal => goal.Status is ResultGoalStatus.Unknown or ResultGoalStatus.Unavailable))
            return "已达成目标此前已领取；部分其他结果无法确定。";
        if (row.Goals.Any(goal => goal.Status == ResultGoalStatus.Unknown))
            return "现有证据不足以确定部分目标。";
        if (row.Goals.Any(goal => goal.Status == ResultGoalStatus.Unavailable))
            return "此成绩的部分目标结果不可用。";
        if (row.Goals.Any(goal => goal.Achieved))
            return "没有新星数：已达成目标在之前的赛事周末已领取。";
        return "没有新星数：本赛事周末未达成星级目标。";
    }

    private static string Localized(UiLanguage language, string english, string chinese) =>
        language == UiLanguage.Chinese ? chinese : english;

    private static string EnglishGoalDescription(GoalPredicate predicate, string fallback) => predicate.Kind switch
    {
        GoalPredicateKind.Finished => "Finish the race",
        GoalPredicateKind.PitStopsAtLeast => $"Finish with at least {predicate.MinimumCount} pit stops",
        GoalPredicateKind.RefuellingStopsAtLeast => $"Finish after at least {predicate.MinimumCount} refuelling stops",
        GoalPredicateKind.TyreChangesAtLeast => $"Finish after at least {predicate.MinimumCount} full tyre changes",
        GoalPredicateKind.WetTyreChangesAtLeast => $"Change to a full set of wet tyres at least {predicate.MinimumCount} times during the race and finish",
        GoalPredicateKind.DryTyreChangesAtLeast => $"Change to a full set of dry tyres at least {predicate.MinimumCount} times during the race and finish",
        GoalPredicateKind.StartedOnWetTyres => "Start the race on a full set of wet tyres and finish",
        GoalPredicateKind.ClassPositionAtMost => $"Finish in the GT3 top {predicate.ClassPosition}",
        GoalPredicateKind.ClassGridPositionAtMost => $"Start in the GT3 top {predicate.ClassPosition}",
        GoalPredicateKind.ChampionshipPointsAtLeast => $"Score at least {predicate.MinimumPoints} series points",
        GoalPredicateKind.ClassFastestSector => $"Fastest GT3 sector S{predicate.Sector}",
        GoalPredicateKind.ClassAnyFastestSector => "Fastest GT3 time in any sector",
        GoalPredicateKind.OvertakesAtLeast => $"At least {predicate.MinimumOvertakes} same-class overtakes",
        GoalPredicateKind.ZeroIncidents => "Finish without incidents",
        GoalPredicateKind.ZeroReceivedPenalties => "Finish without receiving penalties",
        GoalPredicateKind.ZeroPitStops => "Finish without pit stops",
        GoalPredicateKind.FinishFuelFractionBelow => $"Finish with less than {Number(predicate.MaximumRemainingFraction!.Value * 100)}% fuel",
        GoalPredicateKind.FinishVirtualEnergyFractionBelow => $"Finish with less than {Number(predicate.MaximumRemainingFraction!.Value * 100)}% virtual energy",
        GoalPredicateKind.ContinuousFollowing => $"Follow the same GT3 within {Number(predicate.MaximumGapSeconds!.Value)} seconds for {Number(predicate.MinimumDurationSeconds!.Value)} seconds",
        _ => fallback
    };

    private static string Number(double value) => value.ToString("G15", CultureInfo.InvariantCulture);

    private static bool TryChineseGenerated(string title, out string english)
    {
        english = "";
        switch (title)
        {
            case "完成比赛": english = "Finish the race"; return true;
            case "任一赛段 GT3 最快": english = "Fastest GT3 time in any sector"; return true;
            case "无任何事故记录完赛": english = "Finish without incidents"; return true;
            case "未收到处罚完赛": english = "Finish without receiving penalties"; return true;
            case "不进站完赛": english = "Finish without pit stops"; return true;
        }

        if (TryBetween(title, "GT3 前 ", " 名完赛", out var position) && IsCanonicalInteger(position))
        { english = $"Finish in the GT3 top {position}"; return true; }
        if (TryBetween(title, "GT3 前 ", " 名发车", out position) && IsCanonicalInteger(position))
        { english = $"Start in the GT3 top {position}"; return true; }
        if (TryBetween(title, "系列赛总积分至少 ", " 分", out var points) && IsCanonicalInteger(points))
        { english = $"Score at least {points} series points"; return true; }
        if (TryBetween(title, "S", " 赛段 GT3 最快", out var sector) && IsCanonicalInteger(sector))
        { english = $"Fastest GT3 sector S{sector}"; return true; }
        if (TryBetween(title, "至少 ", " 次同组别超车", out var overtakes) && IsCanonicalInteger(overtakes))
        { english = $"At least {overtakes} same-class overtakes"; return true; }
        if (TryBetween(title, "燃油低于 ", "% 完赛", out var fuel) && IsCanonicalNumber(fuel))
        { english = $"Finish with less than {fuel}% fuel"; return true; }
        if (TryBetween(title, "虚拟能量低于 ", "% 完赛", out var energy) && IsCanonicalNumber(energy))
        { english = $"Finish with less than {energy}% virtual energy"; return true; }
        if (TryTwoNumbers(title, "与同一 GT3 前车秒差不超过 ", " 秒持续 ", " 秒", out var gap, out var duration)
            && IsCanonicalNumber(gap) && IsCanonicalNumber(duration))
        { english = $"Follow the same GT3 within {gap} seconds for {duration} seconds"; return true; }
        return false;
    }

    private static bool TryEnglishBuiltIn(string title, out string chinese)
    {
        chinese = "";
        switch (title)
        {
            case "Finish the race": chinese = "完成比赛"; return true;
            case "Finish the GT3 race": chinese = "完成 GT3 比赛"; return true;
            case "GT3 class podium": chinese = "GT3 组别前三"; return true;
            case "GT3 class win": chinese = "GT3 组别冠军"; return true;
            case "Fastest GT3 time in any sector": chinese = "任一赛段 GT3 最快"; return true;
            case "Finish without incidents": chinese = "无任何事故记录完赛"; return true;
            case "Finish without receiving penalties": chinese = "未收到处罚完赛"; return true;
            case "Finish without pit stops": chinese = "不进站完赛"; return true;
        }

        if (TryBetween(title, "Finish in the GT3 top ", "", out var position) && IsCanonicalInteger(position))
        { chinese = $"GT3 前 {position} 名完赛"; return true; }
        if (TryBetween(title, "Start in the GT3 top ", "", out position) && IsCanonicalInteger(position))
        { chinese = $"GT3 前 {position} 名发车"; return true; }
        if (TryBetween(title, "Score at least ", " series points", out var points) && IsCanonicalInteger(points))
        { chinese = $"系列赛总积分至少 {points} 分"; return true; }
        if (TryBetween(title, "Fastest GT3 sector S", "", out var sector) && IsCanonicalInteger(sector))
        { chinese = $"S{sector} 赛段 GT3 最快"; return true; }
        if (TryBetween(title, "At least ", " same-class overtakes", out var overtakes) && IsCanonicalInteger(overtakes))
        { chinese = $"至少 {overtakes} 次同组别超车"; return true; }
        if (TryBetween(title, "Finish with less than ", "% fuel", out var fuel) && IsCanonicalNumber(fuel))
        { chinese = $"燃油低于 {fuel}% 完赛"; return true; }
        if (TryBetween(title, "Finish with less than ", "% virtual energy", out var energy) && IsCanonicalNumber(energy))
        { chinese = $"虚拟能量低于 {energy}% 完赛"; return true; }
        if (TryTwoNumbers(title, "Follow the same GT3 within ", " seconds for ", " seconds", out var gap, out var duration)
            && IsCanonicalNumber(gap) && IsCanonicalNumber(duration))
        { chinese = $"与同一 GT3 前车秒差不超过 {gap} 秒持续 {duration} 秒"; return true; }
        return false;
    }

    private static bool TryBetween(string title, string prefix, string suffix, out string middle)
    {
        middle = "";
        if (!title.StartsWith(prefix, StringComparison.Ordinal) || !title.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var end = title.Length - suffix.Length;
        if (end <= prefix.Length) return false;
        middle = title[prefix.Length..end];
        return true;
    }

    private static bool TryTwoNumbers(string title, string prefix, string separator, string suffix,
        out string first, out string second)
    {
        first = second = "";
        if (!TryBetween(title, prefix, suffix, out var middle)) return false;
        var split = middle.IndexOf(separator, StringComparison.Ordinal);
        if (split < 0) return false;
        first = middle[..split];
        second = middle[(split + separator.Length)..];
        return true;
    }

    // Only canonical renderings of the generated values count; an authored title that merely looks
    // similar (extra precision, signs or whitespace) stays untouched.
    private static bool IsCanonicalInteger(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
        && value == parsed.ToString(CultureInfo.InvariantCulture);

    private static bool IsCanonicalNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
        && double.IsFinite(parsed) && value == Number(parsed);
}
