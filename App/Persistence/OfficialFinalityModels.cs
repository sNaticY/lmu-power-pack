using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Version tags for the S3 finality/control layer. These are evidence-protocol versions, never
/// official LMU semantics and never an award authorization.
/// </summary>
internal static class OfficialFinalityVersions
{
    internal const string ProtocolVersion = "official-finality-v1";
    internal const string SaveControlVersion = "official-save-control-v1";
    internal const string ResumeObservationVersion = "official-resume-observation-v1";
    internal const string ResumeBranchVersion = "official-resume-branch-v1";
    internal const string NormalFinalityVersion = "official-normal-finality-v1";
    internal const string FinalDnfEvidenceLinkVersion = "official-finaldn-evidence-v1";
    internal const string SaveRulesVersion = "lmu-save-match-v1";
}

/// <summary>A frozen pre-dispatch save baseline entry. Paths are retained only for audit.</summary>
public sealed record OfficialSaveBaselineEntryRecord(
    string Name,
    string Category,
    string AbsolutePath,
    string Sha256,
    long Length,
    DateTimeOffset LastWriteTimeUtc);

/// <summary>
/// Pre-dispatch save baseline captured in the same reservation as the dispatch intent. An
/// incomplete baseline still permits a normal-finish decision but never SaveProgress/FinalDnf.
/// </summary>
public sealed record OfficialSaveBaselineRecord(
    string RootPath,
    DateTimeOffset CapturedAtUtc,
    ImmutableArray<OfficialSaveBaselineEntryRecord> Entries,
    string SetDigest,
    string RulesVersion,
    bool IsComplete,
    ImmutableArray<string> IssueCodes);

/// <summary>
/// Explicit caller-frozen save matching inputs for one scored session. Values are mapping policy,
/// not facts read back from the game; an absent/blank value blocks save matching.
/// </summary>
public sealed record OfficialSaveSessionMapping(
    SessionKind Kind,
    string ExpectedScene,
    string ExpectedPlayerVehicleDisplay,
    double ExpectedDurationMinutes,
    string? ExpectedCarAssetId = null);

/// <summary>Explicit per-layout mapping used by the resume evidence merger (never inferred).</summary>
public sealed record OfficialLayoutMapping(
    string LayoutKey,
    int TurnCount,
    string Source,
    string RulesVersion,
    string RequiredTrackData,
    string? TrackAssetId = null);

/// <summary>
/// Control inputs supplied to the eligible dispatch reservation. saveRoot, mapping and the
/// captured baseline are persisted atomically with the execution intent; they cannot be added to
/// an existing execution later.
/// </summary>
public sealed record OfficialExecutionControl(
    string SaveRoot,
    string MappingProfileVersion,
    string FrozenConfigDigest,
    ImmutableArray<OfficialSaveSessionMapping> Sessions,
    string ExpectedPlayerName,
    string ExpectedVehicleFile,
    OfficialLayoutMapping? Layout = null);

/// <summary>
/// Frozen qualification protocol attached to exactly one new execution reservation. It records
/// the save root, explicit mapping, layout policy and the pre-dispatch baseline. It is not proof
/// of save ownership and does not authorize rewards.
/// </summary>
public sealed record OfficialExecutionEligibility(
    string ProtocolVersion,
    string SaveRoot,
    string MappingProfileVersion,
    string FrozenConfigDigest,
    string ExpectedPlayerName,
    string ExpectedVehicleFile,
    OfficialSaveBaselineRecord Baseline,
    ImmutableArray<OfficialSaveSessionMapping> Sessions,
    OfficialLayoutMapping? Layout,
    string Fingerprint);

public enum OfficialSaveDecisionKind
{
    SaveProgress,
    FinalDnf
}

/// <summary>Persisted per-session matcher outcome. CanConfirmFinalDnf is still only a candidate gate.</summary>
public sealed record OfficialSaveMatchRecord(
    SessionId SessionId,
    SessionKind Kind,
    string Outcome,
    string Reason,
    bool CanSaveProgress,
    bool CanConfirmFinalDnf,
    string? MatchedName,
    string? MatchedSha256,
    long? MatchedLength,
    DateTimeOffset? MatchedWriteTimeUtc,
    double? SessionElapsedTime,
    string? MatchFingerprint,
    string? SnapshotDigest,
    string? BaselineFingerprint,
    ImmutableArray<string> IssueCodes);

/// <summary>Audit record of one read-only save scan; it is not a save decision.</summary>
public sealed record OfficialSaveRefreshRecord(
    Guid RequestId,
    string RefreshId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    string SaveRoot,
    string ScanStatus,
    DateTimeOffset ScannedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string SetDigest,
    bool BaselineComplete,
    string BaselineFingerprint,
    string MappingProfileVersion,
    string FrozenConfigDigest,
    ImmutableArray<OfficialSaveMatchRecord> Matches,
    ImmutableArray<string> IssueCodes,
    DateTime CreatedAtUtc);

/// <summary>
/// Idempotency receipt for an explicit SaveProgress or FinalDnf decision. SaveProgress only
/// retains a pause/save reference; FinalDnf is the user-confirmed finality path and never
/// fabricates safety facts.
/// </summary>
public sealed record OfficialSaveDecisionRecord(
    Guid RequestId,
    string DecisionId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId SessionId,
    SessionKind Kind,
    OfficialSaveDecisionKind Decision,
    string RefreshId,
    string? SaveName,
    string? SavePath,
    string? SaveSha256,
    long? SaveLength,
    DateTimeOffset? SaveWriteTimeUtc,
    double? SessionElapsedTime,
    string MatchFingerprint,
    string Reason,
    DateTime DecidedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EvidenceLinkVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewSubjectFingerprint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReviewVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EvidenceSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? EvidenceLength = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeBranchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeDerivationDigest = null);

public sealed record OfficialResultBaselineEntryRecord(
    string Name,
    string AbsolutePath,
    string Sha256,
    long Length,
    DateTimeOffset LastWriteTimeUtc);

/// <summary>Results-directory observation lower bound frozen before any resume capture.</summary>
public sealed record OfficialResumeObservationRecord(
    Guid RequestId,
    string ObservationId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId SessionId,
    SessionKind Kind,
    string ResultsRoot,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset BaselineCapturedAtUtc,
    string BaselineDigest,
    ImmutableArray<OfficialResultBaselineEntryRecord> Baseline,
    ImmutableArray<string> IssueCodes,
    DateTime CreatedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LmuArchivedEvidence? OriginalEvidence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SaveDecisionId { get; init; }
}

public sealed record OfficialResumeEvidenceRefRecord(
    string Sha256,
    long Length,
    int Sequence,
    bool IsTerminal);

public sealed record OfficialResumeCheckpointRecord(
    string SaveHash,
    double SessionElapsedTime,
    string ParentEvidenceSha256,
    string ChildEvidenceSha256);

/// <summary>
/// Persisted selected resume branch. Evidence is stored in linear order; the terminal reference
/// is the last one. SafetyFactsReady only means the pure merge produced P1 records, never that
/// settlement or rewards are authorized.
/// </summary>
public sealed record OfficialResumeBranchRecord(
    Guid RequestId,
    string BranchId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId SessionId,
    SessionKind Kind,
    string ObservationId,
    string DerivationDigest,
    string LeafSha256,
    long LeafLength,
    ImmutableArray<OfficialResumeEvidenceRefRecord> Evidence,
    ImmutableArray<OfficialResumeCheckpointRecord> Checkpoints,
    ImmutableArray<string> SaveDecisionIds,
    bool SafetyFactsReady,
    int TerminalLaps,
    int? TerminalCompletedLaps,
    ImmutableArray<string> IssueCodes,
    DateTime CapturedAtUtc);

/// <summary>A stored normal-finish finality decision. It never writes a ledger or a reward.</summary>
public sealed record OfficialNormalFinalityRecord(
    Guid RequestId,
    string FinalityId,
    string RequestFingerprint,
    CareerId CareerId,
    AttemptId AttemptId,
    EventId EventId,
    SessionId SessionId,
    SessionKind Kind,
    string EvidenceSha256,
    long EvidenceLength,
    string FinishStatus,
    bool FromResumeBranch,
    string? BranchId,
    string? DerivationDigest,
    bool SafetyFactsReady,
    string RulesVersion,
    DateTime AssessedAtUtc);

/// <summary>Independent S3 state; deliberately separate from reviews, settlements and the safety ledger.</summary>
internal sealed record OfficialFinalityState(
    ImmutableArray<OfficialSaveRefreshRecord> Refreshes,
    ImmutableArray<OfficialSaveDecisionRecord> SaveDecisions,
    ImmutableArray<OfficialResumeObservationRecord> Observations,
    ImmutableArray<OfficialResumeBranchRecord> Branches,
    ImmutableArray<OfficialNormalFinalityRecord> Finalities)
{
    internal static OfficialFinalityState Empty { get; } = new([], [], [], [], []);

    internal OfficialResumeObservationRecord? CurrentObservationFor(SessionId sessionId)
    {
        var decision = SaveDecisions.LastOrDefault(d => d.SessionId == sessionId);
        if (decision?.Decision != OfficialSaveDecisionKind.SaveProgress) return null;
        var observation = Observations.LastOrDefault(o => o.SessionId == sessionId);
        return observation is not null && (observation.SaveDecisionId == decision.DecisionId
            || observation.SaveDecisionId is null && SaveDecisions.Count(d => d.SessionId == sessionId) == 1)
            ? observation : null;
    }

    internal OfficialResumeBranchRecord? CurrentBranchFor(SessionId sessionId) =>
        CurrentObservationFor(sessionId) is { } observation
            ? Branches.LastOrDefault(b => b.SessionId == sessionId && b.ObservationId == observation.ObservationId)
            : null;

    internal bool IsCurrentLoad(OfficialConfirmedSaveLoad load) =>
        CurrentObservationFor(load.SessionId)?.ObservationId == load.ObservationId
        && SaveDecisions.LastOrDefault(d => d.SessionId == load.SessionId)?.SaveSha256 == load.SaveSha256;

    internal bool HasState =>
        !Refreshes.IsDefaultOrEmpty || !SaveDecisions.IsDefaultOrEmpty || !Observations.IsDefaultOrEmpty
        || !Branches.IsDefaultOrEmpty || !Finalities.IsDefaultOrEmpty;

    internal bool HasAnyReceipt(Guid requestId) =>
        Refreshes.Any(r => r.RequestId == requestId) || SaveDecisions.Any(r => r.RequestId == requestId)
        || Observations.Any(r => r.RequestId == requestId) || Branches.Any(r => r.RequestId == requestId)
        || Finalities.Any(r => r.RequestId == requestId);
}

internal static class OfficialFinalityFingerprints
{
    internal static string Eligibility(OfficialExecutionEligibility value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.ProtocolVersion, value.SaveRoot, value.MappingProfileVersion, value.FrozenConfigDigest,
            value.ExpectedPlayerName, value.ExpectedVehicleFile, value.Baseline, value.Sessions, value.Layout
        });

    internal static string Refresh(OfficialSaveRefreshRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.CareerId, value.AttemptId, value.SaveRoot, value.ScanStatus, value.ScannedAtUtc,
            value.CompletedAtUtc, value.SetDigest, value.BaselineComplete, value.BaselineFingerprint,
            value.MappingProfileVersion, value.FrozenConfigDigest, value.Matches, value.IssueCodes
        });

    internal static string RefreshRequest(CareerId careerId, AttemptId attemptId) =>
        OfficialCareerStore.PayloadFingerprint(new { Kind = "SaveRefresh", careerId, attemptId });

    internal static string SaveDecision(OfficialSaveDecisionRecord value)
    {
        if (value.EvidenceLinkVersion is null && value.ReviewId is null
            && value.ReviewSubjectFingerprint is null && value.ReviewVersion is null
            && value.EvidenceSha256 is null && value.EvidenceLength is null
            && value.ResumeBranchId is null && value.ResumeDerivationDigest is null)
            // Legacy decisions keep their exact previous payload.
            return OfficialCareerStore.PayloadFingerprint(new
            {
                value.CareerId, value.AttemptId, value.SessionId, value.Kind, value.Decision, value.RefreshId,
                value.SaveName, value.SavePath, value.SaveSha256, value.SaveLength, value.SaveWriteTimeUtc,
                value.SessionElapsedTime, value.MatchFingerprint, value.Reason
            });

        if (value.ResumeBranchId is null && value.ResumeDerivationDigest is null)
            // Linked decisions from attempt2 keep the same payload when they are not resumed.
            return OfficialCareerStore.PayloadFingerprint(new
            {
                value.CareerId, value.AttemptId, value.SessionId, value.Kind, value.Decision, value.RefreshId,
                value.SaveName, value.SavePath, value.SaveSha256, value.SaveLength, value.SaveWriteTimeUtc,
                value.SessionElapsedTime, value.MatchFingerprint, value.Reason, value.EvidenceLinkVersion,
                value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
                value.EvidenceSha256, value.EvidenceLength
            });

        return OfficialCareerStore.PayloadFingerprint(new
        {
            value.CareerId, value.AttemptId, value.SessionId, value.Kind, value.Decision, value.RefreshId,
            value.SaveName, value.SavePath, value.SaveSha256, value.SaveLength, value.SaveWriteTimeUtc,
            value.SessionElapsedTime, value.MatchFingerprint, value.Reason, value.EvidenceLinkVersion,
            value.ReviewId, value.ReviewSubjectFingerprint, value.ReviewVersion,
            value.EvidenceSha256, value.EvidenceLength, value.ResumeBranchId, value.ResumeDerivationDigest
        });
    }

    internal static string SaveDecisionRequest(CareerId careerId, AttemptId attemptId, SessionId sessionId,
        OfficialSaveDecisionKind decision, string refreshId) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            Kind = "SaveDecision", careerId, attemptId, sessionId, Decision = decision, refreshId
        });

    internal static string Observation(OfficialResumeObservationRecord value)
    {
        var baseline = value.OriginalEvidence is null ? LegacyObservation(value)
            : OfficialCareerStore.PayloadFingerprint(new { Baseline = LegacyObservation(value), value.OriginalEvidence });
        return value.SaveDecisionId is null ? baseline
            : OfficialCareerStore.PayloadFingerprint(new { Baseline = baseline, value.SaveDecisionId });
    }

    private static string LegacyObservation(OfficialResumeObservationRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.CareerId, value.AttemptId, value.SessionId, value.Kind, value.ResultsRoot,
            value.StartedAtUtc, value.BaselineCapturedAtUtc, value.BaselineDigest, value.Baseline,
            value.IssueCodes
        });

    internal static string ObservationRequest(CareerId careerId, AttemptId attemptId, SessionId sessionId) =>
        OfficialCareerStore.PayloadFingerprint(new { Kind = "ResumeObservation", careerId, attemptId, sessionId });

    internal static string Branch(OfficialResumeBranchRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.CareerId, value.AttemptId, value.SessionId, value.Kind, value.ObservationId,
            value.DerivationDigest, value.LeafSha256, value.LeafLength, value.Evidence, value.Checkpoints,
            value.SaveDecisionIds, value.SafetyFactsReady, value.TerminalLaps,
            value.TerminalCompletedLaps, value.IssueCodes
        });

    internal static string BranchRequest(CareerId careerId, AttemptId attemptId, SessionId sessionId,
        string observationId) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            Kind = "ResumeCapture", careerId, attemptId, sessionId, observationId
        });

    internal static string Finality(OfficialNormalFinalityRecord value) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            value.CareerId, value.AttemptId, value.EventId, value.SessionId, value.Kind,
            value.EvidenceSha256, value.EvidenceLength, value.FinishStatus, value.FromResumeBranch,
            value.BranchId, value.DerivationDigest, value.SafetyFactsReady, value.RulesVersion
        });

    internal static string FinalityRequest(CareerId careerId, AttemptId attemptId, SessionId sessionId) =>
        OfficialCareerStore.PayloadFingerprint(new { Kind = "NormalFinality", careerId, attemptId, sessionId });

    internal static string ResultBaselineDigest(IEnumerable<OfficialResultBaselineEntryRecord> entries) =>
        OfficialCareerStore.PayloadFingerprint(entries
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new { e.Name, e.Sha256, e.Length, e.LastWriteTimeUtc }).ToArray());
}
