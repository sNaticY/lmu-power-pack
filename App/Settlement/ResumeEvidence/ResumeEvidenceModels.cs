using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;

namespace LMUPowerPack.Settlement.ResumeEvidence;

/// <summary>
/// Explicit caller-frozen identity for one selected resume branch. This is product/context binding,
/// not proof that the save or evidence belongs to a career until S3 verifies it.
/// </summary>
internal sealed record ResumeEvidenceIdentity(
    string AttemptId,
    string SessionId,
    SessionKind Kind,
    string PlayerName,
    string VehicleId,
    string TrackData,
    TrackLayoutFacts Layout);

/// <summary>Parent -> child save checkpoint. Time is a finite, non-negative session elapsed value.</summary>
internal sealed record ResumeCheckpointReference(string SaveHash, double SessionElapsedTime);

/// <summary>
/// One evidence segment in the caller-selected linear branch. The first segment has no incoming
/// checkpoint; every later segment must carry the checkpoint from its immediate parent.
/// </summary>
internal sealed record ResumeEvidenceSegment(
    RealSessionObservation Observation,
    ResumeCheckpointReference? FromPreviousCheckpoint);

internal enum ResumeEvidenceIssue
{
    InvalidIdentity,
    EmptyEvidence,
    UnsupportedReaderVersion,
    IdentityMismatch,
    EvidenceConflict,
    MissingCheckpoint,
    UnexpectedCheckpoint,
    InvalidCheckpointTime,
    BranchConflict,
    InheritedEventMismatch,
    UnresolvedEventTime
}

/// <summary>One unique evidence reference in selected-branch order; the terminal reference is last.</summary>
internal sealed record ResumeEvidenceReference(
    string Sha256,
    long Length,
    int Sequence,
    bool IsTerminal);

internal sealed record ResumeEvidenceCheckpoint(
    string SaveHash,
    double SessionElapsedTime,
    string ParentEvidenceSha256,
    string ChildEvidenceSha256);

internal sealed record ResumeEventSource(
    string EvidenceSha256,
    long EvidenceLength,
    int OriginalSourceOrdinal);

/// <summary>
/// One output event. <see cref="Event"/> and the first-source fields are compatibility/provenance
/// for the retained occurrence; <see cref="Sources"/> lists every matching observation source,
/// including inherited child prefixes. The derived normalization copy may use a synthetic ordinal
/// only so equal-time ordering is stable.
/// </summary>
internal sealed record ResumeMergedXEvent(
    RealXEvent Event,
    string EvidenceSha256,
    long EvidenceLength,
    int OriginalSourceOrdinal,
    ImmutableArray<ResumeEventSource> Sources);

/// <summary>
/// Pure in-memory merge result. The derivation digest covers the explicit formal Attempt/Session
/// identity, selected evidence/checkpoints and merged facts, not file paths or a technical run id.
/// It is not an original XML hash.
/// </summary>
internal sealed record ResumeEvidenceMergeResult(
    string? DerivationDigest,
    ImmutableArray<ResumeEvidenceReference> EvidenceReferences,
    ResumeEvidenceReference? TerminalEvidence,
    ImmutableArray<ResumeEvidenceCheckpoint> Checkpoints,
    ImmutableArray<RealLapFacts> TerminalLaps,
    int? TerminalCompletedLaps,
    ImmutableArray<ResumeMergedXEvent> MergedEvents,
    ImmutableArray<SafetyRecord> Records,
    ImmutableArray<RealFactsIssue> P1Issues,
    ImmutableArray<ResumeEvidenceIssue> Issues)
{
    /// <summary>
    /// No implicit finality: this only means the selected branch was structurally mergeable and
    /// P1 produced records. Session finality and settlement authority remain S3 concerns.
    /// </summary>
    public bool IsReady => DerivationDigest is not null
        && !Issues.IsDefault
        && Issues.IsEmpty
        && !P1Issues.IsDefault
        && P1Issues.IsEmpty;
}
