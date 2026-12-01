using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Version tags for the verified settlement envelope. These are on-disk protocol versions, not LMU
/// semantics. The envelope is optional and omitted for legacy/synthetic snapshots.
/// </summary>
internal static class OfficialVerifiedVersions
{
    internal const string Envelope = "official-verified-v1";
    internal const string Receipt = "official-verified-receipt-v1";
    internal const string ReceiptV2 = "official-verified-receipt-v2";
    internal const string QualifyingEnd = "official-qualifying-end-v1";
    internal const string CompletedAttempt = "official-completed-attempt-v1";
    internal const string ClosedAttempt = "official-closed-attempt-v1";
    internal const string QualifyingLifecycleSource = "lmu-lifecycle-v1";
}

/// <summary>Explicit lifecycle observation captured for a qualifying session. XML finish alone is
/// not this proof; a capture integration must supply the typed transition.</summary>
internal enum OfficialQualifyingTransition
{
    QualifyingToRace = 0
}

internal enum OfficialVerifiedFinalityProofKind
{
    NormalFinality = 0,
    FinalDnf = 1
}

/// <summary>Exact verified archive identity retained in a receipt. Paths are not part of identity.</summary>
internal sealed record OfficialVerifiedEvidenceRef(string Sha256, long Length, string ReaderVersion);

/// <summary>One evaluated frozen goal. Unknown is never stored: an unknown goal blocks mutation.</summary>
internal sealed record OfficialVerifiedGoalOutcome(
    StableGoalId GoalId,
    GoalPredicate Predicate,
    string Status,
    string Reason,
    int? ClassPosition);

/// <summary>
/// Independent finality reference retained with a verified receipt. Normal finality points at the
/// stored S3 record; DNF points at the stored human FinalDnf decision. Neither is inferred from XML.
/// </summary>
internal sealed record OfficialVerifiedFinalityProof(
    OfficialVerifiedFinalityProofKind Kind,
    string ProofId,
    string EvidenceSha256,
    long EvidenceLength,
    string FinishStatus,
    bool SafetyFactsReady,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BranchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DerivationDigest = null);

/// <summary>
/// Production verified settlement receipt. Source is explicit and mandatory so a persisted receipt
/// can never be reinterpreted as synthetic. The fingerprint covers every stable field except the
/// correlation RequestId and wall-clock settlement time.
/// </summary>
internal sealed record OfficialVerifiedSettlementReceipt(
    string Version,
    Guid RequestId,
    string RequestFingerprint,
    FactSource Source,
    CareerId CareerId,
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    SessionId SessionId,
    SessionKind Kind,
    string RulesVersion,
    string ContentSha256,
    string SetupSha256,
    string ExecutionFingerprint,
    string ReviewId,
    string ReviewSubjectFingerprint,
    long ReviewVersion,
    ImmutableArray<OfficialVerifiedEvidenceRef> Evidence,
    string FactsDigest,
    ImmutableArray<SafetyRecord> SafetyRecords,
    bool HasFinalDnf,
    bool RaceFinished,
    int? ClassPosition,
    ImmutableArray<OfficialVerifiedGoalOutcome> Goals,
    ImmutableArray<StableGoalId> GoalsMet,
    ResultState Result,
    DateTime SettledAtUtc,
    ImmutableArray<OfficialSessionBinding> RequiredSessions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? QualifyingReceiptId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    OfficialVerifiedFinalityProof? FinalityProof = null,
    /// <summary>Verified series points for this round; absent on legacy single-event receipts.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ChampionshipPoints = null,
    /// <summary>
    /// Durable measurement facts for v2 receipts. Absent on v1 receipts, whose exact fingerprint
    /// and facts digest remain unchanged. A missing optional measurement is retained as null and
    /// can only leave that individual goal Unknown.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    OfficialVerifiedGoalFacts? GoalFacts = null);

/// <summary>
/// Distinct persisted qualifying-completion observation bound to the exact attempt/session/evidence
/// and the frozen execution eligibility. It is not a final Race result and never by itself awards
/// stars or finality.
/// </summary>
internal sealed record OfficialQualifyingEndRecord(
    string Version,
    Guid RequestId,
    string QualifyingEndId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId SessionId,
    SessionKind Kind,
    string ExecutionFingerprint,
    string EvidenceSha256,
    long EvidenceLength,
    string ReaderVersion,
    OfficialQualifyingTransition Transition,
    string Source,
    DateTime ObservedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeBranchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeDerivationDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    OfficialQToRaceLifecycleRecord? Lifecycle = null);

/// <summary>
/// Terminal attempt audit. It retains the original frozen binding, execution/eligibility and the
/// complete independent S3 finality state after the active fields are cleared. AuditId is the
/// content digest of this archived context + terminal receipt.
/// </summary>
internal sealed record OfficialCompletedAttemptRecord(
    string Version,
    Guid RequestId,
    string AuditId,
    CareerId CareerId,
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    ResultState Outcome,
    string TerminalReceiptFingerprint,
    OfficialAttemptBinding OriginalBinding,
    OfficialRunExecution OriginalExecution,
    OfficialFinalityState OriginalFinality,
    DateTime CompletedAtUtc);

/// <summary>Preserved, explicitly closed attempt. Not a finish, DNF or settlement receipt.</summary>
internal sealed record OfficialClosedAttemptRecord(string Version, Guid RequestId, string AuditId,
    CareerId CareerId, EventId EventId, AttemptId AttemptId, StageId StageId, string Reason,
    OfficialAttemptBinding OriginalBinding, OfficialRunExecution? OriginalExecution,
    OfficialFinalityState OriginalFinality, DateTime ClosedAtUtc);

/// <summary>Versioned creation provenance; AI is what was actually authored at creation, not a
/// projection-time fallback. No ownership assets are implied.</summary>
internal sealed record OfficialCareerCreationRecord(
    string Version,
    Guid RequestId,
    CareerId CareerId,
    string ContentVersion,
    string RulesVersion,
    string AiSource,
    int AiInitialValue,
    int AiEventDelta,
    int AiEffectiveValue,
    int AiMinimum,
    int AiMaximum,
    DateTime CreatedAtUtc,
    string Fingerprint);

/// <summary>Persisted exact-context correlation for one successful create/enroll/dispatch request.</summary>
internal sealed record OfficialOperationRecord(
    string Version,
    Guid RequestId,
    string Kind,
    string ContextFingerprint,
    CareerId CareerId,
    AttemptId? AttemptId,
    DateTime CreatedAtUtc,
    string Fingerprint);

/// <summary>Atomic admission proof retained with the binding/execution. It never becomes a
/// permanent ownership flag; it records what a specific read reported for this exact request.</summary>
internal sealed record OfficialAdmissionRecord(
    string Version,
    Guid RequestId,
    string Purpose,
    CareerId CareerId,
    AttemptId? AttemptId,
    EventId EventId,
    string SeasonId,
    string TrackAssetId,
    string CarAssetId,
    string ContentSha256,
    string RequestFingerprint,
    string ProviderVersion,
    string Source,
    string Label,
    DateTimeOffset CapturedAtUtc,
    ImmutableArray<string> ReadDigests,
    string Fingerprint,
    /// <summary>Round identity for a series admission; absent on legacy single-event records.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StageId? StageId = null);

/// <summary>Ordered trusted Q→Race observations retained with the qualifying-end proof.</summary>
internal sealed record OfficialQToRaceLifecycleRecord(
    string Version,
    string Source,
    string QualifyingToken,
    DateTimeOffset QualifyingAtUtc,
    string QualifyingDigest,
    string RaceToken,
    DateTimeOffset RaceAtUtc,
    string RaceDigest,
    DateTimeOffset ExecutionStartedAtUtc,
    SessionId QualifyingSession,
    SessionId RaceSession,
    string ExecutionRunId,
    string ExecutionFingerprint,
    string Fingerprint);

/// <summary>Nullable schema-2 verified envelope. Legacy synthetic settlements remain in their own
/// array and are never mixed into this state.</summary>
internal sealed record OfficialBestLapRecord(
    CareerId CareerId, AttemptId AttemptId, SessionId SessionId, SessionKind Kind,
    string TrackAssetId, string LayoutKey, string TrackName,
    string CarAssetId, string CarName, TimeSpan LapTime, DateTime SettledAtUtc);

internal sealed record OfficialVerifiedState(
    string Version,
    ImmutableArray<OfficialVerifiedSettlementReceipt> Receipts,
    ImmutableArray<OfficialQualifyingEndRecord> QualifyingEnds,
    ImmutableArray<OfficialCompletedAttemptRecord> CompletedAttempts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    OfficialCareerCreationRecord? Creation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ImmutableArray<OfficialOperationRecord>? Operations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ImmutableArray<OfficialAdmissionRecord>? Admissions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ImmutableArray<OfficialClosedAttemptRecord>? ClosedAttempts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ImmutableArray<OfficialBestLapRecord>? BestLaps = null)
{
    internal bool HasState =>
        !Receipts.IsDefaultOrEmpty || !QualifyingEnds.IsDefaultOrEmpty || !CompletedAttempts.IsDefaultOrEmpty
        || Creation is not null || Operations is { IsDefaultOrEmpty: false }
        || Admissions is { IsDefaultOrEmpty: false } || ClosedAttempts is { IsDefaultOrEmpty: false }
        || BestLaps is { IsDefaultOrEmpty: false };
}

internal static class OfficialVerifiedFingerprints
{
    internal static string Receipt(OfficialVerifiedSettlementReceipt value) => value.Version switch
    {
        OfficialVerifiedVersions.Receipt => ReceiptV1(value),
        OfficialVerifiedVersions.ReceiptV2 => ReceiptV2(value),
        _ => throw new InvalidOperationException($"Unsupported receipt version '{value.Version}'.")
    };

    /// <summary>Frozen legacy shape, including the null points branch. Never edit.</summary>
    private static string ReceiptV1(OfficialVerifiedSettlementReceipt value) =>
        value.ChampionshipPoints is null
            ? OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.Source, value.CareerId, value.EventId, value.AttemptId, value.StageId,
                value.SessionId, value.Kind, value.RulesVersion, value.ContentSha256, value.SetupSha256,
                value.ExecutionFingerprint, value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
                value.Evidence,
                value.FactsDigest, value.SafetyRecords, value.HasFinalDnf, value.RaceFinished,
                value.ClassPosition, value.Goals, value.GoalsMet, value.Result, value.RequiredSessions,
                value.QualifyingReceiptId, value.FinalityProof
            })
            : OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.Source, value.CareerId, value.EventId, value.AttemptId, value.StageId,
                value.SessionId, value.Kind, value.RulesVersion, value.ContentSha256, value.SetupSha256,
                value.ExecutionFingerprint, value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
                value.Evidence,
                value.FactsDigest, value.SafetyRecords, value.HasFinalDnf, value.RaceFinished,
                value.ClassPosition, value.Goals, value.GoalsMet, value.Result, value.RequiredSessions,
                value.QualifyingReceiptId, value.FinalityProof, value.ChampionshipPoints
            });

    /// <summary>v2 covers the durable measurement facts; optional nulls stay omitted.</summary>
    private static string ReceiptV2(OfficialVerifiedSettlementReceipt value) =>
        value.ChampionshipPoints is null
            ? OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.Source, value.CareerId, value.EventId, value.AttemptId, value.StageId,
                value.SessionId, value.Kind, value.RulesVersion, value.ContentSha256, value.SetupSha256,
                value.ExecutionFingerprint, value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
                value.Evidence,
                value.FactsDigest, value.SafetyRecords, value.HasFinalDnf, value.RaceFinished,
                value.ClassPosition, value.Goals, value.GoalsMet, value.Result, value.RequiredSessions,
                value.QualifyingReceiptId, value.FinalityProof, value.GoalFacts
            })
            : OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.Source, value.CareerId, value.EventId, value.AttemptId, value.StageId,
                value.SessionId, value.Kind, value.RulesVersion, value.ContentSha256, value.SetupSha256,
                value.ExecutionFingerprint, value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
                value.Evidence,
                value.FactsDigest, value.SafetyRecords, value.HasFinalDnf, value.RaceFinished,
                value.ClassPosition, value.Goals, value.GoalsMet, value.Result, value.RequiredSessions,
                value.QualifyingReceiptId, value.FinalityProof, value.GoalFacts, value.ChampionshipPoints
            });

    internal static string QualifyingEnd(OfficialQualifyingEndRecord value)
    {
        if (value.ResumeBranchId is null && value.ResumeDerivationDigest is null && value.Lifecycle is null)
            return OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.CareerId, value.AttemptId, value.SessionId, value.Kind,
                value.ExecutionFingerprint, value.EvidenceSha256, value.EvidenceLength, value.ReaderVersion,
                value.Transition, value.Source, value.ObservedAtUtc
            });
        return OfficialCareerStore.PayloadFingerprint(new
        {
            value.Version, value.CareerId, value.AttemptId, value.SessionId, value.Kind,
            value.ExecutionFingerprint, value.EvidenceSha256, value.EvidenceLength, value.ReaderVersion,
            value.Transition, value.Source, value.ObservedAtUtc, value.ResumeBranchId,
            value.ResumeDerivationDigest, value.Lifecycle
        });
    }

    internal static string Creation(OfficialCareerCreationRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.Version, value.RequestId, value.CareerId, value.ContentVersion, value.RulesVersion,
            value.AiSource, value.AiInitialValue, value.AiEventDelta, value.AiEffectiveValue,
            value.AiMinimum, value.AiMaximum, value.CreatedAtUtc
        });

    internal static string Operation(OfficialOperationRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.Version, value.RequestId, value.Kind, value.ContextFingerprint, value.CareerId,
            value.AttemptId, value.CreatedAtUtc
        });

    internal static string Admission(OfficialAdmissionRecord value) =>
        value.StageId is null
            ? OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.RequestId, value.Purpose, value.CareerId, value.AttemptId,
                value.EventId, value.SeasonId, value.TrackAssetId, value.CarAssetId, value.ContentSha256,
                value.RequestFingerprint, value.ProviderVersion, value.Source, value.Label,
                value.CapturedAtUtc, value.ReadDigests
            })
            : OfficialCareerStore.PayloadFingerprint(new
            {
                value.Version, value.RequestId, value.Purpose, value.CareerId, value.AttemptId,
                value.EventId, value.SeasonId, value.TrackAssetId, value.CarAssetId, value.ContentSha256,
                value.RequestFingerprint, value.ProviderVersion, value.Source, value.Label,
                value.CapturedAtUtc, value.ReadDigests, value.StageId
            });

    /// <summary>Stage is part of the issued admission request for a series; legacy records omit it.</summary>
    internal static string AdmissionRequest(string purpose, Guid requestId, string seasonId,
        string trackAssetId, string carAssetId, string contentSha256, StageId? stageId = null) =>
        stageId is null
            ? OfficialCareerStore.PayloadFingerprint(new
            {
                Purpose = purpose, RequestId = requestId, SeasonId = seasonId,
                TrackAssetId = trackAssetId, CarAssetId = carAssetId, ContentSha256 = contentSha256
            })
            : OfficialCareerStore.PayloadFingerprint(new
            {
                Purpose = purpose, RequestId = requestId, SeasonId = seasonId,
                TrackAssetId = trackAssetId, CarAssetId = carAssetId, ContentSha256 = contentSha256,
                StageId = stageId
            });

    internal static string Lifecycle(OfficialQToRaceLifecycleRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.Version, value.Source, value.QualifyingToken, value.QualifyingAtUtc,
            value.QualifyingDigest, value.RaceToken, value.RaceAtUtc, value.RaceDigest,
            value.ExecutionStartedAtUtc, value.QualifyingSession, value.RaceSession,
            value.ExecutionRunId, value.ExecutionFingerprint
        });

    internal static string CompletedAttempt(OfficialCompletedAttemptRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.Version, value.CareerId, value.EventId, value.AttemptId, value.StageId, value.Outcome,
            value.TerminalReceiptFingerprint, value.OriginalBinding, value.OriginalExecution,
            value.OriginalFinality, value.CompletedAtUtc
        });

    internal static string FactsDigest(
        SessionKind kind, ImmutableArray<SafetyRecord> records, bool hasFinalDnf,
        bool raceFinished, int? classPosition, OfficialVerifiedGoalFacts? goalFacts = null) =>
        goalFacts is null
            ? OfficialSettlementFingerprints.FactsDigest(
                kind, records, hasFinalDnf, raceFinished, classPosition, FactSource.VerifiedLmu)
            : OfficialCareerStore.PayloadFingerprint(new
            {
                Kind = kind,
                Source = FactSource.VerifiedLmu,
                RecordSequence = OfficialSettlementFingerprints.RecordSequence(records),
                HasFinalDnf = hasFinalDnf,
                RaceFinished = raceFinished,
                ClassPosition = classPosition,
                GoalFacts = goalFacts
            });
}
