using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Settlement.ResumeEvidence;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Persistence;

public partial class OfficialCareerStore
{
    private static void ValidateAll(IEnumerable<OfficialCareerSnapshot> snapshots)
    {
        var all = snapshots as IReadOnlyList<OfficialCareerSnapshot> ?? snapshots.ToArray();
        var ids = new HashSet<CareerId>();
        // Ownership must be complete before any binding is checked. Otherwise a foreign binding
        // could be accepted merely because its owning snapshot happened to sort later.
        var ledgerOwners = new Dictionary<SessionId, CareerId>();
        foreach (var snapshot in all)
            foreach (var entry in snapshot.SafetyLedger)
                if (!ledgerOwners.TryAdd(entry.SessionId, snapshot.Career.Id))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"A SessionId is settled in more than one career: '{entry.SessionId.Value}' in careers " +
                        $"'{ledgerOwners[entry.SessionId].Value}' and '{snapshot.Career.Id.Value}'.");
        var bindingSessions = new Dictionary<SessionId, CareerId>();
        var runs = new Dictionary<string, CareerId>(StringComparer.Ordinal);
        var operationRequests = new Dictionary<Guid, CareerId>();
        var activeAttempts = new List<(CareerId Career, AttemptId Attempt)>();
        foreach (var snapshot in all)
        {
            snapshot.Entry?.Validate();
            var career = snapshot.Career;
            if (snapshot.Verified?.Operations is { } operations)
                foreach (var operation in operations)
                    if (!operationRequests.TryAdd(operation.RequestId, career.Id))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            $"An operation RequestId is persisted in more than one career: '{operation.RequestId}' in careers " +
                            $"'{operationRequests[operation.RequestId].Value}' and '{career.Id.Value}'.");
            ValidateReviews(snapshot);
            if (snapshot.SchemaVersion < CurrentSchemaVersion
                && (snapshot.Finality is not null || snapshot.Verified is not null
                    || snapshot.ActiveExecution?.Eligibility is not null))
                throw Error(OfficialPersistenceError.CorruptFile, "S3 control/finality/verified state requires schema 2.");
            ValidateFinality(snapshot);
            if (string.IsNullOrWhiteSpace(career.Id.Value) || snapshot.Revision < 0
                || !Enum.IsDefined(career.Grade) || career.Grade != snapshot.Safety.Grade
                || snapshot.SafetyLedger.IsDefault || snapshot.Settlements.IsDefault)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid formal career identity, revision or license.");
            if (!ids.Add(career.Id))
                throw Error(OfficialPersistenceError.CorruptFile,
                    $"Duplicate formal career identity: '{career.Id.Value}'.");
            var ledger = new Dictionary<SessionId, SettledSession>();
            foreach (var entry in snapshot.SafetyLedger)
            {
                if (!ledger.TryAdd(entry.SessionId, entry.Settlement))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"A SessionId occurs in multiple formal ledgers: '{entry.SessionId.Value}' in career '{career.Id.Value}'.");
            }
            if (snapshot.SyntheticFixture && (snapshot.Safety.History.Any(e => e.Source != FactSource.SyntheticFixture)
                || snapshot.SafetyLedger.Any(e => e.Settlement.Fingerprint.Source != FactSource.SyntheticFixture)))
                throw Error(OfficialPersistenceError.CorruptFile, "A synthetic career contains non-synthetic safety facts.");
            if (!snapshot.SyntheticFixture && (!snapshot.Settlements.IsEmpty || snapshot.SyntheticGoalPlan is not null))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement state requires an explicitly marked synthetic career.");
            if (snapshot.SyntheticFixture && snapshot.Verified is not null)
                throw Error(OfficialPersistenceError.CorruptFile, "Verified settlement state requires a non-synthetic career.");
            if (snapshot.StarAwards is { } awards && (awards.IsDefault || snapshot.Verified is null
                || awards.Any(award => award is null || award.Stars <= 0 || !career.ClaimedGoals.Contains(award.GoalId))
                || awards.Select(award => award.GoalId).Distinct().Count() != awards.Length))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid career star awards.");
            var validationId = new SessionId("validation-only");
            while (ledger.ContainsKey(validationId)) validationId = new SessionId(Guid.NewGuid().ToString("N"));
            // Reuse the pure engine's validation without ever applying its returned state.
            var validation = SafetyEngine.Settle(snapshot.Safety, new SessionSafetyFacts
            {
                SessionId = validationId, Kind = SessionKind.Race,
                Source = snapshot.Safety.History.FirstOrDefault()?.Source
                    ?? snapshot.SafetyLedger.FirstOrDefault()?.Settlement.Fingerprint.Source ?? FactSource.VerifiedLmu,
                Records = [], HasFinalDnf = false
            }, ledger.ToImmutableDictionary());
            if (validation is SafetySettlementResult.Invalid or SafetySettlementResult.MixedSource)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid formal safety state or ledger.");
            ValidateSettlements(snapshot, ledger);
            ValidateGoalPlan(snapshot);
            ValidateVerified(snapshot, ledger);
            if (career.ActiveAttempt is null && snapshot.ActiveBinding is not null)
                throw Error(OfficialPersistenceError.CorruptFile, "A pre-race binding requires an active attempt.");
            if (snapshot.ActiveExecution is not null && snapshot.ActiveBinding is null)
                throw Error(OfficialPersistenceError.CorruptFile, "An execution has no pre-race binding.");
            ValidateSeriesPlan(snapshot);
            var activeEvents = career.Participation.Where(p => p.Value is ParticipationState.Entered or ParticipationState.InProgress).ToArray();
            var activeStages = career.Stages.Where(p => p.Value.Participation is ParticipationState.Entered or ParticipationState.InProgress).ToArray();
            if (career.ActiveAttempt is { } activeAttempt)
                activeAttempts.Add((career.Id, activeAttempt.Id));
            if (snapshot.ActiveExecution is null && (activeEvents.Any(p => p.Value == ParticipationState.InProgress)
                || activeStages.Any(p => p.Value.Participation == ParticipationState.InProgress)))
                throw Error(OfficialPersistenceError.CorruptFile, "In-progress activity has lost its execution intent.");
            if (snapshot.ActiveBinding is null && (activeEvents.Length != 0 || activeStages.Length != 0
                || career.Results.Values.Any(r => r is ResultState.PendingVerification or ResultState.PendingAdjudication)))
                throw Error(OfficialPersistenceError.CorruptFile, "Unfinished activity has no durable attempt binding.");
            if (snapshot.ActiveBinding is not { } binding) continue;
            var attempt = career.ActiveAttempt!;
            var content = binding.Content;
            var series = content.Type == EventType.Championship;
            var stageIndex = attempt.NextStageIndex;
            if (binding.CareerId != career.Id || binding.AttemptId != attempt.Id || binding.EventId != attempt.EventId
                || string.IsNullOrWhiteSpace(attempt.Id.Value) || content.Id != binding.EventId
                || content.Stages.IsDefaultOrEmpty
                || (!series && content.Stages.Length != 1)
                || (series && content.Stages.Length < 2)
                || stageIndex < 0 || stageIndex >= content.Stages.Length
                || content.Stages[stageIndex].Id != binding.StageId
                || activeEvents.Length != 1 || activeEvents[0].Key != binding.EventId
                || activeStages.Length != 1 || activeStages[0].Key != binding.StageId || activeStages[0].Value.IsSettled
                || string.IsNullOrWhiteSpace(binding.StageId.Value) || string.IsNullOrWhiteSpace(content.RulesVersion)
                || binding.Intent != OfficialEntryIntent.LoadWeekend || binding.BoundAtUtc.Kind != DateTimeKind.Utc
                || binding.ContentSha256 != ContentFingerprint(content)
                || binding.Sessions.IsDefaultOrEmpty || binding.Sessions.Select(s => s.Kind).Distinct().Count() != binding.Sessions.Length)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid or unsupported formal binding.");
            if (series)
            {
                var plan = snapshot.SeriesPlan
                    ?? throw Error(OfficialPersistenceError.CorruptFile, "A series binding requires its frozen series plan.");
                if (plan.EventId != binding.EventId || plan.RulesVersion != content.RulesVersion
                    || plan.Rounds.Length != content.Stages.Length
                    || !plan.Rounds.Select(round => round.StageId).SequenceEqual(content.Stages.Select(stage => stage.Id))
                    || plan.IndexOf(binding.StageId) != stageIndex
                    || plan.RoundAt(stageIndex) is not { } round
                    || round.SelectedCarAssetId is null || round.BoundAtUtc is null || round.ContentSha256 is null
                    || content.Ownership.Cars.Length != 1
                    || round.SelectedCarAssetId != content.Ownership.Cars[0]
                    || round.Execution.CarAssetId != content.Ownership.Cars[0]
                    || plan.Rounds[0].SelectedCarAssetId != content.Ownership.Cars[0]
                    || content.Ownership.Tracks.Length != 1
                    || content.Ownership.Tracks[0] != round.Execution.TrackAssetId
                    || content.Ownership.Seasons.Length != 1
                    || content.Ownership.Seasons[0] != round.Execution.Season
                    || round.ContentSha256 != binding.ContentSha256
                    || PayloadFingerprint(OfficialSeriesBinding.FrozenFor(plan, stageIndex,
                        round.SelectedCarAssetId)) != round.ContentSha256
                    || binding.ExecutionProfileSha256 != PayloadFingerprint(round.Execution)
                    || snapshot.ActiveExecution is { } run && run.Setup.Rules != round.Execution.Rules)
                    throw Error(OfficialPersistenceError.CorruptFile, "The series binding does not match its frozen round plan.");
            }
            else if (snapshot.SeriesPlan is not null)
            {
                throw Error(OfficialPersistenceError.CorruptFile, "Single-event content cannot carry a series plan.");
            }
            foreach (var session in binding.Sessions)
            {
                if (session.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                    || string.IsNullOrWhiteSpace(session.SessionId.Value))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid formal SessionId.");
                if (ledgerOwners.TryGetValue(session.SessionId, out var owner))
                {
                    // A qualifying session remains bound while the race is still pending. That one
                    // overlap is legal only inside the same career and only with its committed receipt;
                    // a SessionId from another career's ledger is never reusable.
                    if (owner != career.Id
                        || (!snapshot.Settlements.Any(r => r.SessionId == session.SessionId
                                && r.AttemptId == binding.AttemptId && r.Kind == session.Kind)
                            && !(snapshot.Verified?.Receipts.Any(r => r.SessionId == session.SessionId
                                && r.AttemptId == binding.AttemptId && r.Kind == session.Kind) ?? false)))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            $"A bound SessionId reuses another settlement: '{session.SessionId.Value}' bound by career " +
                            $"'{career.Id.Value}' but settled by career '{owner.Value}'.");
                }
                if (!bindingSessions.TryAdd(session.SessionId, career.Id))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"Invalid or reused formal SessionId: '{session.SessionId.Value}' in career '{career.Id.Value}' " +
                        $"was already bound by career '{bindingSessions[session.SessionId].Value}'.");
            }
            if (snapshot.ActiveExecution is { } execution)
            {
                if (activeEvents[0].Value != ParticipationState.InProgress
                    || activeStages[0].Value.Participation != ParticipationState.InProgress)
                    throw Error(OfficialPersistenceError.CorruptFile, "Execution intent and activity markers disagree.");
                ValidateExecution(binding, execution);
                if (!runs.TryAdd(execution.RunId, career.Id))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"A RunId is linked to multiple careers: '{execution.RunId}' in careers " +
                        $"'{runs[execution.RunId].Value}' and '{career.Id.Value}'.");
            }
        }
        if (activeAttempts.Count > 1)
            throw Error(OfficialPersistenceError.CorruptFile,
                "Multiple active official attempts; entry is blocked: " +
                string.Join(", ", activeAttempts.Select(a => $"career '{a.Career.Value}' attempt '{a.Attempt.Value}'")) + ".");
    }

    /// <summary>
    /// Validates the frozen series plan independently of the current catalog. A bound round must
    /// have a selected native vehicle and content digest; earlier rounds must already be settled,
    /// and no round after NextStageIndex may claim a binding.
    /// </summary>
    private static void ValidateSeriesPlan(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.SeriesPlan is not { } plan) return;
        if (snapshot.SyntheticFixture)
            throw Error(OfficialPersistenceError.CorruptFile, "A synthetic career cannot carry a series plan.");
        if (plan.Version != OfficialSeriesPlan.CurrentVersion
            || string.IsNullOrWhiteSpace(plan.ContentVersion) || string.IsNullOrWhiteSpace(plan.RulesVersion)
            || plan.Content is null || plan.Content.Id != plan.EventId
            || plan.Content.Type != EventType.Championship
            || plan.Content.RulesVersion != plan.RulesVersion
            || plan.Content.Stages.IsDefaultOrEmpty || plan.Content.Stages.Length < 2
            || plan.Rounds.IsDefaultOrEmpty || plan.Rounds.Length > 20
            || plan.Rounds.Length != plan.Content.Stages.Length
            || !plan.Rounds.Select(round => round.StageId).SequenceEqual(plan.Content.Stages.Select(stage => stage.Id))
            || !ValidFingerprint(plan.Fingerprint)
            || plan.Fingerprint != OfficialSeriesFingerprints.Plan(plan))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen series plan identity.");
        var career = snapshot.Career;
        if (career.ActiveAttempt is not { } attempt || attempt.EventId != plan.EventId
            || career.Results.ContainsKey(plan.EventId))
            throw Error(OfficialPersistenceError.CorruptFile,
                "A frozen series plan requires its still-active attempt and no edition result.");
        if (attempt.NextStageIndex < 0 || attempt.NextStageIndex >= plan.Rounds.Length)
            throw Error(OfficialPersistenceError.CorruptFile, "The series next-stage index is outside its plan.");
        var stages = new HashSet<StageId>();
        var seriesCar = plan.Rounds[0].SelectedCarAssetId;
        for (var index = 0; index < plan.Rounds.Length; index++)
        {
            var round = plan.Rounds[index]
                ?? throw Error(OfficialPersistenceError.CorruptFile, "The series plan has an empty round.");
            if (round.Index != index || string.IsNullOrWhiteSpace(round.StageId.Value) || !stages.Add(round.StageId)
                || string.IsNullOrWhiteSpace(round.Title) || string.IsNullOrWhiteSpace(round.Venue)
                || !ValidPlanExecution(round.Execution)
                || (round.Dispatch is { } dispatch && !ValidPlanDispatch(dispatch)))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen series round plan.");
            var bound = round.SelectedCarAssetId is not null;
            if (bound != (round.BoundAtUtc is not null) || bound != (round.ContentSha256 is not null)
                || bound && (string.IsNullOrWhiteSpace(round.SelectedCarAssetId)
                    || round.SelectedCarAssetId != round.Execution.CarAssetId
                    || (seriesCar is not null && round.SelectedCarAssetId != seriesCar)
                    || round.BoundAtUtc!.Value.Kind != DateTimeKind.Utc)
                || round.ContentSha256 is { } digest && !ValidFingerprint(digest))
                throw Error(OfficialPersistenceError.CorruptFile, "The series round binding state is inconsistent.");
            if (index < attempt.NextStageIndex && !bound)
                throw Error(OfficialPersistenceError.CorruptFile, "A past series round has no frozen binding.");
            if (index > attempt.NextStageIndex && bound)
                throw Error(OfficialPersistenceError.CorruptFile, "A future series round is already bound.");
            if (career.Stages.TryGetValue(round.StageId, out var stage))
            {
                if (index < attempt.NextStageIndex && !stage.IsSettled)
                    throw Error(OfficialPersistenceError.CorruptFile, "A past series round is not settled.");
                if (index == attempt.NextStageIndex && stage.IsSettled)
                    throw Error(OfficialPersistenceError.CorruptFile, "The current series round is already settled.");
            }
            else if (index < attempt.NextStageIndex)
            {
                throw Error(OfficialPersistenceError.CorruptFile, "A past series round has no stage record.");
            }
        }
    }

    private static bool ValidPlanExecution(ExecutionProfile execution) =>
        execution.Ai?.IsConsistent == true && execution.Layout is not null && execution.Rules is not { IsValid: false }
        && !string.IsNullOrWhiteSpace(execution.Season) && !string.IsNullOrWhiteSpace(execution.TrackAssetId)
        && !string.IsNullOrWhiteSpace(execution.CarAssetId) && !string.IsNullOrWhiteSpace(execution.CarClass)
        && !execution.GridClasses.IsDefaultOrEmpty && !execution.Sessions.IsDefault
        && execution.Sessions.Select(session => session.Kind).SequenceEqual(new[] { SessionKind.Qualifying, SessionKind.Race })
        && execution.Sessions.All(session => session is not null && session.Road is not null
            && !session.Weather.IsDefault && !session.Weather.Any(node => node is null))
        && !string.IsNullOrWhiteSpace(execution.Layout.LayoutKey) && execution.Layout.TurnCount > 0
        && !string.IsNullOrWhiteSpace(execution.Layout.Source) && !string.IsNullOrWhiteSpace(execution.Layout.RulesVersion);

    private static bool ValidPlanDispatch(DispatchProfile dispatch) =>
        DispatchProfile.IsSupportedVersion(dispatch.ProfileVersion)
        && dispatch.ReviewedMapping is not null && !string.IsNullOrWhiteSpace(dispatch.SaveRoot)
        && Path.IsPathFullyQualified(dispatch.SaveRoot)
        && !string.IsNullOrWhiteSpace(dispatch.ExpectedPlayerName)
        && !dispatch.Sessions.IsDefaultOrEmpty
        && dispatch.Sessions.Select(session => session.Kind).SequenceEqual(new[] { SessionKind.Qualifying, SessionKind.Race })
        && dispatch.Sessions.All(session => session is not null
            && !string.IsNullOrWhiteSpace(session.ExpectedScene)
            && !string.IsNullOrWhiteSpace(session.ExpectedPlayerVehicleDisplay));

    private static void ValidateSettlements(OfficialCareerSnapshot snapshot, IReadOnlyDictionary<SessionId, SettledSession> ledger)
    {
        if (!snapshot.Settlements.Any())
        {
            if (snapshot.SyntheticFixture && snapshot.SafetyLedger.Length != 0)
                throw Error(OfficialPersistenceError.CorruptFile, "A synthetic ledger entry has no settlement receipt.");
            return;
        }
        if (!snapshot.SyntheticFixture)
            throw Error(OfficialPersistenceError.CorruptFile, "Settlement records require a marked synthetic career.");
        var requestIds = new HashSet<Guid>();
        var sessionIds = new HashSet<SessionId>();
        var attemptKinds = new HashSet<(AttemptId Attempt, SessionKind Kind)>();
        foreach (var record in snapshot.Settlements)
        {
            if (record.CareerId != snapshot.Career.Id || record.RequestId == Guid.Empty
                || !requestIds.Add(record.RequestId) || !sessionIds.Add(record.SessionId)
                || !attemptKinds.Add((record.AttemptId, record.Kind))
                || record.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                || string.IsNullOrWhiteSpace(record.EventId.Value) || string.IsNullOrWhiteSpace(record.AttemptId.Value)
                || string.IsNullOrWhiteSpace(record.StageId.Value) || string.IsNullOrWhiteSpace(record.SessionId.Value)
                || string.IsNullOrWhiteSpace(record.RulesVersion) || string.IsNullOrWhiteSpace(record.ReviewId)
                || !ValidFingerprint(record.RequestFingerprint) || !ValidFingerprint(record.FactsDigest)
                || !ValidFingerprint(record.ContentSha256) || !ValidFingerprint(record.SetupSha256)
                || !ValidFingerprint(record.GoalPlanFingerprint)
                || record.SafetyRecords.IsDefault || record.GoalPlan.IsDefault || record.GoalsMet.IsDefault
                || record.RequiredSessions.IsDefaultOrEmpty
                || record.Evidence.IsDefaultOrEmpty || record.ReviewVersion < 0
                || record.SettledAtUtc.Kind != DateTimeKind.Utc || record.ClassPosition is <= 0
                || record.SafetyRecords.Any(r => r.Kind is not (SafetyRecordKind.Corner or SafetyRecordKind.X)))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid settlement receipt identity or fields.");
            var requiredIds = new HashSet<SessionId>();
            foreach (var required in record.RequiredSessions)
                if (required.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                    || string.IsNullOrWhiteSpace(required.SessionId.Value) || !requiredIds.Add(required.SessionId))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid required-session history in a receipt.");
            var requiredKinds = record.RequiredSessions.Select(s => s.Kind).ToArray();
            if (!(requiredKinds is [SessionKind.Race] || requiredKinds is [SessionKind.Qualifying, SessionKind.Race])
                || !record.RequiredSessions.Any(s => s.SessionId == record.SessionId && s.Kind == record.Kind))
                throw Error(OfficialPersistenceError.CorruptFile, "A receipt does not contain its own required session.");
            if (record.GoalsMet.Any(g => !snapshot.Career.ClaimedGoals.Contains(g)))
                throw Error(OfficialPersistenceError.CorruptFile, "A settled goal is no longer claimed by its career.");
            if (!ledger.TryGetValue(record.SessionId, out var settled)
                || settled.Fingerprint != OfficialSettlementFingerprints.SafetyFingerprint(
                    record.Kind, record.SafetyRecords, record.HasFinalDnf, FactSource.SyntheticFixture))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt does not match its safety ledger entry.");
            var evidenceFingerprints = ImmutableArray.CreateBuilder<string>();
            foreach (var evidence in record.Evidence)
            {
                if (string.IsNullOrWhiteSpace(evidence.RunId)
                    || !Path.IsPathFullyQualified(evidence.Archive.ArchivedPath)
                    || evidence.Archive.Length <= 0 || !ValidFingerprint(evidence.Archive.Sha256)
                    || evidence.Archive.ArchivedAtUtc.Kind != DateTimeKind.Utc
                    || evidence.Fingerprint != OfficialReviewCapture.EvidenceFingerprint(evidence.Archive)
                    || evidenceFingerprints.Contains(evidence.Fingerprint, StringComparer.Ordinal))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid or duplicate settlement evidence.");
                evidenceFingerprints.Add(evidence.Fingerprint);
            }
            if (record.FactsDigest != OfficialSettlementFingerprints.FactsDigest(record.Kind, record.SafetyRecords,
                    record.HasFinalDnf, record.RaceFinished, record.ClassPosition, FactSource.SyntheticFixture)
                || record.GoalPlanFingerprint != OfficialSettlementFingerprints.GoalPlanFingerprint(
                    record.EventId, record.AttemptId, record.StageId, record.ContentSha256, record.GoalPlan)
                || record.RequestFingerprint != OfficialSettlementFingerprints.RequestFingerprint(
                    record.CareerId, record.EventId, record.AttemptId, record.StageId, record.SessionId, record.Kind,
                    record.RulesVersion, record.ContentSha256, record.SetupSha256, record.ReviewId,
                    record.ReviewSubjectFingerprint, record.ReviewVersion, evidenceFingerprints.ToImmutable(),
                    record.FactsDigest, record.GoalPlan, record.GoalPlanFingerprint, record.RequiredSessions))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt fingerprint no longer matches its facts.");
            var planIds = new HashSet<StableGoalId>();
            var planOrder = new List<string>();
            foreach (var goal in record.GoalPlan)
            {
                if (string.IsNullOrWhiteSpace(goal.GoalId.Value) || !planIds.Add(goal.GoalId)
                    || !OfficialSettlementFingerprints.ValidPredicate(goal.Predicate))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid settlement goal predicate.");
                planOrder.Add(goal.GoalId.Value);
            }
            if (!planOrder.SequenceEqual(planOrder.OrderBy(v => v, StringComparer.Ordinal))
                || record.GoalsMet.Distinct().Count() != record.GoalsMet.Length
                || !record.GoalsMet.Select(g => g.Value).SequenceEqual(record.GoalsMet.Select(g => g.Value).OrderBy(v => v, StringComparer.Ordinal))
                || record.GoalsMet.Any(g => !planIds.Contains(g)))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement goals are not members of its frozen plan.");
            if (record.Kind == SessionKind.Race && record.RaceFinished)
            {
                if (record.ClassPosition is null
                    && record.GoalPlan.Any(g => g.Predicate.Kind == SyntheticGoalPredicateKind.ClassPositionAtMost))
                    throw Error(OfficialPersistenceError.CorruptFile, "A finished race goal has no class-position fact.");
                var evaluated = record.GoalPlan
                    .Where(g => g.Predicate.Kind == SyntheticGoalPredicateKind.Finished
                        || (record.ClassPosition is { } position && g.Predicate.ClassPosition is { } maximum
                            && position <= maximum))
                    .Select(g => g.GoalId).OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray();
                if (!record.GoalsMet.SequenceEqual(evaluated))
                    throw Error(OfficialPersistenceError.CorruptFile, "Settlement goals do not match its complete facts.");
            }
            if (record.Kind == SessionKind.Qualifying
                && (record.GoalsMet.Length != 0 || record.Result != ResultState.None || record.RaceFinished))
                throw Error(OfficialPersistenceError.CorruptFile, "Qualifying settlement cannot award goals or settle a stage.");
            if (record.Kind == SessionKind.Race
                && (record.Result != (record.RaceFinished ? ResultState.Finished : ResultState.Dnf)
                    || (!record.RaceFinished && (record.GoalsMet.Length != 0 || !record.HasFinalDnf)))
                || record.HasFinalDnf && record.RaceFinished)
                throw Error(OfficialPersistenceError.CorruptFile, "Race settlement result is inconsistent with its facts.");
            var review = snapshot.Reviews.SingleOrDefault(r => r.Id == record.ReviewId)
                ?? throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt has no review object.");
            var context = review.Context;
            if (context.CareerId != record.CareerId || context.EventId != record.EventId
                || context.AttemptId != record.AttemptId || context.StageId != record.StageId
                || context.SessionId != record.SessionId || context.Kind != record.Kind
                || context.RulesVersion != record.RulesVersion || context.ContentSha256 != record.ContentSha256
                || context.SetupSha256 != record.SetupSha256
                || review.SubjectFingerprint != record.ReviewSubjectFingerprint
                || record.ReviewVersion > review.Version)
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt does not match its review object.");
            var currentEvidence = OfficialReviewCapture.EvidenceSet(review);
            if (record.Evidence[0].Fingerprint != review.Evidence.Fingerprint
                || record.Evidence.Any(e => !currentEvidence.Contains(e.Fingerprint)))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt evidence is not part of its review.");
            if (snapshot.ActiveBinding is { } binding && binding.AttemptId == record.AttemptId)
            {
                if (snapshot.SyntheticGoalPlan is not { } plan
                    || record.EventId != binding.EventId || record.StageId != binding.StageId
                    || record.ContentSha256 != binding.ContentSha256
                    || record.RulesVersion != binding.Content.RulesVersion
                    || !binding.Sessions.Any(s => s.SessionId == record.SessionId && s.Kind == record.Kind)
                    || !record.GoalPlan.SequenceEqual(plan.Goals))
                    throw Error(OfficialPersistenceError.CorruptFile, "Settlement receipt conflicts with the retained binding.");
            }
        }
        if (sessionIds.Count != snapshot.SafetyLedger.Length
            || snapshot.SafetyLedger.Any(e => !sessionIds.Contains(e.SessionId)))
            throw Error(OfficialPersistenceError.CorruptFile, "A synthetic ledger entry has no settlement receipt.");
        foreach (var group in snapshot.Settlements.GroupBy(s => s.AttemptId))
        {
            var hasRace = group.Any(s => s.Kind == SessionKind.Race);
            var required = group.First().RequiredSessions;
            if (group.Any(s => !s.RequiredSessions.SequenceEqual(required)))
                throw Error(OfficialPersistenceError.CorruptFile, "Settlements for one attempt disagree on required sessions.");
            if (snapshot.ActiveBinding is { } active && active.AttemptId == group.Key)
            {
                if (!required.SequenceEqual(active.Sessions))
                    throw Error(OfficialPersistenceError.CorruptFile, "Required sessions do not match the retained binding.");
                if (hasRace)
                    throw Error(OfficialPersistenceError.CorruptFile, "A race settlement cannot retain its active binding.");
            }
            else if (!hasRace)
            {
                throw Error(OfficialPersistenceError.CorruptFile, "An attempt has a settlement without a completed race.");
            }
            if (hasRace && required.Any(session => !group.Any(record =>
                    record.SessionId == session.SessionId && record.Kind == session.Kind)))
                throw Error(OfficialPersistenceError.CorruptFile, "A completed attempt is missing a required-session receipt.");
        }
        // A later retry legitimately overwrites the stage/result markers, so only the latest race
        // receipt per event is checked against the current career projection. If a retry attempt is
        // active for that event, its own stage markers are not a retry result yet.
        foreach (var eventGroup in snapshot.Settlements.Where(s => s.Kind == SessionKind.Race).GroupBy(s => s.EventId))
        {
            var latest = eventGroup.Last();
            if (!snapshot.Career.Results.TryGetValue(latest.EventId, out var result) || result != latest.Result)
                throw Error(OfficialPersistenceError.CorruptFile, "A settled race no longer matches its finalized result marker.");
            // A retry resets the stage record before its own race; the prior finalized result remains
            // in Results until that retry settles, so only the stage marker is retry-sensitive.
            if (snapshot.ActiveBinding is { } active && active.EventId == latest.EventId) continue;
            if (!snapshot.Career.Participation.TryGetValue(latest.EventId, out var participation)
                || participation != ParticipationState.Participated)
                throw Error(OfficialPersistenceError.CorruptFile, "A settled race no longer matches its event participation marker.");
            if (!snapshot.Career.Stages.TryGetValue(latest.StageId, out var stage)
                || stage.Participation != ParticipationState.Participated || stage.Result != latest.Result)
                throw Error(OfficialPersistenceError.CorruptFile, "A settled race no longer matches its finalized stage marker.");
        }
    }

    private static void ValidateGoalPlan(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.SyntheticGoalPlan is not { } plan)
        {
            if (snapshot.SyntheticFixture && snapshot.ActiveBinding is { } bound
                && snapshot.Settlements.Any(s => s.AttemptId == bound.AttemptId))
                throw Error(OfficialPersistenceError.CorruptFile, "An active attempt with a receipt lost its goal plan.");
            return;
        }
        if (!snapshot.SyntheticFixture || snapshot.ActiveBinding is not { } binding)
            throw Error(OfficialPersistenceError.CorruptFile, "A goal plan requires a marked synthetic active binding.");
        if (plan.EventId != binding.EventId || plan.AttemptId != binding.AttemptId || plan.StageId != binding.StageId
            || plan.ContentSha256 != binding.ContentSha256 || plan.Goals.IsDefault
            || plan.Fingerprint != OfficialSettlementFingerprints.GoalPlanFingerprint(
                plan.EventId, plan.AttemptId, plan.StageId, plan.ContentSha256, plan.Goals))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid or stale synthetic goal plan.");
        var ids = new HashSet<StableGoalId>();
        var ordered = new List<string>();
        foreach (var goal in plan.Goals)
        {
            if (string.IsNullOrWhiteSpace(goal.GoalId.Value) || !ids.Add(goal.GoalId)
                || !OfficialSettlementFingerprints.ValidPredicate(goal.Predicate))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid synthetic goal predicate.");
            ordered.Add(goal.GoalId.Value);
        }
        if (!ordered.SequenceEqual(ordered.OrderBy(v => v, StringComparer.Ordinal))
            || !plan.Goals.Select(g => g.GoalId).SequenceEqual(AuthoredGoalIds(binding.Content)))
            throw Error(OfficialPersistenceError.CorruptFile, "Synthetic goal plan does not map every authored goal exactly.");
    }

    private static ImmutableArray<StableGoalId> AuthoredGoalIds(FrozenOfficialEvent content) =>
        content.Stages.SelectMany(s => s.Goals).Concat(content.OverallGoals)
            .Select(g => g.Id).Distinct().OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray();

    private static ImmutableArray<GoalDefinition> AuthoredGoals(FrozenOfficialEvent content) =>
        content.Stages.SelectMany(s => s.Goals).Concat(content.OverallGoals)
            .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal).ToImmutableArray();

    private static bool IsFinalStage(FrozenOfficialEvent content, StageId stageId) =>
        content.Stages.Length > 0 && content.Stages[^1].Id == stageId;

    /// <summary>Round goals are always local; overall goals belong only to the final round.</summary>
    private static ImmutableArray<GoalDefinition> AuthoredGoalsFor(FrozenOfficialEvent content,
        StageId stageId, bool includeOverall) =>
        (content.Stages.FirstOrDefault(stage => stage.Id == stageId)?.Goals ?? [])
            .Concat(includeOverall ? content.OverallGoals : [])
            .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal).ToImmutableArray();

    private static ImmutableArray<StableGoalId> AuthoredGoalIdsFor(FrozenOfficialEvent content,
        StageId stageId, bool includeOverall) =>
        AuthoredGoalsFor(content, stageId, includeOverall)
            .Select(goal => goal.Id).ToImmutableArray();

    /// <summary>
    /// A v2 race receipt may retain Unknown only for an optional per-goal measurement. Legacy v1
    /// receipts and every base/configuration failure must stay Met/NotMet.
    /// </summary>
    private static bool ValidRaceGoalStatus(OfficialVerifiedSettlementReceipt receipt,
        OfficialVerifiedGoalOutcome goal) =>
        goal.Status is "Met" or "NotMet"
        || receipt.Version == OfficialVerifiedVersions.ReceiptV2
            && goal.Status == "Unknown" && GoalEvaluator.IsOptionalMeasurementKind(goal.Predicate.Kind);

    /// <summary>
    /// A persisted telemetry proof must match the archived binding and execution, not only the
    /// receipt's echoed fields: career/event/attempt/stage/session/kind/run/native/content and the
    /// frozen execution fingerprint. A proof from another run never authorizes stars.
    /// </summary>
    internal static bool TelemetryMatchesContext(OfficialVerifiedSettlementReceipt receipt,
        TelemetryGoalProof proof, OfficialAttemptBinding binding, OfficialRunExecution execution)
    {
        var nativeSessionId = execution.ResumeLoad?.NativeSessionId
            ?? execution.NativeSessionId
            ?? execution.Checkpoint?.NativeSessionId;
        return nativeSessionId is > 0
            && execution.Eligibility is { } eligibility
            && proof.Binding is { } proofBinding
            && proofBinding == new TelemetryBinding(binding.CareerId.Value, binding.EventId.Value,
                binding.AttemptId.Value, binding.StageId.Value, receipt.SessionId.Value, receipt.Kind,
                execution.RunId, nativeSessionId.Value, binding.ContentSha256)
            && string.Equals(proof.ExecutionFingerprint, eligibility.Fingerprint, StringComparison.Ordinal);
    }

    /// <summary>
    /// Points from every round before <paramref name="stageId"/>, or null when any prior round has
    /// no single decisive verified receipt. A qualifying DNF legitimately ends a round with zero
    /// points; it never contributes a partial total.
    /// </summary>
    private static int? PriorRoundReceipts(OfficialVerifiedState state, FrozenOfficialEvent content,
        AttemptId attemptId, StageId stageId)
    {
        var index = -1;
        for (var i = 0; i < content.Stages.Length; i++)
            if (content.Stages[i].Id == stageId) { index = i; break; }
        if (index <= 0) return index == 0 ? 0 : null;
        var total = 0;
        for (var i = 0; i < index; i++)
        {
            var stage = content.Stages[i].Id;
            var races = state.Receipts.Where(receipt => receipt.AttemptId == attemptId
                && receipt.StageId == stage && receipt.Kind == SessionKind.Race).ToArray();
            if (races.Length == 1)
            {
                if (races[0].ChampionshipPoints is not { } points) return null;
                total += points;
                continue;
            }
            if (races.Length > 1) return null;
            var qualifyingDnfs = state.Receipts.Count(receipt => receipt.AttemptId == attemptId
                && receipt.StageId == stage && receipt.Kind == SessionKind.Qualifying
                && receipt.Result == ResultState.Dnf);
            if (qualifyingDnfs != 1) return null;
        }
        return total;
    }

    private static bool ValidFingerprint(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length == 64 && value.All(Uri.IsHexDigit);

    private static void ValidateReviews(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.Reviews.IsDefault || snapshot.Reviews.Select(r => r.Id).Distinct().Count() != snapshot.Reviews.Length
            || snapshot.Reviews.Select(r => r.Context.SessionId).Distinct().Count() != snapshot.Reviews.Length)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid or duplicate review cases.");
        var receipts = new HashSet<Guid>();
        foreach (var review in snapshot.Reviews)
        {
            var context = review.Context;
            if (snapshot.ActiveBinding is { } binding && binding.AttemptId == context.AttemptId
                && binding.StageId == context.StageId
                && (binding.EventId != context.EventId || binding.StageId != context.StageId
                    || binding.Content.RulesVersion != context.RulesVersion || binding.ContentSha256 != context.ContentSha256
                    || !binding.Sessions.Any(s => s.SessionId == context.SessionId && s.Kind == context.Kind)))
                throw Error(OfficialPersistenceError.CorruptFile, "Review does not match its pre-race binding.");
            if (snapshot.ActiveBinding is { } active && snapshot.ActiveExecution is { } execution
                && active.AttemptId == context.AttemptId && active.StageId == context.StageId)
            {
                var setup = execution.Setup.Sessions.SingleOrDefault(s => s.Kind == context.Kind);
                if (execution.AttemptId != context.AttemptId || setup is null
                    || context.SetupSha256 != execution.SetupSha256
                    || context.CarAssetId != execution.Setup.CarAssetId
                    || context.ExpectedLength != setup.Length)
                    throw Error(OfficialPersistenceError.CorruptFile, "Review configuration does not match its execution.");
            }
            if (context.CareerId != snapshot.Career.Id || string.IsNullOrWhiteSpace(context.SessionId.Value)
                || context.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                || string.IsNullOrWhiteSpace(context.AttemptId.Value) || string.IsNullOrWhiteSpace(context.EventId.Value)
                || string.IsNullOrWhiteSpace(context.StageId.Value) || string.IsNullOrWhiteSpace(context.RulesVersion)
                || context.ExpectedTrackNames.IsDefault || context.ExpectedLength <= TimeSpan.Zero
                || review.Id != PayloadFingerprint(new { context.CareerId, context.SessionId })
                || review.SubjectFingerprint != OfficialReviewCapture.SubjectFingerprint(context, review.Evidence.Fingerprint)
                || review.CapturedAtUtc.Kind != DateTimeKind.Utc || review.Version < 0 || !Enum.IsDefined(review.Status)
                || review.Conflicts.IsDefault || review.Decisions.IsDefault || review.Candidate is null)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid fixed review identity or state.");
            var fingerprints = new HashSet<string>(StringComparer.Ordinal);
            foreach (var evidence in review.Conflicts.Prepend(review.Evidence))
                if (string.IsNullOrWhiteSpace(evidence.RunId) || !Path.IsPathFullyQualified(evidence.Archive.ArchivedPath)
                    || evidence.Archive.Length <= 0 || evidence.Archive.Sha256.Length != 64 || !evidence.Archive.Sha256.All(Uri.IsHexDigit)
                    || evidence.Fingerprint != OfficialReviewCapture.EvidenceFingerprint(evidence.Archive)
                    || !fingerprints.Add(evidence.Fingerprint))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid or duplicate review evidence.");
            if (review.Conflicts.Length > 0 && review.Status == OfficialReviewStatus.PendingVerification)
                throw Error(OfficialPersistenceError.CorruptFile, "Conflicting evidence cannot return to pending verification.");
            if (review.Evaluation is { } evaluation
                && (evaluation.ReaderVersion != "lmu-review-v1" || evaluation.Checks.IsDefault || evaluation.Issues.IsDefault
                    || evaluation.EvidenceFingerprints.IsDefault
                    || !evaluation.EvidenceFingerprints.SequenceEqual(OfficialReviewCapture.EvidenceSet(review))
                    || evaluation.VerifiedAtUtc.Kind != DateTimeKind.Utc || evaluation.Issues.Length == 0
                    || evaluation.Fingerprint != EvaluationFingerprint(review.SubjectFingerprint, evaluation)))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid review evaluation.");
            foreach (var receipt in review.Decisions)
                if (receipt.RequestId == Guid.Empty || !receipts.Add(receipt.RequestId) || receipt.ReviewId != review.Id
                    || !Enum.IsDefined(receipt.Kind) || string.IsNullOrWhiteSpace(receipt.Reason)
                    || receipt.RulesVersion != context.RulesVersion || receipt.SubjectFingerprint != review.SubjectFingerprint
                    || receipt.AtUtc.Kind != DateTimeKind.Utc || receipt.EvidenceSummary != review.Evidence.Fingerprint
                    || receipt.ReviewVersion < 0 || receipt.ReviewVersion >= review.Version
                    || receipt.EvidenceFingerprints.IsDefaultOrEmpty || receipt.EvidenceFingerprints[0] != review.Evidence.Fingerprint
                    || receipt.EvidenceFingerprints.Distinct().Count() != receipt.EvidenceFingerprints.Length
                    || receipt.EvidenceFingerprints.Any(f => !OfficialReviewCapture.EvidenceSet(review).Contains(f))
                    || string.IsNullOrWhiteSpace(receipt.EvaluationFingerprint))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid manual review receipt.");
            if (review.Status == OfficialReviewStatus.Rejected && !review.Decisions.Any(d => d.Kind == OfficialReviewDecisionKind.Reject))
                throw Error(OfficialPersistenceError.CorruptFile, "Rejected review has no explicit rejection receipt.");
            if (review.Status != OfficialReviewStatus.Rejected && review.Decisions.Any(d => d.Kind == OfficialReviewDecisionKind.Reject))
                throw Error(OfficialPersistenceError.CorruptFile, "An explicit rejection cannot be silently undone.");
        }
    }

    internal static string EvaluationFingerprint(string subject, OfficialReviewEvaluation evaluation) => PayloadFingerprint(new
    {
        Subject = subject, evaluation.ReaderVersion, evaluation.EvidenceReadable, evaluation.Facts, evaluation.Checks, evaluation.Issues,
        evaluation.EvidenceFingerprints
    });

    private static void ValidateExecution(OfficialAttemptBinding binding, OfficialRunExecution execution)
    {
        if (execution.AttemptId != binding.AttemptId || string.IsNullOrWhiteSpace(execution.RunId)
            || execution.RequestedAtUtc.Kind != DateTimeKind.Utc || execution.RequestedAtUtc < binding.BoundAtUtc
            || execution.SetupSha256 != PayloadFingerprint(execution.Setup))
            throw Error(OfficialPersistenceError.CorruptFile, "Execution identity or frozen setup is invalid.");
        try { ValidateSetup(binding, execution.Setup); }
        catch (OfficialPersistenceException ex)
        {
            throw Error(OfficialPersistenceError.CorruptFile, "Stored execution setup conflicts with its binding.", ex);
        }
        ValidateEligibility(binding, execution);
        if (execution.NativeSessionId is <= 0)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid native weekend identity.");
        if (execution.NativeBindingRecoveries is { } recoveries)
        {
            var requests = new HashSet<Guid>();
            if (recoveries.IsDefault)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid native binding recovery history.");
            foreach (var recovery in recoveries)
                if (recovery.Version != OfficialRunService.NativeRecoveryVersion
                    || recovery.RequestId == Guid.Empty || !requests.Add(recovery.RequestId)
                    || recovery.CareerId != binding.CareerId || recovery.AttemptId != execution.AttemptId
                    || recovery.RunId != execution.RunId || recovery.NativeSessionId <= 0
                    || recovery.NativeSessionId != execution.NativeSessionId || recovery.PriorRevision < 0
                    || recovery.Source is not ("career checkpoint" or "bound run record" or "run backup")
                    || recovery.RecoveredAtUtc == default || recovery.RecoveredAtUtc.Kind != DateTimeKind.Utc
                    || !ValidFingerprint(recovery.ConfirmationFingerprint)
                    || !ValidFingerprint(recovery.PreviousRunFingerprint)
                    || !ValidFingerprint(recovery.RestoredRunFingerprint)
                    || recovery.Fingerprint != PayloadFingerprint(recovery with { Fingerprint = "" }))
                    throw Error(OfficialPersistenceError.CorruptFile, "Native binding recovery does not match the frozen attempt.");
        }
        if (execution.ResumeLoad is { } loaded && (loaded.NativeSessionId <= 0
            || loaded.NativeSessionId != execution.NativeSessionId
            || !binding.Sessions.Any(s => s.SessionId == loaded.SessionId)
            || !ValidFingerprint(loaded.SaveSha256) || !ValidFingerprint(loaded.ObservationId)
            || !ValidFingerprint(loaded.Fingerprint)
            || (loaded.IdentityRecordingId is not null || loaded.IdentityRecordingSha256 is not null)
                && (!Guid.TryParseExact(loaded.IdentityRecordingId, "N", out _) || !ValidFingerprint(loaded.IdentityRecordingSha256))
            || loaded.Fingerprint != PayloadFingerprint(loaded with { Fingerprint = "" })
            || loaded.LoadWindow.StartedAtUtc.Kind != DateTimeKind.Utc || loaded.LoadWindow.StartedAtUtc == default
            || loaded.LoadWindow.CompletedAtUtc.Kind != DateTimeKind.Utc
            || loaded.LoadWindow.CompletedAtUtc < loaded.LoadWindow.StartedAtUtc))
            throw Error(OfficialPersistenceError.CorruptFile, "Confirmed save load does not match the frozen native attempt.");
        if (execution.Checkpoint is not { } checkpoint) return;
        if (checkpoint.NativeSessionId != execution.NativeSessionId)
            throw Error(OfficialPersistenceError.CorruptFile, "Checkpoint native weekend differs from its attempt.");
        if (checkpoint.NativeLoadWindow is { } window && (execution.NativeSessionId is null
            || window.StartedAtUtc == default || window.StartedAtUtc.Kind != DateTimeKind.Utc
            || window.CompletedAtUtc.Kind != DateTimeKind.Utc || window.CompletedAtUtc < window.StartedAtUtc))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid persisted native weekend load association.");
        if (!Enum.IsDefined(checkpoint.Status) || checkpoint.CreatedAtUtc.Kind != DateTimeKind.Utc
            || checkpoint.NotBeforeUtc.Kind != DateTimeKind.Utc || checkpoint.CreatedAtUtc < execution.RequestedAtUtc
            || !Path.IsPathFullyQualified(checkpoint.InstallDirectory) || !Path.IsPathFullyQualified(checkpoint.ResultsRoot)
            || checkpoint.ExpectedTrackNames.IsDefault || checkpoint.Sessions.IsDefault
            || checkpoint.Sessions.Select(s => s.Kind).Distinct().Count() != checkpoint.Sessions.Length)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid official collection checkpoint.");
        if (checkpoint.Status is LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview
            && execution.Setup.Sessions.Any(s => !checkpoint.Sessions.Any(c => c.Kind == s.Kind && c.Status == LmuRunSessionStatus.Collected)))
            throw Error(OfficialPersistenceError.CorruptFile, "Completed collection checkpoint is missing a session candidate.");
        foreach (var candidate in checkpoint.Sessions)
        {
            var session = binding.Sessions.SingleOrDefault(s => s.Kind == candidate.Kind);
            if (!execution.Setup.Sessions.Any(s => s.Kind == candidate.Kind) || !Enum.IsDefined(candidate.Status)
                || candidate.SessionId != session?.SessionId || candidate.PostChecks.IsDefault
                || (candidate.Kind != SessionKind.Practice && session is null))
                throw Error(OfficialPersistenceError.CorruptFile, "Candidate does not belong to a pre-bound SessionId.");
            if (candidate.Status == LmuRunSessionStatus.Collected
                && (candidate.Evidence is null || candidate.Result is null))
                throw Error(OfficialPersistenceError.CorruptFile, "Collected candidate has no evidence or result.");
            if (candidate.Evidence is { } evidence && (!Path.IsPathFullyQualified(evidence.ArchivedPath)
                || evidence.Length <= 0 || evidence.Sha256.Length != 64 || !evidence.Sha256.All(Uri.IsHexDigit)))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid candidate evidence reference.");
            if (candidate.Evidence is { } linked && execution.NativeSessionId is { } native
                && (linked.NativeSessionId != native || linked.NativeLoadTimestamp is null))
                throw Error(OfficialPersistenceError.CorruptFile, "Candidate has no association with the bound native weekend.");
        }
    }

    internal static void ValidateSetup(OfficialAttemptBinding binding, OfficialRunSetup setup)
    {
        if (LmuSimulatorBridge.Validate(setup.ToRequest()).Count != 0
            || !setup.Sessions.Select(s => s.Kind).SequenceEqual(setup.Sessions.Select(s => s.Kind).Order())
            || !setup.Sessions.Where(s => s.Kind != SessionKind.Practice).Select(s => s.Kind)
                .SequenceEqual(binding.Sessions.Select(s => s.Kind).Order()))
            throw Error(OfficialPersistenceError.InvalidInput, "Explicit LMU setup must match the pre-bound scoring sessions in source order.");
        var race = setup.Sessions.SingleOrDefault(s => s.Kind == SessionKind.Race);
        if (race is not null)
        {
            var stage = binding.Content.Stages.FirstOrDefault(candidate => candidate.Id == binding.StageId);
            if (stage?.RaceInfo is not { DurationMinutes: > 0 } info
                || race.Length != TimeSpan.FromMinutes(info.DurationMinutes))
                throw Error(OfficialPersistenceError.InvalidInput, "Race length must match the frozen authored stage.");
        }
    }

    internal static void ValidateEligibility(OfficialAttemptBinding binding, OfficialRunExecution execution)
    {
        if (execution.Eligibility is not { } eligibility) return;
        if (eligibility.ProtocolVersion != OfficialFinalityVersions.ProtocolVersion) throw Error(OfficialPersistenceError.CorruptFile, "Unexpected S3 eligibility protocol version.");
        if (!Path.IsPathFullyQualified(eligibility.SaveRoot)) throw Error(OfficialPersistenceError.CorruptFile, "The frozen save root must be fully qualified.");
        if (string.IsNullOrWhiteSpace(eligibility.MappingProfileVersion) || string.IsNullOrWhiteSpace(eligibility.FrozenConfigDigest)
            || string.IsNullOrWhiteSpace(eligibility.ExpectedPlayerName) || string.IsNullOrWhiteSpace(eligibility.ExpectedVehicleFile))
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen mapping profile, config digest and player identity are required.");
        if (eligibility.Sessions.IsDefaultOrEmpty || eligibility.Sessions.Select(s => s.Kind).Distinct().Count() != eligibility.Sessions.Length
            || !eligibility.Sessions.Select(s => s.Kind).Order().SequenceEqual(binding.Sessions.Select(s => s.Kind).Order()))
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen save mapping does not cover exactly the bound sessions.");
        if (eligibility.Baseline is not { } baseline) throw Error(OfficialPersistenceError.CorruptFile, "The frozen execution eligibility has no baseline.");
        if (!Path.IsPathFullyQualified(baseline.RootPath) || !string.Equals(baseline.RootPath, eligibility.SaveRoot, StringComparison.OrdinalIgnoreCase))
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen baseline root differs from the save root.");
        if (baseline.CapturedAtUtc.Offset != TimeSpan.Zero || baseline.Entries.IsDefault || baseline.IssueCodes.IsDefault)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen save baseline shape or timestamp.");
        if (!ValidFingerprint(baseline.SetDigest) || !ValidFingerprint(eligibility.Fingerprint))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen baseline or eligibility fingerprint.");
        if (baseline.IsComplete != baseline.IssueCodes.IsEmpty)
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen baseline completeness and issue set disagree.");
        if (baseline.IsComplete && baseline.CapturedAtUtc.UtcDateTime > execution.RequestedAtUtc)
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen baseline was captured after dispatch.");
        if (eligibility.Fingerprint != OfficialFinalityFingerprints.Eligibility(eligibility))
            throw Error(OfficialPersistenceError.CorruptFile, "The frozen eligibility fingerprint no longer matches its fields.");

        foreach (var mapping in eligibility.Sessions)
            if (mapping.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                || string.IsNullOrWhiteSpace(mapping.ExpectedScene)
                || string.IsNullOrWhiteSpace(mapping.ExpectedPlayerVehicleDisplay)
                || !double.IsFinite(mapping.ExpectedDurationMinutes) || mapping.ExpectedDurationMinutes <= 0
                || mapping.ExpectedCarAssetId is { Length: 0 })
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen save session mapping.");

        if (eligibility.Layout is { } layout
            && (string.IsNullOrWhiteSpace(layout.LayoutKey) || layout.TurnCount <= 0
                || string.IsNullOrWhiteSpace(layout.Source) || string.IsNullOrWhiteSpace(layout.RulesVersion)
                || string.IsNullOrWhiteSpace(layout.RequiredTrackData)
                || layout.TrackAssetId is { Length: 0 }))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen layout mapping.");

        var names = new HashSet<(string Category, string Name)>();
        foreach (var entry in baseline.Entries)
            if (string.IsNullOrWhiteSpace(entry.Name)
                || entry.Category is not ("RaceWeekend" or "Backup")
                || !Path.IsPathFullyQualified(entry.AbsolutePath)
                || !ValidFingerprint(entry.Sha256) || entry.Length <= 0
                || entry.LastWriteTimeUtc.Offset != TimeSpan.Zero
                || !names.Add((entry.Category, entry.Name)))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid frozen save baseline entry.");
    }

    private static bool AddSaveDecisionSequence(
        Dictionary<SessionId, List<OfficialSaveDecisionKind>> decidedKinds,
        SessionId sessionId, OfficialSaveDecisionKind decision)
    {
        if (!decidedKinds.TryGetValue(sessionId, out var history))
        {
            history = [];
            decidedKinds[sessionId] = history;
        }
        if (history.Contains(OfficialSaveDecisionKind.FinalDnf)) return false;
        history.Add(decision);
        return true;
    }

    private static void ValidateFinalDnfEvidenceLink(OfficialSaveDecisionRecord decision,
        OfficialAttemptBinding binding, OfficialRunExecution execution,
        ImmutableArray<OfficialReviewCase> reviews, OfficialFinalityState state)
    {
        var linkFields = new object?[]
        {
            decision.EvidenceLinkVersion, decision.ReviewId, decision.ReviewSubjectFingerprint,
            decision.ReviewVersion, decision.EvidenceSha256, decision.EvidenceLength,
            decision.ResumeBranchId, decision.ResumeDerivationDigest
        };
        if (linkFields.All(value => value is null))
            return; // Legacy decision: readable, but settlement never adopts it as FinalDnf authority.

        if (decision.Decision != OfficialSaveDecisionKind.FinalDnf
            || decision.EvidenceLinkVersion != OfficialFinalityVersions.FinalDnfEvidenceLinkVersion
            || string.IsNullOrWhiteSpace(decision.ReviewId)
            || !ValidFingerprint(decision.ReviewSubjectFingerprint)
            || decision.ReviewVersion is not >= 0
            || !ValidFingerprint(decision.EvidenceSha256)
            || decision.EvidenceLength is not > 0
            || (decision.ResumeBranchId is null) != (decision.ResumeDerivationDigest is null))
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid FinalDnf evidence link.");

        var review = reviews.SingleOrDefault(r => r.Id == decision.ReviewId)
            ?? throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf evidence link has no review.");
        var branch = decision.ResumeBranchId is { } branchId
            ? state.Branches.SingleOrDefault(b => b.BranchId == branchId)
            : null;
        var linkedEvidence = decision.ResumeBranchId is null
            ? execution.Checkpoint?.Sessions.SingleOrDefault(c =>
                c.SessionId == decision.SessionId && c.Kind == decision.Kind
                && c.Status == LmuRunSessionStatus.Collected)?.Evidence
            : null;
        if (review.Context.CareerId != binding.CareerId || review.Context.EventId != binding.EventId
            || review.Context.AttemptId != binding.AttemptId || review.Context.StageId != binding.StageId
            || review.Context.SessionId != decision.SessionId || review.Context.Kind != decision.Kind
            || review.Context.RulesVersion != binding.Content.RulesVersion
            || review.Context.ContentSha256 != binding.ContentSha256
            || review.Context.SetupSha256 != execution.SetupSha256
            || review.SubjectFingerprint != decision.ReviewSubjectFingerprint
            || review.Evidence.RunId != execution.RunId
            || review.Evidence.Fingerprint != $"{review.Evidence.Archive.Sha256}:{review.Evidence.Archive.Length}"
            || decision.ReviewVersion > review.Version
            || review.Status == OfficialReviewStatus.Rejected || !review.Conflicts.IsEmpty)
            throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf evidence link no longer matches its review.");

        if (decision.ResumeBranchId is null)
        {
            if (linkedEvidence is not { } archive
                || archive.Sha256 != decision.EvidenceSha256 || archive.Length != decision.EvidenceLength
                || archive.ArchivedPath != review.Evidence.Archive.ArchivedPath
                || review.Evidence.Fingerprint != $"{decision.EvidenceSha256}:{decision.EvidenceLength}")
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf evidence link no longer matches its base evidence.");
        }
        else if (branch is null || branch.AttemptId != decision.AttemptId
                 || branch.SessionId != decision.SessionId || branch.Kind != decision.Kind
                 || branch.LeafSha256 != decision.EvidenceSha256 || branch.LeafLength != decision.EvidenceLength
                 || branch.DerivationDigest != decision.ResumeDerivationDigest
                 || branch.Evidence.IsDefaultOrEmpty
                 || review.Evidence.Fingerprint != $"{branch.Evidence[0].Sha256}:{branch.Evidence[0].Length}")
        {
            throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf evidence link no longer matches its resume branch.");
        }
    }

}
