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
    private static void ValidateVerified(OfficialCareerSnapshot snapshot,
        IReadOnlyDictionary<SessionId, SettledSession> ledger)
    {
        if (snapshot.Verified is not { } state) return;
        if (snapshot.SyntheticFixture)
            throw Error(OfficialPersistenceError.CorruptFile, "Verified settlement state requires a non-synthetic career.");
        if (snapshot.SchemaVersion < CurrentSchemaVersion)
            throw Error(OfficialPersistenceError.CorruptFile, "Verified settlement state requires schema 2.");
        if (state.Version != OfficialVerifiedVersions.Envelope
            || state.Receipts.IsDefault || state.QualifyingEnds.IsDefault || state.CompletedAttempts.IsDefault
            || state.ClosedAttempts is { IsDefault: true } || state.BestLaps is { IsDefault: true })
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid or unsupported verified settlement envelope.");

        var bestLapKeys = new HashSet<(string, string, string)>();
        foreach (var lap in state.BestLaps ?? [])
        {
            if (lap.CareerId != snapshot.Career.Id || lap.LapTime <= TimeSpan.Zero
                || lap.SettledAtUtc.Kind != DateTimeKind.Utc
                || string.IsNullOrWhiteSpace(lap.TrackAssetId) || string.IsNullOrWhiteSpace(lap.LayoutKey)
                || string.IsNullOrWhiteSpace(lap.TrackName) || string.IsNullOrWhiteSpace(lap.CarAssetId)
                || string.IsNullOrWhiteSpace(lap.CarName)
                || !bestLapKeys.Add((lap.TrackAssetId, lap.LayoutKey, lap.CarAssetId))
                || !state.Receipts.Any(receipt => receipt.CareerId == lap.CareerId
                    && receipt.AttemptId == lap.AttemptId && receipt.SessionId == lap.SessionId
                    && receipt.Kind == lap.Kind && receipt.SettledAtUtc == lap.SettledAtUtc))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid verified best lap record.");
        }

        if (state.Creation is { } creation)
        {
            if (creation.Version != "official-career-creation-v1"
                || creation.CareerId != snapshot.Career.Id || creation.RequestId == Guid.Empty
                || string.IsNullOrWhiteSpace(creation.ContentVersion)
                || string.IsNullOrWhiteSpace(creation.RulesVersion)
                || creation.AiSource != "Manual"
                || creation.AiEffectiveValue != Math.Clamp(
                    creation.AiInitialValue + creation.AiEventDelta, creation.AiMinimum, creation.AiMaximum)
                || creation.AiMinimum >= creation.AiMaximum
                || creation.CreatedAtUtc.Kind != DateTimeKind.Utc
                || !ValidFingerprint(creation.Fingerprint)
                || creation.Fingerprint != OfficialVerifiedFingerprints.Creation(creation))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid career creation provenance.");
        }

        if (state.Operations is { } operations)
        {
            var operationRequests = new HashSet<Guid>();
            foreach (var operation in operations)
            {
                if (operation.Version != "official-operation-v1"
                    || operation.CareerId != snapshot.Career.Id || operation.RequestId == Guid.Empty
                    || !operationRequests.Add(operation.RequestId)
                    || operation.Kind is not ("CreateCareer" or "Enroll" or "PreDispatch" or "CloseAttempt")
                    || string.IsNullOrWhiteSpace(operation.ContextFingerprint)
                    || operation.CreatedAtUtc.Kind != DateTimeKind.Utc
                    || !ValidFingerprint(operation.Fingerprint)
                    || operation.Fingerprint != OfficialVerifiedFingerprints.Operation(operation))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid persisted operation correlation.");
            }
        }

        if (state.Admissions is { } admissions)
        {
            var admissionRequests = new HashSet<Guid>();
            foreach (var admission in admissions)
            {
                if (admission.Version != "official-admission-v1"
                    || admission.CareerId != snapshot.Career.Id || admission.RequestId == Guid.Empty
                    || !admissionRequests.Add(admission.RequestId)
                    || admission.Purpose is not ("Enrollment" or "PreDispatchRecheck")
                    || string.IsNullOrWhiteSpace(admission.SeasonId)
                    || string.IsNullOrWhiteSpace(admission.TrackAssetId)
                    || string.IsNullOrWhiteSpace(admission.CarAssetId)
                    || !ValidFingerprint(admission.ContentSha256)
                    || !ValidFingerprint(admission.RequestFingerprint)
                    || string.IsNullOrWhiteSpace(admission.ProviderVersion)
                    || string.IsNullOrWhiteSpace(admission.Source)
                    || string.IsNullOrWhiteSpace(admission.Label)
                    || admission.RequestFingerprint != OfficialVerifiedFingerprints.AdmissionRequest(
                        admission.Purpose, admission.RequestId, admission.SeasonId,
                        admission.TrackAssetId, admission.CarAssetId, admission.ContentSha256,
                        admission.StageId)
                    || admission.ReadDigests.IsDefault || admission.ReadDigests.Length != 5
                    || admission.ReadDigests.Any(string.IsNullOrWhiteSpace)
                    || !ValidFingerprint(admission.Fingerprint)
                    || admission.Fingerprint != OfficialVerifiedFingerprints.Admission(admission))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid persisted admission evidence.");
                if (admission.AttemptId is not { } admissionAttempt
                    || !(state.Operations ?? []).Any(operation =>
                        operation.Kind == (admission.Purpose == "Enrollment" ? "Enroll" : "PreDispatch")
                        && operation.AttemptId == admissionAttempt))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "Admission evidence has no matching persisted operation.");
                var admissionCandidates = (snapshot.ActiveBinding is { } activeAdmission
                        && activeAdmission.AttemptId == admissionAttempt
                        ? new[] { activeAdmission } : Array.Empty<OfficialAttemptBinding>())
                    .Concat((snapshot.Verified?.CompletedAttempts ?? [])
                        .Where(a => a.AttemptId == admissionAttempt).Select(a => a.OriginalBinding))
                    .Concat((snapshot.Verified?.ClosedAttempts ?? [])
                        .Where(a => a.AttemptId == admissionAttempt).Select(a => a.OriginalBinding))
                    .ToArray();
                var admissionBinding = (admission.StageId is { } admissionStage
                        ? admissionCandidates.FirstOrDefault(b => b.StageId == admissionStage
                            && b.ContentSha256 == admission.ContentSha256)
                        : admissionCandidates.FirstOrDefault(b => b.ContentSha256 == admission.ContentSha256))
                    ?? throw Error(OfficialPersistenceError.CorruptFile,
                        "Admission evidence has no matching archived binding.");
                if (admission.EventId != admissionBinding.EventId
                    || admission.ContentSha256 != admissionBinding.ContentSha256
                    || admissionBinding.CareerId != admission.CareerId)
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "Admission evidence does not match its archived binding.");
                if (admission.Purpose == "Enrollment")
                {
                    // A round-scoped frozen binding records exactly the native track/season/car for
                    // its own round; legacy series records may carry the whole calendar instead.
                    var exactCars = MatchesExactFrozenAsset(admissionBinding.Content.Ownership.Cars,
                        admission.CarAssetId);
                    var exactTrack = MatchesExactFrozenAsset(admissionBinding.Content.Ownership.Tracks,
                        admission.TrackAssetId);
                    var exactSeason = MatchesExactFrozenAsset(admissionBinding.Content.Ownership.Seasons,
                        admission.SeasonId);
                    if (admission.StageId is null
                        && admissionBinding.Content.Type == EventType.Championship
                        && (!exactTrack || !exactSeason))
                    {
                        var legacyRound = snapshot.SeriesPlan is { } legacyPlan
                            && legacyPlan.IndexOf(admissionBinding.StageId) is var legacyIndex
                            && legacyIndex >= 0
                            ? legacyPlan.Rounds[legacyIndex]
                            : null;
                        var legacyExecution = snapshot.ActiveBinding is { } legacyActive
                                && legacyActive.AttemptId == admissionAttempt
                                && legacyActive.StageId == admissionBinding.StageId
                            ? snapshot.ActiveExecution
                            : snapshot.Verified?.CompletedAttempts.LastOrDefault(a =>
                                a.AttemptId == admissionAttempt
                                && a.StageId == admissionBinding.StageId)?.OriginalExecution
                                ?? snapshot.Verified?.ClosedAttempts?.LastOrDefault(a =>
                                    a.AttemptId == admissionAttempt
                                    && a.StageId == admissionBinding.StageId)?.OriginalExecution;
                        exactTrack = legacyRound?.Execution.TrackAssetId == admission.TrackAssetId
                            || legacyExecution?.Setup.TrackAssetId == admission.TrackAssetId;
                        exactSeason = legacyRound?.Execution.Season == admission.SeasonId
                            || legacyExecution?.Setup.Season == admission.SeasonId
                            || admissionBinding.Content.Ownership.Seasons.Contains(admission.SeasonId);
                    }
                    if (!exactCars || !exactTrack || !exactSeason)
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "Enrollment admission evidence does not match its exact frozen ownership requirements.");
                }
                if (admission.Purpose == "PreDispatchRecheck")
                {
                    var admissionExecution = (snapshot.ActiveBinding is { } activeAdmissionBinding
                            && activeAdmissionBinding.AttemptId == admissionAttempt
                            && activeAdmissionBinding.StageId == admissionBinding.StageId
                        ? snapshot.ActiveExecution
                        : snapshot.Verified?.CompletedAttempts.LastOrDefault(a =>
                            a.AttemptId == admissionAttempt && a.StageId == admissionBinding.StageId)?.OriginalExecution
                            ?? snapshot.Verified?.ClosedAttempts?.LastOrDefault(a => a.AttemptId == admissionAttempt
                                && a.StageId == admissionBinding.StageId)?.OriginalExecution)
                            ?? throw Error(OfficialPersistenceError.CorruptFile,
                                "Pre-dispatch admission evidence has no archived execution.");
                    if (admissionExecution.Eligibility is null
                        || admission.SeasonId != admissionExecution.Setup.Season
                        || admission.TrackAssetId != admissionExecution.Setup.TrackAssetId
                        || admission.CarAssetId != admissionExecution.Setup.CarAssetId)
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "Pre-dispatch admission evidence does not match its archived execution.");
                }
            }
        }

        var receiptRequests = new HashSet<Guid>();
        var receiptFingerprints = new HashSet<string>(StringComparer.Ordinal);
        var receiptSessions = new HashSet<(AttemptId AttemptId, SessionId SessionId)>();
        var endRequests = new HashSet<Guid>();
        var endSessions = new HashSet<SessionId>();
        var receiptsByFingerprint = new Dictionary<string, OfficialVerifiedSettlementReceipt>(StringComparer.Ordinal);

        foreach (var receipt in state.Receipts)
        {
            if (receipt.Version is not (OfficialVerifiedVersions.Receipt or OfficialVerifiedVersions.ReceiptV2)
                || receipt.CareerId != snapshot.Career.Id || receipt.RequestId == Guid.Empty
                || !receiptRequests.Add(receipt.RequestId)
                || !receiptSessions.Add((receipt.AttemptId, receipt.SessionId))
                || receipt.Source != FactSource.VerifiedLmu
                || receipt.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                || string.IsNullOrWhiteSpace(receipt.EventId.Value)
                || string.IsNullOrWhiteSpace(receipt.AttemptId.Value)
                || string.IsNullOrWhiteSpace(receipt.StageId.Value)
                || string.IsNullOrWhiteSpace(receipt.SessionId.Value)
                || string.IsNullOrWhiteSpace(receipt.RulesVersion)
                || string.IsNullOrWhiteSpace(receipt.ReviewId)
                || !ValidFingerprint(receipt.RequestFingerprint)
                || !ValidFingerprint(receipt.ContentSha256)
                || !ValidFingerprint(receipt.SetupSha256)
                || !ValidFingerprint(receipt.ExecutionFingerprint)
                || !ValidFingerprint(receipt.ReviewSubjectFingerprint)
                || !ValidFingerprint(receipt.FactsDigest)
                || receipt.ReviewVersion < 0
                || receipt.ClassPosition is <= 0
                || receipt.SettledAtUtc.Kind != DateTimeKind.Utc
                || receipt.SafetyRecords.IsDefault || receipt.Goals.IsDefault || receipt.GoalsMet.IsDefault
                || receipt.Evidence.IsDefaultOrEmpty || receipt.RequiredSessions.IsDefaultOrEmpty
                || receipt.SafetyRecords.Any(r => r.Kind is not (SafetyRecordKind.Corner or SafetyRecordKind.X))
                || (receipt.Version == OfficialVerifiedVersions.ReceiptV2
                    ? receipt.GoalFacts?.IsValid != true
                    : receipt.GoalFacts is not null)
                || receipt.RequestFingerprint != OfficialVerifiedFingerprints.Receipt(receipt)
                || !receiptFingerprints.Add(receipt.RequestFingerprint)
                || !receiptsByFingerprint.TryAdd(receipt.RequestFingerprint, receipt))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid verified settlement receipt identity or fields.");

            if (receipt.FactsDigest != OfficialVerifiedFingerprints.FactsDigest(
                    receipt.Kind, receipt.SafetyRecords, receipt.HasFinalDnf, receipt.RaceFinished,
                    receipt.ClassPosition, receipt.GoalFacts))
                throw Error(OfficialPersistenceError.CorruptFile, "Verified receipt facts digest does not match its facts.");

            var evidenceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var evidence in receipt.Evidence)
                if (!ValidFingerprint(evidence.Sha256) || evidence.Length <= 0
                    || string.IsNullOrWhiteSpace(evidence.ReaderVersion)
                    || !evidenceIds.Add($"{evidence.Sha256}:{evidence.Length}"))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid or duplicate verified evidence reference.");

            var requiredIds = new HashSet<SessionId>();
            foreach (var required in receipt.RequiredSessions)
                if (required.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                    || string.IsNullOrWhiteSpace(required.SessionId.Value) || !requiredIds.Add(required.SessionId))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid verified required-session history.");
            var requiredKinds = receipt.RequiredSessions.Select(s => s.Kind).ToArray();
            if (!(requiredKinds is [SessionKind.Race] || requiredKinds is [SessionKind.Qualifying, SessionKind.Race])
                || !receipt.RequiredSessions.Any(s => s.SessionId == receipt.SessionId && s.Kind == receipt.Kind))
                throw Error(OfficialPersistenceError.CorruptFile, "A verified receipt does not contain its own required session.");
        }

        foreach (var receipt in state.Receipts)
        {
            var context = VerifiedContext(snapshot, receipt.AttemptId, receipt.StageId);
            if (receipt.EventId != context.Binding.EventId || receipt.StageId != context.Binding.StageId
                || receipt.ContentSha256 != context.Binding.ContentSha256
                || receipt.RulesVersion != context.Binding.Content.RulesVersion
                || context.Binding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race]
                || receipt.SetupSha256 != context.Execution.SetupSha256
                || context.Execution.Eligibility is not { } receiptEligibility
                || receipt.ExecutionFingerprint != receiptEligibility.Fingerprint
                || !context.Binding.Sessions.SequenceEqual(receipt.RequiredSessions)
                || context.Execution.AttemptId != receipt.AttemptId
                || !context.Binding.Sessions.Any(s => s.SessionId == receipt.SessionId && s.Kind == receipt.Kind)
                || (snapshot.ActiveBinding is { } activeReceiptBinding
                    && activeReceiptBinding.AttemptId == receipt.AttemptId
                    && activeReceiptBinding.StageId == receipt.StageId
                    && (receipt.Kind == SessionKind.Race
                        || receipt.Kind == SessionKind.Qualifying && receipt.Result == ResultState.Dnf)))
                throw Error(OfficialPersistenceError.CorruptFile, "Verified receipt does not match its archived execution context.");
            if (receipt.GoalFacts?.Telemetry is { } telemetry
                && !TelemetryMatchesContext(receipt, telemetry, context.Binding, context.Execution))
                throw Error(OfficialPersistenceError.CorruptFile,
                    "Persisted telemetry proof does not match its archived attempt/execution binding.");

            var review = snapshot.Reviews.SingleOrDefault(r => r.Id == receipt.ReviewId)
                ?? throw Error(OfficialPersistenceError.CorruptFile, "Verified receipt has no review object.");
            var reviewContext = review.Context;
            var evidenceFingerprint = $"{receipt.Evidence[0].Sha256.ToUpperInvariant()}:{receipt.Evidence[0].Length}";
            if (reviewContext.CareerId != receipt.CareerId || reviewContext.EventId != receipt.EventId
                || reviewContext.AttemptId != receipt.AttemptId || reviewContext.StageId != receipt.StageId
                || reviewContext.SessionId != receipt.SessionId || reviewContext.Kind != receipt.Kind
                || reviewContext.RulesVersion != receipt.RulesVersion || reviewContext.ContentSha256 != receipt.ContentSha256
                || reviewContext.SetupSha256 != receipt.SetupSha256
                || review.SubjectFingerprint != receipt.ReviewSubjectFingerprint
                || receipt.ReviewVersion > review.Version
                || review.Status == OfficialReviewStatus.Rejected
                || review.Evidence.RunId != context.Execution.RunId
                || review.Evidence.Fingerprint != evidenceFingerprint)
                throw Error(OfficialPersistenceError.CorruptFile, "Verified receipt does not match its review object.");

            if (!ledger.TryGetValue(receipt.SessionId, out var settledReceipt)
                || settledReceipt.Fingerprint != OfficialSettlementFingerprints.SafetyFingerprint(
                    receipt.Kind, receipt.SafetyRecords, receipt.HasFinalDnf, FactSource.VerifiedLmu,
                    settledReceipt.Diagnostics.RulesVersion is >= SafetyEngine.PrivateQualifyingRulesVersion
                        && receipt.Kind == SessionKind.Qualifying
                        && context.Execution.Setup.Rules?.PrivateQualifying == true))
                throw Error(OfficialPersistenceError.CorruptFile,
                    "Verified receipt does not match exactly one verified safety-ledger entry.");
            if (receipt.GoalsMet.Any(goal => !snapshot.Career.ClaimedGoals.Contains(goal)))
                throw Error(OfficialPersistenceError.CorruptFile,
                    "A verified settled goal is not claimed by its career.");

            var content = context.Binding.Content;
            var series = content.Type == EventType.Championship;
            var finalStage = IsFinalStage(content, receipt.StageId);
            var includeOverall = !series || finalStage;
            var authored = AuthoredGoalIdsFor(content, receipt.StageId, includeOverall);
            if (receipt.Kind == SessionKind.Qualifying)
            {
                var finalSeriesDnf = series && finalStage && receipt.Result == ResultState.Dnf;
                if (finalSeriesDnf)
                {
                    // A final-round qualifying DNF ends the edition without a race; only the
                    // accumulated overall points goals are evaluated (round-local goals never are).
                    var overallIds = content.OverallGoals.Select(goal => goal.Id)
                        .OrderBy(id => id.Value, StringComparer.Ordinal).ToImmutableArray();
                    var overallGoals = content.OverallGoals
                        .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal).ToImmutableArray();
                    if (receipt.RaceFinished || receipt.ChampionshipPoints != 0
                        || receipt.QualifyingReceiptId is not null || !receipt.HasFinalDnf
                        || !receipt.Goals.Select(g => g.GoalId).SequenceEqual(overallIds)
                        || receipt.Goals.Any(g => !g.Predicate.IsSupported
                            || g.Predicate.Version != GoalPredicate.V1
                            || g.ClassPosition != receipt.ClassPosition
                            || g.Status is not ("Met" or "NotMet")
                            || string.IsNullOrWhiteSpace(g.Reason))
                        || !receipt.GoalsMet.SequenceEqual(receipt.Goals
                            .Where(g => g.Status == "Met").Select(g => g.GoalId)
                            .OrderBy(id => id.Value, StringComparer.Ordinal)))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "A final qualifying DNF has invalid overall goal facts.");
                    var priorPoints = PriorRoundReceipts(state, content, receipt.AttemptId,
                        receipt.StageId) ?? throw Error(OfficialPersistenceError.CorruptFile,
                            "The final series round requires every prior round's verified receipt.");
                    var reevaluated = GoalEvaluator.Evaluate(overallGoals,
                        new GoalEvaluationFacts(SessionKind.Race, "DNF", receipt.ClassPosition, true,
                            receipt.Evidence.Select(e => new GoalEvidenceReference(e.Sha256, e.Length))
                                .ToImmutableArray(), priorPoints));
                    if (reevaluated.Goals.Length != receipt.Goals.Length
                        || reevaluated.Goals.Zip(receipt.Goals).Any(pair =>
                            pair.First.GoalId != pair.Second.GoalId
                            || pair.First.Predicate != pair.Second.Predicate
                            || pair.First.Status.ToString() != pair.Second.Status
                            || pair.First.Reason.ToString() != pair.Second.Reason
                            || pair.First.ClassPosition != pair.Second.ClassPosition)
                        || !reevaluated.MetGoalIds.SequenceEqual(receipt.GoalsMet))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "Final qualifying DNF goals do not match the accumulated receipt facts.");
                }
                else
                {
                    if (!receipt.Goals.IsEmpty || !receipt.GoalsMet.IsEmpty || receipt.RaceFinished
                        || receipt.QualifyingReceiptId is not null || receipt.ChampionshipPoints is not null
                        || receipt.Result is not (ResultState.None or ResultState.Dnf)
                        || (receipt.Result == ResultState.Dnf) != receipt.HasFinalDnf)
                        throw Error(OfficialPersistenceError.CorruptFile, "Verified qualifying receipt has invalid goals or result.");
                }
                if (receipt.Result == ResultState.Dnf && receipt.FinalityProof?.Kind != OfficialVerifiedFinalityProofKind.FinalDnf)
                    throw Error(OfficialPersistenceError.CorruptFile, "Terminal qualifying DNF requires a FinalDnf proof.");
                if (receipt.Result == ResultState.None && receipt.FinalityProof is not null)
                    throw Error(OfficialPersistenceError.CorruptFile, "Normal qualifying completion has no finality proof.");
                if (receipt.Result == ResultState.Dnf
                    && state.Receipts.Any(r => r.AttemptId == receipt.AttemptId
                        && r.StageId == receipt.StageId && r.Kind == SessionKind.Race))
                    throw Error(OfficialPersistenceError.CorruptFile, "A terminal qualifying DNF cannot fabricate a Race receipt.");
                if (series && receipt.Result == ResultState.Dnf && !finalStage
                    && PriorRoundReceipts(state, content, receipt.AttemptId, receipt.StageId) is null)
                    throw Error(OfficialPersistenceError.CorruptFile, "A series round ended without its complete prior-round receipts.");
            }
            else
            {
                int? points = null;
                if (series)
                {
                    points = ChampionshipPoints.Award(receipt.RaceFinished, receipt.ClassPosition, receipt.HasFinalDnf);
                    if (points is null || receipt.ChampionshipPoints != points)
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "A series race receipt must retain its verified round points fact.");
                    if (finalStage && PriorRoundReceipts(state, content, receipt.AttemptId, receipt.StageId) is null)
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "The final series round requires every prior round's verified receipt.");
                }
                else if (receipt.ChampionshipPoints is not null)
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "Single-event receipts cannot claim championship points.");

                if (!receipt.Goals.Select(g => g.GoalId).SequenceEqual(authored)
                    || receipt.Goals.Any(g => !g.Predicate.IsSupported
                        || g.Predicate.Version != GoalPredicate.V1
                        || g.ClassPosition != receipt.ClassPosition
                        || !ValidRaceGoalStatus(receipt, g)
                        || string.IsNullOrWhiteSpace(g.Reason))
                    || !receipt.GoalsMet.SequenceEqual(receipt.Goals
                        .Where(g => g.Status == "Met").Select(g => g.GoalId)
                        .OrderBy(id => id.Value, StringComparer.Ordinal)))
                    throw Error(OfficialPersistenceError.CorruptFile, "Verified race receipt goals are incomplete or inconsistent.");
                if (receipt.RaceFinished)
                {
                    if (receipt.HasFinalDnf || receipt.Result != ResultState.Finished
                        || (receipt.ClassPosition is null
                            && receipt.Goals.Any(g => g.Predicate.Kind == GoalPredicateKind.ClassPositionAtMost)))
                        throw Error(OfficialPersistenceError.CorruptFile, "A finished verified race has inconsistent result facts.");
                }
                else if (!receipt.HasFinalDnf || receipt.Result != ResultState.Dnf)
                    throw Error(OfficialPersistenceError.CorruptFile, "A DNF verified race has inconsistent result facts.");
                else if (receipt.GoalsMet.Any(id => receipt.Goals
                    .First(goal => goal.GoalId == id).Predicate.Kind != GoalPredicateKind.ChampionshipPointsAtLeast))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "A DNF race cannot award round-local goals; only accumulated series points remain eligible.");

                if (receipt.FinalityProof is null)
                    throw Error(OfficialPersistenceError.CorruptFile, "A verified race receipt requires a finality proof.");

                int? championshipPoints = null;
                if (series)
                {
                    if (finalStage)
                    {
                        var prior = PriorRoundReceipts(state, content, receipt.AttemptId, receipt.StageId)!.Value;
                        championshipPoints = prior + points!.Value;
                    }
                    else championshipPoints = points;
                }

                var reevaluated = GoalEvaluator.Evaluate(
                    AuthoredGoalsFor(content, receipt.StageId, includeOverall),
                    new GoalEvaluationFacts(SessionKind.Race,
                        receipt.RaceFinished ? "Finished Normally" : "DNF", receipt.ClassPosition, true,
                        receipt.Evidence.Select(e => new GoalEvidenceReference(e.Sha256, e.Length))
                            .ToImmutableArray(), championshipPoints, receipt.GoalFacts));
                if (reevaluated.Goals.Length != receipt.Goals.Length
                    || reevaluated.Goals.Zip(receipt.Goals).Any(pair =>
                        pair.First.GoalId != pair.Second.GoalId
                        || pair.First.Predicate != pair.Second.Predicate
                        || pair.First.Status.ToString() != pair.Second.Status
                        || pair.First.Reason.ToString() != pair.Second.Reason
                        || pair.First.ClassPosition != pair.Second.ClassPosition)
                    || !reevaluated.MetGoalIds.SequenceEqual(receipt.GoalsMet))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "Verified race goals do not match the frozen predicates and receipt facts.");
                var qBinding = context.Binding.Sessions.Any(s => s.Kind == SessionKind.Qualifying);
                if (qBinding)
                {
                    if (receipt.QualifyingReceiptId is null
                        || !receiptsByFingerprint.TryGetValue(receipt.QualifyingReceiptId, out var qReceipt)
                        || qReceipt.Kind != SessionKind.Qualifying || qReceipt.AttemptId != receipt.AttemptId
                        || qReceipt.Result != ResultState.None)
                        throw Error(OfficialPersistenceError.CorruptFile, "A verified race receipt requires its qualifying receipt.");
                }
                else if (receipt.QualifyingReceiptId is not null)
                    throw Error(OfficialPersistenceError.CorruptFile, "A race-only verified receipt cannot reference qualifying.");
            }

            if (receipt.FinalityProof is { } proof)
                ValidateFinalityProof(context, receipt, proof);
        }

        var receiptSessionIds = state.Receipts.Select(r => r.SessionId).ToHashSet();
        if (snapshot.SafetyLedger.Length != receiptSessionIds.Count
            || snapshot.SafetyLedger.Any(entry => !receiptSessionIds.Contains(entry.SessionId)))
            throw Error(OfficialPersistenceError.CorruptFile,
                "Verified receipts and safety-ledger entries are not a complete one-to-one mapping.");

        foreach (var end in state.QualifyingEnds)
        {
            if (end.Version != OfficialVerifiedVersions.QualifyingEnd
                || end.CareerId != snapshot.Career.Id || end.RequestId == Guid.Empty
                || !endRequests.Add(end.RequestId) || !endSessions.Add(end.SessionId)
                || end.Kind != SessionKind.Qualifying
                || !ValidFingerprint(end.QualifyingEndId) || !ValidFingerprint(end.RequestFingerprint)
                || end.RequestFingerprint != end.QualifyingEndId
                || !ValidFingerprint(end.ExecutionFingerprint)
                || !ValidFingerprint(end.EvidenceSha256) || end.EvidenceLength <= 0
                || string.IsNullOrWhiteSpace(end.ReaderVersion)
                || !Enum.IsDefined(end.Transition)
                || end.Source != OfficialVerifiedVersions.QualifyingLifecycleSource
                || end.ObservedAtUtc.Kind != DateTimeKind.Utc
                || end.QualifyingEndId != OfficialVerifiedFingerprints.QualifyingEnd(end))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid qualifying-end observation.");

            var context = VerifiedContextForSession(snapshot, end.AttemptId, end.SessionId);
            var session = context.Binding.Sessions.SingleOrDefault(s => s.SessionId == end.SessionId);
            if (session is null || session.Kind != SessionKind.Qualifying
                || context.Binding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race]
                || context.Execution.AttemptId != end.AttemptId
                || context.Execution.Eligibility is not { } eligibility
                || end.ExecutionFingerprint != eligibility.Fingerprint)
                throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end observation does not match its bound session.");
            if (end.Lifecycle is { } lifecycle)
            {
                if (lifecycle.Version != "official-q-to-race-v1"
                    || string.IsNullOrWhiteSpace(lifecycle.Source)
                    || lifecycle.QualifyingSession != end.SessionId
                    || lifecycle.RaceSession == end.SessionId
                    || string.IsNullOrWhiteSpace(lifecycle.QualifyingToken)
                    || string.IsNullOrWhiteSpace(lifecycle.RaceToken)
                    || lifecycle.QualifyingToken == lifecycle.RaceToken
                    || string.IsNullOrWhiteSpace(lifecycle.QualifyingDigest)
                    || string.IsNullOrWhiteSpace(lifecycle.RaceDigest)
                    || lifecycle.QualifyingAtUtc == default || lifecycle.RaceAtUtc <= lifecycle.QualifyingAtUtc
                    || lifecycle.ExecutionStartedAtUtc == default
                    || lifecycle.ExecutionStartedAtUtc.UtcDateTime != context.Execution.RequestedAtUtc
                    || lifecycle.QualifyingAtUtc < lifecycle.ExecutionStartedAtUtc
                    || lifecycle.RaceAtUtc < lifecycle.ExecutionStartedAtUtc
                    || lifecycle.ExecutionRunId != context.Execution.RunId
                    || lifecycle.ExecutionFingerprint != eligibility.Fingerprint
                    || !ValidFingerprint(lifecycle.Fingerprint)
                    || lifecycle.Fingerprint != OfficialVerifiedFingerprints.Lifecycle(lifecycle))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid Qualifying→Race lifecycle provenance.");
            }
            var review = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == end.SessionId)
                ?? throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end observation has no review evidence.");
            if (review.Evidence.RunId != context.Execution.RunId
                || (end.ResumeBranchId is null && end.ResumeDerivationDigest is not null)
                || (end.ResumeBranchId is not null && end.ResumeDerivationDigest is null))
                throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end observation has invalid evidence provenance.");

            if (end.ResumeBranchId is { } branchId)
            {
                var branch = context.Finality?.Branches.SingleOrDefault(b => b.BranchId == branchId)
                    ?? throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end observation references a missing resume branch.");
                if (branch.AttemptId != end.AttemptId || branch.SessionId != end.SessionId
                    || branch.Kind != SessionKind.Qualifying
                    || branch.DerivationDigest != end.ResumeDerivationDigest
                    || branch.LeafSha256 != end.EvidenceSha256 || branch.LeafLength != end.EvidenceLength
                    || branch.Evidence.IsDefaultOrEmpty
                    || review.Evidence.Fingerprint != $"{branch.Evidence[0].Sha256.ToUpperInvariant()}:{branch.Evidence[0].Length}")
                    throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end resume branch does not match its terminal evidence.");
            }
            else if (review.Evidence.Fingerprint != $"{end.EvidenceSha256.ToUpperInvariant()}:{end.EvidenceLength}")
            {
                throw Error(OfficialPersistenceError.CorruptFile, "Qualifying-end observation does not match its exact evidence.");
            }

            var qReceipt = state.Receipts.SingleOrDefault(r => r.SessionId == end.SessionId && r.Kind == SessionKind.Qualifying);
            if (qReceipt is not null
                && (qReceipt.Evidence.IsDefaultOrEmpty
                    || qReceipt.Evidence[0].Sha256 != review.Evidence.Archive.Sha256
                    || qReceipt.Evidence[0].Length != review.Evidence.Archive.Length
                    || qReceipt.Evidence[^1].Sha256 != end.EvidenceSha256
                    || qReceipt.Evidence[^1].Length != end.EvidenceLength))
                throw Error(OfficialPersistenceError.CorruptFile, "Qualifying receipt does not match its qualifying-end evidence.");
        }

        foreach (var qReceipt in state.Receipts.Where(r =>
                     r.Kind == SessionKind.Qualifying && r.Result == ResultState.None))
            if (VerifiedContextForSession(snapshot, qReceipt.AttemptId, qReceipt.SessionId).Execution.NativeSessionId is not > 0
                && !state.QualifyingEnds.Any(end => end.AttemptId == qReceipt.AttemptId
                    && end.SessionId == qReceipt.SessionId
                    && end.EvidenceSha256 == qReceipt.Evidence[^1].Sha256
                    && end.EvidenceLength == qReceipt.Evidence[^1].Length))
                throw Error(OfficialPersistenceError.CorruptFile,
                    "A normal qualifying receipt has no matching qualifying-end observation.");

        var auditRequests = new HashSet<Guid>();
        var auditStages = new HashSet<(AttemptId Attempt, StageId Stage)>();
        foreach (var audit in state.CompletedAttempts)
        {
            if (audit.Version != OfficialVerifiedVersions.CompletedAttempt
                || audit.CareerId != snapshot.Career.Id || audit.RequestId == Guid.Empty
                || !auditRequests.Add(audit.RequestId)
                || !auditStages.Add((audit.AttemptId, audit.StageId))
                || !ValidFingerprint(audit.AuditId) || audit.AuditId != OfficialVerifiedFingerprints.CompletedAttempt(audit)
                || !ValidFingerprint(audit.TerminalReceiptFingerprint)
                || audit.Outcome is not (ResultState.Finished or ResultState.Dnf)
                || audit.CompletedAtUtc.Kind != DateTimeKind.Utc
                || audit.OriginalExecution.Eligibility is not { } eligibility
                || !receiptsByFingerprint.TryGetValue(audit.TerminalReceiptFingerprint, out var terminal)
                || terminal.AttemptId != audit.AttemptId || terminal.StageId != audit.StageId
                || terminal.Result != audit.Outcome
                || terminal.RequestId != audit.RequestId)
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid completed-attempt audit.");

            if (audit.OriginalBinding.CareerId != snapshot.Career.Id || audit.OriginalBinding.AttemptId != audit.AttemptId
                || audit.OriginalBinding.EventId != audit.EventId || audit.OriginalBinding.StageId != audit.StageId
                || audit.OriginalBinding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race]
                || audit.OriginalBinding.ContentSha256 != ContentFingerprint(audit.OriginalBinding.Content)
                || audit.OriginalExecution.AttemptId != audit.AttemptId
                || audit.OriginalExecution.SetupSha256 != PayloadFingerprint(audit.OriginalExecution.Setup)
                || audit.OriginalExecution.Eligibility is null
                || (snapshot.ActiveBinding is { } active && active.AttemptId == audit.AttemptId
                    && active.StageId == audit.StageId))
                throw Error(OfficialPersistenceError.CorruptFile, "Completed-attempt audit does not match its archived binding.");

            try
            {
                ValidateSetup(audit.OriginalBinding, audit.OriginalExecution.Setup);
                ValidateEligibility(audit.OriginalBinding, audit.OriginalExecution);
                ValidateExecution(audit.OriginalBinding, audit.OriginalExecution);
                ValidateFinalityCore(snapshot.Career.Id, audit.OriginalFinality,
                    audit.OriginalBinding, audit.OriginalExecution, eligibility, snapshot.Reviews);
            }
            catch (OfficialPersistenceException ex)
            {
                throw Error(OfficialPersistenceError.CorruptFile,
                    "Completed-attempt archived context is invalid.", ex);
            }

            if (!audit.OriginalFinality.HasState
                || terminal.Kind == SessionKind.Qualifying && terminal.Result != ResultState.Dnf
                || terminal.Result != audit.Outcome
                || terminal.FinalityProof is null)
                throw Error(OfficialPersistenceError.CorruptFile, "Completed-attempt audit lacks a terminal receipt or finality.");
        }

        foreach (var closed in state.ClosedAttempts ?? [])
        {
            var binding = closed.OriginalBinding;
            if (closed.Version != OfficialVerifiedVersions.ClosedAttempt || closed.RequestId == Guid.Empty
                || !auditRequests.Add(closed.RequestId)
                || !auditStages.Add((closed.AttemptId, closed.StageId))
                || closed.CareerId != snapshot.Career.Id || binding.CareerId != closed.CareerId
                || binding.AttemptId != closed.AttemptId || binding.EventId != closed.EventId || binding.StageId != closed.StageId
                || binding.Content.Id != closed.EventId || binding.ContentSha256 != ContentFingerprint(binding.Content)
                || binding.BoundAtUtc.Kind != DateTimeKind.Utc || closed.ClosedAtUtc.Kind != DateTimeKind.Utc
                || closed.ClosedAtUtc < binding.BoundAtUtc || string.IsNullOrWhiteSpace(closed.Reason)
                || closed.AuditId != PayloadFingerprint(closed with { AuditId = "" })
                || snapshot.ActiveBinding is { } activeClosed && activeClosed.AttemptId == closed.AttemptId
                    && activeClosed.StageId == closed.StageId
                || !(state.Operations ?? []).Any(o => o.RequestId == closed.RequestId
                    && o.Kind == "CloseAttempt" && o.AttemptId == closed.AttemptId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid closed-unsettled attempt history.");
            if (closed.OriginalExecution is { } execution)
            {
                ValidateExecution(binding, execution);
                if (closed.OriginalFinality.HasState)
                    ValidateFinalityCore(snapshot.Career.Id, closed.OriginalFinality, binding, execution,
                        execution.Eligibility ?? throw Error(OfficialPersistenceError.CorruptFile, "Closed finality lacks frozen eligibility."), snapshot.Reviews);
            }
            else if (closed.OriginalFinality.HasState || state.Receipts.Any(r =>
                r.AttemptId == closed.AttemptId && r.StageId == closed.StageId))
                throw Error(OfficialPersistenceError.CorruptFile, "Closed result history lacks its original execution.");
        }

        foreach (var eventGroup in state.CompletedAttempts.GroupBy(a => a.EventId))
        {
            var latest = eventGroup.OrderBy(audit => audit.CompletedAtUtc).Last();
            if (snapshot.Career.ActiveAttempt is { } activeAttempt && activeAttempt.EventId == latest.EventId)
            {
                if (snapshot.ActiveBinding is null)
                {
                    if (snapshot.Career.Results.ContainsKey(latest.EventId))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "An in-progress series already has an edition result.");
                    if (snapshot.Career.Stages.TryGetValue(latest.StageId, out var inProgressStage)
                        && (inProgressStage.Participation != ParticipationState.Participated
                            || inProgressStage.Result != latest.Outcome))
                        throw Error(OfficialPersistenceError.CorruptFile,
                            "An in-progress series round no longer matches its stage marker.");
                }
                continue;
            }
            if (!snapshot.Career.Results.TryGetValue(latest.EventId, out var result))
                throw Error(OfficialPersistenceError.CorruptFile, "A completed attempt no longer matches its result marker.");
            if (result == ResultState.EditionAbandoned) continue;
            if (!snapshot.Career.Participation.TryGetValue(latest.EventId, out var participation)
                || participation != ParticipationState.Participated)
                throw Error(OfficialPersistenceError.CorruptFile, "A completed attempt no longer matches its participation marker.");
            if (!snapshot.Career.Stages.TryGetValue(latest.StageId, out var stage)
                || stage.Participation != ParticipationState.Participated || stage.Result != latest.Outcome)
                throw Error(OfficialPersistenceError.CorruptFile, "A completed attempt no longer matches its stage marker.");
            var finalStage = IsFinalStage(latest.OriginalBinding.Content, latest.StageId);
            if (result == ResultState.EditionCompleted)
            {
                if (!finalStage || latest.OriginalBinding.Content.Type != EventType.Championship)
                    throw Error(OfficialPersistenceError.CorruptFile,
                        "Only the final series round may complete the edition.");
            }
            else if (result != latest.Outcome)
            {
                throw Error(OfficialPersistenceError.CorruptFile,
                    "A completed attempt no longer matches its finalized result marker.");
            }
        }
    }

    /// <summary>
    /// The admission records one chosen native asset. It can only be checked against an
    /// unambiguous frozen requirement: exactly one required asset per category. Empty or multi-valued
    /// requirements are malformed for admission identity and fail closed instead of matching an
    /// arbitrary member.
    /// </summary>
    private static bool MatchesExactFrozenAsset(ImmutableArray<string> required, string actual) =>
        required.Length == 1 && string.Equals(required[0], actual, StringComparison.Ordinal);

    private static void ValidateFinalityProof((OfficialAttemptBinding Binding, OfficialRunExecution Execution,
        OfficialFinalityState? Finality) context, OfficialVerifiedSettlementReceipt receipt,
        OfficialVerifiedFinalityProof proof)
    {
        if (!Enum.IsDefined(proof.Kind) || string.IsNullOrWhiteSpace(proof.ProofId)
            || !ValidFingerprint(proof.EvidenceSha256) || proof.EvidenceLength <= 0
            || !proof.SafetyFactsReady)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid verified finality proof.");
        var state = context.Finality ?? throw Error(OfficialPersistenceError.CorruptFile,
            "A verified receipt requires an archived finality state.");

        if (proof.Kind == OfficialVerifiedFinalityProofKind.NormalFinality)
        {
            var finality = state.Finalities.SingleOrDefault(f => f.FinalityId == proof.ProofId)
                ?? throw Error(OfficialPersistenceError.CorruptFile, "Normal finality proof is missing.");
            var branch = proof.BranchId is { } branchId
                ? state.Branches.SingleOrDefault(b => b.BranchId == branchId)
                : null;
            if (receipt.Kind != SessionKind.Race || !receipt.RaceFinished
                || proof.FinishStatus != "Finished Normally" || !proof.SafetyFactsReady
                || finality.SessionId != receipt.SessionId || finality.AttemptId != receipt.AttemptId
                || finality.EvidenceSha256 != proof.EvidenceSha256 || finality.EvidenceLength != proof.EvidenceLength
                || finality.FinishStatus != proof.FinishStatus || finality.SafetyFactsReady != proof.SafetyFactsReady
                || finality.BranchId != proof.BranchId || finality.DerivationDigest != proof.DerivationDigest
                || finality.FromResumeBranch != (proof.BranchId is not null))
                throw Error(OfficialPersistenceError.CorruptFile, "Normal finality proof does not match its stored finality.");
            if (proof.BranchId is null)
            {
                if (proof.DerivationDigest is not null
                    || proof.EvidenceSha256 != receipt.Evidence[0].Sha256
                    || proof.EvidenceLength != receipt.Evidence[0].Length)
                    throw Error(OfficialPersistenceError.CorruptFile, "Non-resume finality proof evidence differs from the receipt evidence.");
            }
            else
            {
                if (proof.DerivationDigest is null || branch is null
                    || branch.SessionId != receipt.SessionId || branch.AttemptId != receipt.AttemptId
                    || branch.LeafSha256 != proof.EvidenceSha256 || branch.LeafLength != proof.EvidenceLength
                    || branch.DerivationDigest != proof.DerivationDigest
                    || branch.Evidence.Length != receipt.Evidence.Length
                    || !branch.Evidence.Select((r, i) => new ResumeEvidenceReference(
                            r.Sha256, r.Length, r.Sequence, i == branch.Evidence.Length - 1))
                        .SequenceEqual(receipt.Evidence.Select((r, i) => new ResumeEvidenceReference(
                            r.Sha256, r.Length, i, i == receipt.Evidence.Length - 1)))
                    || proof.EvidenceSha256 != receipt.Evidence[^1].Sha256
                    || proof.EvidenceLength != receipt.Evidence[^1].Length)
                    throw Error(OfficialPersistenceError.CorruptFile, "Resume finality proof does not match its persisted branch evidence.");
            }
        }
        else
        {
            if ((proof.BranchId is null) != (proof.DerivationDigest is null))
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf proof has incomplete resume provenance.");
            var branch = proof.BranchId is { } branchId
                ? state.Branches.SingleOrDefault(b => b.BranchId == branchId)
                : null;
            var targetEvidence = proof.BranchId is null ? receipt.Evidence[0] : receipt.Evidence[^1];
            if (proof.EvidenceSha256 != targetEvidence.Sha256 || proof.EvidenceLength != targetEvidence.Length)
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf proof evidence differs from the receipt evidence.");
            if (proof.BranchId is not null
                && (branch is null || branch.SessionId != receipt.SessionId
                    || branch.AttemptId != receipt.AttemptId || branch.Kind != receipt.Kind
                    || branch.LeafSha256 != proof.EvidenceSha256 || branch.LeafLength != proof.EvidenceLength
                    || branch.DerivationDigest != proof.DerivationDigest
                    || branch.Evidence.Length != receipt.Evidence.Length
                    || !branch.Evidence.Select((r, i) => new ResumeEvidenceReference(
                            r.Sha256, r.Length, r.Sequence, i == branch.Evidence.Length - 1))
                        .SequenceEqual(receipt.Evidence.Select((r, i) => new ResumeEvidenceReference(
                            r.Sha256, r.Length, i, i == receipt.Evidence.Length - 1)))))
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf resume proof does not match its persisted branch evidence.");
            var decision = state.SaveDecisions.SingleOrDefault(d => d.DecisionId == proof.ProofId)
                ?? throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf proof is missing.");
            if (decision.Decision != OfficialSaveDecisionKind.FinalDnf
                || decision.EvidenceLinkVersion != OfficialFinalityVersions.FinalDnfEvidenceLinkVersion
                || decision.ReviewId != receipt.ReviewId
                || decision.ReviewSubjectFingerprint != receipt.ReviewSubjectFingerprint
                || decision.EvidenceSha256 != targetEvidence.Sha256
                || decision.EvidenceLength != targetEvidence.Length
                || decision.ResumeBranchId != proof.BranchId
                || decision.ResumeDerivationDigest != proof.DerivationDigest
                || decision.ReviewVersion is null || decision.ReviewVersion > receipt.ReviewVersion
                || decision.SessionId != receipt.SessionId || decision.AttemptId != receipt.AttemptId
                || proof.FinishStatus != "DNF")
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf proof does not match its stored decision.");
        }
    }

    private static (OfficialAttemptBinding Binding, OfficialRunExecution Execution,
        OfficialFinalityState? Finality) VerifiedContext(OfficialCareerSnapshot snapshot, AttemptId attemptId,
        StageId stageId)
    {
        if (snapshot.ActiveBinding is { } active && active.AttemptId == attemptId && active.StageId == stageId)
        {
            if (snapshot.ActiveExecution is not { } activeExecution)
                throw Error(OfficialPersistenceError.CorruptFile, "An active verified attempt has no execution.");
            return (active, activeExecution, snapshot.Finality);
        }
        var audit = snapshot.Verified?.CompletedAttempts.LastOrDefault(a =>
            a.AttemptId == attemptId && a.StageId == stageId);
        if (audit is not null) return (audit.OriginalBinding, audit.OriginalExecution, audit.OriginalFinality);
        var closed = snapshot.Verified?.ClosedAttempts?.LastOrDefault(a =>
            a.AttemptId == attemptId && a.StageId == stageId && a.OriginalExecution is not null);
        if (closed is { OriginalExecution: { } closedExecution })
            return (closed.OriginalBinding, closedExecution, closed.OriginalFinality);
        throw Error(OfficialPersistenceError.CorruptFile, "A verified receipt has no archived attempt context.");
    }

    /// <summary>Session-scoped resolution for records that identify a bound SessionId but no stage.</summary>
    private static (OfficialAttemptBinding Binding, OfficialRunExecution Execution,
        OfficialFinalityState? Finality) VerifiedContextForSession(OfficialCareerSnapshot snapshot,
        AttemptId attemptId, SessionId sessionId)
    {
        if (snapshot.ActiveBinding is { } active && active.AttemptId == attemptId
            && active.Sessions.Any(session => session.SessionId == sessionId))
        {
            if (snapshot.ActiveExecution is not { } activeExecution)
                throw Error(OfficialPersistenceError.CorruptFile, "An active verified attempt has no execution.");
            return (active, activeExecution, snapshot.Finality);
        }
        var audit = snapshot.Verified?.CompletedAttempts.LastOrDefault(a => a.AttemptId == attemptId
            && a.OriginalBinding.Sessions.Any(session => session.SessionId == sessionId));
        if (audit is not null) return (audit.OriginalBinding, audit.OriginalExecution, audit.OriginalFinality);
        var closed = snapshot.Verified?.ClosedAttempts?.LastOrDefault(a => a.AttemptId == attemptId
            && a.OriginalExecution is not null
            && a.OriginalBinding.Sessions.Any(session => session.SessionId == sessionId));
        if (closed is { OriginalExecution: { } closedExecution })
            return (closed.OriginalBinding, closedExecution, closed.OriginalFinality);
        throw Error(OfficialPersistenceError.CorruptFile, "A verified receipt has no archived attempt context.");
    }

}
