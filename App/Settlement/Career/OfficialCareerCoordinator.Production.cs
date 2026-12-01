using System.Security.Cryptography;
using System.Collections.Immutable;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    private readonly IDispatchProfileSource? _profile;
    private readonly ILmuSessionLifecycleObserver _lifecycleObserver;
    private readonly OfficialFinalityService? _finality;
    private readonly OfficialSettlementService? _settlement;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(CareerId, AttemptId), (Guid RequestId, QToRaceLifecycleProof Proof)> _pendingLifecycle = new();

    public async Task<CareerOperationResult> PreDispatchAsync(Guid requestId, CareerId careerId,
        CancellationToken ct = default)
    {
        // Freeze one immutable reviewed profile for the entire dispatch. Missing input causes no HTTP.
        var binding = (await _careers.LoadAsync(careerId, ct).ConfigureAwait(false))?.ActiveBinding;
        var authored = (binding?.EventId ?? DefaultContent?.Definition.Id) is { } eventId
            ? ContentFor(eventId) : null;
        if (authored is null)
            return await BlockedAsync("Official career content is unavailable for the active event.",
                requestId, careerId, binding?.AttemptId, null, ct).ConfigureAwait(false);
        var profile = DispatchProfileFor(authored.Definition.Id);
        if (profile is null)
            return await BlockedAsync(_profile?.Reason ?? "Reviewed dispatch profile is missing.",
                requestId, careerId, null, null, ct).ConfigureAwait(false);
        var car = binding?.Content.Ownership.Cars.SingleOrDefault() ?? authored.Execution.CarAssetId;
        if (car == profile.ReviewedMapping.CarAssetId)
            return await PreDispatchAsync(requestId, careerId, profile.Configuration, ct).ConfigureAwait(false);
        if (!_capabilities.DispatchEnabled)
            return await BlockedAsync("Session start is disabled by the production activation guard.",
                requestId, careerId, binding?.AttemptId, null, ct).ConfigureAwait(false);
        var proof = await _availability.VerifyPreDispatchAsync(
            authored.ForCar(car).CreateAvailabilityRequest(Guid.NewGuid(), "GT3"), ct).ConfigureAwait(false);
        var configuration = proof.IsVerified ? ConfigurationForVehicle(profile, proof.Vehicle) : null;
        return configuration is null
            ? await BlockedAsync("LMU did not provide the bound GT3 vehicle's exact file and display identity.",
                requestId, careerId, binding?.AttemptId, null, ct, proof).ConfigureAwait(false)
            : await PreDispatchAsync(requestId, careerId, configuration, ct).ConfigureAwait(false);
    }

    /// <summary>One native action: pure preflight, enrollment, then an independent immediate
    /// ownership recheck and dispatch. Each durable step retains its own replay identity.</summary>
    public Task<CareerOperationResult> BeginWeekendAsync(Guid requestId, CareerId careerId,
        CancellationToken ct = default) => BeginWeekendCoreAsync(requestId, careerId, null, ct);

    public Task<CareerOperationResult> BeginWeekendAsync(Guid requestId, CareerId careerId,
        string carAssetId, CancellationToken ct = default) => BeginWeekendCoreAsync(requestId, careerId, carAssetId, ct);

    public Task<CareerOperationResult> BeginWeekendAsync(Guid requestId, CareerId careerId,
        EventId eventId, string carAssetId, CancellationToken ct = default) =>
        BeginWeekendCoreAsync(requestId, careerId, carAssetId, ct, eventId);

    private async Task<CareerOperationResult> BeginWeekendCoreAsync(Guid requestId, CareerId careerId,
        string? selectedCar, CancellationToken ct, EventId? eventId = null)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        var enrollmentAttempted = false;
        try
        {
            foreach (var previous in await _careers.LoadAllAsync(ct).ConfigureAwait(false))
                if (previous.ActiveExecution is not null)
                    await RecoverInactiveStartCoreAsync(previous.Career.Id, ct).ConfigureAwait(false);
            await _runs.RecoverRunCopyAsync(ct).ConfigureAwait(false);
            var requestedEventId = eventId;
            var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
            var effectiveEventId = requestedEventId
                ?? snapshot?.Career.ActiveAttempt?.EventId ?? DefaultContent?.Definition.Id;
            var authored = effectiveEventId is { } eventIdValue ? ContentFor(eventIdValue) : null;
            if (authored is null)
                return await BlockedAsync("Select an authored career event and ensure official content is available.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            // No enrollment or HTTP is allowed when production dispatch is disabled.
            if (!_capabilities.DispatchEnabled)
                return await BlockedAsync("Session start is disabled by the production activation guard.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            if (requestId == Guid.Empty)
                return await BlockedAsync("A non-empty RequestId is required.", requestId, careerId, null, null, ct).ConfigureAwait(false);
            if (selectedCar is not null && string.IsNullOrWhiteSpace(selectedCar))
                return await BlockedAsync("Choose a GT3 car before starting.", requestId, careerId, null, null, ct).ConfigureAwait(false);
            var carId = selectedCar ?? authored.Execution.CarAssetId;
            if (selectedCar is null && snapshot?.SeriesPlan is { } planned
                && snapshot.Career.ActiveAttempt is { } plannedAttempt
                && plannedAttempt.EventId == authored.Definition.Id
                && planned.RoundAt(plannedAttempt.NextStageIndex) is { } plannedRound)
                carId = plannedRound.Execution.CarAssetId;
            if (snapshot?.SeriesPlan is { } lockedSeries
                && lockedSeries.EventId == authored.Definition.Id
                && lockedSeries.Rounds[0].SelectedCarAssetId is { } lockedCar
                && !string.Equals(lockedCar, carId, StringComparison.Ordinal))
                return await BlockedAsync(
                    $"This formal series is locked to {lockedCar}. Finish or close it before changing car.",
                    requestId, careerId, snapshot.Career.ActiveAttempt?.Id, null, ct).ConfigureAwait(false);
            if (snapshot?.ActiveBinding is { } activeBinding)
            {
                if (activeBinding.EventId != authored.Definition.Id || activeBinding.Content.Ownership.Cars.Length != 1 || activeBinding.Content.Ownership.Cars[0] != carId)
                    return await BlockedAsync("The active attempt has a different car. Finish it before starting with another vehicle.",
                        requestId, careerId, activeBinding.AttemptId, null, ct).ConfigureAwait(false);
                if (snapshot.ActiveExecution is not null)
                    return new(CareerOperationStatus.Replayed, "The existing frozen execution was retained.", requestId,
                        careerId, activeBinding.AttemptId, null, await LoadAsync(careerId, ct).ConfigureAwait(false));
            }
            var series = authored.Definition.Type == EventType.Championship;
            var stageIndex = snapshot?.Career.ActiveAttempt is { } seriesAttempt
                && seriesAttempt.EventId == authored.Definition.Id ? seriesAttempt.NextStageIndex : 0;
            if (stageIndex < 0 || stageIndex >= authored.Definition.Stages.Count)
                return await BlockedAsync("The active series has no round for its next stage.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            var stageId = snapshot?.SeriesPlan is { } existingSeries
                && existingSeries.EventId == authored.Definition.Id
                ? existingSeries.RoundAt(stageIndex)?.StageId ?? authored.Definition.Stages[stageIndex].Id
                : authored.Definition.Stages[stageIndex].Id;
            EventContent RoundContent(string car) =>
                !series ? authored.ForCar(car)
                : snapshot?.SeriesPlan is { } plan && plan.EventId == authored.Definition.Id
                    ? OfficialSeriesBinding.FrozenContent(plan, stageIndex, car)
                    : authored.ForCar(car).ForStage(stageId);
            var frozenPlan = series && snapshot?.SeriesPlan is { } plan && plan.EventId == authored.Definition.Id
                ? plan : null;
            var profile = frozenPlan is not null
                ? frozenPlan.RoundAt(stageIndex)?.Dispatch
                : DispatchProfileFor(authored.Definition.Id, stageId);
            if (profile is null)
                return await BlockedAsync(frozenPlan is not null
                        ? "The frozen round has no reviewed dispatch mapping; this series cannot start another round."
                        : _profile?.Reason ?? "Reviewed dispatch profile is missing.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            var profileContent = RoundContent(profile.ReviewedMapping.CarAssetId);
            var mapping = profileContent.ResolveExecutionMapping(profile.Configuration.ReviewedMapping);
            if (!mapping.IsReady)
                return await BlockedAsync("Reviewed execution mapping is not ready.",
                    requestId, careerId, null, null, ct, mapping: mapping).ConfigureAwait(false);
            // Validate the track/machine portion before reading the selected native vehicle.
            _ = BuildControl(profile.Configuration, mapping, profileContent);
            var seasonBlock = await _runs.PrepareSeasonAsync(profileContent.Execution.Season, ct).ConfigureAwait(false);
            if (seasonBlock is not null)
                return await BlockedAsync(seasonBlock, requestId, careerId, null, null, ct).ConfigureAwait(false);
            var content = RoundContent(carId);
            var configuration = profile.Configuration;
            if (selectedCar is not null)
            {
                var proof = await _availability.VerifyEnrollmentAsync(
                    content.CreateAvailabilityRequest(Guid.NewGuid(), "GT3"), ct).ConfigureAwait(false);
                var selectedConfiguration = ExactVerified(proof, carId, content) ? ConfigurationForVehicle(profile, proof.Vehicle) : null;
                if (selectedConfiguration is null)
                    return await BlockedAsync("LMU did not verify an owned GT3 from this season with an exact vehicle file. "
                        + AvailabilityFailureReason(proof), requestId, careerId, null, null, ct, proof).ConfigureAwait(false);
                configuration = selectedConfiguration;
                mapping = content.ResolveExecutionMapping(configuration.ReviewedMapping);
                if (!mapping.IsReady)
                    return await BlockedAsync("The selected vehicle's native mapping is invalid.",
                        requestId, careerId, null, null, ct, proof, mapping).ConfigureAwait(false);
                _ = BuildControl(configuration, mapping, content);
            }
            enrollmentAttempted = true;
            var enrollment = await EnrollCoreAsync(StepRequestId(requestId, "enroll"), careerId, ct, selectedCar, authored).ConfigureAwait(false);
            if (!enrollment.IsSuccess) return enrollment;
            return await PreDispatchCoreAsync(StepRequestId(requestId, "dispatch"), careerId,
                configuration, ct, authored).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (enrollmentAttempted) await DiscardFailedStartCoreAsync(careerId, CancellationToken.None).ConfigureAwait(false);
            }
            finally { _configurationGate.Release(); }
        }
    }

    private static CareerDispatchConfiguration? ConfigurationForVehicle(DispatchProfile profile, LmuAsset? vehicle)
    {
        if (vehicle is null || !vehicle.Owned || string.IsNullOrWhiteSpace(vehicle.Name)
            || string.IsNullOrWhiteSpace(vehicle.VehicleFile)
            || !string.Equals(Path.GetFileNameWithoutExtension(vehicle.VehicleFile), vehicle.Id, StringComparison.OrdinalIgnoreCase))
            return null;
        return profile.Configuration with
        {
            ReviewedMapping = profile.ReviewedMapping with
            {
                CarAssetId = vehicle.Id,
                VehicleFile = Path.GetFileName(vehicle.VehicleFile),
                Provenance = "LMU season-filtered vehicle catalog; " + profile.ReviewedMapping.Provenance
            },
            Sessions = profile.Sessions.Select(session => session with { ExpectedPlayerVehicleDisplay = vehicle.Name }).ToImmutableArray()
        };
    }

    /// <summary>
    /// Resolve one round's exact reviewed mapping from authored round/node mapping or the default
    /// profile for that exact track. The resolved profile is revalidated against this round's
    /// track/layout/sessions and the selected car; null means no frozen dispatch exists and the
    /// first enrollment must be refused without creating an attempt.
    /// </summary>
    private DispatchProfile? ResolveRoundDispatch(EventId eventId, StageId stageId,
        EventContent content, string carId, LmuAsset? vehicle)
    {
        DispatchProfile? dispatch = content.DispatchFor(stageId);
        if (dispatch is null && _content is CareerContentStore store)
            dispatch = store.DispatchFor(eventId, stageId);
        if (dispatch is null && _profile?.Current is { } fallback
            && string.Equals(fallback.ReviewedMapping.TrackAssetId, content.Execution.TrackAssetId,
                StringComparison.Ordinal))
            dispatch = fallback;
        if (dispatch is null) return null;
        if (!string.Equals(dispatch.ReviewedMapping.CarAssetId, carId, StringComparison.Ordinal))
        {
            if (vehicle is null || !vehicle.Owned || string.IsNullOrWhiteSpace(vehicle.Name)
                || string.IsNullOrWhiteSpace(vehicle.VehicleFile)
                || !string.Equals(Path.GetFileNameWithoutExtension(vehicle.VehicleFile), carId,
                    StringComparison.OrdinalIgnoreCase))
                return null;
            dispatch = dispatch with
            {
                ReviewedMapping = dispatch.ReviewedMapping with
                {
                    CarAssetId = carId,
                    VehicleFile = Path.GetFileName(vehicle.VehicleFile),
                    Provenance = "LMU season-filtered vehicle catalog; " + dispatch.ReviewedMapping.Provenance
                },
                Sessions = dispatch.Sessions.Select(session => session with
                {
                    ExpectedPlayerVehicleDisplay = vehicle.Name
                }).ToImmutableArray()
            };
        }
        var mapping = content.ResolveExecutionMapping(dispatch.ReviewedMapping);
        if (!mapping.IsReady) return null;
        try { _ = BuildControl(dispatch.Configuration, mapping, content); }
        catch (OfficialPersistenceException) { return null; }
        return dispatch;
    }

    private async Task<string> CaptureQualifyingEndAsync(CareerId careerId, OfficialAttemptBinding binding,
        LmuLifecycleCapture capture, CancellationToken ct)
    {
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        var execution = snapshot?.ActiveExecution;
        if (execution?.Checkpoint?.Status is not (LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview)
            || execution.Eligibility is null || execution.AttemptId != binding.AttemptId)
            return "Lifecycle recording awaits authoritative collected evidence.";
        var q = binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
        var r = binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
        var proof = capture.BuildProof(new(careerId, binding.AttemptId, q, r, execution.RunId,
            execution.Eligibility.Fingerprint, new DateTimeOffset(DateTime.SpecifyKind(execution.RequestedAtUtc, DateTimeKind.Utc))));
        if (proof.State != QToRaceLifecycleState.Observed)
            return "Lifecycle not observed; settlement remains blocked. " + proof.Reason;
        // Retain the typed proof and independent stable request identity before attempting the write.
        _pendingLifecycle[(careerId, binding.AttemptId)] = (StepRequestId(GuidFromRun(execution.RunId), "q-end"), proof);
        try
        {
            var result = await RecordPendingLifecycleCoreAsync(careerId, binding.AttemptId, ct).ConfigureAwait(false);
            return result.Reason;
        }
        catch (OfficialPersistenceException exception)
        {
            return "Lifecycle proof retained in memory; retry recording in Results. " + exception.Message;
        }
    }

    public bool HasPendingLifecycle(CareerId careerId, AttemptId attemptId)
    {
        return _pendingLifecycle.ContainsKey((careerId, attemptId));
    }

    public async Task<CareerOperationResult> RecordLifecycleAsync(CareerId careerId, AttemptId attemptId,
        CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await RecordPendingLifecycleCoreAsync(careerId, attemptId, ct).ConfigureAwait(false); }
        finally { _configurationGate.Release(); }
    }

    private async Task<CareerOperationResult> RecordPendingLifecycleCoreAsync(CareerId careerId,
        AttemptId attemptId, CancellationToken ct)
    {
        if (!_pendingLifecycle.TryGetValue((careerId, attemptId), out var pending))
            return await BlockedAsync("No retained lifecycle proof. Observation loss on restart cannot authorize rewards.",
                Guid.Empty, careerId, attemptId, null, ct).ConfigureAwait(false);
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput, "The formal career does not exist.");
        var result = await _qualifyingEnds.RecordQualifyingEndAsync(careerId, attemptId,
            pending.Proof.QualifyingSession, pending.RequestId, snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, pending.Proof), ct)
            .ConfigureAwait(false);
        if (result.Status is OfficialQualifyingEndStatus.Applied or OfficialQualifyingEndStatus.Replayed)
            _pendingLifecycle.TryRemove((careerId, attemptId), out _);
        return new(result.Status == OfficialQualifyingEndStatus.Blocked ? CareerOperationStatus.Blocked
                : result.Status == OfficialQualifyingEndStatus.Replayed ? CareerOperationStatus.Replayed : CareerOperationStatus.Succeeded,
            result.Reason, pending.RequestId, careerId, attemptId, pending.Proof.QualifyingSession,
            await LoadAsync(careerId, ct).ConfigureAwait(false), Lifecycle: pending.Proof);
    }

    private async Task<CareerOperationResult> SettleSessionCoreAsync(Guid requestId, CareerId careerId,
        AttemptId attemptId, SessionId sessionId, CancellationToken ct)
    {
        if (!_capabilities.SettlementEnabled || _settlement is null)
            return await BlockedAsync(_capabilities.SettlementDisabledReason, requestId,
                careerId, attemptId, sessionId, ct).ConfigureAwait(false);
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.SyntheticFixture)
            return await BlockedAsync("A non-synthetic formal career is required.", requestId,
                careerId, attemptId, sessionId, ct).ConfigureAwait(false);
        var result = await _settlement.SettleAsync(careerId, attemptId, sessionId,
            requestId, snapshot.Revision, ct).ConfigureAwait(false);
        return new(result.Status == OfficialSettlementStatus.Blocked ? CareerOperationStatus.Blocked
                : result.Status == OfficialSettlementStatus.Replayed ? CareerOperationStatus.Replayed : CareerOperationStatus.Succeeded,
            result.Reason, requestId, careerId, attemptId, sessionId, await LoadAsync(careerId, ct).ConfigureAwait(false));
    }

    /// <summary>Settles a formal weekend. Each finality, qualifying and race step commits
    /// separately and can be retried independently.</summary>
    public async Task<CareerOperationResult> SettleAttemptAsync(Guid requestId, CareerId careerId,
        AttemptId attemptId, CancellationToken ct = default)
    {
        var before = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (_capabilities.SettlementEnabled && before?.ActiveBinding?.AttemptId == attemptId
            && before.ActiveExecution?.Checkpoint?.Status == LmuRunStatus.Failed && _finality is not null)
        {
            try { await _runs.RecoverFailedResultsAsync(careerId, attemptId, _finality.EvidenceStore, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OfficialPersistenceException or LmuPersistenceException or IOException or UnauthorizedAccessException or FormatException)
            {
                return await BlockedAsync("Retry failed: " + ex.Message, requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
            }
        }
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_capabilities.SettlementEnabled || _finality is null || _settlement is null)
                return await BlockedAsync(_capabilities.SettlementDisabledReason, requestId,
                    careerId, attemptId, null, ct).ConfigureAwait(false);
            if (requestId == Guid.Empty)
                return await BlockedAsync("A non-empty RequestId is required.", requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
            var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
            if (snapshot is not null)
            {
                var audits = snapshot.Verified?.CompletedAttempts
                    .Where(a => a.AttemptId == attemptId).ToArray() ?? [];
                if (audits.Length > 0)
                {
                    // A finished attempt (single event or final series round) always replays.
                    if (snapshot.Career.ActiveAttempt?.Id != attemptId)
                        return new(CareerOperationStatus.Replayed,
                            "The attempt already has a terminal audit.", requestId, careerId, attemptId, null,
                            await LoadAsync(careerId, ct).ConfigureAwait(false));
                    // Between series rounds there is nothing bound to settle. Never silently settle
                    // the next round from a stale request.
                    if (snapshot.ActiveBinding is null)
                        return await BlockedAsync(
                            "The series is between rounds; bind the next round before settling.",
                            requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
                }
            }
            if (snapshot is null || snapshot.SyntheticFixture || snapshot.ActiveBinding is not { } binding
                || binding.AttemptId != attemptId
                || binding.Sessions.Select(s => s.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race])
                return await BlockedAsync("The exact active Q+R binding is required.", requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
            if (snapshot.Verified?.CompletedAttempts.Any(a => a.AttemptId == attemptId && a.StageId == binding.StageId) == true)
                return new(CareerOperationStatus.Replayed, "This round already has a terminal audit.", requestId,
                    careerId, attemptId, null, await LoadAsync(careerId, ct).ConfigureAwait(false));
            var q = binding.Sessions[0].SessionId;
            var r = binding.Sessions[1].SessionId;
            // A persisted qualifying FinalDnf is the authority for a round that ended at Q. Do not
            // demand Race normal finality or race settlement; the existing Q settlement path ends
            // the round (final round still evaluates accumulated overall points).
            if (snapshot.Finality?.SaveDecisions.Any(decision =>
                    decision.AttemptId == attemptId && decision.SessionId == q
                    && decision.Decision == OfficialSaveDecisionKind.FinalDnf) == true)
            {
                if (snapshot.Verified?.Receipts.Any(receipt =>
                        receipt.AttemptId == attemptId && receipt.SessionId == q) == true)
                    return new(CareerOperationStatus.Replayed,
                        "The qualifying session already has a settlement receipt.", requestId,
                        careerId, attemptId, q, await LoadAsync(careerId, ct).ConfigureAwait(false));
                return await SettleSessionCoreAsync(StepRequestId(requestId, "settle:" + q.Value),
                    careerId, attemptId, q, ct).ConfigureAwait(false);
            }
            if (snapshot.ActiveExecution?.NativeSessionId is not > 0
                && snapshot.Verified?.QualifyingEnds.Any(e => e.AttemptId == attemptId && e.SessionId == q) != true)
                return await BlockedAsync("The attempt has no persisted native weekend identity (or legacy qualifying proof); unrelated saves are not adopted.",
                    requestId, careerId, attemptId, q, ct).ConfigureAwait(false);
            if (snapshot.Finality?.Finalities.Any(f => f.SessionId == r) != true)
            {
                var finality = await _finality.AssessNormalFinalityAsync(careerId, attemptId, r,
                    StepRequestId(requestId, "race-finality"), snapshot.Revision, ct).ConfigureAwait(false);
                if (finality.Status == OfficialFinalityStatus.Blocked)
                    return await BlockedAsync(finality.Reason, requestId, careerId, attemptId, r, ct).ConfigureAwait(false);
            }
            CareerOperationResult? last = null;
            foreach (var session in new[] { q, r })
            {
                snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
                if (snapshot?.Verified?.Receipts.Any(receipt => receipt.AttemptId == attemptId && receipt.SessionId == session) == true) continue;
                last = await SettleSessionCoreAsync(StepRequestId(requestId, "settle:" + session.Value),
                    careerId, attemptId, session, ct).ConfigureAwait(false);
                if (!last.IsSuccess) return last;
            }
            return last ?? new(CareerOperationStatus.Replayed, "All session settlements already exist.", requestId,
                careerId, attemptId, null, await LoadAsync(careerId, ct).ConfigureAwait(false));
        }
        catch (OfficialPersistenceException exception)
        {
            return await BlockedAsync(exception.Message, requestId, careerId, attemptId, null, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }

    internal static Guid StepRequestId(Guid requestId, string step) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(requestId.ToString("N") + "|" + step)).AsSpan(0, 16));

    private static Guid GuidFromRun(string runId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(runId)).AsSpan(0, 16));
}
