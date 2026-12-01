using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Settlement;

/// <summary>
/// Infrastructure entry point, not registered in the production UI until authored content and
/// settlement gates are ready. The caller supplies resolved LMU asset IDs explicitly; a display
/// venue is never converted into an asset ID. Starting twice is refused, not treated as a retry.
/// </summary>
public sealed partial class OfficialRunService(OfficialCareerStore careers, LmuAutomationCoordinator coordinator,
    LmuRunStore runs, Func<DateTime>? utcNow = null)
{
    internal bool ManualResultChecks => coordinator.ManualResultChecks;
    internal bool IsConfiguring => coordinator.Current?.Status is LmuRunStatus.Created or LmuRunStatus.Launching or LmuRunStatus.SettingUp;
    internal Task<string?> PrepareSeasonAsync(string season, CancellationToken ct) =>
        coordinator.PrepareSeasonAsync(season, ct);

    internal Task StopMonitoringForAttemptCloseAsync(string runId, CancellationToken ct) =>
        coordinator.StopMonitoringForAttemptCloseAsync(runId, ct);

    internal Task<T> WithAttemptCloseLeaseAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        coordinator.WithOperationLeaseAsync(action, ct);

    internal Task ReleaseClosedAttemptAsync(string runId, CancellationToken ct) =>
        runs.ReleaseClosedAttemptAsync(runId, ct);

    internal Task DiscardFailedRunAsync(string runId, CancellationToken ct) =>
        coordinator.DiscardFailedRunAsync(runId, ct);

    internal async Task RecoverRunCopyAsync(CancellationToken ct)
    {
        try
        {
            await coordinator.WithOperationLeaseAsync(async token =>
            {
                var run = await runs.LoadAsync(token).ConfigureAwait(false);
                var snapshots = await careers.LoadAllAsync(token).ConfigureAwait(false);
                if (run is not null && !snapshots.Any(s => s.ActiveExecution?.RunId == run.RunId))
                {
                    if (run.Sessions.Any(session => session.Evidence is not null || session.Result is not null))
                        await runs.ReleaseClosedAttemptAsync(run.RunId, token).ConfigureAwait(false);
                    else
                        await coordinator.DiscardFailedRunAsync(run.RunId, token).ConfigureAwait(false);
                }
                if (snapshots.FirstOrDefault(s => s.ActiveExecution is not null) is { } active)
                    await RestoreMissingRunCopyUnderLeaseAsync(active.Career.Id, active.ActiveBinding?.AttemptId, token).ConfigureAwait(false);
                await coordinator.RefreshCurrentUnderLeaseAsync(token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (LmuAutomationPreAdmissionException) { }
    }

    public async Task<LmuRun> StartAsync(CareerId careerId, AttemptId attemptId,
        LmuWeekendSetupRequest request, bool launchIfNotRunning, long expectedRevision, CancellationToken ct = default)
    {
        var errors = LmuSimulatorBridge.Validate(request);
        if (errors.Count != 0) throw Invalid(string.Join(" ", errors));
        // Copy every nested list before awaiting the global store lock.
        var setup = OfficialRunSetup.Capture(request);
        var execution = await careers.MutateAsync(careerId, expectedRevision, (current, _) =>
        {
            var binding = RequireBinding(current, attemptId);
            if (current.ActiveExecution is not null)
                throw Conflict("This attempt already reserved a dispatch. Reconcile or resume monitoring; do not reload.");
            OfficialCareerStore.ValidateSetup(binding, setup);
            var now = (utcNow ?? (() => DateTime.UtcNow))();
            if (now.Kind != DateTimeKind.Utc || now < binding.BoundAtUtc)
                throw Invalid("Execution intent requires a UTC time not earlier than binding.");
            var reserved = new OfficialRunExecution(attemptId, Guid.NewGuid().ToString("N"), now, setup,
                OfficialCareerStore.PayloadFingerprint(setup), launchIfNotRunning, null);
            var career = current.Career with
            {
                Participation = current.Career.Participation.SetItem(binding.EventId, ParticipationState.InProgress),
                Stages = current.Career.Stages.SetItem(binding.StageId, new StageRecord(ParticipationState.InProgress, ResultState.None))
            };
            return (current with { Career = career, ActiveExecution = reserved, Revision = checked(current.Revision + 1) }, reserved);
        }, ct).ConfigureAwait(false);

        // Never retry this call automatically, including failures before a latest run exists. The
        // intent survives process death, cancellation and ambiguous commits with the SAME SessionIds.
        return await coordinator.StartBoundAsync(execution.RunId, setup.ToRequest(), launchIfNotRunning,
            (run, token) => CaptureAsync(careerId, attemptId, execution.RunId, run, token), ct).ConfigureAwait(false);
    }

    public Task<LmuRun> StartEligibleAsync(CareerId careerId, AttemptId attemptId,
        LmuWeekendSetupRequest request, OfficialExecutionControl control, bool launchIfNotRunning,
        long expectedRevision, CancellationToken ct = default) =>
        StartEligibleCoreAsync(careerId, attemptId, request, control, launchIfNotRunning,
            expectedRevision, null, null, ct);

    /// <summary>Internal atomic admission/correlation seam used by the coordinator. Public callers
    /// cannot mint persisted operation or availability records.</summary>
    internal Task<LmuRun> StartEligibleWithAdmissionAsync(CareerId careerId, AttemptId attemptId,
        LmuWeekendSetupRequest request, OfficialExecutionControl control, bool launchIfNotRunning,
        long expectedRevision, OfficialOperationRecord operation, OfficialAdmissionRecord admission,
        CancellationToken ct = default) =>
        StartEligibleCoreAsync(careerId, attemptId, request, control, launchIfNotRunning,
            expectedRevision, operation, admission, ct);

    private async Task<LmuRun> StartEligibleCoreAsync(CareerId careerId, AttemptId attemptId,
        LmuWeekendSetupRequest request, OfficialExecutionControl control, bool launchIfNotRunning,
        long expectedRevision, OfficialOperationRecord? operation, OfficialAdmissionRecord? admission,
        CancellationToken ct)
    {
        var errors = LmuSimulatorBridge.Validate(request);
        if (errors.Count != 0) throw Invalid(string.Join(" ", errors));
        ValidateControl(control);
        var setup = OfficialRunSetup.Capture(request);
        var controlCopy = control with { Sessions = control.Sessions.ToImmutableArray() };
        var execution = await careers.MutateAsync(careerId, expectedRevision, (current, _) =>
        {
            var binding = RequireBinding(current, attemptId);
            if (current.ActiveExecution is not null)
                throw Conflict("This attempt already reserved a dispatch. Reconcile or resume monitoring; do not reload.");
            OfficialCareerStore.ValidateSetup(binding, setup);
            if (!controlCopy.Sessions.Select(s => s.Kind).Order()
                .SequenceEqual(binding.Sessions.Select(s => s.Kind).Order()))
                throw Invalid("The frozen save mapping must cover exactly the bound scoring sessions.");
            if (admission is not null
                && (admission.Purpose != "PreDispatchRecheck"
                    || admission.CareerId != careerId || admission.AttemptId != attemptId
                    || admission.EventId != binding.EventId
                    || admission.ContentSha256 != binding.ContentSha256
                    || admission.SeasonId != setup.Season
                    || admission.TrackAssetId != setup.TrackAssetId
                    || admission.CarAssetId != setup.CarAssetId
                    || binding.Content.Ownership.Cars.Length != 1
                    || binding.Content.Ownership.Cars[0] != setup.CarAssetId
                    || DateTimeOffset.UtcNow < admission.CapturedAtUtc
                    || DateTimeOffset.UtcNow - admission.CapturedAtUtc > TimeSpan.FromMinutes(2)))
                throw Conflict("The dispatch admission proof is stale, mismatched or no longer fresh at commit.");
            var requestedAt = (utcNow ?? (() => DateTime.UtcNow))();
            if (requestedAt.Kind != DateTimeKind.Utc || requestedAt < binding.BoundAtUtc)
                throw Invalid("Execution intent requires a UTC time not earlier than binding.");
            // The baseline scan happens inside the same reservation mutation, so no other writer can
            // persist a different execution intent between the scan and the atomic snapshot write.
            var scan = LmuSaveScanner.Scan(controlCopy.SaveRoot);
            var baseline = CaptureBaseline(scan);
            if (baseline.CapturedAtUtc.UtcDateTime > requestedAt)
                requestedAt = baseline.CapturedAtUtc.UtcDateTime;
            var eligibility = BuildEligibility(controlCopy, baseline);
            var reserved = new OfficialRunExecution(attemptId, Guid.NewGuid().ToString("N"), requestedAt, setup,
                OfficialCareerStore.PayloadFingerprint(setup), launchIfNotRunning, null, eligibility);
            var career = current.Career with
            {
                Participation = current.Career.Participation.SetItem(binding.EventId, ParticipationState.InProgress),
                Stages = current.Career.Stages.SetItem(binding.StageId, new StageRecord(ParticipationState.InProgress, ResultState.None))
            };
            var verified = current.Verified;
            if (operation is not null || admission is not null)
            {
                verified ??= new OfficialVerifiedState(OfficialVerifiedVersions.Envelope, [], [], []);
                if (operation is not null)
                    verified = verified with { Operations = (verified.Operations ?? []).Add(operation) };
                if (admission is not null)
                    verified = verified with { Admissions = (verified.Admissions ?? []).Add(admission) };
            }
            return (current with
            {
                Career = career,
                ActiveExecution = reserved,
                Verified = verified,
                Revision = checked(current.Revision + 1)
            }, reserved);
        }, ct).ConfigureAwait(false);

        return await coordinator.StartBoundAsync(execution.RunId, setup.ToRequest(), launchIfNotRunning,
            (run, token) => CaptureAsync(careerId, attemptId, execution.RunId, run, token), ct).ConfigureAwait(false);
    }

    private static void ValidateControl(OfficialExecutionControl control)
    {
        if (control is null || !Path.IsPathFullyQualified(control.SaveRoot)
            || string.IsNullOrWhiteSpace(control.MappingProfileVersion)
            || string.IsNullOrWhiteSpace(control.FrozenConfigDigest)
            || string.IsNullOrWhiteSpace(control.ExpectedPlayerName)
            || string.IsNullOrWhiteSpace(control.ExpectedVehicleFile)
            || control.Sessions.IsDefaultOrEmpty
            || control.Sessions.Select(s => s.Kind).Distinct().Count() != control.Sessions.Length
            || control.Sessions.Any(s => s.Kind is not (SessionKind.Qualifying or SessionKind.Race)
                || string.IsNullOrWhiteSpace(s.ExpectedScene)
                || string.IsNullOrWhiteSpace(s.ExpectedPlayerVehicleDisplay)
                || !double.IsFinite(s.ExpectedDurationMinutes) || s.ExpectedDurationMinutes <= 0
                || s.ExpectedCarAssetId is { Length: 0 }))
            throw Invalid("Explicit save root, mapping profile, player identity and one duration per scored session are required.");
        if (control.Layout is { } layout
            && (string.IsNullOrWhiteSpace(layout.LayoutKey) || layout.TurnCount <= 0
                || string.IsNullOrWhiteSpace(layout.Source) || string.IsNullOrWhiteSpace(layout.RulesVersion)
                || string.IsNullOrWhiteSpace(layout.RequiredTrackData) || layout.TrackAssetId is { Length: 0 }))
            throw Invalid("An explicit layout mapping requires key, turns, source, rules version and TrackData.");
    }

    private static OfficialSaveBaselineRecord CaptureBaseline(LmuSaveScanResult scan)
    {
        var complete = LmuSaveScanner.TryCreateBaseline(scan, out var baseline, out var baselineIssues);
        var issueCodes = scan.Issues.Select(i => i.Kind.ToString())
            .Concat(baselineIssues.Select(i => i.Kind.ToString()))
            .Distinct().Order(StringComparer.Ordinal).ToImmutableArray();
        var entries = (baseline?.Entries ?? scan.Entries.Select(e => new LmuSaveBaselineEntry(
                e.Name, e.Category, e.AbsolutePath, e.Sha256, e.Length, e.LastWriteTimeUtc)))
            .Select(e => new OfficialSaveBaselineEntryRecord(e.Name, e.Category.ToString(), e.AbsolutePath,
                e.Sha256, e.Length, e.LastWriteTimeUtc))
            .OrderBy(e => e.Category, StringComparer.Ordinal)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
        return new OfficialSaveBaselineRecord(scan.RootPath, scan.CompletedAtUtc, entries, scan.SetDigest,
            LmuSaveVersions.RulesVersion, complete, issueCodes);
    }

    private static OfficialExecutionEligibility BuildEligibility(OfficialExecutionControl control,
        OfficialSaveBaselineRecord baseline)
    {
        var eligibility = new OfficialExecutionEligibility(
            OfficialFinalityVersions.ProtocolVersion, control.SaveRoot, control.MappingProfileVersion,
            control.FrozenConfigDigest, control.ExpectedPlayerName, control.ExpectedVehicleFile, baseline,
            control.Sessions.OrderBy(s => s.Kind).ToImmutableArray(), control.Layout, string.Empty);
        return eligibility with { Fingerprint = OfficialFinalityFingerprints.Eligibility(eligibility) };
    }

    public async Task<LmuRun> ResumeMonitoringAsync(CareerId careerId, AttemptId attemptId, CancellationToken ct = default)
    {
        var current = await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw Invalid("Formal career does not exist.");
        var binding = RequireBinding(current, attemptId);
        var execution = current.ActiveExecution ?? throw Conflict("No execution is linked to this attempt.");
        var raceAfterResumedQualifying = execution.ResumeLoad is { } load
            && binding.Sessions.Any(s => s.SessionId == load.SessionId && s.Kind == SessionKind.Qualifying)
            && current.Finality?.IsCurrentLoad(load) == true && current.Finality.CurrentBranchFor(load.SessionId) is not null
                ? load : null;
        return await coordinator.ResumeBoundMonitoringAsync(execution.RunId,
            (run, token) => CaptureAsync(careerId, attemptId, execution.RunId, run, token,
                strictResume: true, confirmedResume: raceAfterResumedQualifying),
            ct, raceAfterResumedQualifying?.LoadWindow).ConfigureAwait(false);
    }

    /// <summary>Read-only observations, not an atomic cursor and not authorization to resume/load.
    /// The actual resume repeats identity checks under both operation and snapshot locks.</summary>
    public async Task<OfficialRunReconciliation> ReconcileAsync(CareerId careerId, CancellationToken ct = default)
    {
        var snapshot = await ReconcileSnapshotAsync(careerId, ct).ConfigureAwait(false);
        return snapshot.Reconciliation;
    }

    /// <summary>One coherent career/run pair for observation callers. The returned outcome is
    /// derived from exactly the <see cref="Career"/> and <see cref="Run"/> instances returned here;
    /// a later run promotion cannot be mixed into this observation.</summary>
    internal async Task<OfficialRunReconciliationSnapshot> ReconcileSnapshotAsync(
        CareerId careerId, CancellationToken ct = default)
    {
        var current = await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw Invalid("Formal career does not exist.");
        if (current.ActiveExecution is not { } execution)
            return new(current, new(OfficialReconciliationStatus.NoExecution, null), null);
        var latest = await runs.LoadAsync(ct).ConfigureAwait(false);
        if (latest is null)
            return new(current, new(OfficialReconciliationStatus.RunMissing, execution), null);
        var status = latest.RunId != execution.RunId
            ? execution.Checkpoint?.Sessions.Any(s => s.Evidence is not null) == true
                ? OfficialReconciliationStatus.CandidateRetained
                : OfficialReconciliationStatus.LatestRunReplaced
            : execution.Setup.Matches(latest.Request)
                && CheckpointIdentityMatches(execution.Checkpoint, latest)
                && TerminalStatusMatches(execution.Checkpoint, latest.Status)
                && RetainedCandidatesMatch(execution.Checkpoint, BuildCheckpoint(current.ActiveBinding!, latest))
                ? OfficialReconciliationStatus.LinkedRunAvailable
                : OfficialReconciliationStatus.IdentityConflict;
        return new(current, new(status, execution), latest);
    }

    private async Task CaptureAsync(CareerId careerId, AttemptId attemptId, string expectedRunId, LmuRun run, CancellationToken ct,
        bool strictResume = false, OfficialConfirmedSaveLoad? confirmedResume = null)
    {
        var conflict = await careers.MutateAsync(careerId, null, (current, _) =>
        {
            var binding = RequireBinding(current, attemptId);
            var execution = current.ActiveExecution ?? throw Conflict("The dispatch intent is missing.");
            if (execution.RunId != expectedRunId || run.RunId != expectedRunId || !execution.Setup.Matches(run.Request)
                || !CheckpointIdentityMatches(execution.Checkpoint, run, allowStaleTrackNames: !strictResume))
                throw Conflict("Run identity/configuration differs from the frozen dispatch; no adoption is allowed.");
            if (confirmedResume is not null && (execution.ResumeLoad != confirmedResume
                || current.Finality?.IsCurrentLoad(confirmedResume) != true))
                throw Conflict("The confirmed reload changed while checking this weekend's results.");
            if (!TerminalStatusMatches(execution.Checkpoint, run.Status)
                && !CanRetainConfirmedContinuation(current, run, confirmedResume))
                throw Conflict("The stored run is terminal; result observation cannot reopen it without a verified continuation.");
            var checkpoint = BuildCheckpoint(binding, run);
            if (execution.NativeSessionId is { } storedNative && run.NativeSessionId != storedNative)
                throw Conflict("The native weekend differs from the persisted attempt; no adoption is allowed.");
            if (run.NativeSessionId is { } nativeId && current.Verified?.CompletedAttempts.Any(
                    audit => audit.AttemptId != attemptId && audit.OriginalExecution.NativeSessionId == nativeId) == true)
                throw Conflict("This native weekend already belongs to a completed attempt; it cannot be rebound.");
            if (run.NativeSessionId is { } closedNative && current.Verified?.ClosedAttempts?.Any(
                    audit => audit.AttemptId != attemptId && audit.OriginalExecution?.NativeSessionId == closedNative) == true)
                throw Conflict("This native weekend belongs to a preserved closed attempt; it cannot be rebound.");
            // Freeze original cases before considering incoming variants. A new XML for the same
            // SessionId must be quarantined, never replace the checkpoint being reviewed.
            var reviews = execution.Checkpoint is { } original
                ? OfficialReviewCapture.Capture(current.Reviews, binding, execution, original) : current.Reviews;
            var incomingReviews = OfficialReviewCapture.Capture(reviews, binding, execution, checkpoint);
            if (incomingReviews.Any(r => r.Conflicts.Length > 0)
                && OfficialCareerStore.PayloadFingerprint(incomingReviews) != OfficialCareerStore.PayloadFingerprint(reviews))
                return (current with { Reviews = incomingReviews, Revision = checked(current.Revision + 1) }, true);
            reviews = incomingReviews;
            if (strictResume && !RetainedCandidatesMatch(execution.Checkpoint, checkpoint))
                throw Conflict("Latest run has lost or changed retained candidates; monitoring requires reconciliation.");
            if (execution.Checkpoint is { } retained)
            {
                var candidates = checkpoint.Sessions.ToDictionary(s => s.Kind);
                foreach (var candidate in retained.Sessions.Where(s => s.Status == LmuRunSessionStatus.Collected))
                {
                    if (candidates.TryGetValue(candidate.Kind, out var incoming) && incoming.Status == LmuRunSessionStatus.Collected
                        && CandidateFingerprint(candidate) != CandidateFingerprint(incoming))
                        throw Conflict("A fixed SessionId already has different candidate evidence; no silent replacement is allowed.");
                    candidates[candidate.Kind] = candidate;
                }
                // Cleanup may be based on a stale latest file after its own write failed. Never let
                // that erase an already authoritative evidence reference or resolved track identity.
                checkpoint = checkpoint with
                {
                    Sessions = candidates.Values.OrderBy(s => s.Kind).ToImmutableArray(),
                    ExpectedTrackNames = checkpoint.ExpectedTrackNames.IsEmpty ? retained.ExpectedTrackNames : checkpoint.ExpectedTrackNames
                };
            }
            if (execution.Checkpoint is { } previous
                && OfficialCareerStore.PayloadFingerprint(previous) == OfficialCareerStore.PayloadFingerprint(checkpoint)
                && OfficialCareerStore.PayloadFingerprint(reviews) == OfficialCareerStore.PayloadFingerprint(current.Reviews))
                return (current, false);
            var next = execution with { Checkpoint = checkpoint, NativeSessionId = execution.NativeSessionId ?? run.NativeSessionId };
            return (current with { ActiveExecution = next, Reviews = reviews, Revision = checked(current.Revision + 1) }, false);
        }, ct).ConfigureAwait(false);
        if (conflict) throw Conflict("Conflicting evidence retained for adjudication; original candidate was not replaced.");
    }

    private static OfficialRunCheckpoint BuildCheckpoint(OfficialAttemptBinding binding, LmuRun run) => new(
        run.Status, run.CreatedAtUtc, run.NotBeforeUtc, run.InstallDirectory!, run.ResultsRoot!,
        run.ExpectedTrackNames.ToImmutableArray(),
        run.Sessions.Select(s => new OfficialRunCandidate(
            binding.Sessions.SingleOrDefault(b => b.Kind == s.Kind)?.SessionId, s.Kind, s.Status, s.Evidence,
            s.Result is { } result ? new OfficialCandidateResult(result.FinishPosition, result.DidNotFinish,
                result.IncidentCount, result.Laps.ToImmutableArray()) : null,
             s.PostChecks.ToImmutableArray(), s.Reason)).ToImmutableArray(), run.Detail, run.NativeSessionId, run.NativeLoadWindow);

    private static bool RetainedCandidatesMatch(OfficialRunCheckpoint? retained, OfficialRunCheckpoint incoming) =>
        retained is null || retained.Sessions.Where(s => s.Status == LmuRunSessionStatus.Collected).All(old =>
            incoming.Sessions.Any(next => next.Kind == old.Kind
                && CandidateFingerprint(next) == CandidateFingerprint(old)));

    private static string CandidateFingerprint(OfficialRunCandidate candidate) => OfficialCareerStore.PayloadFingerprint(new
    {
        candidate.SessionId, candidate.Kind, candidate.Status,
        Evidence = candidate.Evidence is { } archive ? OfficialReviewCapture.EvidenceFingerprint(archive) : null,
        candidate.Result, candidate.PostChecks, candidate.Reason
    });

    private static bool CheckpointIdentityMatches(OfficialRunCheckpoint? checkpoint, LmuRun run, bool allowStaleTrackNames = false) =>
        checkpoint is null || (checkpoint.CreatedAtUtc == run.CreatedAtUtc && checkpoint.NotBeforeUtc == run.NotBeforeUtc
            && (checkpoint.NativeSessionId is null || checkpoint.NativeSessionId == run.NativeSessionId)
            && (checkpoint.NativeLoadWindow is null || checkpoint.NativeLoadWindow == run.NativeLoadWindow)
            && checkpoint.InstallDirectory == run.InstallDirectory && checkpoint.ResultsRoot == run.ResultsRoot
            && (checkpoint.ExpectedTrackNames.IsEmpty || checkpoint.ExpectedTrackNames.SequenceEqual(run.ExpectedTrackNames)
                || (allowStaleTrackNames && run.ExpectedTrackNames.Count == 0)));

    // A failed latest-file promotion cannot revoke an authoritative terminal decision. In
    // particular, Interrupted/AwaitingResult in latest must not resurrect an abandoned attempt.
    private static bool TerminalStatusMatches(OfficialRunCheckpoint? checkpoint, LmuRunStatus incoming) =>
        checkpoint?.Status is not (LmuRunStatus.Abandoned or LmuRunStatus.Failed
            or LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview) || checkpoint.Status == incoming;

    private static OfficialAttemptBinding RequireBinding(OfficialCareerSnapshot snapshot, AttemptId attemptId) =>
        snapshot.ActiveBinding is { } binding && binding.AttemptId == attemptId
            ? binding : throw Conflict("This career/attempt has no matching pre-race binding.");

    private static OfficialPersistenceException Invalid(string message) => new(OfficialPersistenceError.InvalidInput, message);
    private static OfficialPersistenceException Conflict(string message) => new(OfficialPersistenceError.Conflict, message);
}

/// <summary>Exact career/run pair used to compute one reconciliation result.</summary>
internal sealed record OfficialRunReconciliationSnapshot(
    OfficialCareerSnapshot Career,
    OfficialRunReconciliation Reconciliation,
    LmuRun? Run);
