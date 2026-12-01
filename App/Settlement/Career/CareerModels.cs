using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

public enum CareerOperationStatus
{
    Succeeded,
    Replayed,
    Blocked,
    Conflict
}

public enum CareerReceiptSource
{
    SyntheticFixture,
    VerifiedLmu
}

/// <summary>Central capability guard. There is no public setter and no UI override path.</summary>
public sealed record CareerCapabilities(bool SettlementEnabled, bool LaunchAllowed, string SettlementDisabledReason)
{
    /// <summary>Separate dispatch-reservation capability.
    /// Internal init so no public caller can mint an enabled capability.</summary>
    public bool DispatchEnabled { get; internal init; }

    public static readonly CareerCapabilities Current = new(
        SettlementEnabled: false,
        LaunchAllowed: false,
        SettlementDisabledReason:
        "Dispatch and settlement are disabled in this isolated configuration.")
    {
        DispatchEnabled = false
    };

    /// <summary>Production dispatch and settlement. Exact mapping, ownership and evidence guards still apply.</summary>
    internal static readonly CareerCapabilities Production = Current with
    {
        DispatchEnabled = true,
        SettlementEnabled = true,
        SettlementDisabledReason = ""
    };

    /// <summary>Isolated test-only capability; never returned by the public production projection.</summary>
    internal static readonly CareerCapabilities IsolatedTest = Current with
    {
        DispatchEnabled = true
    };
}

public sealed record CareerSummary(
    CareerId CareerId,
    LicenseGrade Grade,
    decimal GradeScore,
    bool OwnershipConfirmed,
    bool SyntheticFixture,
    long Revision,
    AttemptId? ActiveAttemptId,
    EventId? ActiveEventId)
{
    public LMUPowerPack.Persistence.CareerEntry? Entry { get; init; }
    public double? ActiveAiDifficulty { get; init; }
    public int EarnedStars { get; init; }
    /// <summary>Current series round, when this career has a frozen multi-round plan.</summary>
    public CareerSeriesView? Series { get; init; }
    public string DisplayName => Entry?.Name ?? "Legacy profile · needs completion";
}

public sealed record CareerGoalView(
    StableGoalId GoalId,
    string Title,
    int Stars,
    GoalPredicate? Predicate,
    bool Claimed);

public sealed record CareerEventView(
    EventId EventId,
    string Title,
    EventType Type,
    LicenseGrade RequiredGrade,
    int StarsRequired,
    ImmutableArray<EventId> Prerequisites,
    StageRaceInfo? RaceInfo,
    ImmutableArray<CareerGoalView> Goals);

public sealed record CareerSessionView(
    SessionId SessionId,
    SessionKind Kind,
    string Status,
    string? EvidenceSha256 = null,
    long? EvidenceLength = null,
    string? Reason = null);

public sealed record CareerBindingView(
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    DateTime BoundAtUtc,
    string ContentSha256,
    ImmutableArray<CareerSessionView> Sessions);

public sealed record CareerExecutionView(
    AttemptId AttemptId,
    string RunId,
    DateTime RequestedAtUtc,
    bool Eligible,
    string SetupSha256,
    string? EligibilityFingerprint,
    string? LayoutKey,
    int? TurnCount,
    string? RequiredTrackData,
    string? RunStatus,
    string? CheckpointDetail,
    ImmutableArray<CareerSessionView> Sessions,
    long? NativeSessionId = null)
{
    public bool AwaitingResumeResult { get; init; }
    public bool ResumeResultRecorded { get; init; }
    public bool RequiresResumeEvidence { get; init; }
}

public sealed record CareerSeriesView(
    /// <summary>1-based index of the current (or just-completed) round.</summary>
    int RoundIndex,
    int RoundCount,
    /// <summary>Verified cumulative Grand Prix points for this attempt.</summary>
    int Points,
    string RoundTitle,
    string Venue,
    StageId StageId,
    ExecutionProfile Execution)
{
    /// <summary>
    /// Frozen exact machine mapping for this round, copied from the series plan. UI may resolve a
    /// reviewed car against <see cref="Execution"/>/<see cref="Dispatch"/> without reading the
    /// mutable content catalog.
    /// </summary>
    public DispatchProfile? Dispatch { get; init; }

    /// <summary>Locked series vehicle; every round of one formal attempt uses this car.</summary>
    public string LockedCarAssetId => Execution.CarAssetId;

    /// <summary>
    /// True only for the locked series car. The returned execution is the frozen round profile;
    /// no mutable content catalog is consulted. UI must reject a different car instead of
    /// silently mapping it.
    /// </summary>
    public bool TryForCar(string carAssetId, out ExecutionProfile execution)
    {
        execution = Execution;
        return !string.IsNullOrWhiteSpace(carAssetId)
            && string.Equals(carAssetId, Execution.CarAssetId, StringComparison.Ordinal);
    }
}

public sealed record CareerStageView(StageId StageId, ParticipationState Participation, ResultState Result);

public sealed record CareerResultView(EventId EventId, ResultState Result);

public sealed record CareerLedgerView(
    SessionId SessionId,
    SessionKind Kind,
    FactSource Source,
    int CornerCount,
    int XCount,
    int ActualX,
    int DnfExtraX,
    bool HasFinalDnf,
    string RecordSequence)
{
    public decimal? SafetyChange { get; init; }
    public int? SafetyGradeSteps { get; init; }
}

public sealed record CareerReceiptView(
    CareerReceiptSource Source,
    SessionId SessionId,
    SessionKind Kind,
    ResultState Result,
    ImmutableArray<StableGoalId> GoalsMet,
    string? RequestFingerprint,
    int EvidenceCount,
    string? EvidenceSummary,
    bool HasFinalDnf,
    int? ClassPosition,
    DateTime? SettledAtUtc)
{
    public AttemptId? AttemptId { get; init; }
    public EventId? EventId { get; init; }
    public string? RunId { get; init; }
    public DateTime? StartedAtUtc { get; init; }

    /// <summary>Frozen goal definitions and outcomes projected from the verified snapshot.
    /// Empty when the receipt has no race goal detail; never inferred from the current catalog.</summary>
    public ImmutableArray<CareerReceiptGoalDetail> GoalDetails { get; init; } = [];

    /// <summary>True only when the frozen binding and every referenced goal definition were found.
    /// Missing detail is displayed as unavailable, never as not-met or as a reward.</summary>
    public bool GoalDetailsAvailable { get; init; }
}

public enum CareerReceiptGoalStatus
{
    Unavailable,
    Met,
    NotMet,
    Unknown
}

public sealed record CareerReceiptGoalDetail(
    StableGoalId GoalId,
    string Title,
    int Stars,
    GoalPredicate? Predicate,
    CareerReceiptGoalStatus Status);

public sealed record CareerAuditView(
    string AuditId,
    AttemptId AttemptId,
    ResultState Outcome,
    string TerminalReceiptFingerprint,
    DateTime CompletedAtUtc);

public sealed record CareerReviewView(
    string ReviewId,
    SessionId SessionId,
    SessionKind Kind,
    OfficialReviewStatus Status,
    int IssueCount,
    int DecisionCount);

public sealed record CareerReviewDecisionView(
    string ReviewId,
    Guid RequestId,
    OfficialReviewDecisionKind Kind,
    string Reason,
    string EvidenceSummary,
    long ReviewVersion,
    DateTime AtUtc);

public sealed record CareerFinalityView(
    string FinalityId,
    SessionId SessionId,
    SessionKind Kind,
    string FinishStatus,
    bool FromResumeBranch,
    bool SafetyFactsReady,
    string EvidenceSha256,
    long EvidenceLength);

public sealed record CareerQualifyingEndView(
    string QualifyingEndId,
    AttemptId AttemptId,
    SessionId SessionId,
    string EvidenceSha256,
    long EvidenceLength,
    string Source,
    DateTime ObservedAtUtc);

public sealed record CareerLifecycleView(
    string State,
    string Reason,
    ImmutableArray<CareerQualifyingEndView> QualifyingEnds);

public sealed record CareerClosedSessionView(SessionId? SessionId, SessionKind Kind, string? EvidenceSha256,
    int? Position);
public sealed record CareerClosedAttemptView(AttemptId AttemptId, EventId EventId, string? RunId,
    DateTime StartedAtUtc, DateTime ClosedAtUtc, string Reason, ImmutableArray<CareerClosedSessionView> Sessions);

public sealed record CareerBestLapView(string TrackAssetId, string LayoutKey, string TrackName,
    string CarAssetId, string CarName, TimeSpan LapTime, SessionKind Kind, DateTime SettledAtUtc);

public sealed record CareerDetail(
    CareerSummary Summary,
    AiProfile? Ai,
    CareerEventView? CurrentEvent,
    ImmutableArray<CareerGoalView> CurrentGoals,
    CareerBindingView? Binding,
    CareerExecutionView? Execution,
    ImmutableArray<CareerStageView> Stages,
    ImmutableArray<CareerResultView> Results,
    ImmutableArray<CareerLedgerView> Ledger,
    ImmutableArray<CareerReceiptView> Receipts,
    ImmutableArray<CareerAuditView> Audits,
    ImmutableArray<CareerReviewView> Reviews,
    ImmutableArray<CareerReviewDecisionView> ReviewDecisions,
    ImmutableArray<CareerFinalityView> Finalities,
    CareerLifecycleView Lifecycle,
    ExecutionMapping DefaultExecutionMapping,
    ImmutableArray<string> DisabledReasons,
    ImmutableArray<CareerClosedAttemptView> ClosedAttempts = default)
{
    /// <summary>Current series round and accumulated points for this attempt.</summary>
    public CareerSeriesView? Series { get; init; }
    public ImmutableArray<CareerBestLapView> BestLaps { get; init; } = [];
}

public sealed record CareerWorkspace(
    OfficialContentAvailability Content,
    ImmutableArray<CareerSummary> Careers,
    CareerId? ActiveCareerId,
    CareerId? SelectedCareerId,
    CareerDetail? Selected,
    ImmutableArray<CareerEventView> Events,
    CareerCapabilities Capabilities,
    ImmutableArray<string> DisabledReasons);

public sealed record CareerOperationResult(
    CareerOperationStatus Status,
    string Reason,
    Guid RequestId,
    CareerId? CareerId,
    AttemptId? AttemptId,
    SessionId? SessionId,
    CareerWorkspace Workspace,
    LmuAvailabilitySnapshot? Availability = null,
    ExecutionMapping? Mapping = null,
    LmuRun? Run = null,
    QToRaceLifecycleProof? Lifecycle = null)
{
    public bool IsSuccess => Status is CareerOperationStatus.Succeeded or CareerOperationStatus.Replayed;
}

public sealed record CareerSaveSessionConfiguration(
    SessionKind Kind,
    string ExpectedScene,
    string ExpectedPlayerVehicleDisplay);

/// <summary>Explicit runtime values; no value is read from global LMU preferences.</summary>
public sealed record CareerDispatchConfiguration(
    string SaveRoot,
    string MappingProfileVersion,
    string ExpectedPlayerName,
    ReviewedMapping? ReviewedMapping,
    ImmutableArray<CareerSaveSessionConfiguration> Sessions);

public enum CareerReadinessState
{
    NoBinding,
    AwaitingDispatch,
    AwaitingEvidence,
    EvidenceCollected,
    SettlementBlocked
}

public sealed record CareerReadiness(
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId SessionId,
    SessionKind? Kind,
    CareerReadinessState State,
    bool SessionBound,
    bool EvidenceCollected,
    bool ReviewPresent,
    bool FinalityPresent,
    bool QualifyingEndPresent,
    bool SettlementBlocked,
    string Reason);
