using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

// Intentionally no Ready/Settled state: B1 has no verifier of finality/safety and no award API.
public enum OfficialReviewStatus { PendingVerification, PendingAdjudication, Rejected }
public enum OfficialReviewDecisionKind { AcceptAnomalies, Reject }
public enum OfficialReviewIssueCode
{
    FinalityUnknown, LayoutCornerCountUnknown, ValidCompletedLapsUnknown, OrderedSafetyFactsUnknown,
    GoalPredicatesUnavailable, SourceTimingUnavailable, MissingOrInvalidField, AmbiguousXml,
    ConfigurationMismatch, EvidenceUnavailable, ConflictingEvidence, CachedSummaryMismatch
}

public sealed record OfficialReviewIssue(OfficialReviewIssueCode Code, string Field);

public sealed record OfficialReviewContext(CareerId CareerId, EventId EventId, AttemptId AttemptId,
    StageId StageId, SessionId SessionId, SessionKind Kind, string RulesVersion, string ContentSha256,
    string SetupSha256, string CarAssetId, ImmutableArray<string> ExpectedTrackNames, TimeSpan ExpectedLength,
    bool HasGoals);

public sealed record OfficialReviewEvidence(string RunId, LmuArchivedEvidence Archive, string Fingerprint);

/// <summary>Observed XML fields only; nullable means missing/invalid, never a fabricated zero.
/// FinishStatus is an observation, NOT finality. CompletedLaps is NOT verified safety lap count.
/// SessionTimestamp is the session child's XML wall-clock value (Unspecified kind), not UTC,
/// source file write time, or finality. Null is omitted from canonical payloads so old
/// serialized evaluations keep their fingerprints.</summary>
public sealed record OfficialObservedFacts(SessionKind? Kind, DateTime? HeaderTimestamp, double? Minutes,
    string? TrackVenue, string? TrackEvent, string? GameVersion, string? PlayerName, string? VehicleFile,
    string? CarClass, int? OverallPosition, int? ClassPosition, int? GridPosition, int? ClassGridPosition,
    string? FinishStatus, int? CompletedLaps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? SessionTimestamp = null);

public sealed record OfficialReviewEvaluation(string ReaderVersion, bool EvidenceReadable,
    OfficialObservedFacts? Facts, ImmutableArray<LmuSettingCheck> Checks,
    ImmutableArray<OfficialReviewIssue> Issues, ImmutableArray<string> EvidenceFingerprints,
    string Fingerprint, DateTime VerifiedAtUtc);

public sealed record OfficialReviewDecision(Guid RequestId, string ReviewId, OfficialReviewDecisionKind Kind,
    string Reason, string RulesVersion, string SubjectFingerprint, string EvaluationFingerprint,
    string EvidenceSummary, long ReviewVersion, ImmutableArray<string> EvidenceFingerprints, DateTime AtUtc);

public sealed record OfficialReviewCase(string Id, OfficialReviewContext Context,
    OfficialReviewEvidence Evidence, OfficialCandidateResult Candidate,
    string SubjectFingerprint, DateTime CapturedAtUtc, long Version, OfficialReviewStatus Status,
    ImmutableArray<OfficialReviewEvidence> Conflicts, OfficialReviewEvaluation? Evaluation,
    ImmutableArray<OfficialReviewDecision> Decisions);

public sealed record OfficialReviewDecisionRequest(Guid RequestId, string ReviewId,
    string SubjectFingerprint, string EvaluationFingerprint, long ReviewVersion, long SnapshotRevision,
    OfficialReviewDecisionKind Kind, string Reason);

internal static class OfficialReviewCapture
{
    internal static string EvidenceFingerprint(LmuArchivedEvidence evidence) =>
        $"{evidence.Sha256.ToUpperInvariant()}:{evidence.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    internal static string SubjectFingerprint(OfficialReviewContext context, string evidenceFingerprint) =>
        OfficialCareerStore.PayloadFingerprint(new { Context = context, Evidence = evidenceFingerprint });

    internal static ImmutableArray<string> EvidenceSet(OfficialReviewCase review) =>
        review.Conflicts.Select(c => c.Fingerprint).OrderBy(f => f, StringComparer.Ordinal)
            .Prepend(review.Evidence.Fingerprint).ToImmutableArray();

    internal static ImmutableArray<OfficialReviewCase> Capture(ImmutableArray<OfficialReviewCase> reviews,
        OfficialAttemptBinding binding, OfficialRunExecution execution, OfficialRunCheckpoint checkpoint)
    {
        var result = reviews.ToList();
        foreach (var candidate in checkpoint.Sessions.Where(s => s.Status == LmuRunSessionStatus.Collected && s.SessionId is not null))
        {
            var context = new OfficialReviewContext(binding.CareerId, binding.EventId, binding.AttemptId,
                binding.StageId, candidate.SessionId!.Value, candidate.Kind, binding.Content.RulesVersion,
                binding.ContentSha256, execution.SetupSha256, execution.Setup.CarAssetId, checkpoint.ExpectedTrackNames,
                execution.Setup.Sessions.Single(s => s.Kind == candidate.Kind).Length,
                candidate.Kind == SessionKind.Race && (binding.Content.Stages
                    .FirstOrDefault(stage => stage.Id == binding.StageId)?.Goals.Length > 0
                    || binding.Content.OverallGoals.Length > 0));
            var evidence = new OfficialReviewEvidence(execution.RunId, candidate.Evidence!, EvidenceFingerprint(candidate.Evidence!));
            var existing = result.FindIndex(r => r.Context.SessionId == context.SessionId);
            if (existing < 0)
            {
                result.Add(new OfficialReviewCase(
                    OfficialCareerStore.PayloadFingerprint(new { context.CareerId, context.SessionId }), context,
                    evidence, candidate.Result!, SubjectFingerprint(context, evidence.Fingerprint), DateTime.UtcNow,
                    0, OfficialReviewStatus.PendingVerification, [], null, []));
                continue;
            }
            var old = result[existing];
            if (OfficialCareerStore.PayloadFingerprint(old.Context) != OfficialCareerStore.PayloadFingerprint(context))
                throw new OfficialPersistenceException(OfficialPersistenceError.Conflict, "Review context changed for a fixed SessionId.");
            if (old.Evidence.Fingerprint == evidence.Fingerprint || old.Conflicts.Any(c => c.Fingerprint == evidence.Fingerprint)) continue;
            result[existing] = old with
            {
                Conflicts = old.Conflicts.Add(evidence), Version = checked(old.Version + 1),
                Status = old.Status == OfficialReviewStatus.Rejected ? old.Status : OfficialReviewStatus.PendingAdjudication, Evaluation = null
            };
        }
        return result.ToImmutableArray();
    }
}
