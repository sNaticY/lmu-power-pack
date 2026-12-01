using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

public enum SessionLaunchSource { Formal, ContinueFormal, Practice, Placement }
public enum SessionCheckOutcome { NothingFound, SavedProgress, CompleteResults, DnfReported }

public sealed record SessionCheckResult(SessionKind Kind, string FinishStatus, int? ClassPosition,
    int? OverallPosition, int? Laps, TimeSpan? BestLap);

public sealed record SessionCheckNotice(SessionLaunchSource Source, SessionCheckOutcome Outcome,
    CareerId? CareerId, AttemptId? AttemptId, string? Track, CareerMatchedSave? Save,
    ImmutableArray<SessionCheckResult> Results)
{
    public bool Settled { get; init; }
    public string? SettlementIssue { get; init; }
}

// Owned by the UI dispatcher. A run notification alone cannot open or dismiss the dialog.
internal sealed class SessionHandoffState
{
    private string? previousRunId;
    internal SessionLaunchSource? Pending { get; private set; }
    internal SessionLaunchSource Source { get; private set; }
    internal LmuRun? Loaded { get; private set; }
    internal bool GameLoading { get; private set; }
    internal bool ContinueNeedsVerification { get; private set; }
    internal bool CheckingStoredWeekend { get; private set; }
    internal SessionCheckNotice? Notice { get; private set; }
    internal bool CanAutomaticallySettle => !CheckingStoredWeekend && Notice is
    {
        Source: SessionLaunchSource.Formal or SessionLaunchSource.ContinueFormal,
        Outcome: SessionCheckOutcome.CompleteResults, CareerId: not null, AttemptId: not null,
        Settled: false, SettlementIssue: null
    };

    internal bool Begin(SessionLaunchSource source, string? currentRunId)
    {
        if (Loaded is not null || Pending is not null || Notice is not null) return false;
        Pending = source;
        GameLoading = false;
        ContinueNeedsVerification = false;
        CheckingStoredWeekend = false;
        previousRunId = currentRunId;
        return true;
    }

    internal bool OpenStoredWeekendCheck(LmuRun run)
    {
        if (run.NativeSessionId is not > 0 || Loaded is not null || Pending is not null || Notice is not null) return false;
        Loaded = run;
        Source = SessionLaunchSource.ContinueFormal;
        CheckingStoredWeekend = true;
        ContinueNeedsVerification = false;
        return true;
    }

    internal bool ObserveGameLoading()
    {
        if (Pending is null || GameLoading) return false;
        GameLoading = true;
        return true;
    }

    internal bool Ready(LmuRun run, SessionLaunchSource source, bool confirmedContinue = false,
        bool continueConfirmationEnded = false)
    {
        var ready = source == SessionLaunchSource.ContinueFormal
            ? (confirmedContinue || continueConfirmationEnded && GameLoading) && run.NativeSessionId is > 0
                && run.Status is LmuRunStatus.AwaitingResult or LmuRunStatus.Interrupted
                    or LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview
            : run.Status == LmuRunStatus.AwaitingResult;
        if (Pending != source || !ready
            || (source != SessionLaunchSource.ContinueFormal && run.RunId == previousRunId)) return false;
        Pending = null;
        GameLoading = false;
        Loaded = run;
        Source = source;
        ContinueNeedsVerification = source == SessionLaunchSource.ContinueFormal && !confirmedContinue;
        return true;
    }

    internal void FinishLoading(SessionLaunchSource source)
    {
        if (Pending == source)
        {
            Pending = null;
            GameLoading = false;
        }
    }

    // Dismiss only this app handoff. Existing results, saves and the formal attempt are retained.
    internal bool Abandon()
    {
        if (Loaded is null) return false;
        Loaded = null;
        return true;
    }

    internal void DismissNotice() => Notice = null;

    internal void RecordSettlement(bool settled, string? issue)
    {
        if (Notice is { } notice) Notice = notice with { Settled = settled, SettlementIssue = issue };
    }

    internal SessionCheckOutcome CompleteCheck(LmuRun? checkedRun, CareerId? career = null,
        AttemptId? attempt = null, CareerResumeState? save = null, CareerExecutionView? execution = null,
        IReadOnlyList<LmuSessionHistoryEntry>? history = null)
    {
        if (Loaded is not { } loaded) return SessionCheckOutcome.NothingFound;
        if (checkedRun?.RunId != loaded.RunId || checkedRun.NativeSessionId != loaded.NativeSessionId)
            return SessionCheckOutcome.NothingFound;
        if (execution?.RunId != loaded.RunId || execution.AttemptId != attempt) execution = null;

        var track = checkedRun.ExpectedTrackNames.FirstOrDefault();
        if (Source is SessionLaunchSource.Formal or SessionLaunchSource.ContinueFormal
            && career is not null && attempt is not null
            && save is { HasMatchedSave: true, MatchedSave: { } matched }
            && save.CareerId == career && save.AttemptId == attempt)
        {
            Notice = new(Source, SessionCheckOutcome.SavedProgress, career, attempt, track, matched, []);
            Loaded = null;
            return Notice.Outcome;
        }

        var collected = checkedRun.Sessions.Where(session => session.Status == LmuRunSessionStatus.Collected
            && session.Result is not null && EvidenceHash(session) is not null).ToArray();
        var complete = checkedRun.Status is LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview
            && loaded.Request.Sessions.Count > 0
            && loaded.Request.Sessions.All(expected => collected.Any(session => session.Kind == expected.Kind));
        // A check opened from Results may display a durable finish, but an older checkpoint
        // cannot supply current results while a retained save still needs its continuation.
        var requiresNewResults = Source == SessionLaunchSource.ContinueFormal
            && (!CheckingStoredWeekend || execution is not { RequiresResumeEvidence: false });
        if (collected.Length == 0 || requiresNewResults && execution?.ResumeResultRecorded != true
            && !collected.Any(session => !loaded.Sessions.Any(previous => previous.Kind == session.Kind
                && EvidenceHash(previous) == EvidenceHash(session)))) return SessionCheckOutcome.NothingFound;

        var results = collected.Select(session =>
        {
            var original = EvidenceHash(session);
            var sha = execution?.Sessions.FirstOrDefault(s => s.Kind == session.Kind)?.EvidenceSha256 ?? original;
            var player = history?.FirstOrDefault(entry => entry.Sha256 == sha)?.Result.Player;
            var result = sha == original ? session.Result : null;
            var finish = player?.FinishStatus ?? (result?.DidNotFinish == true ? "DNF" : "");
            if (string.Equals(finish, "DNF", StringComparison.OrdinalIgnoreCase)) finish = "DNF";
            var position = player?.ClassPosition ?? result?.FinishPosition;
            var best = player?.BestLapTime ?? result?.Laps.Select(lap => (TimeSpan?)lap.LapTime).Min();
            return new SessionCheckResult(session.Kind, finish, position > 0 ? position : null,
                player?.Position > 0 ? player.Position : null, player?.ReportedLapsCompleted, best);
        }).ToImmutableArray();
        var outcome = results.Any(result => result.FinishStatus == "DNF") ? SessionCheckOutcome.DnfReported
            : complete ? SessionCheckOutcome.CompleteResults : SessionCheckOutcome.NothingFound;
        if (outcome == SessionCheckOutcome.NothingFound) return outcome;
        Notice = new(Source, outcome, career, attempt, track, null, results);
        Loaded = null;
        return outcome;
    }

    private static string? EvidenceHash(LmuRunSession session) => session.Evidence?.Sha256 ?? session.StandaloneEvidence?.Sha256;
}
