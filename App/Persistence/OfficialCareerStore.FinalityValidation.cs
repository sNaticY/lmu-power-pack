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
    private static void ValidateFinality(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.Finality is not { } state) return;
        if (state.Refreshes.IsDefault || state.SaveDecisions.IsDefault || state.Observations.IsDefault
            || state.Branches.IsDefault || state.Finalities.IsDefault)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid S3 finality state arrays.");
        if (!state.HasState) return;
        if (snapshot.ActiveBinding is not { } binding || snapshot.ActiveExecution is not { } execution
            || execution.Eligibility is not { } eligibility)
            throw Error(OfficialPersistenceError.CorruptFile, "S3 finality state requires an eligible active execution.");
        ValidateFinalityCore(snapshot.Career.Id, state, binding, execution, eligibility, snapshot.Reviews);
    }

    /// <summary>
    /// Validates the complete S3 state against the exact archived binding/execution. Live state and a
    /// terminal completed-attempt audit use the same invariants; an archived finality is never
    /// accepted merely because no active binding remains.
    /// </summary>
    private static void ValidateFinalityCore(CareerId careerId, OfficialFinalityState state,
        OfficialAttemptBinding binding, OfficialRunExecution execution, OfficialExecutionEligibility eligibility,
        ImmutableArray<OfficialReviewCase> reviews)
    {
        if (state.Refreshes.IsDefault || state.SaveDecisions.IsDefault || state.Observations.IsDefault
            || state.Branches.IsDefault || state.Finalities.IsDefault)
            throw Error(OfficialPersistenceError.CorruptFile, "Invalid S3 finality state arrays.");
        if (!state.HasState) return;

        var receipts = new HashSet<Guid>();
        void RequireReceipt(Guid requestId)
        {
            if (requestId == Guid.Empty || !receipts.Add(requestId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid or duplicate S3 request id.");
        }

        var refreshes = new Dictionary<string, OfficialSaveRefreshRecord>(StringComparer.Ordinal);
        foreach (var refresh in state.Refreshes)
        {
            RequireReceipt(refresh.RequestId);
            if (refresh.CareerId != careerId || refresh.AttemptId != binding.AttemptId
                || !string.Equals(refresh.SaveRoot, eligibility.SaveRoot, StringComparison.OrdinalIgnoreCase)
                || !ValidFingerprint(refresh.RefreshId) || !ValidFingerprint(refresh.RequestFingerprint)
                || !ValidFingerprint(refresh.SetDigest) || !ValidFingerprint(refresh.BaselineFingerprint)
                || refresh.ScannedAtUtc.Offset != TimeSpan.Zero || refresh.CompletedAtUtc.Offset != TimeSpan.Zero
                || refresh.CompletedAtUtc < refresh.ScannedAtUtc || refresh.CreatedAtUtc.Kind != DateTimeKind.Utc
                || refresh.ScanStatus is not ("Complete" or "CompleteEmpty" or "Incomplete" or "Corrupt")
                || refresh.BaselineComplete != eligibility.Baseline.IsComplete
                || !string.Equals(refresh.BaselineFingerprint, eligibility.Baseline.SetDigest, StringComparison.Ordinal)
                || !string.Equals(refresh.MappingProfileVersion, eligibility.MappingProfileVersion, StringComparison.Ordinal)
                || !string.Equals(refresh.FrozenConfigDigest, eligibility.FrozenConfigDigest, StringComparison.Ordinal)
                || refresh.Matches.IsDefaultOrEmpty || refresh.IssueCodes.IsDefault
                || refresh.Matches.Select(m => m.SessionId).Distinct().Count() != refresh.Matches.Length
                || !refresh.Matches.Select(m => m.Kind).Order().SequenceEqual(binding.Sessions.Select(s => s.Kind).Order())
                || refresh.RefreshId != OfficialFinalityFingerprints.Refresh(refresh)
                || refresh.RequestFingerprint != OfficialFinalityFingerprints.RefreshRequest(refresh.CareerId, refresh.AttemptId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid save refresh record.");
            foreach (var match in refresh.Matches)
            {
                var session = binding.Sessions.Single(s => s.Kind == match.Kind);
                if (match.SessionId != session.SessionId || match.IssueCodes.IsDefault
                    || match.Outcome is not ("UniqueMatch" or "NoMatch" or "Ambiguous" or "Incomplete" or "Corrupt")
                    || match.CanSaveProgress != (match.Outcome == "UniqueMatch")
                    || match.CanConfirmFinalDnf != (match.Outcome == "NoMatch")
                    || (match.CanSaveProgress && !refresh.BaselineComplete)
                    || (match.CanConfirmFinalDnf && (!refresh.BaselineComplete
                        || refresh.ScanStatus is not ("Complete" or "CompleteEmpty"))))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid save match record.");
                if (match.CanSaveProgress)
                {
                    if (string.IsNullOrWhiteSpace(match.MatchedName) || !ValidFingerprint(match.MatchedSha256)
                        || match.MatchedLength is not > 0 || match.MatchedWriteTimeUtc?.Offset != TimeSpan.Zero
                        || (match.SessionElapsedTime is not > 0 && !(match.SessionElapsedTime == 0
                            && match.Kind == SessionKind.Race && execution.NativeSessionId is > 0))
                        || !double.IsFinite(match.SessionElapsedTime!.Value)
                        || !ValidFingerprint(match.MatchFingerprint))
                        throw Error(OfficialPersistenceError.CorruptFile, "Invalid matched save reference.");
                }
                else if (match.MatchedName is not null || match.MatchedSha256 is not null
                         || match.MatchedLength is not null || match.MatchedWriteTimeUtc is not null
                         || match.SessionElapsedTime is not null || match.MatchFingerprint is not null)
                    throw Error(OfficialPersistenceError.CorruptFile, "A non-unique save match retains a selected save.");
            }
            if (!refreshes.TryAdd(refresh.RefreshId, refresh))
                throw Error(OfficialPersistenceError.CorruptFile, "Duplicate save refresh identity.");
        }

        var decisions = new Dictionary<string, OfficialSaveDecisionRecord>(StringComparer.Ordinal);
        var decidedKinds = new Dictionary<SessionId, List<OfficialSaveDecisionKind>>();
        foreach (var decision in state.SaveDecisions)
        {
            RequireReceipt(decision.RequestId);
            if (decision.CareerId != careerId || decision.AttemptId != binding.AttemptId
                || !AddSaveDecisionSequence(decidedKinds, decision.SessionId, decision.Decision)
                || !refreshes.TryGetValue(decision.RefreshId, out var refresh)
                || !refresh.Matches.Any(m => m.SessionId == decision.SessionId && m.Kind == decision.Kind)
                || !Enum.IsDefined(decision.Decision)
                || !ValidFingerprint(decision.DecisionId) || !ValidFingerprint(decision.RequestFingerprint)
                || string.IsNullOrWhiteSpace(decision.Reason)
                || decision.DecidedAtUtc.Kind != DateTimeKind.Utc
                || decision.DecisionId != OfficialFinalityFingerprints.SaveDecision(decision)
                || decision.RequestFingerprint != OfficialFinalityFingerprints.SaveDecisionRequest(
                    decision.CareerId, decision.AttemptId, decision.SessionId, decision.Decision, decision.RefreshId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid save decision receipt.");

            ValidateFinalDnfEvidenceLink(decision, binding, execution, reviews, state);
            var match = refresh.Matches.Single(m => m.SessionId == decision.SessionId);
            if (decision.Decision == OfficialSaveDecisionKind.SaveProgress)
            {
                if (!match.CanSaveProgress
                    || !string.Equals(decision.MatchFingerprint, match.MatchFingerprint, StringComparison.Ordinal)
                    || !ValidFingerprint(decision.MatchFingerprint)
                    || string.IsNullOrWhiteSpace(decision.SaveName) || !ValidFingerprint(decision.SaveSha256)
                    || decision.SaveLength is not > 0 || decision.SaveWriteTimeUtc?.Offset != TimeSpan.Zero
                    || (decision.SessionElapsedTime is not > 0 && !(decision.SessionElapsedTime == 0
                        && decision.Kind == SessionKind.Race && execution.NativeSessionId is > 0))
                    || !Path.IsPathFullyQualified(decision.SavePath ?? string.Empty))
                    throw Error(OfficialPersistenceError.CorruptFile, "SaveProgress does not match its refresh.");
            }
            else if (!match.CanConfirmFinalDnf || decision.SaveName is not null || decision.SavePath is not null
                     || decision.SaveSha256 is not null || decision.SaveLength is not null
                     || decision.SaveWriteTimeUtc is not null || decision.SessionElapsedTime is not null)
                throw Error(OfficialPersistenceError.CorruptFile, "FinalDnf does not match its complete no-save refresh.");
            if (!decisions.TryAdd(decision.DecisionId, decision))
                throw Error(OfficialPersistenceError.CorruptFile, "Duplicate save decision identity.");
        }

        var observations = new Dictionary<string, OfficialResumeObservationRecord>(StringComparer.Ordinal);
        foreach (var observation in state.Observations)
        {
            RequireReceipt(observation.RequestId);
            var session = binding.Sessions.SingleOrDefault(s => s.SessionId == observation.SessionId);
            if (observation.CareerId != careerId || observation.AttemptId != binding.AttemptId
                || session is null || observation.Kind != session.Kind
                || !Path.IsPathFullyQualified(observation.ResultsRoot)
                || observation.StartedAtUtc.Offset != TimeSpan.Zero || observation.BaselineCapturedAtUtc.Offset != TimeSpan.Zero
                || observation.BaselineCapturedAtUtc < observation.StartedAtUtc
                || observation.CreatedAtUtc.Kind != DateTimeKind.Utc
                || !ValidFingerprint(observation.ObservationId) || !ValidFingerprint(observation.RequestFingerprint)
                || !ValidFingerprint(observation.BaselineDigest) || observation.Baseline.IsDefault
                || observation.IssueCodes.IsDefault
                || observation.Baseline.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                    != observation.Baseline.Length
                || observation.BaselineDigest != OfficialFinalityFingerprints.ResultBaselineDigest(observation.Baseline)
                || observation.ObservationId != OfficialFinalityFingerprints.Observation(observation)
                || observation.RequestFingerprint != OfficialFinalityFingerprints.ObservationRequest(
                    observation.CareerId, observation.AttemptId, observation.SessionId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid resume observation.");
            foreach (var entry in observation.Baseline)
                if (string.IsNullOrWhiteSpace(entry.Name) || !Path.IsPathFullyQualified(entry.AbsolutePath)
                    || !ValidFingerprint(entry.Sha256) || entry.Length <= 0
                    || entry.LastWriteTimeUtc.Offset != TimeSpan.Zero)
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid resume results baseline entry.");
            if (!observations.TryAdd(observation.ObservationId, observation))
                throw Error(OfficialPersistenceError.CorruptFile, "Duplicate resume observation identity.");
            if (observation.SaveDecisionId is { } decisionId && (!decisions.TryGetValue(decisionId, out var saveDecision)
                || saveDecision.SessionId != observation.SessionId || saveDecision.Decision != OfficialSaveDecisionKind.SaveProgress
                || saveDecision.DecidedAtUtc > observation.CreatedAtUtc))
                throw Error(OfficialPersistenceError.CorruptFile, "Resume observation does not match its save checkpoint.");
        }

        if (execution.ResumeLoad is { } load && (!observations.TryGetValue(load.ObservationId, out var loadObservation)
            || loadObservation.SessionId != load.SessionId
            || loadObservation.StartedAtUtc.UtcDateTime > load.LoadWindow.StartedAtUtc
            || !decisions.Values.Any(d => d.SessionId == load.SessionId
                && d.Decision == OfficialSaveDecisionKind.SaveProgress && d.SaveSha256 == load.SaveSha256)))
            throw Error(OfficialPersistenceError.CorruptFile, "Confirmed native reload has no matching observation/save checkpoint.");
        var branches = new Dictionary<string, OfficialResumeBranchRecord>(StringComparer.Ordinal);
        var observedBranches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in state.Branches)
        {
            RequireReceipt(branch.RequestId);
            if (branch.CareerId != careerId || branch.AttemptId != binding.AttemptId
                || !observations.TryGetValue(branch.ObservationId, out var observation)
                || observation.SessionId != branch.SessionId || observation.Kind != branch.Kind
                || !observedBranches.Add(branch.ObservationId)
                || !ValidFingerprint(branch.BranchId) || !ValidFingerprint(branch.RequestFingerprint)
                || !ValidFingerprint(branch.DerivationDigest) || !ValidFingerprint(branch.LeafSha256)
                || branch.LeafLength <= 0 || branch.Evidence.IsDefaultOrEmpty
                || branch.Checkpoints.IsDefault || branch.SaveDecisionIds.IsDefault
                || branch.IssueCodes.IsDefault || branch.CapturedAtUtc.Kind != DateTimeKind.Utc
                || branch.TerminalLaps < 0 || branch.TerminalCompletedLaps is < 0
                || (branch.SafetyFactsReady && !branch.IssueCodes.IsEmpty)
                || branch.BranchId != OfficialFinalityFingerprints.Branch(branch)
                || branch.RequestFingerprint != OfficialFinalityFingerprints.BranchRequest(
                    branch.CareerId, branch.AttemptId, branch.SessionId, branch.ObservationId))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid resume branch receipt.");

            for (var index = 0; index < branch.Evidence.Length; index++)
            {
                var reference = branch.Evidence[index];
                if (reference.Sequence != index || !ValidFingerprint(reference.Sha256)
                    || reference.Length <= 0
                    || reference.IsTerminal != (index == branch.Evidence.Length - 1)
                    || (index > 0 && branch.Evidence.Take(index).Any(e => e.Sha256 == reference.Sha256)))
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid resume evidence order.");
            }
            var terminal = branch.Evidence[^1];
            if (terminal.Sha256 != branch.LeafSha256 || terminal.Length != branch.LeafLength)
                throw Error(OfficialPersistenceError.CorruptFile, "Resume branch leaf does not match its terminal evidence.");
            if (branch.Checkpoints.Length != branch.Evidence.Length - 1)
                throw Error(OfficialPersistenceError.CorruptFile, "Resume branch checkpoint count does not match its chain.");
            for (var index = 0; index < branch.Checkpoints.Length; index++)
            {
                var checkpoint = branch.Checkpoints[index];
                var save = decisions.Values.SingleOrDefault(d =>
                    d.SessionId == branch.SessionId && d.Decision == OfficialSaveDecisionKind.SaveProgress
                    && string.Equals(d.SaveSha256, checkpoint.SaveHash, StringComparison.OrdinalIgnoreCase));
                if (save is null || checkpoint.ParentEvidenceSha256 != branch.Evidence[index].Sha256
                    || checkpoint.ChildEvidenceSha256 != branch.Evidence[index + 1].Sha256
                    || !double.IsFinite(checkpoint.SessionElapsedTime) || checkpoint.SessionElapsedTime < 0
                    || save.SessionElapsedTime != checkpoint.SessionElapsedTime)
                    throw Error(OfficialPersistenceError.CorruptFile, "Invalid resume checkpoint chain.");
            }
            if (branch.SaveDecisionIds.Distinct().Count() != branch.SaveDecisionIds.Length
                || branch.SaveDecisionIds.Any(id => !decisions.TryGetValue(id, out var decision)
                    || decision.SessionId != branch.SessionId
                    || decision.Decision != OfficialSaveDecisionKind.SaveProgress)
                || branch.Checkpoints.Any(c => !branch.SaveDecisionIds.Any(id =>
                    string.Equals(decisions[id].SaveSha256, c.SaveHash, StringComparison.OrdinalIgnoreCase))))
                throw Error(OfficialPersistenceError.CorruptFile, "Resume branch save decisions are invalid.");
            if (!branches.TryAdd(branch.BranchId, branch))
                throw Error(OfficialPersistenceError.CorruptFile, "Duplicate resume branch identity.");
        }

        var finalizedSessions = new HashSet<SessionId>();
        foreach (var finality in state.Finalities)
        {
            RequireReceipt(finality.RequestId);
            var session = binding.Sessions.SingleOrDefault(s => s.SessionId == finality.SessionId);
            if (finality.CareerId != careerId || finality.AttemptId != binding.AttemptId
                || finality.EventId != binding.EventId || session is null || finality.Kind != session.Kind
                || finality.Kind != SessionKind.Race || !finalizedSessions.Add(finality.SessionId)
                || finality.FinishStatus != "Finished Normally"
                || !ValidFingerprint(finality.FinalityId) || !ValidFingerprint(finality.RequestFingerprint)
                || !ValidFingerprint(finality.EvidenceSha256) || finality.EvidenceLength <= 0
                || string.IsNullOrWhiteSpace(finality.RulesVersion)
                || finality.AssessedAtUtc.Kind != DateTimeKind.Utc
                || finality.FinalityId != OfficialFinalityFingerprints.Finality(finality)
                || finality.RequestFingerprint != OfficialFinalityFingerprints.FinalityRequest(
                    finality.CareerId, finality.AttemptId, finality.SessionId)
                || state.SaveDecisions.Any(d => d.Decision == OfficialSaveDecisionKind.FinalDnf))
                throw Error(OfficialPersistenceError.CorruptFile, "Invalid normal finality receipt.");

            var sessionBranches = state.Branches.Where(b => b.SessionId == finality.SessionId).ToArray();
            if (finality.FromResumeBranch)
            {
                if (finality.BranchId is null || finality.DerivationDigest is null
                    || !branches.TryGetValue(finality.BranchId, out var branch)
                    || branch.SessionId != finality.SessionId || branch.LeafSha256 != finality.EvidenceSha256
                    || branch.LeafLength != finality.EvidenceLength
                    || branch.DerivationDigest != finality.DerivationDigest
                    || sessionBranches.Length == 0 || sessionBranches[^1].BranchId != finality.BranchId)
                    throw Error(OfficialPersistenceError.CorruptFile, "Normal finality does not match its resume branch.");
            }
            else if (finality.BranchId is not null || finality.DerivationDigest is not null
                     || sessionBranches.Length != 0)
                throw Error(OfficialPersistenceError.CorruptFile, "Normal finality ignored an existing resume branch.");
        }
    }

}
