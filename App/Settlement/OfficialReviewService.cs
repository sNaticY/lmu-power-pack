using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement;

/// <summary>Evidence-bound review only. No manual operation here can enable or commit rewards.</summary>
public sealed class OfficialReviewService(OfficialCareerStore careers, LmuEvidenceStore evidence, Func<DateTime>? utcNow = null)
{
    /// <summary>Backfill review objects from pre-B1 formal checkpoints, never from latest-run or external files.</summary>
    public Task<ImmutableArray<OfficialReviewCase>> CapturePendingAsync(CareerId careerId, long expectedRevision, CancellationToken ct = default) =>
        careers.MutateAsync(careerId, expectedRevision, (current, _) =>
        {
            if (current.ActiveBinding is not { } binding || current.ActiveExecution is not { Checkpoint: { } checkpoint } execution)
                return (current, current.Reviews);
            var reviews = OfficialReviewCapture.Capture(current.Reviews, binding, execution, checkpoint);
            if (OfficialCareerStore.PayloadFingerprint(reviews) == OfficialCareerStore.PayloadFingerprint(current.Reviews))
                return (current, current.Reviews);
            return (current with { Reviews = reviews, Revision = checked(current.Revision + 1) }, reviews);
        }, ct);

    public async Task<OfficialReviewCase> VerifyAsync(CareerId careerId, string reviewId, long expectedRevision, CancellationToken ct = default)
    {
        var snapshot = await LoadAsync(careerId, ct).ConfigureAwait(false);
        var review = Find(snapshot, reviewId);
        if (snapshot.Revision != expectedRevision) throw Conflict("Career changed before verification.");
        using var verified = await EvaluateAsync(review, ct).ConfigureAwait(false);
        return await careers.MutateAsync(careerId, expectedRevision, (current, _) =>
        {
            var existing = Find(current, reviewId);
            RequireSameSubject(review, existing);
            if (existing.Evaluation?.Fingerprint == verified.Evaluation.Fingerprint) return (current, existing);
            var next = existing with
            {
                Evaluation = verified.Evaluation, Version = checked(existing.Version + 1),
                Status = existing.Status == OfficialReviewStatus.Rejected ? existing.Status : OfficialReviewStatus.PendingAdjudication
            };
            return (Replace(current, next), next);
        }, ct).ConfigureAwait(false);
    }

    public async Task<OfficialReviewDecision> DecideAsync(CareerId careerId, OfficialReviewDecisionRequest request, CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || !Enum.IsDefined(request.Kind) || string.IsNullOrWhiteSpace(request.Reason))
            throw Invalid("An explicit decision id, action and reason are required.");
        var snapshot = await LoadAsync(careerId, ct).ConfigureAwait(false);
        var review = Find(snapshot, request.ReviewId);
        if (FindReceipt(snapshot, request) is { } replay) return replay;
        RequireDecisionVersion(snapshot, review, request);
        // Hold verified archive handles through the lock and atomic commit. Re-read, don't trust
        // the cached evaluation shown by the UI. Conflicting variants are pinned as well.
        using var verified = await EvaluateAsync(review, ct).ConfigureAwait(false);
        if (verified.Evaluation.Fingerprint != request.EvaluationFingerprint)
            throw Conflict("Evidence changed during confirmation; verify again before making a decision.");
        if (request.Kind == OfficialReviewDecisionKind.AcceptAnomalies && !verified.Evaluation.EvidenceReadable)
            throw Conflict("Unreadable evidence cannot be accepted.");
        return await careers.MutateAsync(careerId, null, (current, _) =>
        {
            if (FindReceipt(current, request) is { } existingReceipt) return (current, existingReceipt);
            var existing = Find(current, request.ReviewId);
            RequireDecisionVersion(current, existing, request);
            var receipt = new OfficialReviewDecision(request.RequestId, review.Id, request.Kind, request.Reason.Trim(),
                review.Context.RulesVersion, review.SubjectFingerprint, request.EvaluationFingerprint,
                review.Evidence.Fingerprint, review.Version, verified.Evaluation.EvidenceFingerprints, UtcNow());
            var next = existing with
            {
                Decisions = existing.Decisions.Add(receipt), Version = checked(existing.Version + 1),
                Status = request.Kind == OfficialReviewDecisionKind.Reject ? OfficialReviewStatus.Rejected : OfficialReviewStatus.PendingAdjudication
            };
            return (Replace(current, next), receipt);
        }, ct).ConfigureAwait(false);
    }

    private async Task<EvaluationLease> EvaluateAsync(OfficialReviewCase review, CancellationToken ct)
    {
        var leases = new List<LmuVerifiedArchive>();
        try
        {
            var issues = new List<OfficialReviewIssue>
            {
                new(OfficialReviewIssueCode.FinalityUnknown, "Finality"),
                new(OfficialReviewIssueCode.LayoutCornerCountUnknown, "LayoutCornerCount"),
                new(OfficialReviewIssueCode.ValidCompletedLapsUnknown, "VerifiedCompletedLaps"),
                new(OfficialReviewIssueCode.OrderedSafetyFactsUnknown, "OrderedSafetyRecords"),
                new(OfficialReviewIssueCode.SourceTimingUnavailable, "OriginalFileWriteTime")
            };
            if (review.Context.HasGoals) issues.Add(new(OfficialReviewIssueCode.GoalPredicatesUnavailable, "Goals"));
            if (!review.Conflicts.IsEmpty) issues.Add(new(OfficialReviewIssueCode.ConflictingEvidence, "Evidence"));
            LmuVerifiedArchive? primary = null;
            foreach (var reference in review.Conflicts.Prepend(review.Evidence))
            {
                try
                {
                    var lease = await evidence.OpenVerifiedAsync(reference.Archive, ct).ConfigureAwait(false);
                    leases.Add(lease);
                    if (reference == review.Evidence) primary = lease;
                }
                catch (LmuPersistenceException)
                { issues.Add(new(OfficialReviewIssueCode.EvidenceUnavailable, reference.Fingerprint)); }
            }
            OfficialObservedFacts? facts = null;
            ImmutableArray<LmuSettingCheck> checks = [];
            if (primary is not null)
            {
                try
                {
                    facts = OfficialEvidenceFactsReader.Read(primary.Xml);
                    AddMissingFields(facts, issues);
                    var expectation = new LmuSessionExpectation(review.Context.Kind, "frozen asset", review.Context.CarAssetId,
                        review.Context.ExpectedLength, DateTime.MinValue);
                    checks = LmuPostRaceCheck.Build(primary.Parsed with { Minutes = facts.Minutes }, expectation,
                        review.Context.ExpectedTrackNames).ToImmutableArray();
                    foreach (var check in checks.Where(c => c.Status != LmuCheckStatus.Verified))
                        issues.Add(new(OfficialReviewIssueCode.ConfigurationMismatch, check.Name));
                    if (facts.ClassPosition is { } position && position != review.Candidate.FinishPosition)
                        issues.Add(new(OfficialReviewIssueCode.CachedSummaryMismatch, "ClassPosition"));
                }
                catch (FormatException) { issues.Add(new(OfficialReviewIssueCode.AmbiguousXml, "Structure")); }
            }
            var evaluation = new OfficialReviewEvaluation("lmu-review-v1", primary is not null, facts, checks,
                issues.Distinct().OrderBy(i => i.Code).ThenBy(i => i.Field, StringComparer.Ordinal).ToImmutableArray(),
                OfficialReviewCapture.EvidenceSet(review), "", UtcNow());
            evaluation = evaluation with { Fingerprint = OfficialCareerStore.EvaluationFingerprint(review.SubjectFingerprint, evaluation) };
            return new EvaluationLease(evaluation, leases);
        }
        catch { foreach (var lease in leases) lease.Dispose(); throw; }
    }

    private static void AddMissingFields(OfficialObservedFacts facts, List<OfficialReviewIssue> issues)
    {
        void Missing(object? value, string field) { if (value is null) issues.Add(new(OfficialReviewIssueCode.MissingOrInvalidField, field)); }
        Missing(facts.Kind, "SessionKind"); Missing(facts.HeaderTimestamp, "TimeString"); Missing(facts.Minutes, "Minutes");
        Missing(facts.PlayerName, "Player"); Missing(facts.VehicleFile, "VehFile"); Missing(facts.CarClass, "CarClass");
        Missing(facts.ClassPosition, "ClassPosition"); Missing(facts.FinishStatus, "FinishStatus"); Missing(facts.CompletedLaps, "Laps");
        if (facts.TrackVenue is null && facts.TrackEvent is null) Missing(null, "Track");
    }

    private async Task<OfficialCareerSnapshot> LoadAsync(CareerId id, CancellationToken ct) =>
        await careers.LoadAsync(id, ct).ConfigureAwait(false) ?? throw Invalid("Formal career does not exist.");

    private static OfficialReviewCase Find(OfficialCareerSnapshot snapshot, string id) =>
        snapshot.Reviews.SingleOrDefault(r => r.Id == id) ?? throw Invalid("Review does not exist in this career.");

    private static OfficialCareerSnapshot Replace(OfficialCareerSnapshot snapshot, OfficialReviewCase review) => snapshot with
    {
        Reviews = snapshot.Reviews.Select(r => r.Id == review.Id ? review : r).ToImmutableArray(), Revision = checked(snapshot.Revision + 1)
    };

    private static void RequireSameSubject(OfficialReviewCase expected, OfficialReviewCase current)
    {
        if (expected.SubjectFingerprint != current.SubjectFingerprint || expected.Version != current.Version)
            throw Conflict("Review changed during verification.");
    }

    private static void RequireDecisionVersion(OfficialCareerSnapshot snapshot, OfficialReviewCase review, OfficialReviewDecisionRequest request)
    {
        if (snapshot.Revision != request.SnapshotRevision || review.Version != request.ReviewVersion
            || review.SubjectFingerprint != request.SubjectFingerprint || review.Evaluation?.Fingerprint != request.EvaluationFingerprint
            || review.Status == OfficialReviewStatus.Rejected)
            throw Conflict("Review/version changed or is already rejected; no decision was recorded.");
    }

    private static OfficialReviewDecision? FindReceipt(OfficialCareerSnapshot snapshot, OfficialReviewDecisionRequest request)
    {
        var receipt = snapshot.Reviews.SelectMany(r => r.Decisions).SingleOrDefault(d => d.RequestId == request.RequestId);
        if (receipt is not null && (receipt.ReviewId != request.ReviewId || receipt.Kind != request.Kind
            || receipt.Reason != request.Reason.Trim() || receipt.SubjectFingerprint != request.SubjectFingerprint
            || receipt.ReviewVersion != request.ReviewVersion
            || receipt.EvaluationFingerprint != request.EvaluationFingerprint))
            throw Conflict("Decision id was already used for different evidence or intent.");
        return receipt;
    }

    private DateTime UtcNow()
    {
        var now = (utcNow ?? (() => DateTime.UtcNow))();
        if (now.Kind != DateTimeKind.Utc) throw Invalid("Review timestamps must be UTC.");
        return now;
    }

    private sealed class EvaluationLease(OfficialReviewEvaluation evaluation, List<LmuVerifiedArchive> leases) : IDisposable
    {
        public OfficialReviewEvaluation Evaluation { get; } = evaluation;
        public void Dispose() { foreach (var lease in leases) lease.Dispose(); }
    }

    private static OfficialPersistenceException Invalid(string message) => new(OfficialPersistenceError.InvalidInput, message);
    private static OfficialPersistenceException Conflict(string message) => new(OfficialPersistenceError.Conflict, message);
}
