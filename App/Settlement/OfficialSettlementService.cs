using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Settlement;

public enum OfficialSettlementStatus { Applied, Replayed, Blocked }

/// <summary>
/// Production settlement result. The caller supplies only stable identifiers, a RequestId and the
/// expected revision; every fact, finality proof and goal result is reconstructed internally.
/// </summary>
public sealed record OfficialSettlementResult(
    OfficialSettlementStatus Status,
    string Reason,
    string? ReceiptId,
    Guid RequestId,
    SessionKind? Kind,
    ResultState? Result,
    ImmutableArray<StableGoalId> GoalsMet,
    long Revision);

/// <summary>
/// Verified-LMU settlement. This is deliberately separate from the isolated synthetic test harness.
/// and never accepts caller-authored facts, goal results or finality booleans. It reopens exact
/// archives through the evidence store, rebuilds real facts and goal evaluations, requires an
/// independent stored normal finality (or a matching human FinalDnf), and commits safety, grade,
/// ledger, goals, stage/result, receipt and terminal audit in one store mutation.
/// </summary>
public sealed partial class OfficialSettlementService(
    OfficialCareerStore careers,
    LmuEvidenceStore evidence,
    Func<DateTime>? utcNow = null,
    ITelemetryGoalProofReader? telemetryProof = null)
{
    private const string FinishedNormally = "Finished Normally";
    private const string Dnf = "DNF";

    /// <summary>Test seam for the composition check; production selects the reader in DI.</summary>
    internal ITelemetryGoalProofReader? TelemetryProofReader => telemetryProof;

    public async Task<OfficialSettlementResult> SettleAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, Guid requestId, long expectedRevision, CancellationToken ct = default)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(careerId.Value)
            || string.IsNullOrWhiteSpace(attemptId.Value) || string.IsNullOrWhiteSpace(sessionId.Value))
            return Blocked("A non-empty career, attempt, session and RequestId are required.", requestId, 0);

        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindReceipt(current, requestId) is { } replay)
            return IsSameRequest(replay, careerId, attemptId, sessionId)
                ? Replayed(replay, current.Revision)
                : Blocked("The RequestId was already used for a different settlement intent.", requestId, current.Revision);
        if (FindSessionReceipt(current, attemptId, sessionId) is not null)
            return Blocked("A verified receipt already exists for this session.", requestId, current.Revision);
        if (current.Revision != expectedRevision)
            return Blocked("The formal career changed; reload before settling.", requestId, current.Revision);
        if (current.SyntheticFixture)
            return Blocked("Verified settlement requires a non-synthetic career.", requestId, current.Revision);

        Prepared prepared;
        try
        {
            prepared = await PrepareAsync(current, careerId, attemptId, sessionId, requestId, ct)
                .ConfigureAwait(false);
        }
        catch (OfficialPersistenceException ex)
        {
            return Blocked(ex.Message, requestId, current.Revision);
        }

        try
        {
            return await careers.MutateAsync(careerId, null, (snapshot, _) =>
            {
                if (FindReceipt(snapshot, requestId) is { } existing)
                    return (snapshot, IsSameRequest(existing, careerId, attemptId, sessionId)
                        ? Replayed(existing, snapshot.Revision)
                        : Blocked("The RequestId was already used for a different settlement intent.", requestId, snapshot.Revision));
                if (FindSessionReceipt(snapshot, attemptId, sessionId) is not null)
                    return (snapshot, Blocked("A verified receipt already exists for this session.", requestId, snapshot.Revision));
                if (snapshot.Revision != prepared.ExpectedRevision)
                    return (snapshot, Blocked("The formal career changed while awaiting the writer lock.", requestId, snapshot.Revision));
                if (snapshot.SyntheticFixture)
                    return (snapshot, Blocked("Verified settlement requires a non-synthetic career.", requestId, snapshot.Revision));

                var binding = RequireActiveBinding(snapshot, attemptId);
                var execution = RequireExecution(snapshot, attemptId);
                var rebuilt = BuildReceipt(snapshot, binding, execution, prepared.Facts, requestId,
                    prepared.Receipt.SettledAtUtc);
                if (rebuilt.RequestFingerprint != prepared.Receipt.RequestFingerprint)
                    throw Conflict("The settlement context changed between validation and commit.");

                var next = Apply(snapshot, binding, execution, rebuilt, prepared.Terminal, prepared.BestLap);
                return (next, Applied(rebuilt, next.Revision));
            }, ct).ConfigureAwait(false);
        }
        catch (OfficialPersistenceException ex) when (ex.Error is OfficialPersistenceError.Conflict
            or OfficialPersistenceError.InvalidInput)
        {
            return Blocked(ex.Message, requestId, current.Revision);
        }
        finally
        {
            foreach (var lease in prepared.Leases) lease.Dispose();
        }
    }

    private async Task<Prepared> PrepareAsync(OfficialCareerSnapshot snapshot, CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, CancellationToken ct)
    {
        var binding = RequireActiveBinding(snapshot, attemptId);
        var execution = RequireExecution(snapshot, attemptId);
        RequireEligibleExecution(binding, execution);
        ValidateNewContent(binding);

        var session = binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId)
            ?? throw Conflict("The SessionId is not part of the active binding.");
        var review = RequireReview(snapshot, binding, execution, session);
        var candidate = RequireCandidate(execution, session);
        if (candidate.Evidence is not { } candidateEvidence
            || candidateEvidence.Sha256 != review.Evidence.Archive.Sha256
            || candidateEvidence.Length != review.Evidence.Archive.Length
            || candidateEvidence.ArchivedPath != review.Evidence.Archive.ArchivedPath)
            throw Conflict("The review evidence does not match the collected session candidate.");

        VerifiedArchiveLease lease;
        try
        {
            lease = await VerifiedArchiveLease.OpenAsync(evidence, review.Evidence.Archive, ct).ConfigureAwait(false);
        }
        catch (LmuPersistenceException ex)
        {
            throw Conflict("The session evidence cannot be reopened and verified.", ex);
        }

        var leases = ImmutableArray.CreateBuilder<VerifiedArchiveLease>();
        leases.Add(lease);
        try
        {
            if (session.Kind == SessionKind.Race)
                leases.AddRange(await OpenPriorQualifyingLeaseAsync(snapshot, binding, execution, ct).ConfigureAwait(false));
            VerifyLeasedEvidence(review, binding, execution, session, lease);

            var branch = snapshot.Finality?.Branches.LastOrDefault(b =>
                b.AttemptId == binding.AttemptId && b.SessionId == session.SessionId
                && b.Kind == session.Kind);
            VerifiedSettlementFacts facts;
            if (branch is not null)
            {
                if (branch.Evidence.IsDefaultOrEmpty
                    || branch.Evidence[0].Sha256 != review.Evidence.Archive.Sha256
                    || branch.Evidence[0].Length != review.Evidence.Archive.Length)
                    throw Conflict("The resume branch does not start at the fixed review evidence.");
                VerifiedResumeBuild resume;
                try
                {
                    resume = await VerifiedResumeFacts.BuildAsync(binding, execution, session, branch, evidence, ct)
                        .ConfigureAwait(false);
                }
                catch (LmuPersistenceException ex)
                {
                    throw Conflict("Resume branch evidence cannot be reopened and verified.", ex);
                }
                leases.AddRange(resume.Leases);
                foreach (var selected in resume.Leases)
                    VerifyLeasedEvidence(review, binding, execution, session, selected);
                if (!resume.Facts.IsReady)
                    throw Conflict("Resume facts are not ready: " + string.Join(", ", resume.Facts.Issues));
                facts = resume.Facts;
            }
            else
            {
                facts = VerifiedSettlementFactsBuilder.Build(binding, execution, sessionId, [lease]);
            }

            if (!facts.IsReady)
                throw Conflict("Verified facts are not ready: " + string.Join(", ", facts.Issues));
            if (facts.Kind != session.Kind)
                throw Conflict("Verified facts are for a different session kind.");
            facts = await AttachTelemetryProofAsync(facts, binding, execution, session, review, ct)
                .ConfigureAwait(false);

            var receipt = BuildReceipt(snapshot, binding, execution, facts, requestId, UtcNow());
            return new Prepared(receipt, facts, snapshot.Revision, IsTerminal(receipt), leases.ToImmutable(),
                ReadBestLap(execution, receipt, leases, branch));
        }
        catch
        {
            foreach (var opened in leases) opened.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Optional per-goal telemetry evidence. The request is built only from the frozen attempt/
    /// execution and the authored goal set; a missing, failed, wrong-binding or invalid proof is
    /// left absent so those goals stay Unknown without blocking safety or known goals.
    /// </summary>
    private async Task<VerifiedSettlementFacts> AttachTelemetryProofAsync(
        VerifiedSettlementFacts facts, OfficialAttemptBinding binding, OfficialRunExecution execution,
        OfficialSessionBinding session, OfficialReviewCase review, CancellationToken ct)
    {
        if (telemetryProof is null || session.Kind != SessionKind.Race || facts.GoalFacts is null)
            return facts;

        var content = binding.Content;
        var series = content.Type == EventType.Championship;
        var finalStage = content.Stages.Length > 0 && content.Stages[^1].Id == binding.StageId;
        var goals = AuthoredGoalsFor(content, binding.StageId, !series || finalStage);
        if (!goals.Any(goal => goal.Predicate is
                { Kind: GoalPredicateKind.OvertakesAtLeast or GoalPredicateKind.ContinuousFollowing }
                or { NeedsServiceTelemetry: true }))
            return facts;
        // A DNF/unrecognized finish makes every non-points goal NotMet or blocked before any
        // measurement is read, so telemetry cannot change the outcome.
        if (!string.Equals(facts.FinishStatus, FinishedNormally, StringComparison.OrdinalIgnoreCase))
            return facts;

        var nativeSessionId = execution.ResumeLoad?.NativeSessionId
            ?? execution.NativeSessionId
            ?? execution.Checkpoint?.NativeSessionId;
        if (nativeSessionId is not > 0 || review.Context.ExpectedTrackNames.IsDefaultOrEmpty)
            return facts;

        var followingGoals = goals
            .Where(goal => goal.Predicate is { Kind: GoalPredicateKind.ContinuousFollowing })
            .Select(goal => new TelemetryFollowingGoal(goal.Id.Value,
                goal.Predicate!.MaximumGapSeconds!.Value, goal.Predicate.MinimumDurationSeconds!.Value))
            .OrderBy(goal => goal.GoalId, StringComparer.Ordinal)
            .ToImmutableArray();
        var request = new TelemetryGoalProofRequest(
            new TelemetryBinding(binding.CareerId.Value, binding.EventId.Value, binding.AttemptId.Value,
                binding.StageId.Value, session.SessionId.Value, session.Kind, execution.RunId,
                nativeSessionId.Value, binding.ContentSha256),
            execution.Eligibility!.Fingerprint,
            new TelemetryGoalIdentity(execution.Eligibility.ExpectedPlayerName,
                execution.Eligibility.ExpectedVehicleFile, execution.Setup.CarAssetId,
                execution.Setup.CarClass, execution.Setup.TrackAssetId,
                review.Context.ExpectedTrackNames),
            followingGoals);

        try
        {
            var proof = await telemetryProof.ReadAsync(request, ct).ConfigureAwait(false);
            if (proof is not null && OfficialVerifiedGoalFacts.TelemetryIsStructurallyValid(proof)
                && proof.Matches(request))
                return facts with { GoalFacts = facts.GoalFacts with { Telemetry = proof } };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Telemetry is optional evidence for individual goals. A reader/file failure must not
            // become a fabricated failure or block independent verified safety.
        }
        return facts;
    }

    private async Task<ImmutableArray<VerifiedArchiveLease>> OpenPriorQualifyingLeaseAsync(
        OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding, OfficialRunExecution execution,
        CancellationToken ct)
    {
        var qualifying = binding.Sessions.SingleOrDefault(s => s.Kind == SessionKind.Qualifying);
        if (qualifying is null) return [];
        var receipt = snapshot.Verified?.Receipts.SingleOrDefault(r =>
            r.AttemptId == binding.AttemptId && r.SessionId == qualifying.SessionId
            && r.Kind == SessionKind.Qualifying);
        if (receipt is null || receipt.Evidence.IsDefaultOrEmpty)
            throw Conflict("Race settlement requires the exact prior qualifying receipt evidence.");
        // Reproduce the stored qualifying safety sequence when a weekend spans the rules update.
        var mergeContinuousContacts = snapshot.SafetyLedger.Single(entry => entry.SessionId == qualifying.SessionId)
            .Settlement.Diagnostics.RulesVersion is >= SafetyEngine.ContinuousContactRulesVersion;
        var review = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == qualifying.SessionId)
            ?? throw Conflict("Race settlement requires the prior qualifying review evidence.");
        if (review.Status == OfficialReviewStatus.Rejected || !review.Conflicts.IsEmpty)
            throw Conflict("A rejected review or unresolved qualifying evidence conflict blocks settlement.");
        var qEnd = snapshot.Verified?.QualifyingEnds.SingleOrDefault(e =>
            e.AttemptId == binding.AttemptId && e.SessionId == qualifying.SessionId);
        if (qEnd is null && execution.NativeSessionId is not > 0)
            throw Conflict("Race settlement requires the prior qualifying-end proof.");

        if (receipt.Evidence.Length > 1)
        {
            var branch = snapshot.Finality?.Branches.LastOrDefault(b =>
                b.AttemptId == binding.AttemptId && b.SessionId == qualifying.SessionId
                && b.Kind == SessionKind.Qualifying);
            if (branch is null
                || branch.Evidence.Length != receipt.Evidence.Length
                || !branch.Evidence.Select((r, i) => (r.Sha256, r.Length, i))
                    .SequenceEqual(receipt.Evidence.Select((r, i) => (r.Sha256, r.Length, i))))
                throw Conflict("The prior qualifying receipt evidence has no matching persisted resume branch.");
            VerifiedResumeBuild resume;
            try
            {
                resume = await VerifiedResumeFacts.BuildAsync(binding, execution, qualifying, branch, evidence, ct,
                        mergeContinuousContacts: mergeContinuousContacts)
                    .ConfigureAwait(false);
            }
            catch (LmuPersistenceException ex)
            {
                throw Conflict("The prior qualifying resume branch cannot be reopened and verified.", ex);
            }
            var leases = resume.Leases;
            try
            {
                foreach (var selected in leases)
                    VerifyLeasedEvidence(review, binding, execution, qualifying, selected);
                if (!resume.Facts.IsReady || resume.Facts.Kind != SessionKind.Qualifying)
                    throw Conflict("The prior qualifying resume branch no longer produces ready verified facts.");
                if (!qFactsMatch(resume.Facts, receipt, qEnd, branch, execution.NativeSessionId))
                    throw Conflict("The prior qualifying receipt no longer matches its rederived resume facts.");
                return leases;
            }
            catch
            {
                foreach (var lease in leases) lease.Dispose();
                throw;
            }
        }

        if (review.Evidence.Archive.Sha256 != receipt.Evidence[0].Sha256
            || review.Evidence.Archive.Length != receipt.Evidence[0].Length)
            throw Conflict("The prior qualifying receipt no longer matches its review evidence.");
        VerifiedArchiveLease single;
        try
        {
            single = await VerifiedArchiveLease.OpenAsync(evidence, review.Evidence.Archive, ct).ConfigureAwait(false);
        }
        catch (LmuPersistenceException ex)
        {
            throw Conflict("Prior qualifying evidence cannot be reopened and verified.", ex);
        }

        try
        {
            VerifyLeasedEvidence(review, binding, execution, qualifying, single);
            var qFacts = VerifiedSettlementFactsBuilder.Build(binding, execution, qualifying.SessionId, [single],
                mergeContinuousContacts: mergeContinuousContacts);
            if (!qFacts.IsReady || qFacts.Kind != SessionKind.Qualifying)
                throw Conflict("The prior qualifying evidence no longer produces ready verified facts.");
            if (!qFactsMatch(qFacts, receipt, qEnd, branch: null, execution.NativeSessionId))
                throw Conflict("The prior qualifying receipt no longer matches rederived verified facts.");
            return [single];
        }
        catch
        {
            single.Dispose();
            throw;
        }
    }

    private static bool qFactsMatch(VerifiedSettlementFacts facts,
        OfficialVerifiedSettlementReceipt receipt, OfficialQualifyingEndRecord? qEnd,
        OfficialResumeBranchRecord? branch, long? nativeSessionId)
    {
        var qEvidence = facts.Evidence;
        if (qEvidence.Length != receipt.Evidence.Length
            || !qEvidence.Select((e, i) => (e.Sha256, e.Length, i))
                .SequenceEqual(receipt.Evidence.Select((e, i) => (e.Sha256, e.Length, i)))
            || !facts.SafetyRecords.SequenceEqual(receipt.SafetyRecords)
            || facts.ClassPosition != receipt.ClassPosition
            || receipt.FactsDigest != OfficialVerifiedFingerprints.FactsDigest(
                SessionKind.Qualifying, facts.SafetyRecords, false, false, facts.ClassPosition)
            || receipt.Result != ResultState.None || receipt.HasFinalDnf || receipt.RaceFinished
            || !receipt.Goals.IsEmpty)
            return false;
        var leaf = receipt.Evidence[^1];
        if (nativeSessionId is > 0) return true; // The exact prior receipt/evidence was rederived above.
        if (qEnd is null) return false;
        if (qEnd.EvidenceSha256 != leaf.Sha256 || qEnd.EvidenceLength != leaf.Length
            || qEnd.Lifecycle is null)
            return false;
        if (branch is null)
            return qEnd.ResumeBranchId is null && qEnd.ResumeDerivationDigest is null;
        return qEnd.ResumeBranchId == branch.BranchId
            && qEnd.ResumeDerivationDigest == branch.DerivationDigest;
    }

    private static void VerifyLeasedEvidence(OfficialReviewCase review, OfficialAttemptBinding binding,
        OfficialRunExecution execution, OfficialSessionBinding session, VerifiedArchiveLease lease)
    {
        if (execution.NativeSessionId is { } native && (lease.NativeSessionId != native
            || lease.NativeLoadTimestamp != lease.Parsed.Timestamp))
            throw Conflict("Reopened result is not associated with this attempt's native weekend.");
        OfficialObservedFacts observed;
        try { observed = OfficialEvidenceFactsReader.Read(lease.Xml); }
        catch (FormatException ex) { throw Conflict("Reopened evidence has an ambiguous structure.", ex); }
        if (observed.Kind != session.Kind)
            throw Conflict("Reopened evidence is a different session kind.");
        var eligibility = execution.Eligibility
            ?? throw Conflict("Verified settlement requires the frozen execution eligibility.");
        if (!string.Equals(observed.PlayerName, eligibility.ExpectedPlayerName, StringComparison.Ordinal))
            throw Conflict("Reopened evidence has a different player identity.");
        if (!string.Equals(observed.VehicleFile, eligibility.ExpectedVehicleFile, StringComparison.Ordinal))
            throw Conflict("Reopened evidence has a different vehicle identity.");
        if (!string.Equals(observed.CarClass, "GT3", StringComparison.OrdinalIgnoreCase))
            throw Conflict("Reopened evidence does not observe the supported GT3 scoring class.");
        var setup = execution.Setup.Sessions.SingleOrDefault(s => s.Kind == session.Kind)
            ?? throw Conflict("The frozen setup has no matching scoring session.");
        var expectation = new LmuSessionExpectation(session.Kind, "frozen asset", execution.Setup.CarAssetId,
            setup.Length, DateTime.MinValue);
        var checks = LmuPostRaceCheck.Build(lease.Parsed with { Minutes = observed.Minutes },
            expectation, review.Context.ExpectedTrackNames);
        var failed = checks.Where(check => check.Status != LmuCheckStatus.Verified).ToArray();
        if (failed.Length == 0) return;
        if (failed.Any(check => check.Name is not ("Track" or "Length")))
            throw Conflict("Reopened evidence fails the vehicle/session configuration checks ("
                + string.Join(", ", failed.Select(check => check.Name))
                + "); only a proven matching archive may settle.");
        if (!HasEvidenceBoundAcceptance(review, lease, failed))
            throw Conflict("Reopened evidence has configuration anomalies without an evidence-bound existing acceptance.");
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

    /// <summary>
    /// Pure receipt reconstruction from one verified facts snapshot. It re-reads the stored review,
    /// qualifying proof/end, normal finality or human FinalDnf and goal evaluations. Any missing or
    /// changed input is a conflict, never a partial receipt.
    /// </summary>
    private static OfficialVerifiedSettlementReceipt BuildReceipt(OfficialCareerSnapshot snapshot,
        OfficialAttemptBinding binding, OfficialRunExecution execution, VerifiedSettlementFacts facts,
        Guid requestId, DateTime settledAtUtc)
    {
        RequireEligibleExecution(binding, execution);
        ValidateNewContent(binding);
        if (snapshot.SeriesPlan is { } seriesPlan)
        {
            var roundIndex = seriesPlan.IndexOf(binding.StageId);
            if (roundIndex < 0
                || seriesPlan.Rounds[roundIndex].Execution.TrackAssetId != execution.Setup.TrackAssetId
                || seriesPlan.Rounds[roundIndex].Execution.Season != execution.Setup.Season
                || seriesPlan.Rounds[roundIndex].SelectedCarAssetId != execution.Setup.CarAssetId)
                throw Conflict("The frozen execution does not match the current round's persisted plan.");
        }
        var session = binding.Sessions.SingleOrDefault(s => s.SessionId == facts.SessionId)
            ?? throw Conflict("The SessionId is not part of the active binding.");
        if (facts.Kind != session.Kind)
            throw Conflict("Verified facts are for a different session kind.");
        var review = RequireReview(snapshot, binding, execution, session);
        var evidenceRefs = facts.Evidence.Select(e =>
            new OfficialVerifiedEvidenceRef(e.Sha256, e.Length, e.ReaderVersion)).ToImmutableArray();
        if (evidenceRefs.IsEmpty || evidenceRefs[0].Sha256 != review.Evidence.Archive.Sha256
            || evidenceRefs[0].Length != review.Evidence.Archive.Length)
            throw Conflict("Verified evidence does not match the fixed review evidence.");

        var finalityState = snapshot.Finality ?? OfficialFinalityState.Empty;
        var finish = facts.FinishStatus;
        OfficialVerifiedFinalityProof? proof = null;
        ResultState result;
        var hasFinalDnf = false;
        string? qualifyingReceiptId = null;
        ImmutableArray<OfficialVerifiedGoalOutcome> goals = [];
        ImmutableArray<StableGoalId> goalsMet = [];
        var raceFinished = false;
        int? championshipPoints = null;
        var content = binding.Content;
        var series = content.Type == EventType.Championship;
        var finalStage = content.Stages.Length > 0 && content.Stages[^1].Id == binding.StageId;
        var includeOverall = !series || finalStage;

        if (session.Kind == SessionKind.Qualifying)
        {
            var end = snapshot.Verified?.QualifyingEnds.LastOrDefault(e =>
                e.AttemptId == binding.AttemptId && e.SessionId == session.SessionId);
            if (string.Equals(finish, FinishedNormally, StringComparison.Ordinal))
            {
                if (execution.NativeSessionId is not > 0 && (end is null
                    || end.Lifecycle is null
                    || end.EvidenceSha256 != evidenceRefs[^1].Sha256
                    || end.EvidenceLength != evidenceRefs[^1].Length
                    || end.ExecutionFingerprint != execution.Eligibility!.Fingerprint))
                    throw Conflict("Normal qualifying settlement requires the exact persisted qualifying-end observation with trusted lifecycle evidence.");
                if (finalityState.SaveDecisions.Any(d => d.SessionId == session.SessionId
                        && d.Decision == OfficialSaveDecisionKind.FinalDnf))
                    throw Conflict("A normal qualifying completion conflicts with a stored FinalDnf decision.");
                result = ResultState.None;
            }
            else if (string.Equals(finish, Dnf, StringComparison.Ordinal))
            {
                var decision = RequireFinalDnf(finalityState, binding.AttemptId, session);
                proof = BuildFinalDnfProof(decision, review, evidenceRefs);
                result = ResultState.Dnf;
                hasFinalDnf = true;
                if (series && finalStage)
                {
                    // The series ends at qualifying without a race; only accumulated points from
                    // already verified rounds remain eligible.
                    var prior = PriorRoundPoints(snapshot, binding);
                    var evaluation = GoalEvaluator.Evaluate(content.OverallGoals,
                        new GoalEvaluationFacts(SessionKind.Race, Dnf, facts.ClassPosition, true,
                            facts.EvidenceReferences, prior));
                    if (evaluation.HasUnknown)
                        throw Conflict("A required overall series goal fact is unknown; settlement is blocked rather than under-awarded.");
                    goals = evaluation.Goals.Select(g => new OfficialVerifiedGoalOutcome(
                        g.GoalId, g.Predicate!, g.Status.ToString(), g.Reason.ToString(), g.ClassPosition)).ToImmutableArray();
                    goalsMet = evaluation.MetGoalIds;
                    championshipPoints = 0;
                }
            }
            else
            {
                throw Conflict($"Qualifying evidence finishes as '{finish ?? "missing"}', not Finished Normally or DNF.");
            }
        }
        else
        {
            var normal = finalityState.Finalities.SingleOrDefault(f =>
                f.AttemptId == binding.AttemptId && f.SessionId == session.SessionId);
            var dnf = finalityState.SaveDecisions.SingleOrDefault(d =>
                d.AttemptId == binding.AttemptId && d.SessionId == session.SessionId
                && d.Decision == OfficialSaveDecisionKind.FinalDnf);
            if (string.Equals(finish, FinishedNormally, StringComparison.Ordinal))
            {
                if (normal is null)
                    throw Conflict("Race settlement requires an independent stored normal-finality decision.");
                if (facts.Evidence.Length > 1 && (!normal.FromResumeBranch || normal.BranchId is null))
                    throw Conflict("The selected resume branch is not the authority for the stored normal finality.");
                if (facts.Evidence.Length == 1 && normal.FromResumeBranch
                    && (execution.ResumeLoad?.SessionId != session.SessionId
                        || snapshot.Finality?.Branches.SingleOrDefault(b => b.BranchId == normal.BranchId) is not { Evidence.Length: 1 }))
                    throw Conflict("Single-file resume finality requires a confirmed native reload and its exact branch.");
                var proofEvidence = normal.FromResumeBranch ? evidenceRefs[^1] : evidenceRefs[0];
                if (normal.EvidenceSha256 != proofEvidence.Sha256
                    || normal.EvidenceLength != proofEvidence.Length
                    || normal.FinishStatus != FinishedNormally || !normal.SafetyFactsReady
                    || (normal.FromResumeBranch
                        && (normal.BranchId is null || normal.DerivationDigest is null)))
                    throw Conflict("The stored normal finality does not match the exact Race evidence and safety readiness.");
                if (dnf is not null)
                    throw Conflict("A normal Race finish conflicts with a stored FinalDnf decision.");
                proof = new OfficialVerifiedFinalityProof(OfficialVerifiedFinalityProofKind.NormalFinality,
                    normal.FinalityId, normal.EvidenceSha256, normal.EvidenceLength,
                    FinishedNormally, normal.SafetyFactsReady, normal.BranchId, normal.DerivationDigest);
                result = ResultState.Finished;
                raceFinished = true;
            }
            else if (string.Equals(finish, Dnf, StringComparison.Ordinal))
            {
                if (dnf is null)
                    throw Conflict("Race DNF settlement requires a matching persisted human FinalDnf decision.");
                if (normal is not null)
                    throw Conflict("A stored normal finality conflicts with a DNF settlement.");
                proof = BuildFinalDnfProof(dnf, review, evidenceRefs);
                result = ResultState.Dnf;
                hasFinalDnf = true;
            }
            else
            {
                throw Conflict($"Race evidence finishes as '{finish ?? "missing"}', not Finished Normally or DNF.");
            }

            int? roundPoints = null;
            int? totalPoints = null;
            if (series)
            {
                // Missing scoring facts are never treated as zero. A DNF is an explicit zero.
                roundPoints = ChampionshipPoints.Award(raceFinished, facts.ClassPosition, hasFinalDnf)
                    ?? throw Conflict("A series round has no verified GT3 class position; points cannot be awarded or defaulted to zero.");
                totalPoints = finalStage
                    ? checked(PriorRoundPoints(snapshot, binding) + roundPoints.Value)
                    : roundPoints;
            }

            var evaluation = GoalEvaluator.Evaluate(
                AuthoredGoalsFor(content, binding.StageId, includeOverall),
                facts.ToGoalEvaluationFacts() with { ChampionshipPoints = totalPoints });
            if (evaluation.HasBlockingUnknown)
                throw Conflict("A required Race goal fact is unknown; settlement is blocked rather than under-awarded: "
                    + string.Join(", ", evaluation.Goals.Where(g => g.Status == GoalEvaluationStatus.Unknown
                            && !GoalEvaluator.IsMeasurementOnlyUnknown(g))
                        .Select(g => $"{g.GoalId.Value}:{g.Reason}")));
            goals = evaluation.Goals.Select(g => new OfficialVerifiedGoalOutcome(
                g.GoalId, g.Predicate!, g.Status.ToString(), g.Reason.ToString(), g.ClassPosition)).ToImmutableArray();
            goalsMet = evaluation.MetGoalIds;
            championshipPoints = roundPoints;

            var qualifying = binding.Sessions.SingleOrDefault(s => s.Kind == SessionKind.Qualifying);
            if (qualifying is not null)
            {
                var qReceipt = snapshot.Verified?.Receipts.SingleOrDefault(r =>
                    r.AttemptId == binding.AttemptId && r.SessionId == qualifying.SessionId
                    && r.Kind == SessionKind.Qualifying);
                if (qReceipt is null || qReceipt.Result != ResultState.None)
                    throw Conflict("Race settlement requires its qualifying safety receipt.");
                var end = snapshot.Verified?.QualifyingEnds.LastOrDefault(e =>
                    e.AttemptId == binding.AttemptId && e.SessionId == qualifying.SessionId);
                if (execution.NativeSessionId is not > 0 && (end is null || qReceipt.Evidence.IsDefaultOrEmpty
                    || qReceipt.Evidence[^1].Sha256 != end.EvidenceSha256
                    || qReceipt.Evidence[^1].Length != end.EvidenceLength))
                    throw Conflict("Race settlement requires the exact persisted qualifying-end proof.");
                qualifyingReceiptId = qReceipt.RequestFingerprint;
            }
        }

        // Race receipts are v2 because they retain durable measurement facts. Qualifying receipts
        // keep the exact legacy v1 shape and digest.
        var goalFacts = session.Kind == SessionKind.Race ? facts.GoalFacts : null;
        var version = session.Kind == SessionKind.Race
            ? OfficialVerifiedVersions.ReceiptV2
            : OfficialVerifiedVersions.Receipt;
        var factsDigest = OfficialVerifiedFingerprints.FactsDigest(session.Kind, facts.SafetyRecords,
            hasFinalDnf, raceFinished, facts.ClassPosition, goalFacts);
        var receipt = new OfficialVerifiedSettlementReceipt(
            version, requestId, string.Empty, FactSource.VerifiedLmu,
            binding.CareerId, binding.EventId, binding.AttemptId, binding.StageId, session.SessionId, session.Kind,
            binding.Content.RulesVersion, binding.ContentSha256, execution.SetupSha256,
            execution.Eligibility!.Fingerprint,
            review.Id, review.SubjectFingerprint, review.Version, evidenceRefs, factsDigest,
            facts.SafetyRecords, hasFinalDnf, raceFinished, facts.ClassPosition,
            goals, goalsMet, result, settledAtUtc, binding.Sessions, qualifyingReceiptId, proof,
            championshipPoints, goalFacts);
        return receipt with { RequestFingerprint = OfficialVerifiedFingerprints.Receipt(receipt) };
    }

    /// <summary>
    /// Points from every already-settled round of this attempt, before the current stage. The final
    /// round may only claim a cumulative threshold when every prior round has exactly one decisive
    /// verified receipt; a qualifying DNF is an explicit zero-point round.
    /// </summary>
    private static int PriorRoundPoints(OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding)
    {
        var content = binding.Content;
        var receipts = snapshot.Verified?.Receipts ?? [];
        var total = 0;
        foreach (var stage in content.Stages)
        {
            if (stage.Id == binding.StageId) return total;
            var races = receipts.Where(receipt => receipt.AttemptId == binding.AttemptId
                && receipt.StageId == stage.Id && receipt.Kind == SessionKind.Race).ToArray();
            if (races.Length == 1)
            {
                if (races[0].ChampionshipPoints is not { } points)
                    throw Conflict("A prior series round has no verified points fact.");
                total = checked(total + points);
                continue;
            }
            if (races.Length > 1)
                throw Conflict("A prior series round has more than one race receipt.");
            if (receipts.Count(receipt => receipt.AttemptId == binding.AttemptId
                    && receipt.StageId == stage.Id && receipt.Kind == SessionKind.Qualifying
                    && receipt.Result == ResultState.Dnf) != 1)
                throw Conflict("Every prior series round must have one decisive verified receipt before the final round.");
        }
        throw Conflict("The binding stage is not part of the frozen series content.");
    }

    private static OfficialCareerSnapshot Apply(OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding,
        OfficialRunExecution execution, OfficialVerifiedSettlementReceipt receipt, bool terminal,
        OfficialBestLapRecord? bestLap)
    {
        var safety = SafetyEngine.Settle(snapshot.Safety, new SessionSafetyFacts
        {
            SessionId = receipt.SessionId,
            Kind = receipt.Kind,
            Records = receipt.SafetyRecords,
            HasFinalDnf = receipt.HasFinalDnf,
            Source = FactSource.VerifiedLmu,
            IsPrivateQualifying = receipt.Kind == SessionKind.Qualifying
                && execution.Setup.Rules?.PrivateQualifying == true
        }, snapshot.SafetyLedger.ToImmutableDictionary(e => e.SessionId, e => e.Settlement));
        if (safety is not SafetySettlementResult.Settled settled)
            throw Conflict("Verified safety facts cannot be settled against the current ledger.");

        var career = snapshot.Career with { Grade = settled.State.Grade };
        if (receipt.Kind == SessionKind.Race || receipt.Result == ResultState.Dnf)
        {
            var stage = StageSettlement.Settle(career, EventFrom(binding.Content), binding.StageId, receipt.Result);
            if (stage is not StageSettlementResult.Settled settledStage)
                throw Conflict("The frozen stage cannot be settled in its current state.");
            career = settledStage.Career;
        }
        foreach (var goal in receipt.GoalsMet)
            career = GoalClaiming.Claim(career, goal).Career;
        var starAwards = receipt.GoalsMet.IsEmpty
            ? snapshot.StarAwards
            : OfficialStarAwards.Append(snapshot, binding.Content, receipt.GoalsMet);

        var ledger = settled.Ledger.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal)
            .Select(kv => new OfficialSafetyLedgerEntry(kv.Key, kv.Value)).ToImmutableArray();
        var state = snapshot.Verified ?? new OfficialVerifiedState(
            OfficialVerifiedVersions.Envelope, [], [], []);
        var receipts = state.Receipts.Add(receipt);
        state = state with { BestLaps = MergeBestLap(state.BestLaps, bestLap) };

        if (terminal)
        {
            // Every round archives its own binding, execution and finality context; the same
            // AttemptId continues into the next round without a new enrollment.
            var audit = new OfficialCompletedAttemptRecord(
                OfficialVerifiedVersions.CompletedAttempt, receipt.RequestId, string.Empty,
                binding.CareerId, binding.EventId, binding.AttemptId, binding.StageId, receipt.Result,
                receipt.RequestFingerprint, binding, execution,
                snapshot.Finality ?? OfficialFinalityState.Empty, receipt.SettledAtUtc);
            audit = audit with { AuditId = OfficialVerifiedFingerprints.CompletedAttempt(audit) };
            var attemptEnded = career.ActiveAttempt is null;
            return snapshot with
            {
                Career = career,
                StarAwards = starAwards,
                Safety = settled.State,
                SafetyLedger = ledger,
                Verified = state with
                {
                    Receipts = receipts,
                    CompletedAttempts = state.CompletedAttempts.Add(audit)
                },
                ActiveBinding = null,
                ActiveExecution = null,
                Finality = null,
                SeriesPlan = attemptEnded ? null : snapshot.SeriesPlan,
                Revision = checked(snapshot.Revision + 1)
            };
        }

        return snapshot with
        {
            Career = career,
            StarAwards = starAwards,
            Safety = settled.State,
            SafetyLedger = ledger,
            Verified = state with { Receipts = receipts },
            Revision = checked(snapshot.Revision + 1)
        };
    }

    private static bool IsTerminal(OfficialVerifiedSettlementReceipt receipt) =>
        receipt.Kind == SessionKind.Race || receipt.Result == ResultState.Dnf;

    private static OfficialReviewCase RequireReview(OfficialCareerSnapshot snapshot,
        OfficialAttemptBinding binding, OfficialRunExecution execution, OfficialSessionBinding session)
    {
        var review = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == session.SessionId)
            ?? throw Conflict("No fixed review object exists for the bound session.");
        var context = review.Context;
        var setup = execution.Setup.Sessions.SingleOrDefault(s => s.Kind == session.Kind)
            ?? throw Conflict("The frozen setup has no matching scoring session.");
        if (context.CareerId != binding.CareerId || context.EventId != binding.EventId
            || context.AttemptId != binding.AttemptId || context.StageId != binding.StageId
            || context.SessionId != session.SessionId || context.Kind != session.Kind
            || context.RulesVersion != binding.Content.RulesVersion
            || context.ContentSha256 != binding.ContentSha256
            || context.SetupSha256 != execution.SetupSha256 || context.CarAssetId != execution.Setup.CarAssetId
            || context.ExpectedLength != setup.Length)
            throw Conflict("The review object no longer matches the frozen binding, rules or configuration.");
        if (review.Evidence.RunId != execution.RunId)
            throw Conflict("The review evidence belongs to a different execution run.");
        if (review.Status == OfficialReviewStatus.Rejected || !review.Conflicts.IsEmpty)
            throw Conflict("A rejected review or unresolved evidence conflict blocks settlement.");
        if (!Path.IsPathFullyQualified(review.Evidence.Archive.ArchivedPath)
            || review.Evidence.Archive.Length <= 0
            || review.Evidence.Fingerprint != OfficialReviewCapture.EvidenceFingerprint(review.Evidence.Archive))
            throw Conflict("The review evidence is not a fixed verified archive reference.");
        return review;
    }

    private static OfficialRunCandidate RequireCandidate(OfficialRunExecution execution, OfficialSessionBinding session)
    {
        var candidates = execution.Checkpoint?.Sessions
            .Where(c => c.SessionId == session.SessionId && c.Kind == session.Kind
                && c.Status == LmuRunSessionStatus.Collected).ToArray() ?? [];
        if (candidates.Length != 1) throw Conflict("Verified settlement requires exactly one collected candidate.");
        return candidates[0];
    }

    private static OfficialSaveDecisionRecord RequireFinalDnf(OfficialFinalityState state,
        AttemptId attemptId, OfficialSessionBinding session) =>
        state.SaveDecisions.SingleOrDefault(d => d.AttemptId == attemptId
            && d.SessionId == session.SessionId && d.Decision == OfficialSaveDecisionKind.FinalDnf)
        ?? throw Conflict("A non-finished settlement requires a matching persisted human FinalDnf decision.");

    private static OfficialVerifiedFinalityProof BuildFinalDnfProof(OfficialSaveDecisionRecord decision,
        OfficialReviewCase review, ImmutableArray<OfficialVerifiedEvidenceRef> evidence)
    {
        var resumed = decision.ResumeBranchId is not null;
        var target = resumed ? evidence[^1] : evidence[0];
        RequireFinalDnfLink(decision, review, target, resumed);
        return new OfficialVerifiedFinalityProof(OfficialVerifiedFinalityProofKind.FinalDnf,
            decision.DecisionId, target.Sha256, target.Length, Dnf, true,
            decision.ResumeBranchId, decision.ResumeDerivationDigest);
    }

    private static void RequireFinalDnfLink(OfficialSaveDecisionRecord decision, OfficialReviewCase review,
        OfficialVerifiedEvidenceRef evidence, bool resumed)
    {
        if (decision.EvidenceLinkVersion != OfficialFinalityVersions.FinalDnfEvidenceLinkVersion
            || decision.ReviewId != review.Id
            || decision.ReviewSubjectFingerprint != review.SubjectFingerprint
            || decision.ReviewVersion is null || decision.ReviewVersion > review.Version
            || decision.EvidenceSha256 != evidence.Sha256
            || decision.EvidenceLength != evidence.Length
            || (resumed != (decision.ResumeBranchId is not null))
            || (decision.ResumeBranchId is null) != (decision.ResumeDerivationDigest is null))
            throw Conflict("FinalDnf was not captured against this exact review/evidence; legacy decisions are not adopted.");
    }

    private static void ValidateNewContent(OfficialAttemptBinding binding)
    {
        var content = binding.Content;
        var series = content.Type == EventType.Championship;
        if ((!series && content.Stages.Length != 1) || (series && content.Stages.Length < 2)
            || content.PredicateVersion != GoalPredicate.V1
            || binding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race])
            throw Conflict("Verified settlement requires newly frozen version-1 ordered Qualifying+Race content; legacy or race-only content is never adopted.");
        var ids = new HashSet<StableGoalId>();
        foreach (var goal in StageGoals(content).Concat(content.OverallGoals))
        {
            if (!ids.Add(goal.Id) || goal.Predicate is null
                || goal.Predicate.Version != GoalPredicate.V1 || !goal.Predicate.IsSupported)
                throw Conflict("Every authored goal must have one complete, supported version-1 predicate before settlement.");
        }
        if (!series) return;
        // A series overall goal must be cumulative points; a final-round position goal can never be
        // silently awarded as series progress.
        if (content.OverallGoals.Length == 0)
            throw Conflict("A series requires at least one overall ChampionshipPointsAtLeast goal.");
        foreach (var goal in content.OverallGoals)
            if (goal.Predicate!.Kind != GoalPredicateKind.ChampionshipPointsAtLeast)
                throw Conflict("Series overall goals must use ChampionshipPointsAtLeast, not a single-round position predicate.");
        foreach (var goal in StageGoals(content))
            if (goal.Predicate!.Kind == GoalPredicateKind.ChampionshipPointsAtLeast)
                throw Conflict("Championship points goals belong to the overall series goals, not a single round.");
    }

    private static IEnumerable<GoalDefinition> StageGoals(FrozenOfficialEvent content) =>
        content.Stages.SelectMany(stage => stage.Goals);

    /// <summary>Round goals are always local; overall goals are evaluated only on the final round.</summary>
    private static ImmutableArray<GoalDefinition> AuthoredGoalsFor(FrozenOfficialEvent content,
        StageId stageId, bool includeOverall) =>
        (content.Stages.FirstOrDefault(stage => stage.Id == stageId)?.Goals ?? [])
            .Concat(includeOverall ? content.OverallGoals : [])
            .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal).ToImmutableArray();

    private static void RequireEligibleExecution(OfficialAttemptBinding binding, OfficialRunExecution execution)
    {
        if (execution.AttemptId != binding.AttemptId || execution.Eligibility is null)
            throw Conflict("Verified settlement requires the frozen eligible execution of this attempt.");
        try
        {
            OfficialCareerStore.ValidateSetup(binding, execution.Setup);
            OfficialCareerStore.ValidateEligibility(binding, execution);
        }
        catch (OfficialPersistenceException ex)
        {
            throw Conflict("The frozen setup or eligibility is no longer valid.", ex);
        }
    }

    private static OfficialAttemptBinding RequireActiveBinding(OfficialCareerSnapshot snapshot, AttemptId attemptId) =>
        snapshot.ActiveBinding is { } binding && binding.AttemptId == attemptId
            ? binding : throw Conflict("This career/attempt has no matching active pre-race binding.");

    private static OfficialRunExecution RequireExecution(OfficialCareerSnapshot snapshot, AttemptId attemptId) =>
        snapshot.ActiveExecution is { } execution && execution.AttemptId == attemptId
            ? execution : throw Conflict("This attempt has no frozen execution.");

    private static OfficialSettlementResult Applied(OfficialVerifiedSettlementReceipt receipt, long revision) =>
        new(OfficialSettlementStatus.Applied, "Settled from verified evidence.", receipt.RequestFingerprint,
            receipt.RequestId, receipt.Kind, receipt.Result, receipt.GoalsMet, revision);

    private static OfficialSettlementResult Replayed(OfficialVerifiedSettlementReceipt receipt, long revision) =>
        new(OfficialSettlementStatus.Replayed, "The exact receipt already exists.", receipt.RequestFingerprint,
            receipt.RequestId, receipt.Kind, receipt.Result, receipt.GoalsMet, revision);

    private static OfficialSettlementResult Blocked(string reason, Guid requestId, long revision) =>
        new(OfficialSettlementStatus.Blocked, reason, null, requestId, null, null, [], revision);

    private static bool IsSameRequest(OfficialVerifiedSettlementReceipt receipt, CareerId careerId,
        AttemptId attemptId, SessionId sessionId) =>
        receipt.CareerId == careerId && receipt.AttemptId == attemptId && receipt.SessionId == sessionId;

    private static OfficialVerifiedSettlementReceipt? FindReceipt(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Verified?.Receipts.SingleOrDefault(r => r.RequestId == requestId);

    private static OfficialVerifiedSettlementReceipt? FindSessionReceipt(OfficialCareerSnapshot snapshot,
        AttemptId attemptId, SessionId sessionId) =>
        snapshot.Verified?.Receipts.SingleOrDefault(r => r.AttemptId == attemptId && r.SessionId == sessionId);

    private static EventDefinition EventFrom(FrozenOfficialEvent content) => new(
        content.Id, content.Title, content.Type, content.RequiredGrade, content.StarsRequired,
        content.Prerequisites.ToArray(),
        OwnershipRequirements.Of(content.Ownership.Dlc, content.Ownership.Cars, content.Ownership.Tracks,
            content.Ownership.Seasons, content.Ownership.ContentLicenses),
        content.Stages.Select(s => new StageDefinition(s.Id, s.Title, s.Goals.ToArray()) { RaceInfo = s.RaceInfo })
            .ToArray(),
        content.OverallGoals.ToArray());

    private async Task<OfficialCareerSnapshot> LoadAsync(CareerId careerId, CancellationToken ct) =>
        await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
        ?? throw Conflict("The formal career does not exist.");

    private DateTime UtcNow()
    {
        var now = (utcNow ?? (() => DateTime.UtcNow))();
        if (now.Kind != DateTimeKind.Utc) throw Conflict("Settlement timestamps must be UTC.");
        return now;
    }

    private static OfficialPersistenceException Conflict(string message, Exception? inner = null) =>
        new(OfficialPersistenceError.Conflict, message, inner);

    private sealed record Prepared(
        OfficialVerifiedSettlementReceipt Receipt,
        VerifiedSettlementFacts Facts,
        long ExpectedRevision,
        bool Terminal,
        ImmutableArray<VerifiedArchiveLease> Leases,
        OfficialBestLapRecord? BestLap);
}
