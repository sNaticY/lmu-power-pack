using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>Read-only UI projection for the one user-authorized Monza event.</summary>
public sealed record CareerEventCardView(
    EventId EventId,
    string Title,
    string Venue,
    string Car,
    int QualifyingMinutes,
    int RaceMinutes,
    int? ManualAiStrength,
    int AiEventDelta,
    bool IsDryDay,
    LicenseGrade RequiredGrade,
    int StarsRequired,
    int AvailableStars,
    int? ClaimedStars,
    ImmutableArray<CareerGoalView> Goals,
    CareerSummary? Career,
    CareerDetail? Detail,
    bool IsSyntheticCareer,
    bool IsEnrolled,
    ResultState? Result,
    bool CanEnroll,
    string EnrollmentBlockedReason,
    bool CanStart,
    string StartBlockedReason,
    bool CanSettle,
    string SettlementBlockedReason,
    ImmutableArray<CareerSummary> FormalCareers,
    bool ContentAvailable,
    string ContentUnavailableReason)
{
    public bool MapRequirementsMet { get; init; }
    public bool GradeRequirementUnmet { get; init; }
    public bool StarsRequirementUnmet { get; init; }
    public bool PrerequisiteRequirementUnmet { get; init; }
    public ImmutableArray<string> PrerequisiteTitles { get; init; } = [];
    public string Season { get; init; } = "";
    public string TrackAssetId { get; init; } = "";
    public LMUPowerPack.Lmu.LmuGridMode GridMode { get; init; }
    public ImmutableArray<string> GridClasses { get; init; } = [];
    public ImmutableArray<StageDefinition> Rounds { get; init; } = [];
    public CareerSeriesView? Series => IsEnrolled ? Detail?.Series : null;
    public bool HasUsableSave { get; init; }
    public bool WeekendInProgress => IsEnrolled && HasUsableSave;
    // Execution is an operation lock, not the event's saved-progress status.
    public bool WeekendIsRunning => IsEnrolled && Detail?.Execution is { } execution
        && (execution.AwaitingResumeResult
            || execution.RunStatus is not ("EvidenceCaptured" or "PendingReview" or "Failed" or "Abandoned"));
}

/// <summary>
/// Converts the coordinator's authoritative read projection into a deliberately narrow native
/// event card. It does not infer progress, asset ownership, results, eligibility or capabilities.
/// </summary>
public static class CareerUiProjection
{
    /// <summary>Career-wide claims, independent of the event currently selected on the map.</summary>
    public static int TotalClaimedStars(CareerWorkspace? workspace) =>
        workspace?.Selected?.Summary is { SyntheticFixture: false } summary ? summary.EarnedStars : 0;

    public static string SessionCarFor(CareerSeriesView? series, string garagePreference) =>
        series?.LockedCarAssetId ?? garagePreference;

    public static DispatchProfile? FrozenSeriesDispatch(CareerSeriesView series) =>
        series.Dispatch?.ReviewedMapping.TrackAssetId == series.Execution.TrackAssetId ? series.Dispatch : null;

    public static bool CanBeginWeekend(CareerWorkspace? workspace, CareerEventCardView? card,
        string trackBlockedReason = "") =>
        trackBlockedReason.Length == 0 && workspace?.Capabilities.DispatchEnabled == true
            && card is { ContentAvailable: true, IsSyntheticCareer: false, Career: not null }
            && (card.Career.Entry?.IsRated == true || card.IsEnrolled && card.Detail?.Execution is not null)
            && card.Detail?.DefaultExecutionMapping.IsReady == true
            && (card.IsEnrolled || card.MapRequirementsMet && (card.CanEnroll || workspace.ActiveCareerId is not null));

    public static string WeekendTrackBlockedReason(EventContent content, CareerEventCardView card,
        IReadOnlyList<LmuAsset> tracks, bool selectedRoundOnly = false)
    {
        // A new series (including a restart) needs all its tracks. Between rounds, use the
        // frozen current round, which may differ from the authored content.
        var startsSeries = !selectedRoundOnly && content.Definition.Type == EventType.Championship
            && (card.Series is null || card.Detail?.Binding is not null);
        var required = startsSeries
            ? content.Definition.Stages.Select(stage => (Id: content.ExecutionFor(stage.Id).TrackAssetId,
                Venue: stage.RaceInfo?.Venue ?? stage.Title))
            : [(Id: card.TrackAssetId, Venue: card.Venue)];
        var unavailable = required.Select(track => (track.Venue, Asset: tracks.FirstOrDefault(asset => asset.Id == track.Id)))
            .Where(track => track.Asset?.Owned != true).ToArray();
        if (unavailable.Length == 0) return "";

        var venues = string.Join(", ", unavailable.Select(track => track.Venue).Distinct());
        if (unavailable.All(track => track.Asset is { Owned: false, DlcAppId: > 0 }))
            return "Required track DLC is missing: " + venues + ".";
        if (unavailable.All(track => track.Asset is { Owned: false }))
            return "Track not owned · " + venues;
        return (startsSeries ? "This series requires every round's track. Unavailable: " : "LMU track unavailable: ")
            + venues + ".";
    }

    public const string StartBlockedCopy =
        "Race start requires the event's reviewed exact track, session scene and player identity, plus an owned GT3 from the event's season.";

    public const string SettlementBlockedCopy =
        "Settlement requires results linked to this attempt's native weekend, a verified final race outcome and complete safety facts. Captured evidence alone does not award stars or safety points.";

    public static CareerEventCardView Project(
        CareerWorkspace workspace,
        EventContent content, ExecutionMapping? executionMapping = null,
        CareerReadiness? qualifyingReadiness = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(content);

        var eventView = workspace.Events.FirstOrDefault(candidate => candidate.EventId == content.Definition.Id);
        if (eventView is null && workspace.Selected?.CurrentEvent?.EventId == content.Definition.Id)
            eventView = workspace.Selected.CurrentEvent;

        // A configured-but-empty source must not be made to look like an authored event.
        var contentAvailable = workspace.Content.IsConfigured
            && !workspace.Content.IsIntegrationFixture
            && eventView is not null;
        var selected = workspace.Selected;
        var synthetic = selected?.Summary.SyntheticFixture == true;
        var career = synthetic ? null : selected?.Summary;
        var detail = synthetic ? null : selected;
        if (detail is not null && executionMapping is not null) detail = detail with { DefaultExecutionMapping = executionMapping };
        var goals = contentAvailable
            ? eventView!.Goals.Select(goal => goal with { Claimed = !synthetic && career is not null && goal.Claimed }).ToImmutableArray()
            : ImmutableArray<CareerGoalView>.Empty;
        int? claimedStars = career is null ? null : goals.Where(goal => goal.Claimed).Sum(goal => goal.Stars);
        var result = detail?.Results.FirstOrDefault(entry => entry.EventId == content.Definition.Id)?.Result;
        var enrolled = career?.ActiveAttemptId is not null && career.ActiveEventId == content.Definition.Id;

        var execution = enrolled && detail?.Series is { } series ? series.Execution : content.Execution;
        var currentExecution = enrolled ? detail?.Execution : null;
        var qualifying = execution.Sessions.SingleOrDefault(session => session.Kind == SessionKind.Qualifying);
        var race = execution.Sessions.SingleOrDefault(session => session.Kind == SessionKind.Race);
        var dryDay = execution.Sessions.Length == 2 && execution.Sessions.All(session =>
            session.Road.Water == LMUPowerPack.Lmu.LmuStandingWater.Dry
            && session.StartTime == LMUPowerPack.Lmu.LmuRaceStartTime.Afternoon
            && session.Weather.Length > 0
            && session.Weather.All(node => node.Sky == LMUPowerPack.Lmu.LmuSkyCover.Clear && node.RainChance == 0));
        var mappingReady = detail?.DefaultExecutionMapping.IsReady == true;
        // Finality is read from the coordinator, never inferred from a reported DNF. The readiness
        // must belong to this exact active qualifying session, not a previous series round.
        var qualifyingFinalityReady = enrolled && detail is { Binding: { } qBinding }
            && qualifyingReadiness is { SessionBound: true, EvidenceCollected: true, FinalityPresent: true, Kind: SessionKind.Qualifying }
            && qualifyingReadiness.CareerId == career?.CareerId && qualifyingReadiness.AttemptId == qBinding.AttemptId
            && qBinding.Sessions.Any(session => session.Kind == SessionKind.Qualifying && session.SessionId == qualifyingReadiness.SessionId);
        var identityReady = enrolled && (currentExecution?.NativeSessionId is > 0 || detail?.Lifecycle.State == "Recorded" || qualifyingFinalityReady);
        var profileReason = workspace.DisabledReasons.FirstOrDefault(reason =>
            reason.StartsWith("Reviewed dispatch profile", StringComparison.Ordinal));
        var canStart = workspace.Capabilities.DispatchEnabled && contentAvailable && enrolled
            && career?.Entry?.IsRated == true
            && currentExecution is null && mappingReady && !synthetic;
        var startReason = career?.Entry?.IsRated != true && currentExecution is null
            ? "Complete career details and placement, or confirm manual initial AI first."
            : canStart
            ? string.Empty
            : !mappingReady
                ? (profileReason is null ? StartBlockedCopy : profileReason + " " + StartBlockedCopy)
                : currentExecution is not null ? currentExecution.RunStatus is "EvidenceCaptured" or "PendingReview"
                    ? "This weekend's results are recorded. Open Results and select Settle results."
                    : "This weekend is in progress. After driving in LMU, check its results in PowerPack."
                : !workspace.Capabilities.DispatchEnabled ? "Race start is disabled by the production activation guard."
                : enrolled ? "Ready to load this weekend."
                : career is not null ? "Start qualifying and race with your selected GT3. Enrollment is handled automatically."
                : "Enroll this formal career before starting.";
        var canSettle = workspace.Capabilities.SettlementEnabled && contentAvailable && !synthetic
            && enrolled && identityReady
            && currentExecution is { RequiresResumeEvidence: false }
            && (currentExecution.RunStatus is "EvidenceCaptured" or "PendingReview" || qualifyingFinalityReady)
            && detail is { Binding: { } activeBinding }
            && !detail.Receipts.Any(receipt => receipt.Kind == SessionKind.Race
                && activeBinding.Sessions.Any(session => session.SessionId == receipt.SessionId));
        var settleReason = canSettle ? string.Empty
            : !workspace.Capabilities.SettlementEnabled ? workspace.Capabilities.SettlementDisabledReason
            : !identityReady ? "This attempt has no persisted LMU uniqueSessionID. Unrelated saves cannot supply its identity."
            : currentExecution?.RequiresResumeEvidence == true ? "Check this weekend's resumed results before settling."
            : SettlementBlockedCopy;

        var activeElsewhere = workspace.ActiveCareerId is { } activeId
            && career is not null
            && activeId != career.CareerId;
        var hasOtherAttempt = career?.ActiveAttemptId is not null && !enrolled;
        var enrollmentReason = !contentAvailable
            ? workspace.Content.IsIntegrationFixture
                ? "This isolated test content cannot enroll a formal career."
                : workspace.Content.Reason
            : career is null
                ? synthetic
                    ? "This isolated test record cannot enroll in the formal event. Select or create a formal career instead."
                    : "Create or select a formal career before checking LMU availability."
                : activeElsewhere
                    ? "Another formal career already has an active event. Finish or reconcile it before enrolling here."
                    : hasOtherAttempt
                        ? "Another event attempt is active in this formal career. Finish or reconcile it before enrolling here."
                    : enrolled
                        ? "This event is already enrolled for the selected formal career."
                        : string.Empty;
        if (career is not null && career.Entry?.IsRated != true && !enrolled)
            enrollmentReason = "Complete career details and initial AI before enrolling.";
        var prerequisites = content.Definition.Prerequisites;
        var prerequisiteMet = prerequisites.Count == 0 || workspace.Events.Any(e =>
            prerequisites.Contains(e.EventId) && e.Goals.Any(g => g.Claimed));
        var totalClaimed = TotalClaimedStars(workspace);
        var gradeMet = career is not null && career.Grade >= content.Definition.RequiredGrade;
        var starsMet = totalClaimed >= content.Definition.StarsRequired;
        var gatesMet = gradeMet && starsMet && prerequisiteMet;
        if (career is not null && !enrolled && !gatesMet)
            enrollmentReason = "Meet this event's license, claimed-star and prerequisite requirements before entering.";
        var canEnroll = contentAvailable && gatesMet && career?.Entry?.IsRated == true && !activeElsewhere && !hasOtherAttempt && !enrolled;

        return new CareerEventCardView(
            content.Definition.Id,
            content.Definition.Title,
            enrolled && detail?.Series is { } currentSeries ? currentSeries.Venue : content.Definition.Stages.FirstOrDefault()?.RaceInfo?.Venue ?? content.Definition.Title,
            "GT3",
            (int)(qualifying?.Length.TotalMinutes ?? 0),
            (int)(race?.Length.TotalMinutes ?? 0),
            detail?.Ai?.InitialValue,
            execution.Ai.EventDelta,
            dryDay,
            eventView?.RequiredGrade ?? content.Definition.RequiredGrade,
            eventView?.StarsRequired ?? content.Definition.StarsRequired,
            goals.Sum(goal => goal.Stars),
            claimedStars,
            goals,
            career,
            detail,
            synthetic,
            enrolled,
            result,
            canEnroll,
            enrollmentReason,
            canStart,
            startReason,
            canSettle,
            settleReason,
            workspace.Careers.Where(summary => !summary.SyntheticFixture)
                .OrderBy(summary => summary.CareerId.Value, StringComparer.Ordinal)
                .ToImmutableArray(),
            contentAvailable,
            !contentAvailable
                ? workspace.Content.IsIntegrationFixture
                    ? "The integration fixture is isolated from the career map."
                    : workspace.Content.Reason
                : string.Empty)
        {
            MapRequirementsMet = gatesMet,
            GradeRequirementUnmet = career is not null && !gradeMet,
            StarsRequirementUnmet = career is not null && !starsMet,
            PrerequisiteRequirementUnmet = career is not null && !prerequisiteMet,
            PrerequisiteTitles = prerequisites.Select(id => workspace.Events.FirstOrDefault(e => e.EventId == id)?.Title ?? id.Value)
                .ToImmutableArray(),
            Season = execution.Season,
            TrackAssetId = execution.TrackAssetId,
            GridMode = execution.GridMode,
            GridClasses = execution.GridClasses,
            Rounds = content.Definition.Type == EventType.Championship ? content.Definition.Stages.ToImmutableArray() : []
        };
    }
}
