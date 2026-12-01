using System.Collections.Immutable;
using System.Security.Cryptography;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.RealFacts;
using LMUPowerPack.Settlement.ResumeEvidence;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Settlement.Finality;

public enum OfficialFinalityStatus { Applied, Replayed, Blocked }

public sealed record OfficialSaveSessionView(
    SessionId SessionId,
    SessionKind Kind,
    string Outcome,
    string Reason,
    bool CanSaveProgress,
    bool CanConfirmFinalDnf,
    string? MatchedName,
    string? MatchedSha256,
    double? SessionElapsedTime);

public sealed record OfficialSaveRefreshResult(
    OfficialFinalityStatus Status,
    string Reason,
    string? RefreshId,
    long Revision,
    ImmutableArray<OfficialSaveSessionView> Sessions);

public sealed record OfficialSaveDecisionResult(
    OfficialFinalityStatus Status,
    string Reason,
    string? DecisionId,
    OfficialSaveDecisionKind? Decision,
    string? RefreshId,
    long Revision);

public sealed record OfficialResumeObservationResult(
    OfficialFinalityStatus Status,
    string Reason,
    string? ObservationId,
    string? ResultsRoot,
    DateTimeOffset? StartedAtUtc,
    long Revision);

public sealed record OfficialResumeCaptureResult(
    OfficialFinalityStatus Status,
    string Reason,
    string? BranchId,
    string? DerivationDigest,
    string? LeafSha256,
    bool SafetyFactsReady,
    int EvidenceCount,
    long Revision);

public sealed record OfficialNormalFinalityResult(
    OfficialFinalityStatus Status,
    string Reason,
    string? FinalityId,
    string? EvidenceSha256,
    string? FinishStatus,
    bool FromResumeBranch,
    bool SafetyFactsReady,
    long Revision);

internal sealed record OfficialResultFileRecord(
    string Name,
    string AbsolutePath,
    string Sha256,
    long Length,
    DateTimeOffset LastWriteTimeUtc);

internal sealed record OfficialResultScan(
    bool Complete,
    string RootPath,
    ImmutableArray<OfficialResultFileRecord> Files,
    ImmutableArray<string> Issues);

/// <summary>
/// S3 backend for official finality and control capture. It persists decisions and evidence
/// references only; it never writes a safety ledger, reward, receipt, activity marker or DI
/// registration. Every mutating call takes an explicit RequestId and is idempotent for the same
/// semantics; a different semantic reuse of the same id is refused.
/// </summary>
public class OfficialFinalityService(
    OfficialCareerStore careers,
    LmuEvidenceStore evidence,
    Func<DateTime>? utcNow = null)
{
    private const long MaxResultBytes = 64L * 1024 * 1024;
    internal LmuEvidenceStore EvidenceStore => evidence;

    public Task<OfficialSaveRefreshResult> RefreshSavesAsync(CareerId careerId, AttemptId attemptId,
        Guid requestId, long expectedRevision, CancellationToken ct = default) =>
        RefreshCoreAsync(careerId, attemptId, requestId, expectedRevision, ct);

    public Task<OfficialSaveDecisionResult> DecideSaveAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, Guid requestId, long expectedRevision, string refreshId,
        OfficialSaveDecisionKind decision, string reason, CancellationToken ct = default) =>
        DecideCoreAsync(careerId, attemptId, sessionId, requestId, expectedRevision, refreshId, decision, reason, ct);

    public Task<OfficialResumeObservationResult> BeginResumeObservationAsync(CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, long expectedRevision,
        CancellationToken ct = default) =>
        BeginObservationCoreAsync(careerId, attemptId, sessionId, requestId, expectedRevision, ct);

    public Task<OfficialResumeCaptureResult> CaptureResumeEvidenceAsync(CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, string observationId, long expectedRevision,
        CancellationToken ct = default) =>
        CaptureCoreAsync(careerId, attemptId, sessionId, requestId, observationId, expectedRevision, ct);

    public Task<OfficialNormalFinalityResult> AssessNormalFinalityAsync(CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, long expectedRevision,
        CancellationToken ct = default) =>
        AssessCoreAsync(careerId, attemptId, sessionId, requestId, expectedRevision, ct);

    /// <summary>Test seam; production scans the explicit frozen root only.</summary>
    internal virtual LmuSaveScanResult ScanSaves(string root) => LmuSaveScanner.Scan(root);

    /// <summary>Test seam for directory-set races; production enumerates the explicit results root.</summary>
    internal virtual OfficialResultScan ScanResults(string root) => ScanResultFiles(root);

    private async Task<OfficialSaveRefreshResult> RefreshCoreAsync(CareerId careerId, AttemptId attemptId,
        Guid requestId, long expectedRevision, CancellationToken ct)
    {
        if (requestId == Guid.Empty) return BlockedRefresh("A non-empty RequestId is required.", 0);
        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindRefresh(current, requestId) is { } replay)
            return string.Equals(replay.RequestFingerprint, OfficialFinalityFingerprints.RefreshRequest(careerId, attemptId), StringComparison.Ordinal)
                ? ReplayedRefresh(replay, current.Revision)
                : BlockedRefresh("The RequestId was already used with different save-refresh semantics.", current.Revision);
        if (current.Finality?.HasAnyReceipt(requestId) == true)
            return BlockedRefresh("The RequestId was already used by a different finality operation.", current.Revision);
        if (current.Revision != expectedRevision)
            return BlockedRefresh("The formal career changed; reload before refreshing saves.", current.Revision);
        if (!TryRequireEligibility(current, attemptId, out var binding, out var execution, out var blockReason))
            return BlockedRefresh(blockReason, current.Revision);

        var scan = ScanSaves(execution.Eligibility!.SaveRoot);
        var matches = BuildMatches(binding, execution, scan, current.Finality);
        var now = UtcNow();
        var record = NewRefresh(requestId, current.Career.Id, attemptId, execution.Eligibility, scan, matches, now);

        return await careers.MutateAsync(careerId, expectedRevision, (snapshot, _all) =>
        {
            if (FindRefresh(snapshot, requestId) is { } existing)
                return string.Equals(existing.RequestFingerprint, OfficialFinalityFingerprints.RefreshRequest(careerId, attemptId), StringComparison.Ordinal)
                    ? (snapshot, ReplayedRefresh(existing, snapshot.Revision))
                    : (snapshot, BlockedRefresh("The RequestId was already used with different save-refresh semantics.", snapshot.Revision));
            if (snapshot.Finality?.HasAnyReceipt(requestId) == true)
                return (snapshot, BlockedRefresh("The RequestId was already used by a different finality operation.", snapshot.Revision));
            if (!TryRequireEligibility(snapshot, attemptId, out var currentBinding, out var currentExecution, out var currentReason))
                return (snapshot, BlockedRefresh(currentReason, snapshot.Revision));
            if (!string.Equals(currentExecution.Eligibility!.Fingerprint, execution.Eligibility!.Fingerprint, StringComparison.Ordinal))
                return (snapshot, BlockedRefresh("The execution eligibility changed; reload before refreshing saves.", snapshot.Revision));
            var state = snapshot.Finality ?? OfficialFinalityState.Empty;
            var next = snapshot with
            {
                Finality = state with { Refreshes = state.Refreshes.Add(record) },
                Revision = checked(snapshot.Revision + 1)
            };
            return (next, AppliedRefresh(record, next.Revision));
        }, ct).ConfigureAwait(false);
    }

    private async Task<OfficialSaveDecisionResult> DecideCoreAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, Guid requestId, long expectedRevision, string refreshId,
        OfficialSaveDecisionKind decision, string reason, CancellationToken ct)
    {
        if (requestId == Guid.Empty || !Enum.IsDefined(decision) || string.IsNullOrWhiteSpace(reason)
            || string.IsNullOrWhiteSpace(refreshId))
            return BlockedDecision("An explicit RequestId, decision, refresh id and reason are required.", 0);
        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindDecision(current, requestId) is { } replay)
        {
            var expected = OfficialFinalityFingerprints.SaveDecisionRequest(careerId, attemptId, sessionId, decision, refreshId);
            return string.Equals(replay.RequestFingerprint, expected, StringComparison.Ordinal)
                ? ReplayedDecision(replay, current.Revision)
                : BlockedDecision("The RequestId was already used for a different save decision.", current.Revision);
        }
        if (current.Finality?.HasAnyReceipt(requestId) == true)
            return BlockedDecision("The RequestId was already used by a different finality operation.", current.Revision);
        if (current.Revision != expectedRevision)
            return BlockedDecision("The formal career changed; reload before deciding.", current.Revision);
        if (!TryRequireEligibility(current, attemptId, out var binding, out var execution, out var blockReason))
            return BlockedDecision(blockReason, current.Revision);
        if (binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId) is not { } session)
            return BlockedDecision("The SessionId does not belong to the active binding.", current.Revision);
        if (!DecisionSequenceAllows(current.Finality, sessionId, decision, out var sequenceReason))
            return BlockedDecision(sequenceReason, current.Revision);
        if (current.Finality?.Refreshes.Where(r => r.Matches.Any(m => m.SessionId == sessionId)).LastOrDefault() is not { } refresh
            || refresh.RefreshId != refreshId)
            return BlockedDecision("The refresh is missing or not the latest for this session.", current.Revision);
        if (current.Finality?.Finalities.Any(f => f.SessionId == sessionId) == true)
            return BlockedDecision("A normal finality decision already exists for this session.", current.Revision);

        var match = refresh.Matches.Single(m => m.SessionId == sessionId);
        if (decision == OfficialSaveDecisionKind.SaveProgress && !match.CanSaveProgress)
            return BlockedDecision("SaveProgress requires one unique structured mid-session save.", current.Revision);
        if (decision == OfficialSaveDecisionKind.SaveProgress
            && current.Finality?.SaveDecisions.Any(d => d.SessionId == sessionId && d.SaveSha256 == match.MatchedSha256) == true)
            return BlockedDecision("This save checkpoint is already retained; refresh before choosing a newer save.", current.Revision);
        if (decision == OfficialSaveDecisionKind.FinalDnf && !match.CanConfirmFinalDnf)
            return BlockedDecision("FinalDnf requires a complete, successful save enumeration with no candidate.", current.Revision);

        var freshScan = ScanSaves(execution.Eligibility!.SaveRoot);
        if (freshScan.Status is not (LmuSaveScanStatus.Complete or LmuSaveScanStatus.CompleteEmpty))
            return BlockedDecision("The save enumeration is incomplete or corrupt; no decision is allowed.", current.Revision);
        if (!string.Equals(freshScan.SetDigest, refresh.SetDigest, StringComparison.Ordinal))
            return BlockedDecision("The save set changed since the refresh; refresh again before deciding.", current.Revision);
        var freshMatch = BuildMatches(binding, execution, freshScan, current.Finality).Single(m => m.SessionId == sessionId);
        if (decision == OfficialSaveDecisionKind.SaveProgress)
        {
            if (!freshMatch.CanSaveProgress
                || !string.Equals(freshMatch.MatchFingerprint, match.MatchFingerprint, StringComparison.Ordinal))
                return BlockedDecision("The selected save no longer matches the refreshed content.", current.Revision);
            if (!VerifySaveContent(freshScan, freshMatch))
                return BlockedDecision("The selected save changed after the scan; refresh again.", current.Revision);
        }
        else if (!freshMatch.CanConfirmFinalDnf)
            return BlockedDecision("A save candidate appeared after the refresh; FinalDnf is no longer allowed.", current.Revision);

        var now = UtcNow();
        var matchedEntry = freshMatch.MatchedName is null ? null
            : freshScan.Entries.FirstOrDefault(e => string.Equals(e.Name, freshMatch.MatchedName, StringComparison.OrdinalIgnoreCase)
                && e.Sha256 == freshMatch.MatchedSha256 && e.Length == freshMatch.MatchedLength);
        OfficialReviewCase? evidenceReview = null;
        LmuArchivedEvidence? evidenceArchive = null;
        string? evidenceBranchId = null;
        string? evidenceDerivation = null;
        if (decision == OfficialSaveDecisionKind.FinalDnf)
        {
            var link = await TryRequireFinalDnfEvidenceAsync(current, binding, execution, session, ct)
                .ConfigureAwait(false);
            if (!link.Success)
                return BlockedDecision(link.Reason, current.Revision);
            evidenceReview = link.Review;
            evidenceArchive = link.Archive;
            evidenceBranchId = link.BranchId;
            evidenceDerivation = link.Derivation;
        }
        var record = NewDecision(requestId, current.Career.Id, attemptId, session.SessionId, session.Kind,
            decision, refresh.RefreshId, matchedEntry, freshMatch, reason.Trim(), now,
            evidenceReview, evidenceArchive, evidenceBranchId, evidenceDerivation);

        return await careers.MutateAsync(careerId, expectedRevision, (snapshot, _all) =>
        {
            if (FindDecision(snapshot, requestId) is { } existing)
                return string.Equals(existing.RequestFingerprint, OfficialFinalityFingerprints.SaveDecisionRequest(careerId, attemptId, sessionId, decision, refreshId), StringComparison.Ordinal)
                    ? (snapshot, ReplayedDecision(existing, snapshot.Revision))
                    : (snapshot, BlockedDecision("The RequestId was already used for a different save decision.", snapshot.Revision));
            if (snapshot.Finality?.HasAnyReceipt(requestId) == true)
                return (snapshot, BlockedDecision("The RequestId was already used by a different finality operation.", snapshot.Revision));
            if (!TryRequireEligibility(snapshot, attemptId, out _, out var currentExecution, out var currentReason))
                return (snapshot, BlockedDecision(currentReason, snapshot.Revision));
            if (!string.Equals(currentExecution.Eligibility!.Fingerprint, execution.Eligibility!.Fingerprint, StringComparison.Ordinal))
                return (snapshot, BlockedDecision("The execution eligibility changed; reload before deciding.", snapshot.Revision));
            if (!DecisionSequenceAllows(snapshot.Finality, sessionId, decision, out var sequenceReason))
                return (snapshot, BlockedDecision(sequenceReason, snapshot.Revision));
            if (snapshot.Finality?.Finalities.Any(f => f.SessionId == sessionId) == true)
                return (snapshot, BlockedDecision("A normal finality decision already exists for this session.", snapshot.Revision));
            if (!SameFinalDnfEvidence(snapshot, record))
                return (snapshot, BlockedDecision("The FinalDnf evidence link changed before commit.", snapshot.Revision));
            var state = snapshot.Finality ?? OfficialFinalityState.Empty;
            var next = snapshot with
            {
                Finality = state with { SaveDecisions = state.SaveDecisions.Add(record) },
                ActiveExecution = decision == OfficialSaveDecisionKind.SaveProgress && currentExecution.ResumeLoad?.SessionId == sessionId
                    ? currentExecution with { ResumeLoad = null } : currentExecution,
                Revision = checked(snapshot.Revision + 1)
            };
            return (next, AppliedDecision(record, next.Revision));
        }, ct).ConfigureAwait(false);
    }

    private async Task<OfficialResumeObservationResult> BeginObservationCoreAsync(CareerId careerId,
        AttemptId attemptId, SessionId sessionId, Guid requestId, long expectedRevision, CancellationToken ct)
    {
        if (requestId == Guid.Empty) return BlockedObservation("A non-empty RequestId is required.", 0);
        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindObservation(current, requestId) is { } replay)
            return string.Equals(replay.RequestFingerprint, OfficialFinalityFingerprints.ObservationRequest(careerId, attemptId, sessionId), StringComparison.Ordinal)
                ? ReplayedObservation(replay, current.Revision)
                : BlockedObservation("The RequestId was already used with different observation semantics.", current.Revision);
        if (current.Finality?.HasAnyReceipt(requestId) == true)
            return BlockedObservation("The RequestId was already used by a different finality operation.", current.Revision);
        if (current.Revision != expectedRevision)
            return BlockedObservation("The formal career changed; reload before beginning observation.", current.Revision);
        if (!TryRequireEligibility(current, attemptId, out var binding, out var execution, out var blockReason))
            return BlockedObservation(blockReason, current.Revision);
        if (binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId) is not { } session)
            return BlockedObservation("The SessionId does not belong to the active binding.", current.Revision);
        if (execution.Checkpoint?.ResultsRoot is not { } resultsRoot || !Path.IsPathFullyQualified(resultsRoot))
            return BlockedObservation("The frozen results root is not available; collect evidence before resuming.", current.Revision);

        var startedAt = new DateTimeOffset(UtcNow(), TimeSpan.Zero);
        var scan = ScanResults(resultsRoot);
        if (!scan.Complete)
            return BlockedObservation("The results enumeration is incomplete; no observation baseline was stored.", current.Revision);
        var entries = scan.Files.Select(f => new OfficialResultBaselineEntryRecord(
                f.Name, f.AbsolutePath, f.Sha256, f.Length, f.LastWriteTimeUtc))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var capturedAt = new DateTimeOffset(UtcNow(), TimeSpan.Zero);
        if (capturedAt < startedAt) capturedAt = startedAt;
        var record = NewObservation(requestId, current.Career.Id, attemptId, sessionId, session.Kind, resultsRoot,
            startedAt, capturedAt, entries);
        record = record with { SaveDecisionId = current.Finality?.SaveDecisions.LastOrDefault(d =>
            d.SessionId == sessionId && d.Decision == OfficialSaveDecisionKind.SaveProgress)?.DecisionId };
        record = record with { ObservationId = OfficialFinalityFingerprints.Observation(record) };
        // The app may have been shut down before LMU wrote its save-exit XML. Preserve a uniquely
        // attributed original NOW, before loading can overwrite the game's source file.
        if (execution.NativeSessionId is { } native && execution.Checkpoint.NativeLoadWindow is { } originalWindow
            && execution.Checkpoint.Sessions.Any(s => s.SessionId == sessionId && s.Evidence is not null) == false)
        {
            var originals = scan.Files.Select(file => (File: file, Read: ReadResultFile(file)))
                .Where(item => item.Read is { } read && read.Item2.Kind == session.Kind
                    && read.Item2.PlayerName == execution.Eligibility!.ExpectedPlayerName
                    && read.Item2.TrackData == execution.Eligibility.Layout?.RequiredTrackData.Trim()
                    && read.Item1.VehicleFile == execution.Eligibility.ExpectedVehicleFile
                    && read.Item1.HeaderTimestamp is { } header && originalWindow.Contains(header)).ToArray();
            if (originals.Length > 1)
                return BlockedObservation("Multiple original XML files match this native load; resolve the ambiguity before loading.", current.Revision);
            if (originals.Length == 1)
            {
                var original = originals[0];
                var facts = original.Read!.Value;
                var archived = await evidence.ArchiveAsync(execution.RunId, new LmuEvidenceFile(original.File.AbsolutePath,
                    original.File.Length, original.File.LastWriteTimeUtc.UtcDateTime, original.File.Sha256,
                    facts.Item1.GameVersion ?? "", facts.Item2.SessionTag ?? "", facts.Item1.HeaderTimestamp!.Value, native), ct).ConfigureAwait(false);
                record = record with { OriginalEvidence = archived with { NativeSessionId = native,
                    NativeLoadTimestamp = facts.Item1.HeaderTimestamp } };
                record = record with { ObservationId = OfficialFinalityFingerprints.Observation(record) };
            }
        }

        return await careers.MutateAsync(careerId, expectedRevision, (snapshot, _all) =>
        {
            if (FindObservation(snapshot, requestId) is { } existing)
                return string.Equals(existing.RequestFingerprint, OfficialFinalityFingerprints.ObservationRequest(careerId, attemptId, sessionId), StringComparison.Ordinal)
                    ? (snapshot, ReplayedObservation(existing, snapshot.Revision))
                    : (snapshot, BlockedObservation("The RequestId was already used with different observation semantics.", snapshot.Revision));
            if (snapshot.Finality?.HasAnyReceipt(requestId) == true)
                return (snapshot, BlockedObservation("The RequestId was already used by a different finality operation.", snapshot.Revision));
            if (!TryRequireEligibility(snapshot, attemptId, out _, out var currentExecution, out var currentReason))
                return (snapshot, BlockedObservation(currentReason, snapshot.Revision));
            if (!string.Equals(currentExecution.Eligibility!.Fingerprint, execution.Eligibility!.Fingerprint, StringComparison.Ordinal))
                return (snapshot, BlockedObservation("The execution eligibility changed; reload before observing.", snapshot.Revision));
            var state = snapshot.Finality ?? OfficialFinalityState.Empty;
            var next = snapshot with
            {
                Finality = state with { Observations = state.Observations.Add(record) },
                ActiveExecution = currentExecution.ResumeLoad?.SessionId == sessionId
                    ? currentExecution with { ResumeLoad = null } : currentExecution,
                Revision = checked(snapshot.Revision + 1)
            };
            return (next, AppliedObservation(record, next.Revision));
        }, ct).ConfigureAwait(false);
    }

    private async Task<OfficialResumeCaptureResult> CaptureCoreAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, Guid requestId, string observationId, long expectedRevision, CancellationToken ct)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(observationId))
            return BlockedCapture("An explicit RequestId and observation id are required.", 0);
        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindBranch(current, requestId) is { } replay)
        {
            var expected = OfficialFinalityFingerprints.BranchRequest(careerId, attemptId, sessionId, observationId);
            return string.Equals(replay.RequestFingerprint, expected, StringComparison.Ordinal)
                ? ReplayedCapture(replay, current.Revision)
                : BlockedCapture("The RequestId was already used for a different resume capture.", current.Revision);
        }
        if (current.Finality?.HasAnyReceipt(requestId) == true)
            return BlockedCapture("The RequestId was already used by a different finality operation.", current.Revision);
        if (current.Revision != expectedRevision)
            return BlockedCapture("The formal career changed; reload before capturing resume evidence.", current.Revision);
        if (!TryRequireEligibility(current, attemptId, out var binding, out var execution, out var blockReason))
            return BlockedCapture(blockReason, current.Revision);
        if (binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId) is not { } session)
            return BlockedCapture("The SessionId does not belong to the active binding.", current.Revision);
        if (current.Finality?.CurrentObservationFor(sessionId) is not { } observation
            || observation.ObservationId != observationId)
            return BlockedCapture("The observation is missing or not the latest for this session.", current.Revision);
        var decisions = current.Finality?.SaveDecisions
            .Where(d => d.SessionId == sessionId && d.Decision == OfficialSaveDecisionKind.SaveProgress)
            .OrderBy(d => d.DecidedAtUtc).ToArray() ?? [];
        if (decisions.Length == 0)
            return BlockedCapture("A resume branch requires at least one SaveProgress decision.", current.Revision);
        var previousBranch = current.Finality?.Branches.LastOrDefault(b => b.SessionId == sessionId
            && b.ObservationId != observationId);
        var baseEvidence = execution.Checkpoint?.Sessions.SingleOrDefault(c => c.SessionId == sessionId && c.Kind == session.Kind
                && c.Status == LmuRunSessionStatus.Collected)?.Evidence ?? observation.OriginalEvidence;
        var confirmedLoad = execution.ResumeLoad is { } loaded && loaded.SessionId == sessionId
            && loaded.ObservationId == observationId && loaded.NativeSessionId == execution.NativeSessionId
            && current.Finality!.IsCurrentLoad(loaded) ? loaded : null;
        if (execution.NativeSessionId is > 0 && confirmedLoad is null)
            return BlockedCapture("Confirm loading the exact native save before capturing resumed XML.", current.Revision);
        if (execution.Eligibility!.Layout is not { } layout)
            return BlockedCapture("A resume merge requires an explicit frozen layout mapping.", current.Revision);
        if (execution.Checkpoint?.ResultsRoot is not { } resultsRoot)
            return BlockedCapture("The frozen results root is missing.", current.Revision);

        var scan = ScanResults(resultsRoot);
        if (!scan.Complete)
            return BlockedCapture("The results enumeration is incomplete; resume evidence was not captured.", current.Revision);
        var baseline = observation.Baseline.ToDictionary(e => e.Name, e => e, StringComparer.OrdinalIgnoreCase);
        var changed = scan.Files
            .Where(f => !baseline.TryGetValue(f.Name, out var old) || old.Sha256 != f.Sha256 || old.Length != f.Length)
            .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (changed.Length == 0)
            return BlockedCapture("No new or changed result XML appeared after the observation baseline.", current.Revision);

        var candidates = new List<CandidateResult>();
        foreach (var file in changed)
        {
            var read = ReadResultFile(file);
            if (read is null)
                return BlockedCapture($"Result file '{file.Name}' changed or could not be parsed after scanning.", current.Revision);
            var (observationFacts, facts) = read.Value;
            if (facts.Kind != session.Kind
                || !string.Equals(facts.PlayerName, execution.Eligibility!.ExpectedPlayerName, StringComparison.Ordinal)
                || !string.Equals(facts.TrackData, layout.RequiredTrackData.Trim(), StringComparison.Ordinal)
                || !string.Equals(observationFacts.VehicleFile, execution.Eligibility!.ExpectedVehicleFile, StringComparison.Ordinal))
                continue;
            if (confirmedLoad is not null && (observationFacts.HeaderTimestamp is not { } header
                || !confirmedLoad.LoadWindow.Contains(header))) continue;
            candidates.Add(new CandidateResult(file, facts, observationFacts));
        }
        if (candidates.Count == 0)
            return BlockedCapture("No changed result XML matches the frozen player, vehicle, track and session identity.", current.Revision);

        // Each result is assigned to the most recent SaveProgress checkpoint at or before its write
        // time. Within one save interval only the newest result is retained (a re-written file is a
        // replacement, not a new branch). A result before the first save has no legal checkpoint.
        var selected = new List<(OfficialSaveDecisionRecord Decision, CandidateResult Candidate)>();
        foreach (var candidate in candidates)
        {
            var decision = decisions.LastOrDefault(d => d.DecidedAtUtc <= candidate.File.LastWriteTimeUtc.UtcDateTime);
            if (decision is null)
                return BlockedCapture("A changed result precedes every SaveProgress checkpoint.", current.Revision);
            var existing = selected.FindIndex(s => s.Decision.DecisionId == decision.DecisionId);
            if (existing < 0) selected.Add((decision, candidate));
            else if (candidate.File.LastWriteTimeUtc >= selected[existing].Candidate.File.LastWriteTimeUtc)
                selected[existing] = (decision, candidate);
        }
        selected.Sort((left, right) => left.Decision.DecidedAtUtc.CompareTo(right.Decision.DecidedAtUtc));

        using var leases = new LeaseScope();
        RealSessionObservation? baseObservation = null;
        if (baseEvidence is not null && previousBranch is null) try
        {
            var lease = await evidence.OpenVerifiedAsync(baseEvidence, ct).ConfigureAwait(false);
            leases.Add(lease);
            baseObservation = RealSessionFactsReader.Read(lease.Xml, baseEvidence.Sha256, baseEvidence.Length);
        }
        catch (LmuPersistenceException ex)
        {
            return BlockedCapture($"The original archive cannot be verified: {ex.Message}", current.Revision);
        }

        var identity = new ResumeEvidenceIdentity(attemptId.Value, sessionId.Value, session.Kind,
            execution.Eligibility!.ExpectedPlayerName, execution.Eligibility!.ExpectedVehicleFile,
            layout.RequiredTrackData.Trim(), new TrackLayoutFacts(layout.LayoutKey, layout.TurnCount,
                layout.Source, layout.RulesVersion, layout.RequiredTrackData, layout.TrackAssetId));
        var segments = new List<ResumeEvidenceSegment>();
        if (previousBranch is not null)
        {
            try
            {
                var prefixLength = previousBranch.Evidence.Length;
                var resumedCheckpoint = decisions.Last(d => confirmedLoad is null || d.SaveSha256 == confirmedLoad.SaveSha256).SessionElapsedTime!.Value;
                for (var index = 0; index < previousBranch.Checkpoints.Length; index++)
                    if (previousBranch.Checkpoints[index].SessionElapsedTime >= resumedCheckpoint)
                    { prefixLength = index + 1; break; }
                for (var index = 0; index < prefixLength; index++)
                {
                    var reference = previousBranch.Evidence[index];
                    var archive = new LmuArchivedEvidence(ArchivePath(execution.RunId, reference.Sha256),
                        string.Empty, reference.Sha256, reference.Length, DateTime.UtcNow);
                    var lease = await evidence.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
                    leases.Add(lease);
                    var facts = RealSessionFactsReader.Read(lease.Xml, reference.Sha256, reference.Length);
                    var checkpoint = index == 0 ? null : previousBranch.Checkpoints[index - 1];
                    segments.Add(new(facts, checkpoint is null ? null
                        : new ResumeCheckpointReference(checkpoint.SaveHash, checkpoint.SessionElapsedTime)));
                }
            }
            catch (LmuPersistenceException ex)
            {
                return BlockedCapture($"The previous resume archive cannot be verified: {ex.Message}", current.Revision);
            }
        }
        if (baseObservation is not null) segments.Add(new(baseObservation, null));
        foreach (var (decision, candidate) in selected)
        {
            try
            {
                var archived = await evidence.ArchiveAsync(execution.RunId, new LmuEvidenceFile(
                    candidate.File.AbsolutePath, candidate.File.Length, candidate.File.LastWriteTimeUtc.UtcDateTime,
                    candidate.File.Sha256, candidate.Observed.GameVersion ?? string.Empty,
                    candidate.Facts.SessionTag ?? string.Empty, candidate.Observed.HeaderTimestamp ?? DateTime.MinValue), ct)
                    .ConfigureAwait(false);
                var lease = await evidence.OpenVerifiedAsync(archived, ct).ConfigureAwait(false);
                leases.Add(lease);
                var child = RealSessionFactsReader.Read(lease.Xml, archived.Sha256, archived.Length);
                segments.Add(new ResumeEvidenceSegment(child, segments.Count == 0 ? null :
                    new ResumeCheckpointReference(decision.SaveSha256!, decision.SessionElapsedTime!.Value)));
            }
            catch (Exception ex) when (ex is LmuPersistenceException or IOException or UnauthorizedAccessException
                or System.Xml.XmlException or FormatException)
            {
                return BlockedCapture($"Result evidence could not be archived/read: {ex.Message}", current.Revision);
            }
        }

        var merged = ResumeEvidenceMerger.Merge(identity, segments);
        if (!merged.IsReady || merged.TerminalEvidence is null || merged.DerivationDigest is null)
            return BlockedCapture("The selected resume branch is not internally consistent: "
                + string.Join(", ", merged.Issues.Select(i => i.ToString()).Concat(merged.P1Issues.Select(i => i.ToString()))), current.Revision);

        var now = UtcNow();
        var branch = NewBranch(requestId, current.Career.Id, attemptId, sessionId, session.Kind, observationId,
            merged, (previousBranch?.SaveDecisionIds ?? []).Concat(selected.Select(s => s.Decision.DecisionId))
                .Distinct(StringComparer.Ordinal).ToImmutableArray(), now);

        return await careers.MutateAsync(careerId, expectedRevision, (snapshot, _all) =>
        {
            if (FindBranch(snapshot, requestId) is { } existing)
            {
                var expected = OfficialFinalityFingerprints.BranchRequest(careerId, attemptId, sessionId, observationId);
                return string.Equals(existing.RequestFingerprint, expected, StringComparison.Ordinal)
                    ? (snapshot, ReplayedCapture(existing, snapshot.Revision))
                    : (snapshot, BlockedCapture("The RequestId was already used for a different resume capture.", snapshot.Revision));
            }
            if (snapshot.Finality?.HasAnyReceipt(requestId) == true)
                return (snapshot, BlockedCapture("The RequestId was already used by a different finality operation.", snapshot.Revision));
            if (!TryRequireEligibility(snapshot, attemptId, out _, out var currentExecution, out var currentReason))
                return (snapshot, BlockedCapture(currentReason, snapshot.Revision));
            if (!string.Equals(currentExecution.Eligibility!.Fingerprint, execution.Eligibility!.Fingerprint, StringComparison.Ordinal))
                return (snapshot, BlockedCapture("The execution eligibility changed; reload before capturing.", snapshot.Revision));
            if (snapshot.Finality?.CurrentObservationFor(sessionId)?.ObservationId != observationId)
                return (snapshot, BlockedCapture("The observation is missing or not the latest; capture was not stored.", snapshot.Revision));
            if (snapshot.Finality?.Branches.Any(b => b.ObservationId == observationId) == true)
                return (snapshot, BlockedCapture("This observation already has a resume branch.", snapshot.Revision));
            var state = snapshot.Finality ?? OfficialFinalityState.Empty;
            var next = snapshot with
            {
                Finality = state with { Branches = state.Branches.Add(branch) },
                Revision = checked(snapshot.Revision + 1)
            };
            return (next, AppliedCapture(branch, next.Revision));
        }, ct).ConfigureAwait(false);
    }

    private async Task<OfficialNormalFinalityResult> AssessCoreAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, Guid requestId, long expectedRevision, CancellationToken ct)
    {
        if (requestId == Guid.Empty) return BlockedFinality("A non-empty RequestId is required.", 0);
        var current = await LoadAsync(careerId, ct).ConfigureAwait(false);
        if (FindFinality(current, requestId) is { } replay)
            return string.Equals(replay.RequestFingerprint, OfficialFinalityFingerprints.FinalityRequest(careerId, attemptId, sessionId), StringComparison.Ordinal)
                ? ReplayedFinality(replay, current.Revision)
                : BlockedFinality("The RequestId was already used with different finality semantics.", current.Revision);
        if (current.Finality?.HasAnyReceipt(requestId) == true)
            return BlockedFinality("The RequestId was already used by a different finality operation.", current.Revision);
        if (current.Revision != expectedRevision)
            return BlockedFinality("The formal career changed; reload before assessing finality.", current.Revision);
        if (!TryRequireEligibility(current, attemptId, out var binding, out var execution, out var blockReason))
            return BlockedFinality(blockReason, current.Revision);
        if (binding.Sessions.SingleOrDefault(s => s.SessionId == sessionId) is not { } session
            || session.Kind != SessionKind.Race)
            return BlockedFinality("Normal finality requires the bound Race session.", current.Revision);
        if (current.Finality?.Finalities.Any(f => f.SessionId == sessionId) == true)
            return BlockedFinality("A normal finality decision already exists for this session.", current.Revision);
        if (current.Finality?.SaveDecisions.Any(d => d.Decision == OfficialSaveDecisionKind.FinalDnf) == true)
            return BlockedFinality("A user-confirmed FinalDnf already exists for this attempt.", current.Revision);
        if (current.Reviews.Any(r => r.Context.SessionId == sessionId
                && (r.Status == OfficialReviewStatus.Rejected || !r.Conflicts.IsEmpty)))
            return BlockedFinality("An unresolved review conflict or rejection blocks normal finality.", current.Revision);

        var branch = current.Finality?.CurrentBranchFor(sessionId);
        var saveProgress = current.Finality?.SaveDecisions.Any(d =>
            d.SessionId == sessionId && d.Decision == OfficialSaveDecisionKind.SaveProgress) == true;
        if (saveProgress && branch is null)
            return BlockedFinality("A SaveProgress decision requires a captured resume branch before normal finality.", current.Revision);

        string finishStatus;
        string evidenceSha;
        long evidenceLength;
        bool safetyReady;
        string? branchId = null;
        string? derivation = null;
        using var leases = new LeaseScope();
        if (branch is not null)
        {
            var archive = new LmuArchivedEvidence(ArchivePath(execution.RunId, branch.LeafSha256),
                string.Empty, branch.LeafSha256, branch.LeafLength, DateTime.UtcNow);
            try
            {
                var lease = await evidence.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
                leases.Add(lease);
                finishStatus = OfficialEvidenceFactsReader.Read(lease.Xml).FinishStatus ?? string.Empty;
            }
            catch (Exception ex) when (ex is LmuPersistenceException or FormatException)
            {
                return BlockedFinality($"The resume leaf cannot be verified: {ex.Message}", current.Revision);
            }
            evidenceSha = branch.LeafSha256;
            evidenceLength = branch.LeafLength;
            safetyReady = branch.SafetyFactsReady;
            branchId = branch.BranchId;
            derivation = branch.DerivationDigest;
        }
        else
        {
            var raceCandidates = execution.Checkpoint?.Sessions
                .Where(c => c.Kind == SessionKind.Race && c.Status == LmuRunSessionStatus.Collected).ToArray() ?? [];
            if (raceCandidates.Length != 1 || raceCandidates[0].Evidence is not { } archive)
                return BlockedFinality("Normal finality requires exactly one collected Race candidate.", current.Revision);
            try
            {
                var lease = await evidence.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
                leases.Add(lease);
                finishStatus = OfficialEvidenceFactsReader.Read(lease.Xml).FinishStatus ?? string.Empty;
                var facts = RealSessionFactsReader.Read(lease.Xml, archive.Sha256, archive.Length);
                var layout = execution.Eligibility!.Layout is { } frozen
                    ? new TrackLayoutFacts(frozen.LayoutKey, frozen.TurnCount, frozen.Source,
                        frozen.RulesVersion, frozen.RequiredTrackData, frozen.TrackAssetId)
                    : null;
                safetyReady = RealSessionFactsNormalizer.Normalize(facts, layout).IsReady;
            }
            catch (Exception ex) when (ex is LmuPersistenceException or FormatException)
            {
                return BlockedFinality($"The race evidence cannot be verified: {ex.Message}", current.Revision);
            }
            evidenceSha = archive.Sha256;
            evidenceLength = archive.Length;
        }

        if (finishStatus != "Finished Normally")
            return BlockedFinality($"The selected Race evidence finishes as '{finishStatus}', not Finished Normally.", current.Revision);

        var record = NewFinality(requestId, current.Career.Id, attemptId, binding.EventId, sessionId, session.Kind,
            evidenceSha, evidenceLength, finishStatus, branchId, derivation, safetyReady, UtcNow());

        return await careers.MutateAsync(careerId, expectedRevision, (snapshot, _all) =>
        {
            if (FindFinality(snapshot, requestId) is { } existing)
                return string.Equals(existing.RequestFingerprint, OfficialFinalityFingerprints.FinalityRequest(careerId, attemptId, sessionId), StringComparison.Ordinal)
                    ? (snapshot, ReplayedFinality(existing, snapshot.Revision))
                    : (snapshot, BlockedFinality("The RequestId was already used with different finality semantics.", snapshot.Revision));
            if (snapshot.Finality?.HasAnyReceipt(requestId) == true)
                return (snapshot, BlockedFinality("The RequestId was already used by a different finality operation.", snapshot.Revision));
            if (!TryRequireEligibility(snapshot, attemptId, out _, out var currentExecution, out var currentReason))
                return (snapshot, BlockedFinality(currentReason, snapshot.Revision));
            if (!string.Equals(currentExecution.Eligibility!.Fingerprint, execution.Eligibility!.Fingerprint, StringComparison.Ordinal))
                return (snapshot, BlockedFinality("The execution eligibility changed; reload before assessing.", snapshot.Revision));
            if (snapshot.Finality?.Finalities.Any(f => f.SessionId == sessionId) == true)
                return (snapshot, BlockedFinality("A normal finality decision already exists for this session.", snapshot.Revision));
            if (snapshot.Finality?.SaveDecisions.Any(d => d.Decision == OfficialSaveDecisionKind.FinalDnf) == true)
                return (snapshot, BlockedFinality("A user-confirmed FinalDnf already exists for this attempt.", snapshot.Revision));
            var latestBranch = snapshot.Finality?.CurrentBranchFor(sessionId);
            if ((latestBranch?.BranchId) != branchId)
                return (snapshot, BlockedFinality("The resume branch head changed; capture finality cannot be stored.", snapshot.Revision));
            var state = snapshot.Finality ?? OfficialFinalityState.Empty;
            var next = snapshot with
            {
                Finality = state with { Finalities = state.Finalities.Add(record) },
                Revision = checked(snapshot.Revision + 1)
            };
            return (next, AppliedFinality(record, next.Revision));
        }, ct).ConfigureAwait(false);
    }

    private static OfficialSaveRefreshRecord NewRefresh(Guid requestId, CareerId careerId, AttemptId attemptId,
        OfficialExecutionEligibility eligibility, LmuSaveScanResult scan,
        ImmutableArray<OfficialSaveMatchRecord> matches, DateTime now)
    {
        var issues = scan.Issues.Select(i => i.Kind.ToString())
            .Concat(matches.SelectMany(m => m.IssueCodes)).Distinct().Order(StringComparer.Ordinal).ToImmutableArray();
        var record = new OfficialSaveRefreshRecord(requestId, string.Empty,
            OfficialFinalityFingerprints.RefreshRequest(careerId, attemptId), careerId, attemptId,
            scan.RootPath, scan.Status.ToString(), scan.ScannedAtUtc, scan.CompletedAtUtc, scan.SetDigest,
            eligibility.Baseline.IsComplete, eligibility.Baseline.SetDigest, eligibility.MappingProfileVersion,
            eligibility.FrozenConfigDigest, matches, issues, now);
        return record with { RefreshId = OfficialFinalityFingerprints.Refresh(record) };
    }

    private async Task<(bool Success, OfficialReviewCase Review, LmuArchivedEvidence Archive,
        string? BranchId, string? Derivation, string Reason)> TryRequireFinalDnfEvidenceAsync(
        OfficialCareerSnapshot snapshot, OfficialAttemptBinding binding, OfficialRunExecution execution,
        OfficialSessionBinding session, CancellationToken ct)
    {
        var found = snapshot.Reviews.SingleOrDefault(r => r.Context.SessionId == session.SessionId);
        if (found is null)
            return Fail("A FinalDnf decision requires the fixed review evidence for this session.");
        if (found.Status == OfficialReviewStatus.Rejected || !found.Conflicts.IsEmpty)
            return Fail("A rejected review or unresolved evidence conflict cannot be linked to FinalDnf.");
        if (found.Context.CareerId != binding.CareerId || found.Context.EventId != binding.EventId
            || found.Context.AttemptId != binding.AttemptId || found.Context.StageId != binding.StageId
            || found.Context.SessionId != session.SessionId || found.Context.Kind != session.Kind
            || found.Context.RulesVersion != binding.Content.RulesVersion
            || found.Context.ContentSha256 != binding.ContentSha256
            || found.Context.SetupSha256 != execution.SetupSha256
            || found.Evidence.RunId != execution.RunId
            || found.Evidence.Fingerprint != OfficialReviewCapture.EvidenceFingerprint(found.Evidence.Archive))
            return Fail("The review evidence does not match the frozen FinalDnf context.");

        var branch = snapshot.Finality?.CurrentBranchFor(session.SessionId);
        if (branch is null && snapshot.Finality?.SaveDecisions.Any(d =>
            d.SessionId == session.SessionId && d.Decision == OfficialSaveDecisionKind.SaveProgress) == true)
            return Fail("The latest saved progress requires its own captured continuation before final DNF.");
        LmuArchivedEvidence archive;
        string? branchId = null;
        string? derivation = null;
        if (branch is not null)
        {
            if (branch.Evidence.IsDefaultOrEmpty
                || found.Evidence.Fingerprint != $"{branch.Evidence[0].Sha256}:{branch.Evidence[0].Length}")
                return Fail("The resume branch does not start at the fixed review evidence.");
            archive = new LmuArchivedEvidence(evidence.ArchivePathFor(execution.RunId, branch.LeafSha256),
                string.Empty, branch.LeafSha256, branch.LeafLength, DateTime.UtcNow);
            branchId = branch.BranchId;
            derivation = branch.DerivationDigest;
        }
        else
        {
            var candidate = execution.Checkpoint?.Sessions.SingleOrDefault(c =>
                c.SessionId == session.SessionId && c.Kind == session.Kind
                && c.Status == LmuRunSessionStatus.Collected);
            if (candidate?.Evidence is not { } baseEvidence
                || baseEvidence.Sha256 != found.Evidence.Archive.Sha256
                || baseEvidence.Length != found.Evidence.Archive.Length
                || baseEvidence.ArchivedPath != found.Evidence.Archive.ArchivedPath)
                return Fail("FinalDnf requires the exact collected session evidence retained in the checkpoint.");
            archive = baseEvidence;
        }

        LmuVerifiedArchive lease;
        try
        {
            lease = await evidence.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
        }
        catch (LmuPersistenceException ex)
        {
            return Fail($"The FinalDnf candidate cannot be reopened and verified: {ex.Message}");
        }

        using (lease)
        {
            OfficialObservedFacts observed;
            try { observed = OfficialEvidenceFactsReader.Read(lease.Xml); }
            catch (FormatException)
            {
                return Fail("The FinalDnf candidate cannot be parsed as a result document.");
            }
            var eligibility = execution.Eligibility
                ?? throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                    "FinalDnf requires the frozen execution eligibility.");
            if (observed.Kind != session.Kind
                || !string.Equals(observed.PlayerName, eligibility.ExpectedPlayerName, StringComparison.Ordinal)
                || !string.Equals(observed.VehicleFile, eligibility.ExpectedVehicleFile, StringComparison.Ordinal)
                || !string.Equals(observed.FinishStatus, "DNF", StringComparison.OrdinalIgnoreCase))
                return Fail("FinalDnf requires a positively recognized DNF with the exact session/player/vehicle identity.");
        }

        return (true, found, archive, branchId, derivation, string.Empty);

        static (bool, OfficialReviewCase, LmuArchivedEvidence, string?, string?, string) Fail(string reason) =>
            (false, null!, null!, null, null, reason);
    }

    private static bool DecisionSequenceAllows(OfficialFinalityState? state, SessionId sessionId,
        OfficialSaveDecisionKind decision, out string reason)
    {
        var existing = state?.SaveDecisions.Where(d => d.SessionId == sessionId).ToArray() ?? [];
        if (existing.Any(d => d.Decision == OfficialSaveDecisionKind.FinalDnf))
        {
            reason = "A save decision of this kind already exists for this session.";
            return false;
        }
        if (decision == OfficialSaveDecisionKind.FinalDnf
            && existing.Any(d => d.Decision != OfficialSaveDecisionKind.SaveProgress))
        {
            reason = "FinalDnf may follow only a retained SaveProgress history.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    private static bool SameFinalDnfEvidence(OfficialCareerSnapshot snapshot, OfficialSaveDecisionRecord decision)
    {
        if (decision.EvidenceLinkVersion is null) return true;
        var review = snapshot.Reviews.SingleOrDefault(r => r.Id == decision.ReviewId);
        if (review is null) return false;
        if (decision.ResumeBranchId is { } branchId)
        {
            var branch = snapshot.Finality?.Branches.SingleOrDefault(b => b.BranchId == branchId
                && b.AttemptId == decision.AttemptId && b.SessionId == decision.SessionId);
            return branch is not null && branch.Kind == decision.Kind
                && branch.LeafSha256 == decision.EvidenceSha256
                && branch.LeafLength == decision.EvidenceLength
                && branch.DerivationDigest == decision.ResumeDerivationDigest
                && branch.Evidence.IsDefaultOrEmpty == false
                && review.Evidence.Fingerprint == $"{branch.Evidence[0].Sha256}:{branch.Evidence[0].Length}"
                && review.Version == decision.ReviewVersion
                && review.SubjectFingerprint == decision.ReviewSubjectFingerprint;
        }
        var candidate = snapshot.ActiveExecution?.Checkpoint?.Sessions.SingleOrDefault(c =>
            c.SessionId == decision.SessionId && c.Kind == decision.Kind
            && c.Status == LmuRunSessionStatus.Collected);
        return candidate?.Evidence is { } archive
            && review.Version == decision.ReviewVersion
            && review.SubjectFingerprint == decision.ReviewSubjectFingerprint
            && review.Evidence.Fingerprint == $"{decision.EvidenceSha256}:{decision.EvidenceLength}"
            && review.Evidence.RunId == snapshot.ActiveExecution!.RunId
            && archive.Sha256 == decision.EvidenceSha256 && archive.Length == decision.EvidenceLength
            && archive.ArchivedPath == review.Evidence.Archive.ArchivedPath;
    }

    private static OfficialSaveDecisionRecord NewDecision(Guid requestId, CareerId careerId, AttemptId attemptId,
        SessionId sessionId, SessionKind kind, OfficialSaveDecisionKind decision, string refreshId,
        LmuSaveEntry? matched, OfficialSaveMatchRecord match, string reason, DateTime now,
        OfficialReviewCase? review = null, LmuArchivedEvidence? evidence = null,
        string? resumeBranchId = null, string? resumeDerivationDigest = null)
    {
        var record = new OfficialSaveDecisionRecord(requestId, string.Empty,
            OfficialFinalityFingerprints.SaveDecisionRequest(careerId, attemptId, sessionId, decision, refreshId),
            careerId, attemptId, sessionId, kind, decision, refreshId,
            matched?.Name, matched?.AbsolutePath, matched?.Sha256, matched?.Length,
            matched is null ? null : matched.LastWriteTimeUtc, matched?.Save?.SessionET,
            match.MatchFingerprint ?? string.Empty, reason, now,
            review is null ? null : OfficialFinalityVersions.FinalDnfEvidenceLinkVersion,
            review?.Id, review?.SubjectFingerprint, review?.Version, evidence?.Sha256, evidence?.Length,
            resumeBranchId, resumeDerivationDigest);
        return record with { DecisionId = OfficialFinalityFingerprints.SaveDecision(record) };
    }

    private static OfficialResumeObservationRecord NewObservation(Guid requestId, CareerId careerId,
        AttemptId attemptId, SessionId sessionId, SessionKind kind, string resultsRoot,
        DateTimeOffset startedAt, DateTimeOffset capturedAt, ImmutableArray<OfficialResultBaselineEntryRecord> entries)
    {
        var record = new OfficialResumeObservationRecord(requestId, string.Empty,
            OfficialFinalityFingerprints.ObservationRequest(careerId, attemptId, sessionId), careerId, attemptId,
            sessionId, kind, resultsRoot, startedAt, capturedAt,
            OfficialFinalityFingerprints.ResultBaselineDigest(entries), entries, [], capturedAt.UtcDateTime);
        return record with { ObservationId = OfficialFinalityFingerprints.Observation(record) };
    }

    private static OfficialResumeBranchRecord NewBranch(Guid requestId, CareerId careerId, AttemptId attemptId,
        SessionId sessionId, SessionKind kind, string observationId, ResumeEvidenceMergeResult merged,
        ImmutableArray<string> saveDecisionIds, DateTime now)
    {
        var evidenceRefs = merged.EvidenceReferences
            .Select(r => new OfficialResumeEvidenceRefRecord(r.Sha256, r.Length, r.Sequence, r.IsTerminal))
            .ToImmutableArray();
        var checkpoints = merged.Checkpoints
            .Select(c => new OfficialResumeCheckpointRecord(c.SaveHash, c.SessionElapsedTime,
                c.ParentEvidenceSha256, c.ChildEvidenceSha256))
            .ToImmutableArray();
        var terminal = merged.TerminalEvidence!;
        var record = new OfficialResumeBranchRecord(requestId, string.Empty,
            OfficialFinalityFingerprints.BranchRequest(careerId, attemptId, sessionId, observationId), careerId,
            attemptId, sessionId, kind, observationId, merged.DerivationDigest!, terminal.Sha256, terminal.Length,
            evidenceRefs, checkpoints, saveDecisionIds, merged.IsReady, merged.TerminalLaps.Length,
            merged.TerminalCompletedLaps, [], now);
        return record with { BranchId = OfficialFinalityFingerprints.Branch(record) };
    }

    private static OfficialNormalFinalityRecord NewFinality(Guid requestId, CareerId careerId, AttemptId attemptId,
        EventId eventId, SessionId sessionId, SessionKind kind, string evidenceSha, long evidenceLength,
        string finishStatus, string? branchId, string? derivation, bool safetyReady, DateTime now)
    {
        var record = new OfficialNormalFinalityRecord(requestId, string.Empty,
            OfficialFinalityFingerprints.FinalityRequest(careerId, attemptId, sessionId), careerId, attemptId,
            eventId, sessionId, kind, evidenceSha, evidenceLength, finishStatus, branchId is not null, branchId,
            derivation, safetyReady, OfficialFinalityVersions.NormalFinalityVersion, now);
        return record with { FinalityId = OfficialFinalityFingerprints.Finality(record) };
    }

    internal static ImmutableArray<OfficialSaveMatchRecord> BuildMatches(OfficialAttemptBinding binding,
        OfficialRunExecution execution, LmuSaveScanResult scan, OfficialFinalityState? finality)
    {
        var eligibility = execution.Eligibility!;
        var baseline = eligibility.Baseline.IsComplete
            ? new LmuSaveBaseline(eligibility.Baseline.RootPath, eligibility.Baseline.CapturedAtUtc,
                eligibility.Baseline.Entries.Select(e => new LmuSaveBaselineEntry(e.Name,
                    e.Category == "Backup" ? LmuSaveCategory.Backup : LmuSaveCategory.RaceWeekend,
                    e.AbsolutePath, e.Sha256, e.Length, e.LastWriteTimeUtc)).ToImmutableArray(),
                eligibility.Baseline.SetDigest, LmuSaveVersions.RulesVersion)
            : null;
        var results = ImmutableArray.CreateBuilder<OfficialSaveMatchRecord>();
        foreach (var session in binding.Sessions.OrderBy(s => s.Kind))
        {
            var mapping = eligibility.Sessions.SingleOrDefault(m => m.Kind == session.Kind);
            if (mapping is null)
            {
                results.Add(new(session.SessionId, session.Kind, "Incomplete", "missing frozen save mapping",
                    false, false, null, null, null, null, null, null, scan.SetDigest, baseline?.SetDigest, ["MissingMapping"]));
                continue;
            }
            var match = LmuSaveMatcher.Match(new LmuSaveMatchInput(
                binding.AttemptId.Value, session.SessionId.Value, session.Kind,
                new DateTimeOffset(execution.RequestedAtUtc, TimeSpan.Zero), baseline, scan,
                mapping.ExpectedScene, mapping.ExpectedPlayerVehicleDisplay, mapping.ExpectedDurationMinutes,
                eligibility.MappingProfileVersion, eligibility.FrozenConfigDigest, mapping.ExpectedCarAssetId,
                execution.NativeSessionId, GetSaveContinuation(binding.AttemptId, session.SessionId, execution, finality)));
            results.Add(new OfficialSaveMatchRecord(session.SessionId, session.Kind, match.Outcome.ToString(),
                match.Reason, match.CanSaveProgress, match.CanConfirmFinalDnf, match.Matched?.Name,
                match.Matched?.Sha256, match.Matched?.Length, match.Matched?.LastWriteTimeUtc,
                match.Matched?.Save?.SessionET, match.MatchedFingerprint, match.SnapshotDigest,
                match.BaselineFingerprint,
                match.Issues.Select(i => i.Kind.ToString()).Distinct().Order(StringComparer.Ordinal).ToImmutableArray()));
        }
        return results.ToImmutable();
    }

    private static LmuSaveContinuation? GetSaveContinuation(AttemptId attemptId, SessionId sessionId,
        OfficialRunExecution execution, OfficialFinalityState? finality)
    {
        if (finality is null || execution.NativeSessionId is not > 0) return null;
        var decisions = finality.SaveDecisions.Where(d => d.AttemptId == attemptId && d.SessionId == sessionId).ToArray();
        if (decisions.LastOrDefault() is not { Decision: OfficialSaveDecisionKind.SaveProgress,
            SaveSha256: { } sha, SessionElapsedTime: { } elapsed }) return null;
        var resumedAt = execution.ResumeLoad is { } load && load.SessionId == sessionId
            && load.NativeSessionId == execution.NativeSessionId && finality.IsCurrentLoad(load)
                ? load.LoadWindow.CompletedAtUtc : (DateTime?)null;
        var earlierHashes = decisions.Where(d => d.Decision == OfficialSaveDecisionKind.SaveProgress && d.SessionElapsedTime < elapsed)
            .Select(d => d.SaveSha256).OfType<string>().ToImmutableArray();
        return new(sha, elapsed, resumedAt, earlierHashes);
    }

    private static bool VerifySaveContent(LmuSaveScanResult scan, OfficialSaveMatchRecord match)
    {
        var entry = scan.Entries.SingleOrDefault(e => string.Equals(e.Name, match.MatchedName, StringComparison.OrdinalIgnoreCase)
            && e.Sha256 == match.MatchedSha256 && e.Length == match.MatchedLength);
        if (entry is null) return false;
        try
        {
            var bytes = File.ReadAllBytes(entry.AbsolutePath);
            return bytes.LongLength == entry.Length
                && string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), entry.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static (OfficialObservedFacts Observed, RealSessionObservation Facts)? ReadResultFile(OfficialResultFileRecord file)
    {
        try
        {
            var bytes = File.ReadAllBytes(file.AbsolutePath);
            if (bytes.LongLength != file.Length
                || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                return null;
            var xml = LmuResultParser.ReadXml(bytes);
            return (OfficialEvidenceFactsReader.Read(xml), RealSessionFactsReader.Read(xml, file.Sha256, file.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
            or FormatException or ArgumentException) { return null; }
    }

    private static OfficialResultScan ScanResultFiles(string? root)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(root)) return new(false, root ?? string.Empty, [], ["MissingRoot"]);
        string full;
        try { full = Path.GetFullPath(root); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(false, root, [], ["InvalidRoot"]); }
        if (!Directory.Exists(full)) return new(false, full, [], ["MissingRoot"]);
        string[] names;
        try { names = Directory.GetFiles(full, "*.xml", SearchOption.TopDirectoryOnly)
            .OrderBy(n => Path.GetFileName(n), StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(false, full, [], ["IoError"]); }

        var files = ImmutableArray.CreateBuilder<OfficialResultFileRecord>();
        foreach (var path in names)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxResultBytes) { issues.Add("FileTooLargeOrEmpty"); continue; }
                var bytes = File.ReadAllBytes(path);
                var after = new FileInfo(path);
                if (after.Length != info.Length || after.LastWriteTimeUtc != info.LastWriteTimeUtc)
                { issues.Add("FileChangedDuringScan"); continue; }
                files.Add(new OfficialResultFileRecord(Path.GetFileName(path), path,
                    Convert.ToHexString(SHA256.HashData(bytes)), bytes.LongLength,
                    new DateTimeOffset(after.LastWriteTimeUtc.ToUniversalTime())));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { issues.Add("IoError"); }
        }
        string[] afterNames;
        try { afterNames = Directory.GetFiles(full, "*.xml", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { issues.Add("IoError"); afterNames = []; }
        if (!names.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(afterNames.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)))
            issues.Add("SetChangedDuringScan");
        return new(issues.Count == 0, full, files.ToImmutable(), issues.Distinct().Order(StringComparer.Ordinal).ToImmutableArray());
    }

    private static bool TryRequireEligibility(OfficialCareerSnapshot snapshot, AttemptId attemptId,
        out OfficialAttemptBinding binding, out OfficialRunExecution execution, out string reason)
    {
        binding = null!;
        execution = null!;
        reason = string.Empty;
        if (snapshot.ActiveBinding is not { } found || found.AttemptId != attemptId)
        { reason = "The active binding does not match the requested attempt."; return false; }
        binding = found;
        if (snapshot.ActiveExecution is not { } run || run.AttemptId != attemptId || run.Eligibility is null)
        { reason = "The execution has no frozen S3 eligibility; legacy executions cannot gain one."; return false; }
        execution = run;
        return true;
    }

    private static OfficialSaveRefreshRecord? FindRefresh(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Finality?.Refreshes.SingleOrDefault(r => r.RequestId == requestId);

    private static OfficialSaveDecisionRecord? FindDecision(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Finality?.SaveDecisions.SingleOrDefault(r => r.RequestId == requestId);

    private static OfficialResumeObservationRecord? FindObservation(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Finality?.Observations.SingleOrDefault(r => r.RequestId == requestId);

    private static OfficialResumeBranchRecord? FindBranch(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Finality?.Branches.SingleOrDefault(r => r.RequestId == requestId);

    private static OfficialNormalFinalityRecord? FindFinality(OfficialCareerSnapshot snapshot, Guid requestId) =>
        snapshot.Finality?.Finalities.SingleOrDefault(r => r.RequestId == requestId);

    private async Task<OfficialCareerSnapshot> LoadAsync(CareerId careerId, CancellationToken ct) =>
        await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
        ?? throw Invalid("The formal career does not exist.");

    private DateTime UtcNow()
    {
        var now = (utcNow ?? (() => DateTime.UtcNow))();
        if (now.Kind != DateTimeKind.Utc) throw Invalid("S3 timestamps must be UTC.");
        return now;
    }

    private string ArchivePath(string runId, string sha256) =>
        evidence.ArchivePathFor(runId, sha256);

    private static OfficialSaveRefreshResult AppliedRefresh(OfficialSaveRefreshRecord record, long revision) =>
        new(OfficialFinalityStatus.Applied, record.Matches.Any(m => m.CanSaveProgress)
                ? "Save refresh stored; a unique save candidate is available."
                : record.Matches.Any(m => m.CanConfirmFinalDnf)
                    ? "Save refresh stored; no save candidate is available."
                    : "Save refresh stored; no save action is available.",
            record.RefreshId, revision, View(record));

    private static OfficialSaveRefreshResult ReplayedRefresh(OfficialSaveRefreshRecord record, long revision) =>
        new(OfficialFinalityStatus.Replayed, "The refresh RequestId already has this exact receipt.",
            record.RefreshId, revision, View(record));

    private static ImmutableArray<OfficialSaveSessionView> View(OfficialSaveRefreshRecord record) =>
        record.Matches.Select(m => new OfficialSaveSessionView(m.SessionId, m.Kind, m.Outcome, m.Reason,
            m.CanSaveProgress, m.CanConfirmFinalDnf, m.MatchedName, m.MatchedSha256, m.SessionElapsedTime)).ToImmutableArray();

    private static OfficialSaveRefreshResult BlockedRefresh(string reason, long revision) =>
        new(OfficialFinalityStatus.Blocked, reason, null, revision, []);

    private static OfficialSaveDecisionResult AppliedDecision(OfficialSaveDecisionRecord record, long revision) =>
        new(OfficialFinalityStatus.Applied, record.Decision == OfficialSaveDecisionKind.SaveProgress
                ? "SaveProgress recorded; the attempt is paused by reference only (no load is promised)."
                : "FinalDnf confirmed for this attempt; no safety facts or rewards were written.",
            record.DecisionId, record.Decision, record.RefreshId, revision);

    private static OfficialSaveDecisionResult ReplayedDecision(OfficialSaveDecisionRecord record, long revision) =>
        new(OfficialFinalityStatus.Replayed, "The decision RequestId already has this exact receipt.",
            record.DecisionId, record.Decision, record.RefreshId, revision);

    private static OfficialSaveDecisionResult BlockedDecision(string reason, long revision) =>
        new(OfficialFinalityStatus.Blocked, reason, null, null, null, revision);

    private static OfficialResumeObservationResult AppliedObservation(OfficialResumeObservationRecord record, long revision) =>
        new(OfficialFinalityStatus.Applied, "Resume observation baseline frozen; no save was loaded.",
            record.ObservationId, record.ResultsRoot, record.StartedAtUtc, revision);

    private static OfficialResumeObservationResult ReplayedObservation(OfficialResumeObservationRecord record, long revision) =>
        new(OfficialFinalityStatus.Replayed, "The observation RequestId already has this exact receipt.",
            record.ObservationId, record.ResultsRoot, record.StartedAtUtc, revision);

    private static OfficialResumeObservationResult BlockedObservation(string reason, long revision) =>
        new(OfficialFinalityStatus.Blocked, reason, null, null, null, revision);

    private static OfficialResumeCaptureResult AppliedCapture(OfficialResumeBranchRecord record, long revision) =>
        new(OfficialFinalityStatus.Applied, "Selected resume branch captured and merged; finality is still separate.",
            record.BranchId, record.DerivationDigest, record.LeafSha256, record.SafetyFactsReady,
            record.Evidence.Length, revision);

    private static OfficialResumeCaptureResult ReplayedCapture(OfficialResumeBranchRecord record, long revision) =>
        new(OfficialFinalityStatus.Replayed, "The capture RequestId already has this exact receipt.",
            record.BranchId, record.DerivationDigest, record.LeafSha256, record.SafetyFactsReady,
            record.Evidence.Length, revision);

    private static OfficialResumeCaptureResult BlockedCapture(string reason, long revision) =>
        new(OfficialFinalityStatus.Blocked, reason, null, null, null, false, 0, revision);

    private static OfficialNormalFinalityResult AppliedFinality(OfficialNormalFinalityRecord record, long revision) =>
        new(OfficialFinalityStatus.Applied, "Normal finality stored; no ledger, reward or activity change was made.",
            record.FinalityId, record.EvidenceSha256, record.FinishStatus, record.FromResumeBranch,
            record.SafetyFactsReady, revision);

    private static OfficialNormalFinalityResult ReplayedFinality(OfficialNormalFinalityRecord record, long revision) =>
        new(OfficialFinalityStatus.Replayed, "The finality RequestId already has this exact receipt.",
            record.FinalityId, record.EvidenceSha256, record.FinishStatus, record.FromResumeBranch,
            record.SafetyFactsReady, revision);

    private static OfficialNormalFinalityResult BlockedFinality(string reason, long revision) =>
        new(OfficialFinalityStatus.Blocked, reason, null, null, null, false, false, revision);

    private static OfficialPersistenceException Invalid(string message) =>
        new(OfficialPersistenceError.InvalidInput, message);

    private readonly record struct CandidateResult(
        OfficialResultFileRecord File,
        RealSessionObservation Facts,
        OfficialObservedFacts Observed);

    /// <summary>Holds verified archive handles through the atomic state commit, then releases them.</summary>
    private sealed class LeaseScope : IDisposable
    {
        private readonly List<LmuVerifiedArchive> _leases = [];
        public void Add(LmuVerifiedArchive lease) => _leases.Add(lease);
        public void Dispose()
        {
            foreach (var lease in _leases) lease.Dispose();
            _leases.Clear();
        }
    }
}
