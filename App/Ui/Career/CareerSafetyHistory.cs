using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

public sealed record SafetyHistoryPoint(DateTime AtUtc, SessionKind Kind, LicenseGrade Grade, decimal Score,
    SessionId SessionId, LicenseGrade BeforeGrade, decimal BeforeScore)
{
    public string BeforeLabel => $"{BeforeGrade} {BeforeScore.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}";
    public string AfterLabel => $"{Grade} {Score.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}";
}

public static class CareerSafetyHistory
{
    public static IReadOnlyList<SafetyHistoryPoint> BuildWeekends(CareerDetail? career)
    {
        var points = Build(career, int.MaxValue);
        if (career is null || points.Count == 0) return points;
        var attempts = career.Receipts.Where(r => r.Source == CareerReceiptSource.VerifiedLmu).ToDictionary(r => r.SessionId, r => r.AttemptId);
        return points.GroupBy(p => attempts[p.SessionId]?.Value is { } attempt ? "attempt:" + attempt : "session:" + p.SessionId.Value)
            .Select(group => group.Last()).OrderBy(p => p.AtUtc).TakeLast(12).ToArray();
    }

    // Reconstruct from stored diagnostics, not today's scoring formula. Never show an
    // inferred timeline unless the complete history reconciles with the current record.
    public static IReadOnlyList<SafetyHistoryPoint> Build(CareerDetail? career, int limit = 12)
    {
        if (career is null || career.Summary.SyntheticFixture) return [];
        var receipts = career.Receipts.Where(r => r.Source == CareerReceiptSource.VerifiedLmu)
            .OrderBy(r => r.SettledAtUtc).ThenBy(r => r.Kind).ThenBy(r => r.SessionId.Value).ToArray();
        var ledger = career.Ledger.Where(l => l.Source == FactSource.VerifiedLmu).ToArray();
        if (receipts.Length == 0 || receipts.Length != ledger.Length
            || receipts.Select(r => r.SessionId).Distinct().Count() != receipts.Length) return [];

        var initial = SafetyState.New();
        var score = initial.GradeScore;
        var grade = initial.Grade;
        var points = new List<SafetyHistoryPoint>();
        foreach (var receipt in receipts)
        {
            var entries = ledger.Where(l => l.SessionId == receipt.SessionId).ToArray();
            if (receipt.SettledAtUtc is not { } at || entries.Length != 1
                || entries[0].SafetyChange is not { } delta
                || entries[0].SafetyGradeSteps is not { } steps) return [];
            var beforeScore = score;
            var beforeGrade = grade;
            score = Math.Clamp(score + delta - (steps >= 0 ? 0.6m : 0.4m) * steps, 0m, 5m);
            grade = (LicenseGrade)((int)grade + steps);
            if (!Enum.IsDefined(grade)) return [];
            points.Add(new(at, receipt.Kind, grade, score, receipt.SessionId, beforeGrade, beforeScore));
        }
        if (grade != career.Summary.Grade || score != career.Summary.GradeScore) return [];
        return points.TakeLast(limit).ToArray();
    }
}
