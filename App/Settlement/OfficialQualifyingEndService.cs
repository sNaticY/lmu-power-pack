using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Settlement.Facts;

namespace LMUPowerPack.Settlement;

/// <summary>
/// Typed capture seam for a qualifying-completion lifecycle observation. It is deliberately
/// internal: a caller-provided bool is never accepted, and the exact trusted Q→Race proof must be
/// supplied and is persisted with its ordered observations/source/digests.
/// </summary>
internal sealed record OfficialQualifyingEndObservation(
    OfficialQualifyingTransition Transition, QToRaceLifecycleProof? Lifecycle = null);

public enum OfficialQualifyingEndStatus { Applied, Replayed, Blocked }

public sealed record OfficialQualifyingEndResult(
    OfficialQualifyingEndStatus Status,
    string Reason,
    string? QualifyingEndId,
    Guid RequestId,
    long Revision);

/// <summary>
/// Persists the distinct qualifying-end proof. It reopens the exact qualifying archive, rebuilds
/// real facts, and stores the typed transition plus exact evidence identity and execution
/// fingerprint. XML "Finished Normally" alone is never this proof.
/// </summary>
public sealed class OfficialQualifyingEndService(
    OfficialCareerStore careers,
    LmuEvidenceStore evidence,
    Func<DateTime>? utcNow = null)
{
    /// <summary>
    /// Capture seam only. The typed observation must come from lifecycle capture; this method is
    /// internal so a UI caller cannot supply a bare boolean to bypass qualifying authority.
    /// </summary>
    internal async Task<OfficialQualifyingEndResult> RecordQualifyingEndAsync(CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, long expectedRevision,
        OfficialQualifyingEndObservation observation, CancellationToken ct = default)
    {
        if (requestId == Guid.Empty || observation is null
            || observation.Transition != OfficialQualifyingTransition.QualifyingToRace
            || observation.Lifecycle is not { State: QToRaceLifecycleState.Observed } lifecycle
            || string.IsNullOrWhiteSpace(lifecycle.Source)
            || string.Equals(lifecycle.Source, "unsupported", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(careerId.Value) || string.IsNullOrWhiteSpace(attemptId.Value)
            || string.IsNullOrWhiteSpace(sessionId.Value))
            return Blocked("A non-empty RequestId and a trusted observed QualifyingToRace lifecycle proof are required.", requestId, 0);

        var current = await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw Conflict("The formal career does not exist.");
        if (FindEnd(current, requestId) is { } replay)
            return IsSameRequest(replay, careerId, attemptId, sessionId)
                ? Replayed(replay, current.Revision)
                : Blocked("The RequestId was already used for a different qualifying-end intent.", requestId, current.Revision);
        if (FindSessionEnd(current, attemptId, sessionId) is not null)
            return Blocked("A qualifying-end observation already exists for this session.", requestId, current.Revision);
        if (current.Revision != expectedRevision)
            return Blocked("The formal career changed; reload before recording qualifying completion.", requestId, current.Revision);
        if (current.SyntheticFixture)
            return Blocked("Verified qualifying completion requires a non-synthetic career.", requestId, current.Revision);

        OfficialQualifyingEndRecord record;
        try
        {
            record = await BuildRecordAsync(current, attemptId, sessionId, requestId, lifecycle, ct).ConfigureAwait(false);
        }
        catch (OfficialPersistenceException ex)
        {
            return Blocked(ex.Message, requestId, current.Revision);
        }

        try
        {
            return await careers.MutateAsync(careerId, null, (snapshot, _) =>
            {
                if (FindEnd(snapshot, requestId) is { } existing)
                    return (snapshot, IsSameRequest(existing, careerId, attemptId, sessionId)
                        ? Replayed(existing, snapshot.Revision)
                        : Blocked("The RequestId was already used for a different qualifying-end intent.", requestId, snapshot.Revision));
                if (FindSessionEnd(snapshot, attemptId, sessionId) is not null)
                    return (snapshot, Blocked("A qualifying-end observation already exists for this session.", requestId, snapshot.Revision));
                if (snapshot.Revision != current.Revision)
                    return (snapshot, Blocked("The formal career changed while awaiting the writer lock.", requestId, snapshot.Revision));
                if (snapshot.SyntheticFixture)
                    return (snapshot, Blocked("Verified qualifying completion requires a non-synthetic career.", requestId, snapshot.Revision));

                var rebuilt = BuildRecord(snapshot, attemptId, sessionId, requestId,
                    record.ExecutionFingerprint, record.EvidenceSha256, record.EvidenceLength,
                    record.ReaderVersion, record.ObservedAtUtc,
                    record.ResumeBranchId, record.ResumeDerivationDigest, record.Lifecycle);
                if (rebuilt.QualifyingEndId != record.QualifyingEndId)
                    throw Conflict("The qualifying-end context changed between validation and commit.");
                var state = snapshot.Verified ?? new OfficialVerifiedState(
                    OfficialVerifiedVersions.Envelope, [], [], []);
                var next = snapshot with
                {
                    Verified = state with { QualifyingEnds = state.QualifyingEnds.Add(rebuilt) },
                    Revision = checked(snapshot.Revision + 1)
                };
                return (next, Applied(rebuilt, next.Revision));
            }, ct).ConfigureAwait(false);
        }
        catch (OfficialPersistenceException ex) when (ex.Error is OfficialPersistenceError.Conflict
            or OfficialPersistenceError.InvalidInput)
        {
            return Blocked(ex.Message, requestId, current.Revision);
        }
    }

    private async Task<OfficialQualifyingEndRecord> BuildRecordAsync(OfficialCareerSnapshot snapshot,
        AttemptId attemptId, SessionId sessionId, Guid requestId, QToRaceLifecycleProof lifecycle,
        CancellationToken ct)
    {
        var binding = snapshot.ActiveBinding is { } active && active.AttemptId == attemptId
            ? active : throw Conflict("This career/attempt has no matching active pre-race binding.");
        var execution = snapshot.ActiveExecution is { } activeExecution && activeExecution.AttemptId == attemptId
            ? activeExecution : throw Conflict("This attempt has no frozen execution.");
        if (binding.Content.PredicateVersion != GoalPredicate.V1
            || binding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race])
            throw Conflict("Normal qualifying completion requires newly frozen Q+Race content.");
        if (execution.Eligibility is null)
            throw Conflict("Normal qualifying completion requires the frozen eligible execution.");
        var session = binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId)
            ?? throw Conflict("The SessionId is not the bound qualifying session.");
        if (session.Kind != SessionKind.Qualifying)
            throw Conflict("A qualifying-end observation requires the bound Qualifying session.");
        var candidate = execution.Checkpoint?.Sessions.SingleOrDefault(c =>
            c.SessionId == sessionId && c.Kind == SessionKind.Qualifying
            && c.Status == LmuRunSessionStatus.Collected)
            ?? throw Conflict("Normal qualifying completion requires exactly one collected Qualifying candidate.");
        if (candidate.Evidence is not { } archive)
            throw Conflict("The collected Qualifying candidate has no evidence.");
        var review = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == sessionId)
            ?? throw Conflict("No fixed review object exists for the qualifying session.");
        if (review.Context.AttemptId != attemptId || review.Context.Kind != SessionKind.Qualifying
            || review.Evidence.RunId != execution.RunId
            || review.Status == OfficialReviewStatus.Rejected || !review.Conflicts.IsEmpty
            || review.Evidence.Archive.Sha256 != archive.Sha256
            || review.Evidence.Archive.Length != archive.Length
            || review.Evidence.Archive.ArchivedPath != archive.ArchivedPath)
            throw Conflict("The qualifying review does not match the collected session evidence.");
        var lifecycleRecord = BuildLifecycle(lifecycle, binding, execution, sessionId);

        var branch = snapshot.Finality?.Branches.LastOrDefault(b =>
            b.AttemptId == attemptId && b.SessionId == sessionId && b.Kind == SessionKind.Qualifying);
        if (branch is not null)
        {
            if (branch.Evidence.IsDefaultOrEmpty
                || branch.Evidence[0].Sha256 != review.Evidence.Archive.Sha256
                || branch.Evidence[0].Length != review.Evidence.Archive.Length)
                throw Conflict("The qualifying resume branch does not start at the fixed review evidence.");
            VerifiedResumeBuild resume;
            try
            {
                resume = await VerifiedResumeFacts.BuildAsync(binding, execution, session, branch, evidence, ct)
                    .ConfigureAwait(false);
            }
            catch (LmuPersistenceException ex)
            {
                throw Conflict("The qualifying resume branch cannot be reopened and verified.", ex);
            }
            using var leaseScope = new ResumeLeaseScope(resume.Leases);
            foreach (var selected in resume.Leases)
                VerifyLeasedEvidence(review, binding, execution, session, selected);
            if (!resume.Facts.IsReady)
                throw Conflict("Resumed qualifying facts are not ready: " + string.Join(", ", resume.Facts.Issues));
            if (resume.Facts.Kind != SessionKind.Qualifying
                || !string.Equals(resume.Facts.FinishStatus, "Finished Normally", StringComparison.Ordinal))
                throw Conflict("Normal qualifying completion requires affirmatively finished qualifying evidence.");
            var leaf = branch.Evidence[^1];
            return BuildRecord(snapshot, attemptId, sessionId, requestId,
                execution.Eligibility.Fingerprint, leaf.Sha256, leaf.Length,
                resume.Facts.ReaderVersion, UtcNow(), branch.BranchId, branch.DerivationDigest,
                lifecycleRecord);
        }

        VerifiedArchiveLease lease;
        try
        {
            lease = await VerifiedArchiveLease.OpenAsync(evidence, review.Evidence.Archive, ct).ConfigureAwait(false);
        }
        catch (LmuPersistenceException ex)
        {
            throw Conflict("The qualifying evidence cannot be reopened and verified.", ex);
        }
        using (lease)
        {
            VerifyLeasedEvidence(review, binding, execution, session, lease);
            var facts = VerifiedSettlementFactsBuilder.Build(binding, execution, sessionId, [lease]);
            if (!facts.IsReady)
                throw Conflict("Verified qualifying facts are not ready: " + string.Join(", ", facts.Issues));
            if (facts.Kind != SessionKind.Qualifying
                || !string.Equals(facts.FinishStatus, "Finished Normally", StringComparison.Ordinal))
                throw Conflict("Normal qualifying completion requires affirmatively finished qualifying evidence.");
            var record = BuildRecord(snapshot, attemptId, sessionId, requestId,
                execution.Eligibility.Fingerprint, archive.Sha256, archive.Length,
                facts.ReaderVersion, UtcNow(), resumeBranchId: null, resumeDerivationDigest: null,
                lifecycle: lifecycleRecord);
            if (record.ExecutionFingerprint != execution.Eligibility.Fingerprint)
                throw Conflict("The qualifying-end execution context is invalid.");
            return record;
        }
    }

    private sealed class ResumeLeaseScope(ImmutableArray<VerifiedArchiveLease> leases) : IDisposable
    {
        public void Dispose()
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static void VerifyLeasedEvidence(OfficialReviewCase review, OfficialAttemptBinding binding,
        OfficialRunExecution execution, OfficialSessionBinding session, VerifiedArchiveLease lease)
    {
        OfficialObservedFacts observed;
        try { observed = OfficialEvidenceFactsReader.Read(lease.Xml); }
        catch (FormatException ex) { throw Conflict("Reopened evidence has an ambiguous structure.", ex); }
        if (observed.Kind != SessionKind.Qualifying)
            throw Conflict("Reopened evidence is not the bound qualifying session.");
        var eligibility = execution.Eligibility
            ?? throw Conflict("Qualifying completion requires the frozen execution eligibility.");
        if (!string.Equals(observed.PlayerName, eligibility.ExpectedPlayerName, StringComparison.Ordinal))
            throw Conflict("Reopened qualifying evidence has a different player identity.");
        if (!string.Equals(observed.VehicleFile, eligibility.ExpectedVehicleFile, StringComparison.Ordinal))
            throw Conflict("Reopened qualifying evidence has a different vehicle identity.");
        if (!string.Equals(observed.CarClass, "GT3", StringComparison.OrdinalIgnoreCase))
            throw Conflict("Reopened qualifying evidence does not observe the supported GT3 scoring class.");
        var setup = execution.Setup.Sessions.SingleOrDefault(s => s.Kind == session.Kind)
            ?? throw Conflict("The frozen setup has no matching qualifying session.");
        var checks = LmuPostRaceCheck.Build(lease.Parsed with { Minutes = observed.Minutes },
            new LmuSessionExpectation(session.Kind, "frozen asset", execution.Setup.CarAssetId, setup.Length,
                DateTime.MinValue), review.Context.ExpectedTrackNames);
        var failed = checks.Where(check => check.Status != LmuCheckStatus.Verified).ToArray();
        if (failed.Length == 0) return;
        if (failed.Any(check => check.Name is not ("Track" or "Length")))
            throw Conflict("Reopened qualifying evidence fails the vehicle/session configuration checks.");
        if (!HasEvidenceBoundAcceptance(review, lease, failed))
            throw Conflict("Reopened qualifying evidence has configuration anomalies without an evidence-bound acceptance.");
    }

    private static bool HasEvidenceBoundAcceptance(OfficialReviewCase review, VerifiedArchiveLease lease,
        IReadOnlyList<LmuSettingCheck> failed)
    {
        if (review.Evaluation is not { } evaluation || evaluation.Issues.IsDefault) return false;
        var evidenceFingerprint = $"{lease.Sha256.ToUpperInvariant()}:{lease.Length}";
        if (review.Evidence.Fingerprint != evidenceFingerprint
            || evaluation.EvidenceFingerprints.IsDefault
            || !evaluation.EvidenceFingerprints.Contains(evidenceFingerprint)) return false;
        var decision = review.Decisions.IsDefault
            ? null
            : review.Decisions.LastOrDefault(d => d.Kind == OfficialReviewDecisionKind.AcceptAnomalies);
        return decision is not null
            && decision.ReviewId == review.Id
            && decision.SubjectFingerprint == review.SubjectFingerprint
            && decision.EvaluationFingerprint == evaluation.Fingerprint
            && decision.EvidenceSummary == evidenceFingerprint
            && !decision.EvidenceFingerprints.IsDefault
            && decision.EvidenceFingerprints.Contains(evidenceFingerprint)
            && decision.ReviewVersion <= review.Version
            && failed.All(check => evaluation.Issues.Any(issue =>
                issue.Code == OfficialReviewIssueCode.ConfigurationMismatch && issue.Field == check.Name));
    }

    private static OfficialQualifyingEndRecord BuildRecord(OfficialCareerSnapshot snapshot,
        AttemptId attemptId, SessionId sessionId, Guid requestId, string executionFingerprint,
        string evidenceSha256, long evidenceLength, string readerVersion, DateTime observedAtUtc,
        string? resumeBranchId = null, string? resumeDerivationDigest = null,
        OfficialQToRaceLifecycleRecord? lifecycle = null)
    {
        var record = new OfficialQualifyingEndRecord(
            OfficialVerifiedVersions.QualifyingEnd, requestId, string.Empty, string.Empty,
            snapshot.Career.Id, attemptId, sessionId, SessionKind.Qualifying, executionFingerprint,
            evidenceSha256, evidenceLength, readerVersion, OfficialQualifyingTransition.QualifyingToRace,
            OfficialVerifiedVersions.QualifyingLifecycleSource, observedAtUtc,
            resumeBranchId, resumeDerivationDigest, lifecycle);
        var fingerprint = OfficialVerifiedFingerprints.QualifyingEnd(record);
        return record with { QualifyingEndId = fingerprint, RequestFingerprint = fingerprint };
    }

    private static OfficialQToRaceLifecycleRecord BuildLifecycle(QToRaceLifecycleProof proof,
        OfficialAttemptBinding binding, OfficialRunExecution execution, SessionId sessionId)
    {
        var race = binding.Sessions.SingleOrDefault(s => s.Kind == SessionKind.Race)
            ?? throw Conflict("A Q→Race proof requires the bound Race session.");
        var context = proof.Context
            ?? throw Conflict("The typed Q→Race proof has no frozen execution context.");
        if (context.ExecutionStartedAtUtc == default
            || context.ExecutionStartedAtUtc.UtcDateTime != execution.RequestedAtUtc)
            throw Conflict("The Q→Race proof execution start does not match the durable dispatch request.");
        if (context.CareerId != binding.CareerId || context.AttemptId != binding.AttemptId
            || context.QualifyingSession != sessionId || context.RaceSession != race.SessionId
            || context.ExecutionRunId != execution.RunId
            || execution.Eligibility is null
            || context.ExecutionFingerprint != execution.Eligibility.Fingerprint)
            throw Conflict("The Q→Race proof context does not match this career/attempt/run/execution/session.");
        if (proof.QualifyingSession != sessionId || proof.RaceSession != race.SessionId
            || proof.QualifyingObservation is not { } q || proof.RaceObservation is not { } r
            || q.Phase != LmuSessionPhase.Qualifying || r.Phase != LmuSessionPhase.Race
            || q.ObservedAtUtc < context.ExecutionStartedAtUtc
            || r.ObservedAtUtc < context.ExecutionStartedAtUtc
            || q.ObservedAtUtc >= r.ObservedAtUtc
            || string.IsNullOrWhiteSpace(proof.Source)
            || string.Equals(proof.Source, "unsupported", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(q.Source, proof.Source, StringComparison.Ordinal)
            || !string.Equals(r.Source, proof.Source, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(q.SessionToken) || string.IsNullOrWhiteSpace(r.SessionToken)
            || q.SessionToken == r.SessionToken
            || string.IsNullOrWhiteSpace(q.RawDigest) || string.IsNullOrWhiteSpace(r.RawDigest))
            throw Conflict("The typed Q→Race proof is not a trusted ordered observation for this binding.");
        var record = new OfficialQToRaceLifecycleRecord("official-q-to-race-v1", proof.Source,
            q.SessionToken, q.ObservedAtUtc, q.RawDigest, r.SessionToken, r.ObservedAtUtc,
            r.RawDigest, context.ExecutionStartedAtUtc, sessionId, race.SessionId,
            context.ExecutionRunId, context.ExecutionFingerprint, string.Empty);
        return record with { Fingerprint = OfficialVerifiedFingerprints.Lifecycle(record) };
    }

    private static OfficialQualifyingEndRecord? FindEnd(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Verified?.QualifyingEnds.SingleOrDefault(e => e.RequestId == requestId);

    private static OfficialQualifyingEndRecord? FindSessionEnd(OfficialCareerSnapshot snapshot,
        AttemptId attemptId, SessionId sessionId) =>
        snapshot.Verified?.QualifyingEnds.SingleOrDefault(e =>
            e.AttemptId == attemptId && e.SessionId == sessionId);

    private static bool IsSameRequest(OfficialQualifyingEndRecord record, CareerId careerId,
        AttemptId attemptId, SessionId sessionId) =>
        record.CareerId == careerId && record.AttemptId == attemptId && record.SessionId == sessionId;

    private static OfficialQualifyingEndResult Applied(OfficialQualifyingEndRecord record, long revision) =>
        new(OfficialQualifyingEndStatus.Applied, "Qualifying completion recorded.", record.QualifyingEndId,
            record.RequestId, revision);

    private static OfficialQualifyingEndResult Replayed(OfficialQualifyingEndRecord record, long revision) =>
        new(OfficialQualifyingEndStatus.Replayed, "The exact qualifying-end observation already exists.",
            record.QualifyingEndId, record.RequestId, revision);

    private static OfficialQualifyingEndResult Blocked(string reason, Guid requestId, long revision) =>
        new(OfficialQualifyingEndStatus.Blocked, reason, null, requestId, revision);

    private DateTime UtcNow()
    {
        var now = (utcNow ?? (() => DateTime.UtcNow))();
        if (now.Kind != DateTimeKind.Utc) throw Conflict("Qualifying-end timestamps must be UTC.");
        return now;
    }

    private static OfficialPersistenceException Conflict(string message, Exception? inner = null) =>
        new(OfficialPersistenceError.Conflict, message, inner);
}
