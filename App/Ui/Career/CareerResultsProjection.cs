using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Ui.Career;

public enum ResultGoalStatus { Unavailable, Met, NotMet, Unknown }
public sealed record ResultStarView(string Title, int Stars, bool Achieved, bool Awarded,
    ResultGoalStatus Status = ResultGoalStatus.Unavailable);
public sealed record SessionResultRow(string Key, string Title, SessionKind Kind, DateTime At,
    string Status, int? Position, bool Settled, bool CurrentAttempt, string Safety,
    ImmutableArray<ResultStarView> Goals, string? Car = null, int? Laps = null, TimeSpan? BestLap = null,
    decimal? SafetyChange = null, bool ClosedWithoutSettlement = false,
    AttemptId? AttemptId = null, SafetyHistoryPoint? SafetyRating = null,
    int? ClassGridPosition = null, int? OverallGridPosition = null, int? OverallPosition = null,
    int? ActualX = null, int? DnfExtraX = null)
{
    public int AwardedStars => Goals.Where(g => g.Awarded).Sum(g => g.Stars);
    public string SessionLabel => Kind == SessionKind.Qualifying ? "Qualifying" : Kind.ToString();
    public string PositionLabel => Position is > 0 ? $"P{Position}" : "—";
    /// <summary>True only when the receipt's frozen goal details were available, so an empty
    /// race target list means "no targets", not "detail could not be read".</summary>
    public bool GoalsAvailable { get; init; }
    public CareerMatchedSave? SavedProgress { get; init; }
    public string StarsExplanation => !Settled || Kind != SessionKind.Race ? ""
        : AwardedStars > 0 ? $"{AwardedStars} new star(s) claimed this weekend. Each target can be claimed once."
        : Goals.IsDefaultOrEmpty ? (GoalsAvailable
            ? "No new stars: no star targets were achieved this weekend."
            : "Star target details are unavailable for this result.")
        : Goals.Any(g => g.Achieved) && Goals.Any(g => g.Status is ResultGoalStatus.Unknown or ResultGoalStatus.Unavailable)
            ? "Achieved targets were already claimed; some other outcomes could not be determined."
        : Goals.Any(g => g.Status == ResultGoalStatus.Unknown) ? "Some targets could not be determined from the available evidence."
        : Goals.Any(g => g.Status == ResultGoalStatus.Unavailable) ? "Some target outcomes are unavailable for this result."
        : Goals.Any(g => g.Achieved) ? "No new stars: achieved targets were already claimed in an earlier weekend."
        : "No new stars: no star targets were achieved this weekend.";
}

public static class CareerResultsProjection
{
    public static ImmutableArray<SessionResultRow> Build(CareerDetail? career,
        IReadOnlyList<LmuSessionHistoryEntry> history, LmuRun? run, LmuRun? practice,
        IReadOnlyList<PracticeResultSummary>? practiceResults = null, CareerResumeState? resume = null)
    {
        var rows = new List<SessionResultRow>();
        var claimed = new HashSet<StableGoalId>();
        var safetyHistory = CareerSafetyHistory.Build(career, int.MaxValue).ToDictionary(p => p.SessionId);
        var receipts = career?.Receipts.Where(r => r.Source == CareerReceiptSource.VerifiedLmu)
            .OrderBy(r => r.SettledAtUtc).ThenBy(r => r.Kind).ToArray() ?? [];
        foreach (var receipt in receipts)
        {
            var matched = history.FirstOrDefault(h => ContainsEvidence(receipt, h.Sha256));
            var ledger = career?.Ledger.FirstOrDefault(l => l.SessionId == receipt.SessionId
                && l.Source == FactSource.VerifiedLmu);
            var delta = ledger?.SafetyChange;
            var details = receipt.GoalDetails.IsDefault ? [] : receipt.GoalDetails;
            var goals = receipt.Kind != SessionKind.Race ? ImmutableArray<ResultStarView>.Empty
                : details.Select(g =>
                {
                    var status = g.Status switch
                    {
                        CareerReceiptGoalStatus.Met => ResultGoalStatus.Met,
                        CareerReceiptGoalStatus.NotMet => ResultGoalStatus.NotMet,
                        CareerReceiptGoalStatus.Unknown => ResultGoalStatus.Unknown,
                        _ => ResultGoalStatus.Unavailable
                    };
                    var achieved = status == ResultGoalStatus.Met;
                    return new ResultStarView(CareerGoalDescription.Describe(g.Predicate, g.Title),
                        g.Stars, achieved, achieved && claimed.Add(g.GoalId), status);
                }).ToImmutableArray();
            rows.Add(new("receipt:" + receipt.SessionId.Value,
                TrackTitle(matched?.Result.TrackVenue ?? career?.CurrentEvent?.Title ?? "Race weekend"),
                receipt.Kind, matched?.Result.Timestamp ?? receipt.StartedAtUtc?.ToLocalTime()
                    ?? receipt.SettledAtUtc?.ToLocalTime() ?? DateTime.MinValue,
                receipt.HasFinalDnf ? "DNF" : "Completed", receipt.ClassPosition, true, false, ChangeLabel(delta), goals,
                matched?.Result.Player?.VehName, matched?.Result.Player?.ReportedLapsCompleted, matched?.Result.Player?.BestLapTime,
                SafetyChange: delta, AttemptId: receipt.AttemptId,
                SafetyRating: safetyHistory.GetValueOrDefault(receipt.SessionId),
                ClassGridPosition: Positive(matched?.Result.Player?.ClassGridPos),
                OverallGridPosition: Positive(matched?.Result.Player?.GridPos),
                OverallPosition: Positive(matched?.Result.Player?.Position),
                ActualX: ledger?.ActualX, DnfExtraX: ledger?.DnfExtraX)
            { GoalsAvailable = receipt.GoalDetailsAvailable });
        }

        foreach (var closed in career?.ClosedAttempts.IsDefault == false ? career.ClosedAttempts : [])
        {
            foreach (var session in closed.Sessions)
            {
                if (receipts.Any(r => r.AttemptId == closed.AttemptId && r.Kind == session.Kind)) continue;
                if (session.EvidenceSha256 is null) continue;
                var matched = history.FirstOrDefault(h => h.Sha256 == session.EvidenceSha256);
                rows.Add(new("closed:" + closed.AttemptId.Value + ":" + session.Kind,
                    TrackTitle(matched?.Result.TrackVenue ?? "Race weekend"), session.Kind,
                    matched?.Result.Timestamp ?? closed.StartedAtUtc.ToLocalTime(), "Closed · not settled",
                    matched?.Result.Player?.ClassPosition ?? session.Position, false, false, "Not settled", [],
                    matched?.Result.Player?.VehName, matched?.Result.Player?.LapsCompleted, matched?.Result.Player?.BestLapTime,
                    ClosedWithoutSettlement: true, AttemptId: closed.AttemptId));
            }
        }

        // Only the run belonging to this formal career can be shown as awaiting its settlement.
        var isBoundRun = run is not null && career?.Execution?.RunId == run.RunId;
        var savedProgress = resume is { HasMatchedSave: true } && resume.CareerId == career?.Summary.CareerId
            && resume.AttemptId == career?.Binding?.AttemptId ? resume.MatchedSave : null;
        foreach (var active in new[] { isBoundRun ? run : null, practice }.OfType<LmuRun>())
        {
            foreach (var requested in active.Request.Sessions)
            {
                if (receipts.Any(r => r.RunId == active.RunId && r.Kind == requested.Kind)) continue;
                var session = active.Sessions.FirstOrDefault(s => s.Kind == requested.Kind);
                var projected = isBoundRun && active.RunId == career?.Execution?.RunId
                    ? career.Execution.Sessions.FirstOrDefault(s => s.Kind == requested.Kind) : null;
                var latestSha = projected?.EvidenceSha256 ?? session?.Evidence?.Sha256;
                if (active.Status == LmuRunStatus.Failed && active.NativeSessionId is not > 0 && latestSha is null) continue;
                var resumed = latestSha is not null && latestSha != session?.Evidence?.Sha256;
                var matched = history.FirstOrDefault(h => h.Sha256 == latestSha);
                var collected = resumed || session?.Result is not null;
                var didNotFinish = resumed ? matched?.Result.Player?.FinishStatus == "DNF" : session?.Result?.DidNotFinish == true;
                var save = savedProgress?.SessionId == projected?.SessionId
                    && matched?.Result.Player?.FinishStatus != "Finished Normally"
                    ? savedProgress : null;
                rows.Add(new("run:" + active.RunId + ":" + requested.Kind,
                    TrackTitle(active.ExpectedTrackNames.FirstOrDefault() ?? career?.CurrentEvent?.Title ?? "Race weekend"), requested.Kind,
                    save?.SavedAtUtc.LocalDateTime ?? matched?.Result.Timestamp ?? active.CreatedAtUtc.ToLocalTime(),
                    save is not null ? "Save detected" : collected ? (didNotFinish ? "DNF reported" : "Result recorded")
                        : active.Status == LmuRunStatus.Failed ? "Stopped" : "Awaiting result",
                    save is not null ? save.ClassPosition : resumed ? matched?.Result.Player?.ClassPosition : session?.Result?.FinishPosition,
                    false, requested.Kind != SessionKind.Practice,
                    requested.Kind == SessionKind.Practice ? "—" : save is not null ? "Not settled"
                        : collected ? "Awaiting settlement" : "Awaiting result", [],
                    save?.Car ?? matched?.Result.Player?.VehName,
                    save is not null ? save.CompletedLaps : matched?.Result.Player?.LapsCompleted,
                    save is not null ? save.BestLap : matched?.Result.Player?.BestLapTime,
                    AttemptId: requested.Kind == SessionKind.Practice ? null : career?.Binding?.AttemptId)
                { SavedProgress = save });
            }
        }

        // Only summaries recorded by the explicit App practice completion path can add a row.
        // Unmatched game XML is never an inclusion source, even if its time/track/car looks right.
        foreach (var entry in (practiceResults ?? []).Where(p => p.CareerId == career?.Summary.CareerId.Value
            && p.RunId != practice?.RunId))
        {
            rows.Add(new("practice:" + entry.RunId, TrackTitle(entry.Track), SessionKind.Practice,
                entry.StartedAtUtc.ToLocalTime(), entry.DidNotFinish ? "DNF reported" : "Practice recorded",
                entry.Position > 0 ? entry.Position : null, false, false, "—", [],
                BestLap: entry.BestLap));
        }
        return rows.OrderByDescending(r => r.At).ThenByDescending(r => r.Kind).ToImmutableArray();
    }

    private static bool ContainsEvidence(CareerReceiptView receipt, string sha) =>
        receipt.EvidenceSummary?.Split('|').Any(e => e.StartsWith(sha + ":", StringComparison.Ordinal)) == true;

    private static string TrackTitle(string venue) => venue == "Autodromo Nazionale Monza" ? "Monza" : venue;
    private static int? Positive(int? value) => value is > 0 ? value : null;
    private static string ChangeLabel(decimal? change) => change switch
    {
        null => "—",
        0 => "0.00",
        _ => change.Value.ToString("+0.00;−0.00;0.00", System.Globalization.CultureInfo.InvariantCulture)
    };
}
