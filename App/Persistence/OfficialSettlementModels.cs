using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

public enum SyntheticGoalPredicateKind { Finished, ClassPositionAtMost }

/// <summary>
/// Explicit executable predicate for a synthetic goal. Authored goal titles are never interpreted:
/// every authored goal id must be mapped before collection, and only these two executable shapes
/// are accepted. ClassPosition is a class position (not an overall position).
/// </summary>
public sealed record SyntheticGoalPredicate(SyntheticGoalPredicateKind Kind, int? ClassPosition = null);

public sealed record SyntheticGoalBinding(StableGoalId GoalId, SyntheticGoalPredicate Predicate);

/// <summary>Frozen before collection; retained while the attempt is active as the audit trail of
/// the predicates used by the synthetic settlement harness.</summary>
public sealed record OfficialSyntheticGoalPlan(
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    string ContentSha256,
    ImmutableArray<SyntheticGoalBinding> Goals,
    string Fingerprint);

/// <summary>
/// One committed per-session settlement. This is also the idempotency receipt: RequestId is a
/// caller correlation id, while RequestFingerprint is the actual settlement identity (paths and
/// RunIds are deliberately excluded). No public API can write this type.
/// </summary>
public sealed record OfficialSettlementRecord(
    Guid RequestId,
    string RequestFingerprint,
    CareerId CareerId,
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    SessionId SessionId,
    SessionKind Kind,
    string RulesVersion,
    string ContentSha256,
    string SetupSha256,
    string ReviewId,
    string ReviewSubjectFingerprint,
    long ReviewVersion,
    ImmutableArray<OfficialReviewEvidence> Evidence,
    string FactsDigest,
    ImmutableArray<SafetyRecord> SafetyRecords,
    bool HasFinalDnf,
    bool RaceFinished,
    int? ClassPosition,
    ImmutableArray<SyntheticGoalBinding> GoalPlan,
    string GoalPlanFingerprint,
    ImmutableArray<StableGoalId> GoalsMet,
    ResultState Result,
    DateTime SettledAtUtc,
    ImmutableArray<OfficialSessionBinding> RequiredSessions = default);

/// <summary>
/// Canonical hashes shared by the synthetic harness and the store validator. Paths, timestamps and
/// technical RunIds are intentionally absent from settlement identity.
/// </summary>
internal static class OfficialSettlementFingerprints
{
    internal static string RecordSequence(ImmutableArray<SafetyRecord> records) =>
        records.IsDefault ? "" : string.Concat(records.Select(r => r.Kind == SafetyRecordKind.Corner ? 'C' : 'X'));

    internal static SessionFingerprint SafetyFingerprint(
        SessionKind kind, ImmutableArray<SafetyRecord> records, bool hasFinalDnf, FactSource source,
        bool isPrivateQualifying = false) => new()
    {
        Kind = kind,
        Source = source,
        RecordSequence = RecordSequence(records),
        HasFinalDnf = hasFinalDnf,
        IsPrivateQualifying = isPrivateQualifying
    };

    internal static string FactsDigest(
        SessionKind kind, ImmutableArray<SafetyRecord> records, bool hasFinalDnf,
        bool raceFinished, int? classPosition, FactSource source) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            Kind = kind,
            Source = source,
            RecordSequence = RecordSequence(records),
            HasFinalDnf = hasFinalDnf,
            RaceFinished = raceFinished,
            ClassPosition = classPosition
        });

    internal static string GoalPlanFingerprint(
        EventId eventId, AttemptId attemptId, StageId stageId, string contentSha256,
        ImmutableArray<SyntheticGoalBinding> goals) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            EventId = eventId,
            AttemptId = attemptId,
            StageId = stageId,
            ContentSha256 = contentSha256,
            Goals = OrderedGoals(goals)
        });

    internal static string RequestFingerprint(
        CareerId careerId, EventId eventId, AttemptId attemptId, StageId stageId,
        SessionId sessionId, SessionKind kind, string rulesVersion, string contentSha256,
        string setupSha256, string reviewId, string reviewSubjectFingerprint, long reviewVersion,
        ImmutableArray<string> evidenceFingerprints, string factsDigest,
        ImmutableArray<SyntheticGoalBinding> goalPlan, string goalPlanFingerprint,
        ImmutableArray<OfficialSessionBinding> requiredSessions) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            CareerId = careerId,
            EventId = eventId,
            AttemptId = attemptId,
            StageId = stageId,
            SessionId = sessionId,
            Kind = kind,
            RulesVersion = rulesVersion,
            ContentSha256 = contentSha256,
            SetupSha256 = setupSha256,
            ReviewId = reviewId,
            ReviewSubjectFingerprint = reviewSubjectFingerprint,
            ReviewVersion = reviewVersion,
            EvidenceFingerprints = evidenceFingerprints.IsDefault ? [] : evidenceFingerprints.ToArray(),
            FactsDigest = factsDigest,
            GoalPlan = OrderedGoals(goalPlan),
            GoalPlanFingerprint = goalPlanFingerprint,
            RequiredSessions = requiredSessions.IsDefault ? [] : requiredSessions.ToArray()
        });

    internal static SyntheticGoalBinding[] OrderedGoals(ImmutableArray<SyntheticGoalBinding> goals) =>
        goals.IsDefault
            ? []
            : goals.OrderBy(g => g.GoalId.Value, StringComparer.Ordinal).ToArray();

    internal static bool ValidPredicate(SyntheticGoalPredicate? predicate) => predicate switch
    {
        { Kind: SyntheticGoalPredicateKind.Finished, ClassPosition: null } => true,
        { Kind: SyntheticGoalPredicateKind.ClassPositionAtMost, ClassPosition: >= 1 and <= 99 } => true,
        _ => false
    };
}
