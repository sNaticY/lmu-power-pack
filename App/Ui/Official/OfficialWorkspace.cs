#nullable enable
using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Finality;

namespace LMUPowerPack.App.Ui.Official;

public sealed record OfficialCareerView(
    CareerId CareerId,
    LicenseGrade Grade,
    decimal GradeScore,
    bool OwnershipConfirmed,
    int ClaimedStars,
    bool IsIntegrationFixture,
    EventId? ActiveEventId,
    AttemptId? ActiveAttemptId);

public sealed record OfficialCheckpointView(
    SessionKind Kind,
    SessionId? SessionId,
    LmuRunSessionStatus Status,
    string? EvidenceSha256,
    long? EvidenceLength,
    string? Reason);

/// <summary>Immutable projection of the active formal career. Never a reward or settlement view.</summary>
public sealed record OfficialWorkspace(
    OfficialContentAvailability Content,
    ImmutableArray<OfficialCareerView> Careers,
    CareerId? SelectedCareerId,
    long Revision,
    OfficialAttemptBinding? Binding,
    bool ExecutionReserved,
    string? RunId,
    LmuRunStatus? RunStatus,
    ImmutableArray<OfficialCheckpointView> Checkpoint,
    OfficialSaveRefreshRecord? LastRefresh,
    ImmutableArray<OfficialSaveDecisionRecord> SaveDecisions,
    ImmutableArray<OfficialResumeObservationRecord> Observations,
    ImmutableArray<OfficialResumeBranchRecord> Branches,
    ImmutableArray<OfficialNormalFinalityRecord> Finalities,
    ImmutableArray<OfficialReviewCase> Reviews)
{
    public ImmutableHashSet<SessionId> LoadsAwaitingRefresh { get; init; } = [];
    public bool HasCareer => SelectedCareerId is not null;
    public bool CanChooseContent => Content.IsConfigured && Careers.Length > 0;
    public bool HasBinding => Binding is not null;
    public bool HasExecution => ExecutionReserved;

    public OfficialSaveMatchRecord? MatchFor(SessionId sessionId) =>
        LastRefresh?.Matches.SingleOrDefault(match => match.SessionId == sessionId);

    public OfficialSaveDecisionRecord? DecisionFor(SessionId sessionId) =>
        SaveDecisions.LastOrDefault(decision => decision.SessionId == sessionId);

    public OfficialResumeBranchRecord? BranchFor(SessionId sessionId) =>
        ResumeState.CurrentBranchFor(sessionId);

    public OfficialResumeObservationRecord? ObservationFor(SessionId sessionId) =>
        ResumeState.CurrentObservationFor(sessionId);

    private OfficialFinalityState ResumeState => new([], SaveDecisions, Observations, Branches, Finalities);

    public OfficialSessionActions ActionsFor(SessionId sessionId)
    {
        var bound = Binding?.Sessions.Any(s => s.SessionId == sessionId) == true;
        var terminal = !bound || HasFinalDnf || FinalityFor(sessionId) is not null;
        var saved = DecisionFor(sessionId)?.Decision == OfficialSaveDecisionKind.SaveProgress;
        var evidence = Checkpoint.Any(c => c.SessionId == sessionId && c.EvidenceSha256 is not null);
        var observed = ObservationFor(sessionId) is not null;
        var branch = BranchFor(sessionId) is not null;
        return new(!terminal && ExecutionReserved && saved && (!observed || branch),
            !terminal && ExecutionReserved && saved && observed && !branch,
            !terminal && ExecutionReserved && evidence && (!saved || branch),
            !terminal && ExecutionReserved && saved && observed && !branch && !LoadsAwaitingRefresh.Contains(sessionId)
                && DecisionFor(sessionId)?.SaveSha256 == MatchFor(sessionId)?.MatchedSha256
                && MatchFor(sessionId)?.CanSaveProgress == true,
            LoadsAwaitingRefresh.Contains(sessionId) ? "Refresh saves in this app session before loading. After a submitted or uncertain load, inspect LMU before refreshing."
                : terminal ? "This session/attempt already has a terminal decision, or is not active."
                : saved ? !observed ? "Record a resume baseline before loading or continuing manually."
                    : !branch ? "Baseline recorded. Load the confirmed save, or load it manually in LMU; then capture new resumed XML."
                    : "Resume evidence retained. The saved checkpoint can be loaded again, or the final outcome can be verified."
                : !evidence ? "Save in LMU first, then refresh and preserve the matching save. No result XML is needed to load it."
                : "Keep a unique matching save with Save progress first, or assess the normal finish evidence.");
    }

    public OfficialNormalFinalityRecord? FinalityFor(SessionId sessionId) =>
        Finalities.LastOrDefault(finality => finality.SessionId == sessionId);

    public OfficialReviewCase? ReviewFor(SessionId sessionId) =>
        Reviews.LastOrDefault(review => review.Context.SessionId == sessionId);

    /// <summary>A SaveDecision exists for the session, so the normal-finality path must use its branch.</summary>
    public bool RequiresResumeBranch(SessionId sessionId) =>
        DecisionFor(sessionId)?.Decision == OfficialSaveDecisionKind.SaveProgress;

    public bool HasFinalDnf => SaveDecisions.Any(d => d.Decision == OfficialSaveDecisionKind.FinalDnf);
}

public sealed record OfficialSessionActions(bool CanObserve, bool CanCapture, bool CanAssess, bool CanLoad, string Reason);
