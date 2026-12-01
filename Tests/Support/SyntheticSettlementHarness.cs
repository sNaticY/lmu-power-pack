using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;

namespace LMUPowerPack.Tests.Support;

/// <summary>Complete synthetic facts. This is deliberately not a public production API: the
/// harness accepts only marked synthetic careers in an explicit isolated directory.</summary>
internal sealed record SyntheticSessionFacts(
    SessionKind Kind,
    ImmutableArray<SafetyRecord> SafetyRecords,
    bool HasFinalDnf,
    bool RaceFinished,
    int? ClassPosition,
    FactSource Source);

/// <summary>
/// A proposal is self-describing so an exact restart/replay does not depend on the latest run,
/// paths or RunIds. Fingerprint is the settlement identity used for idempotency.
/// </summary>
internal sealed record OfficialSettlementProposal(
    Guid RequestId,
    CareerId CareerId,
    EventId EventId,
    AttemptId AttemptId,
    StageId StageId,
    ImmutableArray<OfficialSessionBinding> RequiredSessions,
    SessionId SessionId,
    SessionKind Kind,
    string RulesVersion,
    string ContentSha256,
    string SetupSha256,
    string ReviewId,
    string ReviewSubjectFingerprint,
    long ReviewVersion,
    ImmutableArray<OfficialReviewEvidence> Evidence,
    SyntheticSessionFacts Facts,
    ImmutableArray<SyntheticGoalBinding> GoalPlan,
    string GoalPlanFingerprint,
    string FactsDigest,
    long ExpectedRevision)
{
    internal string Fingerprint => OfficialSettlementFingerprints.RequestFingerprint(
        CareerId, EventId, AttemptId, StageId, SessionId, Kind, RulesVersion, ContentSha256, SetupSha256,
        ReviewId, ReviewSubjectFingerprint, ReviewVersion,
        Evidence.IsDefault ? [] : Evidence.Select(e => e.Fingerprint).ToImmutableArray(),
        FactsDigest, GoalPlan, GoalPlanFingerprint, RequiredSessions);

    internal static OfficialSettlementProposal FromRecord(OfficialSettlementRecord record, long expectedRevision = 0) => new(
        record.RequestId, record.CareerId, record.EventId, record.AttemptId, record.StageId,
        record.RequiredSessions, record.SessionId, record.Kind, record.RulesVersion, record.ContentSha256,
        record.SetupSha256, record.ReviewId, record.ReviewSubjectFingerprint, record.ReviewVersion, record.Evidence,
        new SyntheticSessionFacts(record.Kind, record.SafetyRecords, record.HasFinalDnf, record.RaceFinished,
            record.ClassPosition, FactSource.SyntheticFixture),
        record.GoalPlan, record.GoalPlanFingerprint, record.FactsDigest, expectedRevision);
}

/// <summary>
/// Isolated synthetic settlement harness. It is internal, requires non-default stores and a marked
/// synthetic career, and never touches LMU. Real finality/safety blockers in OfficialReviewService
/// are not changed; this type only exercises the complete synthetic facts path.
/// </summary>
internal sealed class SyntheticSettlementHarness
{
    private readonly OfficialCareerStore _careers;
    private readonly LmuEvidenceStore _evidence;
    private readonly Func<DateTime> _utcNow;

    internal SyntheticSettlementHarness(OfficialCareerStore careers, LmuEvidenceStore evidence, Func<DateTime>? utcNow = null)
    {
        _careers = careers ?? throw new ArgumentNullException(nameof(careers));
        _evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        if (careers.IsDefaultDirectory)
            throw new InvalidOperationException("Synthetic settlement requires an explicit isolated directory, not the production default.");
        if (evidence.UsesDefaultDirectory)
            throw new InvalidOperationException("Synthetic evidence requires an explicit isolated directory, not the production default.");
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Freeze every authored goal id to an executable predicate before collection begins.</summary>
    internal Task<OfficialSyntheticGoalPlan> FreezeGoalPlanAsync(
        CareerId careerId,
        AttemptId attemptId,
        IReadOnlyDictionary<StableGoalId, SyntheticGoalPredicate> predicates,
        long expectedRevision,
        CancellationToken ct = default)
    {
        if (predicates is null) throw Invalid("Explicit synthetic goal predicates are required.");
        var supplied = predicates.ToImmutableDictionary(kv => kv.Key, kv => kv.Value);
        return _careers.MutateAsync(careerId, expectedRevision, (current, _) =>
        {
            RequireSynthetic(current);
            var binding = current.ActiveBinding ?? throw Conflict("There is no active binding to freeze goals for.");
            if (binding.AttemptId != attemptId) throw Conflict("This attempt has no matching pre-race binding.");
            if (current.ActiveExecution is not null)
                throw Conflict("Goal predicates must be frozen before collection starts; this attempt has already dispatched.");
            RequireBindingScope(binding);
            var authored = AuthoredGoalIds(binding.Content);
            if (supplied.Count != authored.Length || authored.Any(id => !supplied.ContainsKey(id))
                || supplied.Keys.Any(id => !authored.Contains(id)))
                throw Invalid("Every authored goal must be mapped exactly; unknown or missing goal ids block settlement.");
            foreach (var predicate in supplied.Values)
                if (!OfficialSettlementFingerprints.ValidPredicate(predicate))
                    throw Invalid("Only Finished and ClassPositionAtMost(1..99) are executable synthetic predicates.");
            var goals = authored.Select(id => new SyntheticGoalBinding(id, supplied[id])).ToImmutableArray();
            var fingerprint = OfficialSettlementFingerprints.GoalPlanFingerprint(
                binding.EventId, binding.AttemptId, binding.StageId, binding.ContentSha256, goals);
            if (current.SyntheticGoalPlan is { } existing)
            {
                if (existing.Fingerprint == fingerprint) return (current, existing);
                throw Conflict("Synthetic goal predicates were already frozen differently for this attempt.");
            }
            var plan = new OfficialSyntheticGoalPlan(binding.EventId, binding.AttemptId, binding.StageId,
                binding.ContentSha256, goals, fingerprint);
            return (current with { SyntheticGoalPlan = plan, Revision = checked(current.Revision + 1) }, plan);
        }, ct);
    }

    /// <summary>
    /// Build a proposal from the frozen binding, review and goal plan. No archive is read here;
    /// Commit re-reads and reparses the exact evidence set.
    /// </summary>
    internal async Task<OfficialSettlementProposal> BuildProposalAsync(
        CareerId careerId,
        AttemptId attemptId,
        SessionId sessionId,
        Guid requestId,
        SyntheticSessionFacts facts,
        long expectedRevision,
        CancellationToken ct = default)
    {
        if (requestId == Guid.Empty) throw Invalid("An explicit request id is required.");
        RequireFactsShape(facts);
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw Invalid("Formal career does not exist.");
        return BuildProposalCore(snapshot, attemptId, sessionId, requestId, facts, expectedRevision);
    }

    /// <summary>
    /// Atomic per-session commit. Receipt lookup happens before any version/active/evidence check;
    /// exact replays never write, while changed intent for an already-settled session conflicts.
    /// </summary>
    internal async Task<OfficialSettlementRecord> CommitAsync(
        OfficialSettlementProposal proposal,
        CancellationToken ct = default)
    {
        if (proposal is null) throw Invalid("A settlement proposal is required.");
        if (proposal.RequestId == Guid.Empty) throw Invalid("An explicit request id is required.");
        RequireFactsShape(proposal.Facts);
        if (proposal.FactsDigest != OfficialSettlementFingerprints.FactsDigest(proposal.Facts.Kind,
                proposal.Facts.SafetyRecords, proposal.Facts.HasFinalDnf, proposal.Facts.RaceFinished,
                proposal.Facts.ClassPosition, proposal.Facts.Source))
            throw Conflict("The proposal facts digest does not match its complete facts.");

        var initial = await _careers.LoadAsync(proposal.CareerId, ct).ConfigureAwait(false)
            ?? throw Invalid("Formal career does not exist.");
        if (FindReceipt(initial, proposal) is { } replay) return replay;

        RequireSynthetic(initial);
        if (initial.Revision != proposal.ExpectedRevision)
            throw Conflict("The formal career changed after the proposal; no settlement was written.");
        var expected = BuildProposalCore(initial, proposal.AttemptId, proposal.SessionId,
            proposal.RequestId, proposal.Facts, proposal.ExpectedRevision);
        if (expected.Fingerprint != proposal.Fingerprint)
            throw Conflict("The proposal no longer matches its binding, review, rules, evidence set or facts.");

        var currentLeases = new List<LmuVerifiedArchive>();
        var priorLeases = new List<LmuVerifiedArchive>();
        try
        {
            try
            {
                foreach (var evidence in expected.Evidence)
                    currentLeases.Add(await _evidence.OpenVerifiedAsync(evidence.Archive, ct).ConfigureAwait(false));
                // Previously committed evidence damage blocks new awards but never revokes the receipt
                // itself: exact replays returned above without touching these archives.
                foreach (var record in initial.Settlements)
                    foreach (var evidence in record.Evidence)
                        priorLeases.Add(await _evidence.OpenVerifiedAsync(evidence.Archive, ct).ConfigureAwait(false));
            }
            catch (LmuPersistenceException ex)
            {
                throw Conflict("Committed or proposed evidence cannot be reopened and reparsed; no settlement was written.", ex);
            }

            var review = initial.Reviews.SingleOrDefault(r => r.Id == expected.ReviewId)
                ?? throw Conflict("The fixed review object is missing.");
            ValidateObserved(expected, review.Context, currentLeases[0]);

            return await _careers.MutateAsync(proposal.CareerId, null, (current, _) =>
            {
                // Recheck the receipt under the writer lock. Two concurrent exact commits therefore
                // return the same receipt and the second performs no write.
                if (FindReceipt(current, proposal) is { } existing) return (current, existing);
                RequireSynthetic(current);
                if (current.Revision != proposal.ExpectedRevision)
                    throw Conflict("The formal career changed while awaiting the writer lock.");
                var rebuilt = BuildProposalCore(current, proposal.AttemptId, proposal.SessionId,
                    proposal.RequestId, proposal.Facts, proposal.ExpectedRevision);
                if (rebuilt.Fingerprint != proposal.Fingerprint)
                    throw Conflict("The proposal changed between validation and commit.");
                var now = UtcNow();
                var record = Apply(current, rebuilt, now);
                return (record.Next, record.Receipt);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var lease in currentLeases) lease.Dispose();
            foreach (var lease in priorLeases) lease.Dispose();
        }
    }

    private static OfficialSettlementProposal BuildProposalCore(
        OfficialCareerSnapshot snapshot,
        AttemptId attemptId,
        SessionId sessionId,
        Guid requestId,
        SyntheticSessionFacts facts,
        long expectedRevision)
    {
        RequireSynthetic(snapshot);
        var binding = snapshot.ActiveBinding ?? throw Conflict("The attempt has no pre-race binding.");
        if (binding.AttemptId != attemptId) throw Conflict("This attempt has no matching pre-race binding.");
        RequireBindingScope(binding);
        var session = binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId)
            ?? throw Conflict("The SessionId is not one of the bound scoring sessions.");
        if (facts.Kind != session.Kind) throw Conflict("Facts do not belong to the bound session kind.");
        var execution = snapshot.ActiveExecution
            ?? throw Conflict("The attempt has no frozen execution or configuration.");
        if (execution.AttemptId != attemptId) throw Conflict("Execution does not belong to this attempt.");
        var review = RequireReview(snapshot, binding, execution, session);
        var plan = RequirePlan(snapshot, binding);
        if (session.Kind == SessionKind.Race && binding.Sessions.Any(s => s.Kind == SessionKind.Qualifying))
        {
            var qualifying = binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying);
            if (!snapshot.Settlements.Any(r => r.SessionId == qualifying.SessionId
                    && r.Kind == SessionKind.Qualifying && r.AttemptId == binding.AttemptId))
                throw Conflict("The bound qualifying session must settle before the race.");
            if (snapshot.Settlements.Any(r => r.AttemptId == binding.AttemptId && r.Kind == SessionKind.Race))
                throw Conflict("This race already has a committed settlement.");
        }

        var evidence = OrderedEvidence(review);
        var evidenceFingerprints = evidence.Select(e => e.Fingerprint).ToImmutableArray();
        var factsDigest = OfficialSettlementFingerprints.FactsDigest(
            facts.Kind, facts.SafetyRecords, facts.HasFinalDnf, facts.RaceFinished, facts.ClassPosition, facts.Source);
        var fingerprint = OfficialSettlementFingerprints.RequestFingerprint(
            binding.CareerId, binding.EventId, binding.AttemptId, binding.StageId, session.SessionId, session.Kind,
            binding.Content.RulesVersion, binding.ContentSha256, execution.SetupSha256, review.Id,
            review.SubjectFingerprint, review.Version, evidenceFingerprints, factsDigest, plan.Goals, plan.Fingerprint,
            binding.Sessions);
        return new OfficialSettlementProposal(requestId, binding.CareerId, binding.EventId, binding.AttemptId,
            binding.StageId, binding.Sessions, session.SessionId, session.Kind, binding.Content.RulesVersion,
            binding.ContentSha256, execution.SetupSha256, review.Id, review.SubjectFingerprint, review.Version,
            evidence, facts, plan.Goals, plan.Fingerprint, factsDigest, expectedRevision);
    }

    private (OfficialCareerSnapshot Next, OfficialSettlementRecord Receipt) Apply(
        OfficialCareerSnapshot current, OfficialSettlementProposal proposal, DateTime now)
    {
        var binding = current.ActiveBinding
            ?? throw Conflict("The pre-race binding disappeared before commit.");
        if (now < binding.BoundAtUtc) throw Conflict("Settlement time cannot precede the binding.");
        var safetyFacts = new SessionSafetyFacts
        {
            SessionId = proposal.SessionId,
            Kind = proposal.Kind,
            Records = proposal.Facts.SafetyRecords,
            HasFinalDnf = proposal.Facts.HasFinalDnf,
            Source = FactSource.SyntheticFixture
        };
        var safety = SafetyEngine.Settle(current.Safety, safetyFacts,
            current.SafetyLedger.ToImmutableDictionary(e => e.SessionId, e => e.Settlement));
        if (safety is not SafetySettlementResult.Settled settled)
            throw Conflict("Safety facts cannot be settled (conflict, provenance mismatch or invalid input).");

        var goalsMet = EvaluateGoals(proposal);
        // CareerState.Grade and SafetyState.Grade are one authoritative license value and are
        // cross-checked by the store, so every settlement updates both in this commit.
        var career = current.Career with { Grade = settled.State.Grade };
        var result = ResultState.None;
        if (proposal.Kind == SessionKind.Race)
        {
            result = proposal.Facts.RaceFinished ? ResultState.Finished : ResultState.Dnf;
            var stage = StageSettlement.Settle(career, EventFrom(binding.Content), proposal.StageId, result);
            if (stage is not StageSettlementResult.Settled settledStage)
                throw Conflict("The frozen stage cannot be settled in its current state.");
            career = settledStage.Career;
        }
        foreach (var goal in goalsMet)
            career = GoalClaiming.Claim(career, goal).Career;

        var receipt = new OfficialSettlementRecord(
            proposal.RequestId, proposal.Fingerprint, proposal.CareerId, proposal.EventId, proposal.AttemptId,
            proposal.StageId, proposal.SessionId, proposal.Kind, proposal.RulesVersion, proposal.ContentSha256,
            proposal.SetupSha256, proposal.ReviewId, proposal.ReviewSubjectFingerprint, proposal.ReviewVersion,
            proposal.Evidence, proposal.FactsDigest, proposal.Facts.SafetyRecords, proposal.Facts.HasFinalDnf,
            proposal.Facts.RaceFinished, proposal.Facts.ClassPosition, proposal.GoalPlan,
            proposal.GoalPlanFingerprint, goalsMet, result, now, proposal.RequiredSessions);
        var ledger = settled.Ledger.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal)
            .Select(kv => new OfficialSafetyLedgerEntry(kv.Key, kv.Value)).ToImmutableArray();
        var next = current with
        {
            Career = career,
            Safety = settled.State,
            SafetyLedger = ledger,
            Settlements = current.Settlements.Add(receipt),
            ActiveBinding = proposal.Kind == SessionKind.Race ? null : current.ActiveBinding,
            ActiveExecution = proposal.Kind == SessionKind.Race ? null : current.ActiveExecution,
            SyntheticGoalPlan = proposal.Kind == SessionKind.Race ? null : current.SyntheticGoalPlan,
            Revision = checked(current.Revision + 1)
        };
        return (next, receipt);
    }

    private static ImmutableArray<StableGoalId> EvaluateGoals(OfficialSettlementProposal proposal)
    {
        if (proposal.Kind != SessionKind.Race || !proposal.Facts.RaceFinished) return [];
        var met = new List<StableGoalId>();
        foreach (var goal in proposal.GoalPlan)
        {
            switch (goal.Predicate.Kind)
            {
                case SyntheticGoalPredicateKind.Finished:
                    met.Add(goal.GoalId);
                    break;
                case SyntheticGoalPredicateKind.ClassPositionAtMost:
                    if (proposal.Facts.ClassPosition is not { } position)
                        throw Conflict("A class-position goal has no complete class-position fact.");
                    if (goal.Predicate.ClassPosition is { } maximum && position <= maximum)
                        met.Add(goal.GoalId);
                    break;
                default:
                    throw Conflict("Unknown synthetic goal predicate.");
            }
        }
        return met.OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray();
    }

    private static void ValidateObserved(OfficialSettlementProposal proposal, OfficialReviewContext context,
        LmuVerifiedArchive primary)
    {
        OfficialObservedFacts observed;
        try { observed = OfficialEvidenceFactsReader.Read(primary.Xml); }
        catch (FormatException) { throw Conflict("Reopened evidence has an ambiguous structure."); }
        if (observed.Kind != proposal.Kind)
            throw Conflict("Reopened evidence is a different session kind.");
        // Only the known LMU final-status vocabulary is accepted. An unknown/missing value is not
        // quietly treated as a finish, and a race finish requires the affirmative status.
        var status = observed.FinishStatus;
        var finished = string.Equals(status, "Finished Normally", StringComparison.OrdinalIgnoreCase);
        var finalDnf = string.Equals(status, "DNF", StringComparison.OrdinalIgnoreCase);
        if (proposal.Kind == SessionKind.Race)
        {
            if (proposal.Facts.RaceFinished)
            {
                if (!finished)
                    throw Conflict("A claimed race finish is not affirmatively present in the reopened evidence.");
            }
            else if (!finalDnf)
            {
                throw Conflict("A non-finished race requires an affirmative final DNF in the reopened evidence.");
            }
        }
        else if (proposal.Facts.HasFinalDnf)
        {
            if (!finalDnf)
                throw Conflict("A claimed qualifying final DNF is not present in the reopened evidence.");
        }
        else if (!finished)
        {
            throw Conflict("A qualifying settlement requires an affirmative finished status.");
        }
        if (proposal.Facts.ClassPosition is { } position)
        {
            if (observed.ClassPosition != position)
                throw Conflict("Observed class position differs from the proposed complete facts.");
        }
        else if (proposal.Kind == SessionKind.Race
            && proposal.GoalPlan.Any(g => g.Predicate.Kind == SyntheticGoalPredicateKind.ClassPositionAtMost))
            throw Conflict("A class-position goal has no complete class-position fact.");

        var expectation = new LmuSessionExpectation(proposal.Kind, "frozen asset", context.CarAssetId,
            context.ExpectedLength, DateTime.MinValue);
        var checks = LmuPostRaceCheck.Build(primary.Parsed with { Minutes = observed.Minutes }, expectation,
            context.ExpectedTrackNames);
        if (checks.Any(c => c.Status != LmuCheckStatus.Verified))
            throw Conflict("Reopened evidence does not match the frozen configuration.");
    }

    private static OfficialReviewCase RequireReview(OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding,
        OfficialRunExecution execution, OfficialSessionBinding session)
    {
        var review = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == session.SessionId)
            ?? throw Conflict("No fixed review object exists for this session.");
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
        if (review.Status == OfficialReviewStatus.Rejected)
            throw Conflict("A rejected review cannot be settled.");
        if (!review.Conflicts.IsEmpty)
            throw Conflict("A review with conflicting evidence cannot be settled.");
        return review;
    }

    private static OfficialSyntheticGoalPlan RequirePlan(OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding)
    {
        var plan = snapshot.SyntheticGoalPlan
            ?? throw Conflict("Executable synthetic goal predicates were not frozen before collection.");
        if (plan.EventId != binding.EventId || plan.AttemptId != binding.AttemptId || plan.StageId != binding.StageId
            || plan.ContentSha256 != binding.ContentSha256 || plan.Goals.IsDefault
            || plan.Fingerprint != OfficialSettlementFingerprints.GoalPlanFingerprint(
                plan.EventId, plan.AttemptId, plan.StageId, plan.ContentSha256, plan.Goals)
            || !plan.Goals.Select(g => g.GoalId).SequenceEqual(AuthoredGoalIds(binding.Content)))
            throw Conflict("The frozen synthetic goal plan no longer maps every authored goal.");
        foreach (var goal in plan.Goals)
            if (!OfficialSettlementFingerprints.ValidPredicate(goal.Predicate))
                throw Conflict("The frozen synthetic goal plan contains an invalid predicate.");
        return plan;
    }

    private static void RequireBindingScope(OfficialAttemptBinding binding)
    {
        if (binding.Content.Type != EventType.Single || binding.Content.Stages.IsDefaultOrEmpty
            || binding.Content.Stages.Length != 1)
            throw Invalid("Only a single-stage single event is supported; championships remain disabled.");
        var kinds = binding.Sessions.Select(s => s.Kind).ToArray();
        var raceOnly = kinds is [SessionKind.Race];
        var qualifyingThenRace = kinds is [SessionKind.Qualifying, SessionKind.Race];
        if (!raceOnly && !qualifyingThenRace)
            throw Invalid("Only Race or Qualifying+Race scoring sessions are supported.");
    }

    private static ImmutableArray<OfficialReviewEvidence> OrderedEvidence(OfficialReviewCase review) =>
        review.Conflicts.OrderBy(c => c.Fingerprint, StringComparer.Ordinal)
            .Prepend(review.Evidence).ToImmutableArray();

    private static ImmutableArray<StableGoalId> AuthoredGoalIds(FrozenOfficialEvent content) =>
        content.Stages.SelectMany(s => s.Goals).Concat(content.OverallGoals)
            .Select(g => g.Id).Distinct().OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray();

    private static EventDefinition EventFrom(FrozenOfficialEvent content) => new(
        content.Id, content.Title, content.Type, content.RequiredGrade, content.StarsRequired,
        content.Prerequisites.ToArray(),
        OwnershipRequirements.Of(content.Ownership.Dlc, content.Ownership.Cars, content.Ownership.Tracks,
            content.Ownership.Seasons, content.Ownership.ContentLicenses),
        content.Stages.Select(s => new StageDefinition(s.Id, s.Title, s.Goals.ToArray()) { RaceInfo = s.RaceInfo })
            .ToArray(),
        content.OverallGoals.ToArray());

    private static void RequireSynthetic(OfficialCareerSnapshot snapshot)
    {
        if (!snapshot.SyntheticFixture)
            throw Conflict("Only an explicitly marked synthetic career can use the settlement harness.");
    }

    private static void RequireFactsShape(SyntheticSessionFacts? facts)
    {
        if (facts is null) throw Invalid("Complete synthetic facts are required.");
        if (facts.Source != FactSource.SyntheticFixture)
            throw Invalid("Only SyntheticFixture facts are accepted; VerifiedLmu is not a synthetic fact source.");
        if (facts.Kind is not (SessionKind.Qualifying or SessionKind.Race))
            throw Invalid("Only Qualifying and Race facts are supported; practice and other sessions never settle.");
        if (facts.SafetyRecords.IsDefault)
            throw Invalid("Ordered safety records are required; missing facts are never treated as zero.");
        foreach (var record in facts.SafetyRecords)
            if (record.Kind is not (SafetyRecordKind.Corner or SafetyRecordKind.X))
                throw Invalid("Unknown safety record kind.");
        if (facts.ClassPosition is <= 0) throw Invalid("Class position must be positive.");
        if (facts.RaceFinished && facts.HasFinalDnf)
            throw Invalid("A race cannot be both finished and a final DNF.");
        if (facts.Kind == SessionKind.Qualifying && facts.RaceFinished)
            throw Invalid("Qualifying cannot be marked as a finished race.");
        if (facts.Kind == SessionKind.Race && !facts.RaceFinished && !facts.HasFinalDnf)
            throw Invalid("A non-finished race requires an explicit final DNF fact.");
    }

    private static OfficialSettlementRecord? FindReceipt(OfficialCareerSnapshot snapshot,
        OfficialSettlementProposal proposal)
    {
        var byRequest = snapshot.Settlements.FirstOrDefault(s => s.RequestId == proposal.RequestId);
        if (byRequest is not null)
        {
            if (byRequest.RequestFingerprint != proposal.Fingerprint)
                throw Conflict("This request id was already used for different settlement intent.");
            return byRequest;
        }
        var bySession = snapshot.Settlements.FirstOrDefault(s => s.SessionId == proposal.SessionId);
        if (bySession is not null)
        {
            if (bySession.RequestFingerprint != proposal.Fingerprint)
                throw Conflict("This SessionId was already settled with different facts, rules or evidence.");
            return bySession;
        }
        return null;
    }

    private DateTime UtcNow()
    {
        var now = _utcNow();
        if (now.Kind != DateTimeKind.Utc) throw Invalid("Settlement timestamps must be UTC.");
        return now;
    }

    private static OfficialPersistenceException Invalid(string message) =>
        new(OfficialPersistenceError.InvalidInput, message);

    private static OfficialPersistenceException Conflict(string message, Exception? inner = null) =>
        new(OfficialPersistenceError.Conflict, message, inner);
}
