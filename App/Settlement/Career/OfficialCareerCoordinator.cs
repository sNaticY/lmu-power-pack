using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

/// <summary>
/// Authoritative career coordinator. It reads authored file content, projects career state and
/// exposes identifier-only actions. It never probes or launches LMU from construction/projection,
/// never auto-drives, never invents a default event and never accepts a caller-owned ownership bool.
/// </summary>
public sealed partial class OfficialCareerCoordinator
{
    private static readonly TimeSpan AvailabilityMaxAge = TimeSpan.FromMinutes(2);

    private readonly OfficialCareerStore _careers;
    private readonly IOfficialContentSource _content;
    private readonly ILmuAvailabilityVerifier _availability;
    private readonly OfficialRunService _runs;
    private readonly OfficialQualifyingEndService _qualifyingEnds;
    private readonly SemaphoreSlim _configurationGate;
    private readonly CareerCapabilities _capabilities;
    private readonly Dictionary<Guid, (string Fingerprint, CareerOperationResult Result)> _requests = new();

    public OfficialCareerCoordinator(
        OfficialCareerStore careers,
        IOfficialContentSource content,
        ILmuAvailabilityVerifier availability,
        OfficialRunService runs,
        OfficialQualifyingEndService qualifyingEnds,
        SemaphoreSlim? configurationGate = null,
        IDispatchProfileSource? profile = null,
        ILmuSessionLifecycleObserver? lifecycleObserver = null,
        Finality.OfficialFinalityService? finality = null,
        OfficialSettlementService? settlement = null,
        ILmuAttemptActivity? activity = null)
        : this(careers, content, availability, runs, qualifyingEnds,
            CareerCapabilities.Current, configurationGate, profile, lifecycleObserver, finality, settlement, activity)
    {
    }

    /// <summary>Isolated test seam only. Production DI resolves the public constructor and the
    /// central false capability; no UI code can pass a capability bool.</summary>
    internal OfficialCareerCoordinator(
        OfficialCareerStore careers,
        IOfficialContentSource content,
        ILmuAvailabilityVerifier availability,
        OfficialRunService runs,
        OfficialQualifyingEndService qualifyingEnds,
        CareerCapabilities capabilities,
        SemaphoreSlim? configurationGate = null,
        IDispatchProfileSource? profile = null,
        ILmuSessionLifecycleObserver? lifecycleObserver = null,
        Finality.OfficialFinalityService? finality = null,
        OfficialSettlementService? settlement = null,
        ILmuAttemptActivity? activity = null)
    {
        _careers = careers ?? throw new ArgumentNullException(nameof(careers));
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _availability = availability ?? throw new ArgumentNullException(nameof(availability));
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        _qualifyingEnds = qualifyingEnds ?? throw new ArgumentNullException(nameof(qualifyingEnds));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _configurationGate = configurationGate ?? new SemaphoreSlim(1, 1);
        _profile = profile;
        _lifecycleObserver = lifecycleObserver ?? new UnsupportedSessionLifecycleObserver();
        _finality = finality;
        _settlement = settlement;
        _activity = activity ?? LmuAttemptActivityObserver.Default;
    }

    /// <summary>Shared app-controlled serialization point for enrollment and dispatch configuration.</summary>
    public SemaphoreSlim ConfigurationGate => _configurationGate;
    internal bool ManualResultChecks => _runs.ManualResultChecks;

    /// <summary>Pure read projection; no availability probe and no LMU call.</summary>
    public async Task<CareerWorkspace> LoadAsync(CareerId? selected = null, CancellationToken ct = default)
    {
        var availability = _content.Resolve();
        var all = await _careers.LoadAllAsync(ct).ConfigureAwait(false);
        return Project(availability, all, selected);
    }

    /// <summary>Create the real R 2.5 / 0-star formal career with no persisted ownership assets.</summary>
    internal Task<CareerOperationResult> CreateCareerAsync(Guid requestId, CancellationToken ct = default) =>
        CreateCareerCoreAsync(requestId, new CareerEntry("Integration career", 95, "Manual"), ct);

    public Task<CareerOperationResult> CreateCareerAsync(Guid requestId, string name, CancellationToken ct = default)
    {
        var entry = new CareerEntry(name.Trim());
        entry.Validate();
        return CreateCareerCoreAsync(requestId, entry, ct);
    }

    private async Task<CareerOperationResult> CreateCareerCoreAsync(Guid requestId, CareerEntry? entry, CancellationToken ct)
    {
        var context = entry is { IsRated: false }
            ? "create-career|" + OfficialCareerStore.PayloadFingerprint(entry.Name) : "create-career";
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var replay = await TryReplayAsync(requestId, context, null, null, null, ct).ConfigureAwait(false);
            if (replay is not null) return replay;
            var availability = _content.Resolve();
            if (!availability.IsConfigured || availability.IsIntegrationFixture
                || availability.Catalog.Events.Count == 0)
                return Remember(requestId, context, await BlockedAsync(
                    "The formal career content source is not configured (or this is the isolated fixture).",
                    requestId, null, null, null, ct).ConfigureAwait(false));

            var careerId = new CareerId("career-" + requestId.ToString("N"));
            var existing = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
                return Remember(requestId, context, new CareerOperationResult(
                    CareerOperationStatus.Replayed, "The formal career for this request already exists.",
                    requestId, careerId, null, null, workspace));
            }

            if (DefaultContent is not { } initial)
                return Remember(requestId, context, await BlockedAsync(
                    "Official career content is unavailable; create or repair careers.json first.",
                    requestId, null, null, null, ct).ConfigureAwait(false));

            var now = DateTime.UtcNow;
            var creation = new OfficialCareerCreationRecord(
                "official-career-creation-v1", requestId, careerId, initial.ContentVersion,
                initial.RulesVersion, "Manual",
                initial.Execution.Ai.InitialValue, initial.Execution.Ai.EventDelta,
                initial.Execution.Ai.EffectiveValue, initial.Execution.Ai.Minimum,
                initial.Execution.Ai.Maximum, now, string.Empty);
            creation = creation with { Fingerprint = OfficialVerifiedFingerprints.Creation(creation) };
            var operation = new OfficialOperationRecord("official-operation-v1", requestId,
                "CreateCareer", context, careerId, null, now, string.Empty);
            operation = operation with { Fingerprint = OfficialVerifiedFingerprints.Operation(operation) };
            var verified = new OfficialVerifiedState(OfficialVerifiedVersions.Envelope, [], [], [],
                entry?.IsRated == true ? creation : null, [operation], []);
            await _careers.CreateWithVerifiedAsync(careerId, confirmedOwnership: null, verified, ct, entry)
                .ConfigureAwait(false);
            var created = await LoadAsync(careerId, ct).ConfigureAwait(false);
            return Remember(requestId, context, new CareerOperationResult(
                CareerOperationStatus.Succeeded,
                "Formal career created: R 2.5, 0 stars. Complete placement or confirm manual initial AI.",
                requestId, careerId, null, null, created));
        }
        catch (OfficialPersistenceException exception)
        {
            // The write may have committed before the projection read failed. Reconcile the
            // persisted operation with the SAME identity; never cache an uncertain failure.
            var replay = await TryReplayAsync(requestId, context, null, null, null, ct).ConfigureAwait(false);
            return replay ?? await BlockedAsync(
                exception.Message, requestId, null, null, null, ct).ConfigureAwait(false);
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    /// <summary>
    /// Explicit user enrollment. A fresh LIVE-LMU availability proof is required before entry; the
    /// exact needed season/car/track ownership is used only on a temporary career inside the atomic
    /// entry mutation and is never persisted. No caller-owned bool is accepted.
    /// </summary>
    public async Task<CareerOperationResult> EnrollAsync(
        Guid requestId, CareerId careerId, CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await EnrollCoreAsync(requestId, careerId, ct).ConfigureAwait(false); }
        finally { _configurationGate.Release(); }
    }

    public async Task<CareerOperationResult> EnrollAsync(Guid requestId, CareerId careerId, string carAssetId,
        CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await EnrollCoreAsync(requestId, careerId, ct, carAssetId).ConfigureAwait(false); }
        finally { _configurationGate.Release(); }
    }

    private async Task<CareerOperationResult> EnrollCoreAsync(Guid requestId, CareerId careerId, CancellationToken ct,
        string? selectedCar = null, EventContent? authored = null)
    {
        if ((authored ??= DefaultContent) is null)
            return await BlockedAsync("Official career content is unavailable; enrollment is disabled.",
                requestId, careerId, null, null, ct).ConfigureAwait(false);
        var context = "enroll|" + careerId.Value;
        try
        {
            var initial = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
                ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                    "The formal career does not exist.");
            var series = authored!.Definition.Type == EventType.Championship;
            var carId = selectedCar ?? authored.Execution.CarAssetId;
            var existingAttempt = initial.Career.ActiveAttempt;
            var continuing = series && existingAttempt is { } activeSeries
                && activeSeries.EventId == authored.Definition.Id;

            var stageIndex = continuing ? existingAttempt!.NextStageIndex : 0;
            if (existingAttempt is not null && stageIndex < 0)
                return Remember(requestId, "enroll|" + careerId.Value,
                    await BlockedAsync("The active series has an invalid next-stage index.",
                        requestId, careerId, existingAttempt.Id, null, ct).ConfigureAwait(false));
            StageId stageId;
            EventContent content;
            if (initial.SeriesPlan is { } existingPlan && existingPlan.EventId == authored.Definition.Id)
            {
                var round = existingPlan.RoundAt(stageIndex);
                if (round is null)
                    return Remember(requestId, "enroll|" + careerId.Value,
                        await BlockedAsync("The active series has no authored round for its next stage.",
                            requestId, careerId, existingAttempt?.Id, null, ct).ConfigureAwait(false));
                stageId = round.StageId;
                carId = selectedCar ?? round.Execution.CarAssetId;
                if (existingPlan.Rounds[0].SelectedCarAssetId is { } seriesCar
                    && !string.Equals(seriesCar, carId, StringComparison.Ordinal))
                    return Remember(requestId, "enroll|" + careerId.Value,
                        await BlockedAsync(
                            $"This formal series attempt is locked to {seriesCar}. Start a new attempt to change car.",
                            requestId, careerId, existingAttempt?.Id, null, ct).ConfigureAwait(false));
                content = OfficialSeriesBinding.FrozenContent(existingPlan, stageIndex, carId);
            }
            else
            {
                if (continuing)
                    return Remember(requestId, "enroll|" + careerId.Value,
                        await BlockedAsync("The active series has no frozen plan; finish or close it before a new attempt.",
                            requestId, careerId, existingAttempt!.Id, null, ct).ConfigureAwait(false));
                stageId = authored.Definition.Stages[0].Id;
                content = authored.ForCar(carId).ForStage(stageId);
            }

            context = "enroll|" + careerId.Value + "|" + authored.Definition.Id.Value
                + "|" + content.Execution.CarAssetId
                + (series ? "|" + stageId.Value : "");
            var replay = await TryReplayAsync(requestId, context, careerId, null, null, ct).ConfigureAwait(false);
            if (replay is not null) return replay;
            var availability = _content.Resolve();
            if (!availability.IsConfigured || availability.IsIntegrationFixture
                || availability.Catalog.TryGet(authored.Definition.Id) is null)
                return Remember(requestId, context, await BlockedAsync(
                    "Official career content is not configured or the isolated fixture is active; enrollment is disabled.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));

            if (initial.SyntheticFixture)
                return Remember(requestId, context, await BlockedAsync(
                    "Synthetic fixture careers are isolated from the formal coordinator.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));
            if (initial.ActiveBinding is { } existingBinding)
            {
                if (!existingBinding.Content.Ownership.Cars.SequenceEqual(content.Frozen.Ownership.Cars))
                    return Remember(requestId, context, await BlockedAsync(
                        "The active attempt has a different frozen car. Finish it before changing the attempt's vehicle.",
                        requestId, careerId, existingBinding.AttemptId, null, ct).ConfigureAwait(false));
                if (existingBinding.EventId == authored.Definition.Id
                    && existingBinding.StageId == stageId
                    && existingBinding.Sessions.Select(session => session.Kind)
                        .SequenceEqual(content.Execution.Sessions.Select(session => session.Kind)))
                {
                    var replayWorkspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
                    return Remember(requestId, context, new CareerOperationResult(
                        CareerOperationStatus.Replayed, "This career already has the current round bound.",
                        requestId, careerId, existingBinding.AttemptId, null, replayWorkspace));
                }
                return Remember(requestId, context, await BlockedAsync(
                    "Another formal attempt is already active for this career.", requestId, careerId, null, null, ct).ConfigureAwait(false));
            }
            if (initial.ActiveExecution is not null)
                return Remember(requestId, context, await BlockedAsync(
                    "An execution already exists without an active binding; reconcile before enrolling.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));
            if (existingAttempt is not null && !continuing)
                return Remember(requestId, context, await BlockedAsync(
                    "Another formal attempt is already active for this career.",
                    requestId, careerId, existingAttempt.Id, null, ct).ConfigureAwait(false));

            var allCareers = await _careers.LoadAllAsync(ct).ConfigureAwait(false);
            if (initial.Entry?.IsRated != true)
                return await BlockedAsync("Complete career details and initial AI before enrolling a new formal weekend.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            if (allCareers.Any(other => other.Career.Id != careerId && other.Career.ActiveAttempt is not null))
                return Remember(requestId, context, await BlockedAsync(
                    "Another formal attempt is active. Resume or finish it before starting a new attempt.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));

            if (continuing && initial.SeriesPlan is { } continuingPlan
                && continuingPlan.RoundAt(stageIndex)?.Dispatch is null)
                return Remember(requestId, "enroll|" + careerId.Value,
                    await BlockedAsync(
                        "The frozen round has no reviewed dispatch mapping; this series cannot start another round.",
                        requestId, careerId, existingAttempt?.Id, null, ct).ConfigureAwait(false));

            var availabilityRequest = content.CreateAvailabilityRequest(Guid.NewGuid(), selectedCar is null ? null : "GT3");
            var availabilityProof = await _availability.VerifyEnrollmentAsync(
                availabilityRequest, ct).ConfigureAwait(false);
            if (!ExactVerified(availabilityProof, content.Execution.CarAssetId, content))
                return Remember(requestId, context, await BlockedAsync(
                    "LIVE LMU did not verify the exact season/car/track ownership: " + AvailabilityFailureReason(availabilityProof),
                    requestId, careerId, null, null, ct, availabilityProof).ConfigureAwait(false));
            if (!MatchesIssuedAdmission(availabilityProof, availabilityRequest, LmuAvailabilityPurpose.Enrollment))
                return Remember(requestId, context, await BlockedAsync(
                    "The availability proof does not match the issued enrollment request/purpose.",
                    requestId, careerId, null, null, ct, availabilityProof).ConfigureAwait(false));

            // Freeze every authored round's resolved machine mapping before any active attempt is
            // written. A later round may not borrow a mutable catalog profile that was never frozen.
            IReadOnlyList<DispatchProfile?>? resolvedDispatches = null;
            EventContent? resolvedAuthored = null;
            if (series && initial.SeriesPlan is null)
            {
                var dispatchList = new List<DispatchProfile?>();
                var stageExecutions = new List<StageExecution>();
                foreach (var stage in authored.Definition.Stages)
                {
                    var roundContent = authored.ForCar(carId).ForStage(stage.Id);
                    // A new series requires every venue. Do this read-only check before creating
                    // an attempt, so an unowned later round cannot strand a partially begun tour.
                    if (roundContent.Execution.TrackAssetId != content.Execution.TrackAssetId
                        || roundContent.Execution.Season != content.Execution.Season)
                    {
                        var roundRequest = roundContent.CreateAvailabilityRequest(Guid.NewGuid(),
                            selectedCar is null ? null : "GT3");
                        var roundProof = await _availability.VerifyEnrollmentAsync(roundRequest, ct).ConfigureAwait(false);
                        if (!ExactVerified(roundProof, carId, roundContent)
                            || !MatchesIssuedAdmission(roundProof, roundRequest, LmuAvailabilityPurpose.Enrollment))
                            return Remember(requestId, context, await BlockedAsync(
                                "This series requires every round's track. Unavailable: "
                                    + (stage.RaceInfo?.Venue ?? stage.Title) + ".",
                                requestId, careerId, null, null, ct, roundProof).ConfigureAwait(false));
                    }
                    var roundDispatch = ResolveRoundDispatch(authored.Definition.Id, stage.Id,
                        roundContent, carId, availabilityProof.Vehicle);
                    if (roundDispatch is null)
                        return Remember(requestId, context, await BlockedAsync(
                            $"No resolved machine dispatch for series round '{stage.Title}' (track '{roundContent.Execution.TrackAssetId}'). "
                                + "Add a reviewed round mapping or a default profile for that exact track; no attempt was created.",
                            requestId, careerId, null, null, ct, availabilityProof).ConfigureAwait(false));
                    dispatchList.Add(roundDispatch);
                    stageExecutions.Add(new StageExecution(stage.Id, roundContent.Execution, roundDispatch));
                }
                resolvedDispatches = dispatchList;
                resolvedAuthored = authored with { StageExecutions = stageExecutions.ToImmutableArray() };
            }

            var transientOwnership = Ownership.Of(
                cars: [content.Execution.CarAssetId],
                tracks: [content.Execution.TrackAssetId],
                seasons: [content.Execution.Season]);
            // A series entry is evaluated for the current round only; future rounds prove their own
            // track at their own enrollment. The frozen series content still records every track.
            var entryDefinition = series
                ? content.Definition with
                {
                    Ownership = OwnershipRequirements.Of(
                        dlc: content.Definition.Ownership.Dlc,
                        cars: [content.Execution.CarAssetId],
                        tracks: [content.Execution.TrackAssetId],
                        seasons: [content.Execution.Season],
                        licenses: content.Definition.Ownership.ContentLicenses)
                }
                : content.Definition;

            var operation = BuildOperation(requestId, "Enroll", context, careerId, null);
            var binding = await _careers.MutateAsync(careerId, initial.Revision, (current, all) =>
            {
                if (current.ActiveBinding is not null || current.ActiveExecution is not null)
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                        "The career changed while enrolling; no binding was written.");
                if (!ExactVerified(availabilityProof, content.Execution.CarAssetId, content))
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                        "The live admission proof is no longer fresh/verified at commit; no binding was written.");
                if (!MatchesIssuedAdmission(availabilityProof, availabilityRequest, LmuAvailabilityPurpose.Enrollment))
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                        "The live admission proof no longer matches the issued enrollment request; no binding was written.");

                var sessions = content.Execution.Sessions.Select(session => session.Kind).ToArray();
                OfficialCareerSnapshot seeded;
                OfficialAttemptBinding nextBinding;
                if (series && current.Career.ActiveAttempt is { } seriesAttempt
                    && seriesAttempt.EventId == authored.Definition.Id)
                {
                    var index = seriesAttempt.NextStageIndex;
                    var (bound, roundBinding) = OfficialSeriesBinding.BindRound(current, index, carId, sessions,
                        DateTime.UtcNow, authored);
                    seeded = bound;
                    nextBinding = roundBinding;
                }
                else
                {
                    var tempCareer = current.Career with
                    {
                        Owned = transientOwnership,
                        OwnershipConfirmed = true
                    };
                    var tempAll = all.Select(state => state.Career.Id == careerId ? tempCareer : state.Career).ToArray();
                    var progress = new OfficialCareerProgress(current, availability.Catalog);
                    var entry = AttemptGate.TryEnterAcrossCareers(tempCareer, tempAll,
                        entryDefinition, progress.EarnedStars, progress.CompletedEvents());
                    if (entry is not CrossSlotEntryResult.Entered entered)
                        throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                            entry switch
                            {
                                CrossSlotEntryResult.Locked locked => "Entry is locked: " + string.Join(", ", locked.Reasons),
                                CrossSlotEntryResult.Busy busy => $"Another formal attempt is active for career {busy.OwnerCareerId}.",
                                CrossSlotEntryResult.Invalid invalid => invalid.Reason,
                                _ => "Entry gate returned an unknown result."
                            });

                    if (series)
                    {
                        var planSource = resolvedAuthored ?? authored;
                        var plan = OfficialSeriesBinding.CreatePlan(planSource, resolvedDispatches);
                        var seed = current with { Career = entered.Career, SeriesPlan = plan };
                        var (bound, roundBinding) = OfficialSeriesBinding.BindRound(seed, 0, carId, sessions,
                            DateTime.UtcNow, planSource);
                        seeded = bound;
                        nextBinding = roundBinding;
                    }
                    else
                    {
                        var frozen = content.Frozen;
                        var sessionBindings = sessions.Select(kind => new OfficialSessionBinding(
                            new SessionId(Guid.NewGuid().ToString("N")), kind)).ToImmutableArray();
                        nextBinding = new OfficialAttemptBinding(
                            careerId, content.Definition.Id, entered.Attempt.Id, stageId,
                            OfficialEntryIntent.LoadWeekend, DateTime.UtcNow, frozen,
                            OfficialCareerStore.ContentFingerprint(frozen), sessionBindings,
                            OfficialCareerStore.PayloadFingerprint(content.Execution));
                        seeded = current with
                        {
                            Career = entered.Career,
                            ActiveBinding = nextBinding,
                            Revision = checked(current.Revision + 1)
                        };
                    }
                }

                var boundAdmission = BuildAdmission(availabilityProof, availabilityRequest,
                    LmuAvailabilityPurpose.Enrollment, careerId, nextBinding.AttemptId,
                    nextBinding.EventId, nextBinding.ContentSha256, nextBinding.StageId);
                var boundOperation = operation with
                {
                    AttemptId = nextBinding.AttemptId, Fingerprint = string.Empty
                };
                boundOperation = boundOperation with
                {
                    Fingerprint = OfficialVerifiedFingerprints.Operation(boundOperation)
                };
                // Availability ownership is transient: evaluate against it, persist no assets.
                var persistedCareer = seeded.Career with
                {
                    Owned = Ownership.Empty,
                    OwnershipConfirmed = false
                };
                var next = seeded with
                {
                    Career = persistedCareer,
                    ActiveBinding = nextBinding,
                    ActiveExecution = null,
                    Verified = AppendVerified(current, boundOperation, boundAdmission),
                    Revision = checked(current.Revision + 1)
                };
                return (next, nextBinding);
            }, ct).ConfigureAwait(false);

            var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
            return Remember(requestId, context, new CareerOperationResult(
                CareerOperationStatus.Succeeded,
                series ? "Enrollment bound the current series round. LIVE LMU availability was checked; no ownership was persisted."
                    : "Enrollment bound the attempt. LIVE LMU availability was checked; no ownership was persisted.",
                requestId, careerId, binding.AttemptId, null, workspace, availabilityProof));
        }
        catch (OfficialPersistenceException exception)
        {
            return Remember(requestId, "enroll|" + careerId.Value, await BlockedAsync(
                exception.Message, requestId, careerId, null, null, ct).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Explicit pre-dispatch recheck. It requires fresh availability, a ready explicit reviewed
    /// mapping, and the exact frozen profile before invoking the existing eligible dispatch path.
    /// It never launches LMU and never auto-drives.
    /// </summary>
    public async Task<CareerOperationResult> PreDispatchAsync(
        Guid requestId, CareerId careerId, CareerDispatchConfiguration configuration,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await PreDispatchCoreAsync(requestId, careerId, configuration, ct).ConfigureAwait(false); }
        finally { _configurationGate.Release(); }
    }

    private async Task<CareerOperationResult> PreDispatchCoreAsync(Guid requestId, CareerId careerId,
        CareerDispatchConfiguration configuration, CancellationToken ct, EventContent? authored = null)
    {
        CareerOperationResult result;
        var discarded = false;
        try
        {
            result = await PreDispatchAttemptCoreAsync(requestId, careerId, configuration, ct, authored).ConfigureAwait(false);
        }
        finally
        {
            if (_capabilities.DispatchEnabled)
                discarded = await DiscardFailedStartCoreAsync(careerId, CancellationToken.None).ConfigureAwait(false);
        }
        return result with
        {
            Workspace = await LoadAsync(careerId, ct).ConfigureAwait(false),
            Reason = discarded ? "The failed start was discarded. You can start again. " + (result.Run?.Detail ?? result.Reason) : result.Reason
        };
    }

    private async Task<CareerOperationResult> PreDispatchAttemptCoreAsync(Guid requestId, CareerId careerId,
        CareerDispatchConfiguration configuration, CancellationToken ct, EventContent? authored)
    {
        var context = "dispatch|" + careerId.Value + "|" + OfficialCareerStore.PayloadFingerprint(configuration);
        try
        {
            if (!_capabilities.DispatchEnabled)
                return await BlockedAsync(
                    "Pre-dispatch is disabled by the central capability guard; no availability read, bridge probe or mutation is allowed.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false);
            var replay = await TryReplayAsync(requestId, context, careerId, null, null, ct).ConfigureAwait(false);
            if (replay is not null) return replay;
            var availability = _content.Resolve();
            if (!availability.IsConfigured || availability.IsIntegrationFixture)
                return Remember(requestId, context, await BlockedAsync(
                    "Official career content is not configured or the isolated fixture is active.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));
            var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
                ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                    "The formal career does not exist.");
            if (snapshot.SyntheticFixture)
                return Remember(requestId, context, await BlockedAsync(
                    "Synthetic fixture careers are isolated from the formal coordinator.",
                    requestId, careerId, null, null, ct).ConfigureAwait(false));
            if (snapshot.ActiveBinding is not { } binding)
                return Remember(requestId, context, await BlockedAsync(
                    "A pre-dispatch recheck requires an active pre-race binding.", requestId, careerId, null, null, ct).ConfigureAwait(false));
            if (snapshot.ActiveExecution is not null)
            {
                var existing = await LoadAsync(careerId, ct).ConfigureAwait(false);
                return Remember(requestId, context, new CareerOperationResult(
                    CareerOperationStatus.Replayed,
                    "A dispatch reservation already exists; the existing frozen execution was retained.",
                    requestId, careerId, binding.AttemptId, null, existing));
            }

            if (snapshot.Entry?.IsRated != true)
                return await BlockedAsync("Complete career details and confirm initial AI before formal dispatch.",
                    requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false);

            if (binding.Content.Ownership.Cars.Length != 1)
                return Remember(requestId, context, await BlockedAsync("The attempt has no exact frozen vehicle.",
                    requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
            if ((authored ??= ContentFor(binding.EventId)) is null)
                return Remember(requestId, context, await BlockedAsync(
                    "Official career content is unavailable; the active event cannot be dispatched.",
                    requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
            var series = binding.Content.Type == EventType.Championship;
            if (!series && availability.Catalog.TryGet(binding.EventId) is null)
                return Remember(requestId, context, await BlockedAsync(
                    "Official career content is not configured or the isolated fixture is active.",
                    requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
            EventContent content;
            if (series)
            {
                if (snapshot.SeriesPlan is not { } seriesPlan)
                    return Remember(requestId, context, await BlockedAsync(
                        "The series binding has no frozen plan.", requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
                var index = seriesPlan.IndexOf(binding.StageId);
                if (index < 0)
                    return Remember(requestId, context, await BlockedAsync(
                        "The bound stage is not part of the frozen series plan.", requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
                if (seriesPlan.Rounds[index].Dispatch is not { } frozenDispatch)
                    return Remember(requestId, context, await BlockedAsync(
                        "The frozen round has no reviewed dispatch mapping; this series round cannot start.",
                        requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));
                // Existing series rounds use only the frozen mapping; a caller-supplied or catalog
                // configuration can never replace it.
                configuration = frozenDispatch.Configuration;
                content = OfficialSeriesBinding.FrozenContent(seriesPlan, index, binding.Content.Ownership.Cars[0]);
            }
            else
            {
                content = authored!.ForCar(binding.Content.Ownership.Cars[0]);
            }
            // A renamed single race must still match every frozen field other than its two display titles.
            var dispatchContent = content.Frozen;
            if (dispatchContent.Type == EventType.Single && binding.Content.Type == EventType.Single
                && dispatchContent.Stages is [var authoredStage] && binding.Content.Stages is [var boundStage])
            {
                dispatchContent = dispatchContent with
                {
                    Title = binding.Content.Title,
                    Stages = [authoredStage with { Title = boundStage.Title }]
                };
            }
            var expectedExecutionSha = binding.ExecutionProfileSha256
                ?? OfficialCareerStore.PayloadFingerprint(authored!.ForCar(binding.Content.Ownership.Cars[0]).Execution);
            if (expectedExecutionSha != OfficialCareerStore.PayloadFingerprint(content.Execution)
                || binding.Content.Id != content.Definition.Id
                || binding.Content.PredicateVersion != GoalPredicate.V1
                || binding.Sessions.Select(session => session.Kind).ToArray() is not [SessionKind.Qualifying, SessionKind.Race]
                || binding.ContentSha256 != OfficialCareerStore.ContentFingerprint(dispatchContent)
                || OfficialCareerStore.ContentFingerprint(binding.Content) != binding.ContentSha256)
                return Remember(requestId, context, await BlockedAsync(
                    "The active binding is not the exact frozen Q+R content.", requestId, careerId, binding.AttemptId, null, ct).ConfigureAwait(false));

            var mapping = content.ResolveExecutionMapping(configuration.ReviewedMapping);
            if (!mapping.IsReady)
                return Remember(requestId, context, await BlockedAsync(
                    "Explicit reviewed execution mapping is not ready: "
                    + string.Join("; ", mapping.Issues.Select(issue => issue.Code + ": " + issue.Detail)),
                    requestId, careerId, binding.AttemptId, null, ct, mapping: mapping).ConfigureAwait(false));
            var control = BuildControl(configuration, mapping, content);

            var availabilityRequest = content.CreateAvailabilityRequest(Guid.NewGuid(),
                content.Execution.CarAssetId == authored!.Execution.CarAssetId ? null : "GT3");
            var availabilityProof = await _availability.VerifyPreDispatchAsync(
                availabilityRequest, ct).ConfigureAwait(false);
            if (!ExactVerified(availabilityProof, content.Execution.CarAssetId, content))
                return Remember(requestId, context, await BlockedAsync(
                    "Fresh pre-dispatch LIVE LMU availability did not verify the exact assets: " + AvailabilityFailureReason(availabilityProof),
                    requestId, careerId, binding.AttemptId, null, ct, availabilityProof).ConfigureAwait(false));
            if (!MatchesIssuedAdmission(availabilityProof, availabilityRequest, LmuAvailabilityPurpose.PreDispatchRecheck))
                return Remember(requestId, context, await BlockedAsync(
                    "The availability proof does not match the issued pre-dispatch request/purpose.",
                    requestId, careerId, binding.AttemptId, null, ct, availabilityProof).ConfigureAwait(false));

            var operation = BuildOperation(requestId, "PreDispatch", context, careerId, binding.AttemptId);
            var admission = BuildAdmission(availabilityProof, availabilityRequest,
                LmuAvailabilityPurpose.PreDispatchRecheck, careerId,
                binding.AttemptId, binding.EventId, binding.ContentSha256, binding.StageId);
            try
            {
                var run = await _runs.StartEligibleWithAdmissionAsync(careerId, binding.AttemptId,
                    content.Execution.ToWeekendSetupRequest() with { AiDifficulty = snapshot.Entry.EffectiveAi(content.Execution.Ai.EventDelta) }, control, launchIfNotRunning: false,
                    snapshot.Revision, operation, admission, ct).ConfigureAwait(false);
                var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
                if (run.Status is LmuRunStatus.Failed or LmuRunStatus.Abandoned or LmuRunStatus.Interrupted)
                    return Remember(requestId, context, new CareerOperationResult(
                        CareerOperationStatus.Blocked,
                        $"Dispatch did not reach a reviewable candidate: run {run.RunId} status {run.Status}. {run.Detail}",
                        requestId, careerId, binding.AttemptId, null, workspace, availabilityProof, mapping, run));
                if (run.NativeSessionId is not > 0)
                    return Remember(requestId, context, new CareerOperationResult(
                        CareerOperationStatus.Blocked, "Dispatch has no persisted LMU uniqueSessionID; no result can be settled.",
                        requestId, careerId, binding.AttemptId, null, workspace, availabilityProof, mapping, run));
                return Remember(requestId, context, new CareerOperationResult(
                    CareerOperationStatus.Succeeded,
                    $"Dispatch bound to LMU uniqueSessionID {run.NativeSessionId}; run {run.RunId} status {run.Status}. Results can be verified after restarting the app.",
                    requestId, careerId, binding.AttemptId, null, workspace, availabilityProof, mapping, run));
            }
            catch (LmuAutomationPreAdmissionException exception)
            {
                return Remember(requestId, context, await BlockedAsync(
                    "Dispatch was not started: " + exception.Message,
                    requestId, careerId, binding.AttemptId, null, ct, availabilityProof, mapping).ConfigureAwait(false));
            }
            catch (OfficialPersistenceException exception)
            {
                return Remember(requestId, context, await BlockedAsync(
                    "Dispatch was not started: " + exception.Message,
                    requestId, careerId, binding.AttemptId, null, ct, availabilityProof, mapping).ConfigureAwait(false));
            }
        }
        catch (OfficialPersistenceException exception)
        {
            return Remember(requestId, context, await BlockedAsync(
                exception.Message, requestId, careerId, null, null, ct).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Capture seam for a trusted Q→Race lifecycle proof. Q result collection by itself is never
    /// accepted as this proof; the typed proof must come from the lifecycle source.
    /// </summary>
    public async Task<CareerOperationResult> RecordQualifyingEndAsync(
        Guid requestId, CareerId careerId, AttemptId attemptId, SessionId sessionId,
        QToRaceLifecycleProof lifecycleProof, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lifecycleProof);
        var context = "q-end|" + careerId.Value + "|" + attemptId.Value + "|" + sessionId.Value
            + "|" + lifecycleProof.State + "|" + (lifecycleProof.ObservedAtUtc?.UtcTicks.ToString() ?? "-");
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var replay = await TryReplayAsync(requestId, context, careerId, attemptId, sessionId, ct).ConfigureAwait(false);
            if (replay is not null) return replay;
            if (lifecycleProof.State != QToRaceLifecycleState.Observed
                || lifecycleProof.QualifyingSession != sessionId)
                return Remember(requestId, context, await BlockedAsync(
                    "A typed observed Q→Race lifecycle proof for this qualifying session is required.",
                    requestId, careerId, attemptId, sessionId, ct, lifecycle: lifecycleProof).ConfigureAwait(false));

            var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
                ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                    "The formal career does not exist.");
            if (snapshot.SyntheticFixture)
                return Remember(requestId, context, await BlockedAsync(
                    "Synthetic fixture careers are isolated from the formal coordinator.",
                    requestId, careerId, attemptId, sessionId, ct, lifecycle: lifecycleProof).ConfigureAwait(false));
            var bound = snapshot.ActiveBinding;
            var boundQualifying = bound?.Sessions.SingleOrDefault(session => session.Kind == SessionKind.Qualifying);
            var boundRace = bound?.Sessions.SingleOrDefault(session => session.Kind == SessionKind.Race);
            if (bound is null || bound.AttemptId != attemptId
                || boundQualifying?.SessionId != sessionId
                || boundRace?.SessionId != lifecycleProof.RaceSession)
                return Remember(requestId, context, await BlockedAsync(
                    "The lifecycle proof does not match the frozen Qualifying+Race binding context.",
                    requestId, careerId, attemptId, sessionId, ct, lifecycle: lifecycleProof).ConfigureAwait(false));
            var result = await _qualifyingEnds.RecordQualifyingEndAsync(careerId, attemptId, sessionId,
                requestId, snapshot.Revision,
                new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace,
                    lifecycleProof), ct)
                .ConfigureAwait(false);
            var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
            var status = result.Status switch
            {
                OfficialQualifyingEndStatus.Applied => CareerOperationStatus.Succeeded,
                OfficialQualifyingEndStatus.Replayed => CareerOperationStatus.Replayed,
                _ => CareerOperationStatus.Blocked
            };
            return Remember(requestId, context, new CareerOperationResult(
                status, result.Reason, requestId, careerId, attemptId, sessionId, workspace,
                Lifecycle: lifecycleProof));
        }
        catch (OfficialPersistenceException exception)
        {
            return Remember(requestId, context, await BlockedAsync(
                exception.Message, requestId, careerId, attemptId, sessionId, ct).ConfigureAwait(false));
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    /// <summary>Identifier-only readiness projection; no caller facts, no availability probe.</summary>
    public async Task<CareerReadiness> GetReadinessAsync(
        CareerId careerId, AttemptId attemptId, SessionId sessionId, CancellationToken ct = default)
    {
        var snapshot = await _careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                "The formal career does not exist.");
        var session = snapshot.ActiveBinding is { } binding && binding.AttemptId == attemptId
            ? binding.Sessions.SingleOrDefault(candidate => candidate.SessionId == sessionId)
            : null;
        var candidate = snapshot.ActiveExecution?.AttemptId == attemptId ? snapshot.ActiveExecution.Checkpoint?.Sessions
            .SingleOrDefault(entry => entry.SessionId == sessionId) : null;
        var review = snapshot.Reviews.SingleOrDefault(entry => entry.Context.AttemptId == attemptId && entry.Context.SessionId == sessionId);
        var finalDnf = snapshot.Finality?.SaveDecisions.Any(entry => entry.AttemptId == attemptId
            && entry.SessionId == sessionId
            && entry.Decision == OfficialSaveDecisionKind.FinalDnf) == true;
        var finality = finalDnf
            || snapshot.Finality?.Finalities.Any(entry => entry.AttemptId == attemptId
                && entry.SessionId == sessionId) == true;
        var qualifyingEnd = snapshot.Verified?.QualifyingEnds.Any(entry => entry.AttemptId == attemptId && entry.SessionId == sessionId) == true;
        var nativeIdentity = snapshot.ActiveExecution?.NativeSessionId is > 0;
        var bound = session is not null;
        var collected = candidate is { Status: LmuRunSessionStatus.Collected, Evidence: not null };
        var reason = !bound ? "The SessionId is not in the active binding."
            : snapshot.ActiveExecution is null ? "No dispatch reservation exists."
            : !collected ? "No collected evidence exists for this session."
            : !_capabilities.SettlementEnabled ? _capabilities.SettlementDisabledReason
            : !finalDnf && !nativeIdentity && !qualifyingEnd && session?.Kind == SessionKind.Qualifying ? "This attempt has no persisted native weekend identity."
            : !finality && session?.Kind == SessionKind.Race ? "Race finality must be verified before settlement."
            : "Evidence is collected; Results must explicitly verify and settle it.";
        var state = !bound ? CareerReadinessState.NoBinding
            : snapshot.ActiveExecution is null ? CareerReadinessState.AwaitingDispatch
            : !collected ? CareerReadinessState.AwaitingEvidence
            : review is null ? CareerReadinessState.EvidenceCollected
            : CareerReadinessState.SettlementBlocked;
        return new CareerReadiness(careerId, attemptId, sessionId, session?.Kind, state,
            bound, collected, review is not null, finality, qualifyingEnd,
            SettlementBlocked: !_capabilities.SettlementEnabled, reason);
    }

    /// <summary>
    /// Settlement action is central-guard blocked. It takes identifiers only and never accepts a
    /// caller-owned bool or caller-authored facts.
    /// </summary>
    public async Task<CareerOperationResult> SettleAsync(
        Guid requestId, CareerId careerId, AttemptId attemptId, SessionId sessionId,
        CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await SettleSessionCoreAsync(requestId, careerId, attemptId, sessionId, ct).ConfigureAwait(false); }
        finally { _configurationGate.Release(); }
    }

    private ExecutionMapping ProfileMapping()
    {
        if (DefaultContent is not { } content)
            return new ExecutionMapping(ExecutionMappingStatus.Unresolved, "", "", null, null, null, null,
                [new("ContentUnavailable", "Official career content is unavailable.")]);
        var reviewed = _profile?.Current?.ReviewedMapping;
        return reviewed is null || string.IsNullOrWhiteSpace(reviewed.CarAssetId)
            ? content.ResolveExecutionMapping(reviewed)
            : content.ForCar(reviewed.CarAssetId).ResolveExecutionMapping(reviewed);
    }

    private bool ExactVerified(LmuAvailabilitySnapshot snapshot, string? expectedCar, EventContent content) =>
        snapshot.IsVerified
        && snapshot.Request.SeasonId == content.Execution.Season
        && snapshot.Request.TrackAssetId == content.Execution.TrackAssetId
        && snapshot.Request.CarAssetId == (expectedCar ?? content.Execution.CarAssetId)
        && snapshot.IsUsableAt(DateTimeOffset.UtcNow, AvailabilityMaxAge);

    private static string AvailabilityFailureReason(LmuAvailabilitySnapshot snapshot) =>
        snapshot.Issues.IsDefaultOrEmpty
            ? "the proof is not usable (stale, not verified, or context mismatch)."
            : string.Join("; ", snapshot.Issues.Select(issue => issue.Code + ": " + issue.Detail));

    private OfficialExecutionControl BuildControl(
        CareerDispatchConfiguration configuration, ExecutionMapping mapping, EventContent content)
    {
        var profile = content.Execution;
        if (!Path.IsPathFullyQualified(configuration.SaveRoot)
            || string.IsNullOrWhiteSpace(configuration.MappingProfileVersion)
            || string.IsNullOrWhiteSpace(configuration.ExpectedPlayerName)
            || configuration.Sessions.IsDefaultOrEmpty
            || configuration.Sessions.Select(session => session.Kind).Distinct().Count() != configuration.Sessions.Length
            || !configuration.Sessions.Select(session => session.Kind).OrderBy(kind => kind)
                .SequenceEqual(profile.Sessions.Select(session => session.Kind).OrderBy(kind => kind))
            || configuration.Sessions.Any(session => string.IsNullOrWhiteSpace(session.ExpectedScene)
                || string.IsNullOrWhiteSpace(session.ExpectedPlayerVehicleDisplay))
            || mapping.Layout is null)
            throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                "An exact save root, mapping profile, player identity and explicit session configuration are required.");

        var sessions = profile.Sessions
            .Select(sessionProfile =>
            {
                var configured = configuration.Sessions.SingleOrDefault(session => session.Kind == sessionProfile.Kind)
                    ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                        $"The dispatch configuration is missing the frozen {sessionProfile.Kind} session.");
                return new OfficialSaveSessionMapping(sessionProfile.Kind, configured.ExpectedScene.Trim(),
                    configured.ExpectedPlayerVehicleDisplay.Trim(), sessionProfile.Length.TotalMinutes,
                    profile.CarAssetId);
            })
            .ToImmutableArray();
        var digest = OfficialCareerStore.PayloadFingerprint(new
        {
            Content = content.ContentVersion,
            content.RulesVersion,
            content.Frozen,
            content.Execution,
            Configuration = configuration,
            mapping.Layout
        });
        return new OfficialExecutionControl(configuration.SaveRoot.Trim(), configuration.MappingProfileVersion.Trim(),
            digest, sessions, configuration.ExpectedPlayerName.Trim(), mapping.VehicleFile!.Trim(), mapping.Layout);
    }

    private OfficialAdmissionRecord BuildAdmission(LmuAvailabilitySnapshot proof,
        LmuAvailabilityRequest issuedRequest, LmuAvailabilityPurpose expectedPurpose,
        CareerId careerId, AttemptId? attemptId, EventId eventId, string contentSha, StageId? stageId = null)
    {
        if (!MatchesIssuedAdmission(proof, issuedRequest, expectedPurpose))
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "The availability proof does not match the issued request or purpose; admission was not persisted.");
        var purpose = expectedPurpose == LmuAvailabilityPurpose.Enrollment
            ? "Enrollment" : "PreDispatchRecheck";
        var requestFingerprint = OfficialVerifiedFingerprints.AdmissionRequest(purpose,
            issuedRequest.RequestId, issuedRequest.SeasonId, issuedRequest.TrackAssetId,
            issuedRequest.CarAssetId, contentSha, stageId);
        var record = new OfficialAdmissionRecord("official-admission-v1", issuedRequest.RequestId,
            purpose, careerId, attemptId, eventId, issuedRequest.SeasonId, issuedRequest.TrackAssetId,
            issuedRequest.CarAssetId, contentSha, requestFingerprint, proof.ProviderVersion,
            proof.Source, proof.Label, proof.CapturedAtUtc,
            proof.Reads.Select(read => read.RawResponseDigest ?? string.Empty).ToImmutableArray(),
            string.Empty, stageId);
        return record with { Fingerprint = OfficialVerifiedFingerprints.Admission(record) };
    }

    private bool MatchesIssuedAdmission(LmuAvailabilitySnapshot proof, LmuAvailabilityRequest issuedRequest,
        LmuAvailabilityPurpose expectedPurpose) =>
        issuedRequest.RequestId != Guid.Empty
        && proof.Request.RequestId == issuedRequest.RequestId
        && proof.Request.SeasonId == issuedRequest.SeasonId
        && proof.Request.TrackAssetId == issuedRequest.TrackAssetId
        && proof.Request.CarAssetId == issuedRequest.CarAssetId
        && proof.Purpose == expectedPurpose
        && proof.IsVerified
        && proof.IsFreshAt(DateTimeOffset.UtcNow, AvailabilityMaxAge);

    private static OfficialOperationRecord BuildOperation(Guid requestId, string kind, string context,
        CareerId careerId, AttemptId? attemptId)
    {
        var record = new OfficialOperationRecord("official-operation-v1", requestId, kind, context,
            careerId, attemptId, DateTime.UtcNow, string.Empty);
        return record with { Fingerprint = OfficialVerifiedFingerprints.Operation(record) };
    }

    private static OfficialVerifiedState AppendVerified(OfficialCareerSnapshot snapshot,
        OfficialOperationRecord operation, OfficialAdmissionRecord? admission)
    {
        var state = snapshot.Verified ?? new OfficialVerifiedState(
            OfficialVerifiedVersions.Envelope, [], [], []);
        return state with
        {
            Operations = (state.Operations ?? []).Add(operation),
            Admissions = admission is null ? state.Admissions : (state.Admissions ?? []).Add(admission)
        };
    }

    private async Task<CareerOperationResult?> TryReplayAsync(
        Guid requestId, string fingerprint, CareerId? careerId, AttemptId? attemptId, SessionId? sessionId,
        CancellationToken ct)
    {
        if (requestId == Guid.Empty)
            return await BlockedAsync("A non-empty RequestId is required.", requestId, careerId, attemptId, sessionId, ct).ConfigureAwait(false);
        if (_requests.TryGetValue(requestId, out var prior))
        {
            if (prior.Fingerprint != fingerprint)
                return await ConflictAsync("The RequestId was already used for a different operation or context.",
                    requestId, careerId ?? prior.Result.CareerId, attemptId, sessionId, ct).ConfigureAwait(false);
            var refreshed = await LoadAsync(prior.Result.CareerId ?? careerId, ct).ConfigureAwait(false);
            // A cached failure never becomes a successful replay. A fresh RequestId is required to
            // retry after a Blocked/Conflict outcome.
            return prior.Result.Status is CareerOperationStatus.Succeeded or CareerOperationStatus.Replayed
                ? prior.Result with { Status = CareerOperationStatus.Replayed, Workspace = refreshed }
                : prior.Result with { Workspace = refreshed };
        }

        var all = await _careers.LoadAllAsync(ct).ConfigureAwait(false);
        var operation = all.SelectMany(snapshot => snapshot.Verified?.Operations ?? [])
            .SingleOrDefault(record => record.RequestId == requestId);
        if (operation is null) return null;
        if (operation.ContextFingerprint != fingerprint
            || (careerId is { } requestedCareer && requestedCareer != operation.CareerId)
            || (attemptId is { } requestedAttempt && requestedAttempt != operation.AttemptId))
            return await ConflictAsync("The RequestId was already persisted for a different operation or context.",
                requestId, careerId ?? operation.CareerId, attemptId, sessionId, ct).ConfigureAwait(false);
        var persistedWorkspace = await LoadAsync(operation.CareerId, ct).ConfigureAwait(false);
        if (operation.Kind == "PreDispatch")
            return await ReplayDispatchOperationAsync(operation, requestId, sessionId, persistedWorkspace, ct)
                .ConfigureAwait(false);
        return new CareerOperationResult(CareerOperationStatus.Replayed,
            "The exact persisted operation was replayed after restart.", requestId, operation.CareerId,
            operation.AttemptId, sessionId, persistedWorkspace);
    }

    private async Task<CareerOperationResult> ReplayDispatchOperationAsync(OfficialOperationRecord operation,
        Guid requestId, SessionId? sessionId, CareerWorkspace workspace, CancellationToken ct)
    {
        var snapshot = await _careers.LoadAsync(operation.CareerId, ct).ConfigureAwait(false);
        var attemptId = operation.AttemptId;
        var audit = attemptId is { } attempt
            ? snapshot?.Verified?.CompletedAttempts.LastOrDefault(a => a.AttemptId == attempt)
            : null;
        if (audit is not null)
            return new CareerOperationResult(CareerOperationStatus.Replayed,
                "The persisted dispatch operation is terminal via its completed-attempt audit.",
                requestId, operation.CareerId, operation.AttemptId, sessionId, workspace);
        if (snapshot?.Verified?.ClosedAttempts?.Any(a => a.AttemptId == attemptId) == true)
            return new(CareerOperationStatus.Replayed, "This dispatch was preserved as a closed, unsettled attempt.",
                requestId, operation.CareerId, attemptId, sessionId, workspace);
        var execution = attemptId is { } requestedAttempt
            && snapshot?.ActiveExecution?.AttemptId == requestedAttempt
            ? snapshot.ActiveExecution
            : null;
        if (execution?.Checkpoint?.Status is LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview)
            return new CareerOperationResult(CareerOperationStatus.Replayed,
                "The persisted dispatch operation has authoritative collected evidence.",
                requestId, operation.CareerId, operation.AttemptId, sessionId, workspace);
        var reason = execution is null
            ? "The persisted dispatch reservation has no matching active execution; it is pending/failed, not a successful replay."
            : execution.Checkpoint is null
                ? "The persisted dispatch reservation has no authoritative checkpoint yet; simulator work is not resumed."
                : $"The persisted dispatch reservation is {execution.Checkpoint.Status}, not a successful replay.";
        return new CareerOperationResult(CareerOperationStatus.Blocked, reason, requestId,
            operation.CareerId, operation.AttemptId, sessionId, workspace);
    }

    private CareerOperationResult Remember(Guid requestId, string fingerprint, CareerOperationResult result)
    {
        _requests[requestId] = (fingerprint, result);
        return result;
    }

    private async Task<CareerOperationResult> BlockedAsync(
        string reason, Guid requestId, CareerId? careerId, AttemptId? attemptId, SessionId? sessionId,
        CancellationToken ct, LmuAvailabilitySnapshot? availability = null,
        ExecutionMapping? mapping = null, QToRaceLifecycleProof? lifecycle = null)
    {
        var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
        return new CareerOperationResult(CareerOperationStatus.Blocked, reason, requestId,
            careerId, attemptId, sessionId, workspace, availability, mapping, null, lifecycle);
    }

    private async Task<CareerOperationResult> ConflictAsync(
        string reason, Guid requestId, CareerId? careerId, AttemptId? attemptId, SessionId? sessionId,
        CancellationToken ct)
    {
        var workspace = await LoadAsync(careerId, ct).ConfigureAwait(false);
        return new CareerOperationResult(CareerOperationStatus.Conflict, reason, requestId,
            careerId, attemptId, sessionId, workspace);
    }

    private CareerWorkspace Project(
        OfficialContentAvailability availability, IReadOnlyList<OfficialCareerSnapshot> all, CareerId? selected)
    {
        var active = all.FirstOrDefault(snapshot => snapshot.ActiveBinding is not null
            || snapshot.Career.ActiveAttempt is not null)?.Career.Id;
        var effective = selected ?? active ?? (all.Count == 0 ? null : all.OrderBy(snapshot => snapshot.Career.Id.Value, StringComparer.Ordinal).First().Career.Id);
        var current = effective is null ? null : all.SingleOrDefault(snapshot => snapshot.Career.Id == effective);
        var disabled = new List<string>();
        if (!availability.IsConfigured) disabled.Add(availability.Reason);
        if (availability.IsIntegrationFixture) disabled.Add("The development integration fixture is isolated from the formal coordinator.");
        if (!_capabilities.SettlementEnabled) disabled.Add(_capabilities.SettlementDisabledReason);
        if (_profile?.Current is null) disabled.Add(_profile?.Reason ?? "Reviewed dispatch profile is missing.");
        if (current?.ActiveExecution is null)
        {
            var mapping = ProfileMapping();
            if (!mapping.IsReady)
                disabled.Add("Explicit predispatch execution mapping is unresolved: "
                    + string.Join("; ", mapping.Issues.Select(issue => issue.Detail)));
        }

        var progress = current is null ? null : new OfficialCareerProgress(current, availability.Catalog);
        var events = availability.Catalog.Events
            .Select(definition => EventView(definition, progress))
            .ToImmutableArray();
        var selectedDetail = current is null ? null : Detail(current, availability, disabled, progress!);
        return new CareerWorkspace(availability,
            all.Select(Summary).OrderBy(summary => summary.CareerId.Value, StringComparer.Ordinal).ToImmutableArray(),
            active, effective, selectedDetail, events, _capabilities, disabled.ToImmutableArray());
    }

    /// <summary>
    /// Projects the exact frozen goal definitions referenced by a verified race receipt. The current
    /// catalog is never consulted; a missing binding/definition stays unavailable rather than
    /// falling back to today's authored goals or turning absence into NotMet.
    /// </summary>
    private static (ImmutableArray<CareerReceiptGoalDetail> Details, bool Available) ProjectReceiptGoals(
        OfficialCareerSnapshot snapshot, OfficialVerifiedSettlementReceipt receipt)
    {
        if (receipt.Kind != SessionKind.Race)
            return (ImmutableArray<CareerReceiptGoalDetail>.Empty, false);
        var binding = OfficialStarAwards.FindBinding(snapshot, receipt);
        if (binding is null)
            return (receipt.Goals.Select(goal => new CareerReceiptGoalDetail(
                goal.GoalId, goal.GoalId.Value, 0, goal.Predicate, CareerReceiptGoalStatus.Unavailable))
                .ToImmutableArray(), false);
        var definitions = binding.Content.Stages.SelectMany(stage => stage.Goals)
            .Concat(binding.Content.OverallGoals)
            .ToDictionary(goal => goal.Id);
        var available = receipt.Goals.All(goal => definitions.ContainsKey(goal.GoalId));
        var details = receipt.Goals.Select(goal =>
        {
            if (!definitions.TryGetValue(goal.GoalId, out var definition))
                return new CareerReceiptGoalDetail(goal.GoalId, goal.GoalId.Value, 0, goal.Predicate,
                    CareerReceiptGoalStatus.Unavailable);
            return new CareerReceiptGoalDetail(definition.Id, definition.Title, definition.Stars,
                definition.Predicate, ReceiptGoalStatus(goal.Status));
        }).ToImmutableArray();
        return (details, available);
    }

    private static CareerReceiptGoalStatus ReceiptGoalStatus(string status) => status switch
    {
        "Met" => CareerReceiptGoalStatus.Met,
        "NotMet" => CareerReceiptGoalStatus.NotMet,
        "Unknown" => CareerReceiptGoalStatus.Unknown,
        _ => CareerReceiptGoalStatus.Unavailable
    };

    private CareerDetail Detail(
        OfficialCareerSnapshot snapshot, OfficialContentAvailability availability, List<string> workspaceDisabled,
        OfficialCareerProgress progress)
    {
        var binding = snapshot.ActiveBinding;
        var execution = snapshot.ActiveExecution;
        var checkpoint = execution?.Checkpoint;
        var currentEvent = binding is not null
            ? EventView(binding.Content, progress)
            : snapshot.SeriesPlan is { } seriesPlan
                ? EventView(seriesPlan.Content, progress)
            : availability.Catalog.Events.FirstOrDefault() is { } definition
                ? EventView(definition, progress)
                : null;
        var bindingSessions = binding?.Sessions.Select(session =>
        {
            var candidate = checkpoint?.Sessions.FirstOrDefault(entry => entry.SessionId == session.SessionId);
            return new CareerSessionView(session.SessionId, session.Kind,
                candidate?.Status.ToString() ?? "Pending", candidate?.Evidence?.Sha256,
                candidate?.Evidence?.Length, candidate?.Reason);
        }).ToImmutableArray() ?? [];
        var executionSessions = checkpoint?.Sessions.Select(candidate =>
        {
            var branch = candidate.SessionId is { } sessionId ? snapshot.Finality?.CurrentBranchFor(sessionId) : null;
            return new CareerSessionView(candidate.SessionId ?? default, candidate.Kind, candidate.Status.ToString(),
                branch?.LeafSha256 ?? candidate.Evidence?.Sha256, branch?.LeafLength ?? candidate.Evidence?.Length, candidate.Reason);
        })
            .ToImmutableArray() ?? [];

        var receipts = snapshot.Settlements.Select(receipt => new CareerReceiptView(
                CareerReceiptSource.SyntheticFixture, receipt.SessionId, receipt.Kind, receipt.Result,
                receipt.GoalsMet, receipt.RequestFingerprint, receipt.Evidence.Length,
                string.Join("|", receipt.Evidence.Select(evidence => evidence.Fingerprint)),
                receipt.HasFinalDnf, receipt.ClassPosition, receipt.SettledAtUtc))
            .Concat((snapshot.Verified?.Receipts ?? []).Select(receipt =>
            {
                var receiptExecution = execution is { } activeRun
                        && activeRun.AttemptId == receipt.AttemptId
                        && binding?.StageId == receipt.StageId
                    ? activeRun
                    : snapshot.Verified?.CompletedAttempts.FirstOrDefault(a =>
                        a.AttemptId == receipt.AttemptId && a.StageId == receipt.StageId)?.OriginalExecution
                        ?? snapshot.Verified?.ClosedAttempts?.FirstOrDefault(a =>
                            a.AttemptId == receipt.AttemptId && a.StageId == receipt.StageId)?.OriginalExecution;
                var goals = ProjectReceiptGoals(snapshot, receipt);
                return new CareerReceiptView(
                    CareerReceiptSource.VerifiedLmu, receipt.SessionId, receipt.Kind, receipt.Result,
                    receipt.GoalsMet, receipt.RequestFingerprint, receipt.Evidence.Length,
                    string.Join("|", receipt.Evidence.Select(evidence => $"{evidence.Sha256}:{evidence.Length}")),
                    receipt.HasFinalDnf, receipt.ClassPosition, receipt.SettledAtUtc)
                {
                    AttemptId = receipt.AttemptId,
                    EventId = receipt.EventId,
                    RunId = receiptExecution?.RunId,
                    StartedAtUtc = receiptExecution?.RequestedAtUtc,
                    GoalDetails = goals.Details,
                    GoalDetailsAvailable = goals.Available
                };
            }))
            .OrderBy(receipt => receipt.Kind)
            .ThenBy(receipt => receipt.SessionId.Value, StringComparer.Ordinal)
            .ToImmutableArray();

        var ledger = snapshot.SafetyLedger.Select(entry => new CareerLedgerView(
                entry.SessionId, entry.Settlement.Fingerprint.Kind, entry.Settlement.Fingerprint.Source,
                entry.Settlement.Fingerprint.RecordSequence.Count(character => character == 'C'),
                entry.Settlement.Fingerprint.RecordSequence.Count(character => character == 'X'),
                entry.Settlement.Diagnostics.ActualX, entry.Settlement.Diagnostics.DnfExtraX,
                entry.Settlement.Fingerprint.HasFinalDnf, entry.Settlement.Fingerprint.RecordSequence)
                { SafetyChange = entry.Settlement.Diagnostics.FinalChange,
                    SafetyGradeSteps = entry.Settlement.Diagnostics.GradeSteps })
            .OrderBy(entry => entry.SessionId.Value, StringComparer.Ordinal)
            .ToImmutableArray();

        var audits = (snapshot.Verified?.CompletedAttempts ?? []).Select(audit => new CareerAuditView(
                audit.AuditId, audit.AttemptId, audit.Outcome, audit.TerminalReceiptFingerprint, audit.CompletedAtUtc))
            .OrderBy(audit => audit.CompletedAtUtc)
            .ToImmutableArray();
        var reviews = snapshot.Reviews.Select(review => new CareerReviewView(
                review.Id, review.Context.SessionId, review.Context.Kind, review.Status,
                review.Evaluation?.Issues.Length ?? 0, review.Decisions.Length))
            .OrderBy(review => review.SessionId.Value, StringComparer.Ordinal)
            .ToImmutableArray();
        var reviewDecisions = snapshot.Reviews.SelectMany(review => review.Decisions.Select(decision =>
                new CareerReviewDecisionView(review.Id, decision.RequestId, decision.Kind, decision.Reason,
                    decision.EvidenceSummary, decision.ReviewVersion, decision.AtUtc)))
            .OrderBy(decision => decision.AtUtc)
            .ToImmutableArray();
        var finalities = (snapshot.Finality?.Finalities ?? []).Select(finality => new CareerFinalityView(
                finality.FinalityId, finality.SessionId, finality.Kind, finality.FinishStatus,
                finality.FromResumeBranch, finality.SafetyFactsReady, finality.EvidenceSha256, finality.EvidenceLength))
            .OrderBy(finality => finality.SessionId.Value, StringComparer.Ordinal)
            .ToImmutableArray();
        var qualifyingEnds = (snapshot.Verified?.QualifyingEnds ?? [])
            .Where(end => binding is null || end.AttemptId == binding.AttemptId
                && binding.Sessions.Any(session => session.SessionId == end.SessionId && session.Kind == SessionKind.Qualifying))
            .Select(end => new CareerQualifyingEndView(
                end.QualifyingEndId, end.AttemptId, end.SessionId, end.EvidenceSha256, end.EvidenceLength,
                end.Source, end.ObservedAtUtc))
            .OrderBy(end => end.ObservedAtUtc)
            .ToImmutableArray();
        var lifecycle = qualifyingEnds.IsEmpty
            ? execution?.NativeSessionId is { } native
                ? new CareerLifecycleView("NativeBound", $"LMU uniqueSessionID {native} is persisted for this attempt; no in-memory Q→Race proof is required.", qualifyingEnds)
                : new CareerLifecycleView("Unknown", "No native weekend identity or legacy qualifying proof is recorded.", qualifyingEnds)
            : new CareerLifecycleView("Recorded",
                "A typed QualifyingToRace observation is recorded for the displayed attempt.", qualifyingEnds);

        var disabled = workspaceDisabled.ToList();
        if (binding is null) disabled.Add("No active pre-race binding.");
        if (execution is null) disabled.Add("No dispatch reservation for the active attempt.");
        if (execution?.NativeSessionId is not > 0 && qualifyingEnds.IsEmpty)
            disabled.Add("No persisted LMU native weekend identity is recorded.");
        if (finalities.IsEmpty) disabled.Add("No normal-finality decision is recorded.");
        return new CareerDetail(Summary(snapshot), AiFor(snapshot), currentEvent,
            currentEvent?.Goals ?? [], binding is null ? null : new CareerBindingView(
                binding.EventId, binding.AttemptId, binding.StageId, binding.BoundAtUtc,
                binding.ContentSha256, bindingSessions),
            execution is null ? null : new CareerExecutionView(execution.AttemptId, execution.RunId,
                execution.RequestedAtUtc, execution.Eligibility is not null, execution.SetupSha256,
                execution.Eligibility?.Fingerprint, execution.Eligibility?.Layout?.LayoutKey,
                execution.Eligibility?.Layout?.TurnCount, execution.Eligibility?.Layout?.RequiredTrackData,
                checkpoint?.Status.ToString(), checkpoint?.Detail, executionSessions, execution.NativeSessionId)
                {
                    AwaitingResumeResult = execution.ResumeLoad is { } resumed
                        && snapshot.Finality?.IsCurrentLoad(resumed) == true
                        && snapshot.Finality.CurrentBranchFor(resumed.SessionId) is null,
                    ResumeResultRecorded = execution.ResumeLoad is { } finished
                        && snapshot.Finality?.IsCurrentLoad(finished) == true
                        && snapshot.Finality.CurrentBranchFor(finished.SessionId) is not null,
                    RequiresResumeEvidence = snapshot.Finality is { } finalityState && binding is not null
                        && binding.Sessions.Any(session => finalityState.SaveDecisions.LastOrDefault(d =>
                            d.AttemptId == binding.AttemptId && d.SessionId == session.SessionId)?.Decision
                                == OfficialSaveDecisionKind.SaveProgress
                            && finalityState.CurrentBranchFor(session.SessionId) is null)
                },
            snapshot.Career.Stages.OrderBy(stage => stage.Key.Value, StringComparer.Ordinal)
                .Select(stage => new CareerStageView(stage.Key, stage.Value.Participation, stage.Value.Result)).ToImmutableArray(),
            snapshot.Career.Results.OrderBy(result => result.Key.Value, StringComparer.Ordinal)
                .Select(result => new CareerResultView(result.Key, result.Value)).ToImmutableArray(),
            ledger, receipts, audits, reviews, reviewDecisions, finalities, lifecycle,
              ProfileMapping(), disabled.ToImmutableArray(),
              (snapshot.Verified?.ClosedAttempts ?? []).Select(closed => new CareerClosedAttemptView(
                  closed.AttemptId, closed.EventId, closed.OriginalExecution?.RunId,
                  closed.OriginalExecution?.RequestedAtUtc ?? closed.OriginalBinding.BoundAtUtc, closed.ClosedAtUtc, closed.Reason,
                  closed.OriginalBinding.Sessions.Select(s =>
                  {
                      var candidate = closed.OriginalExecution?.Checkpoint?.Sessions.SingleOrDefault(c => c.Kind == s.Kind);
                      return new CareerClosedSessionView(s.SessionId, s.Kind, candidate?.Evidence?.Sha256, candidate?.Result?.FinishPosition);
                  }).ToImmutableArray())).ToImmutableArray())
        {
            Series = SeriesFor(snapshot),
            BestLaps = (snapshot.Verified?.BestLaps ?? []).Select(lap => new CareerBestLapView(
                lap.TrackAssetId, lap.LayoutKey, lap.TrackName, lap.CarAssetId, lap.CarName,
                lap.LapTime, lap.Kind, lap.SettledAtUtc)).ToImmutableArray()
        };
    }

    private AiProfile? AiFor(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.Entry is not { IsRated: true } entry) return null;
        var eventId = snapshot.ActiveBinding?.EventId ?? snapshot.Career.ActiveAttempt?.EventId;
        var delta = eventId is { } id && ContentFor(id) is { } content
            ? content.Execution.Ai.EventDelta : 0;
        return AiProfile.Manual(entry.InitialAi!.Value, delta, entry.AiAdjustment) with
            { Source = entry.AiSource == "Placement" ? AiSource.Placement : AiSource.Manual };
    }

    /// <summary>
    /// Current round plus verified accumulated points. Between rounds NextStageIndex is the next
    /// round to bind; after completion the last archived attempt identifies the final points.
    /// </summary>
    private static CareerSeriesView? SeriesFor(OfficialCareerSnapshot snapshot)
    {
        if (snapshot.SeriesPlan is not { } plan || plan.Rounds.IsDefaultOrEmpty) return null;
        var attempt = snapshot.Career.ActiveAttempt;
        var attemptId = attempt?.Id
            ?? snapshot.Verified?.CompletedAttempts.LastOrDefault(a => a.EventId == plan.EventId)?.AttemptId;
        if (attemptId is null) return null;
        var index = attempt is not null && attempt.EventId == plan.EventId
            ? Math.Clamp(attempt.NextStageIndex, 0, plan.Rounds.Length - 1)
            : plan.Rounds.Length - 1;
        var round = plan.Rounds[index];
        var lockedCar = plan.Rounds[0].SelectedCarAssetId;
        var execution = lockedCar is null ? round.Execution
            : round.Execution with { CarAssetId = lockedCar };
        var points = (snapshot.Verified?.Receipts ?? [])
            .Where(receipt => receipt.AttemptId == attemptId && receipt.Kind == SessionKind.Race
                && receipt.ChampionshipPoints is not null)
            .Sum(receipt => receipt.ChampionshipPoints!.Value);
        return new CareerSeriesView(index + 1, plan.Rounds.Length, points, round.Title, round.Venue,
            round.StageId, execution) { Dispatch = round.Dispatch };
    }

    private static CareerSummary Summary(OfficialCareerSnapshot snapshot) => new(
        snapshot.Career.Id, snapshot.Career.Grade, snapshot.Safety.GradeScore,
        snapshot.Career.OwnershipConfirmed, snapshot.SyntheticFixture, snapshot.Revision,
        snapshot.ActiveBinding?.AttemptId ?? snapshot.Career.ActiveAttempt?.Id,
        snapshot.ActiveBinding?.EventId ?? snapshot.Career.ActiveAttempt?.EventId)
        {
            Entry = snapshot.Entry,
            ActiveAiDifficulty = snapshot.ActiveExecution?.Setup.AiDifficulty,
            EarnedStars = OfficialStarAwards.Read(snapshot).Sum(award => award.Stars),
            Series = SeriesFor(snapshot)
        };

    private static CareerEventView EventView(EventDefinition definition, OfficialCareerProgress? progress)
    {
        var stage = definition.Stages.FirstOrDefault();
        var goals = definition.AllGoals.Select(goal => new CareerGoalView(
            goal.Id, goal.Title, goal.Stars, goal.Predicate, progress?.IsComplete(definition.Id, goal) == true)).ToImmutableArray();
        return new CareerEventView(definition.Id, definition.Title, definition.Type, definition.RequiredGrade,
            definition.StarsRequired, definition.Prerequisites.ToImmutableArray(), stage?.RaceInfo, goals);
    }

    private static CareerEventView EventView(FrozenOfficialEvent content, OfficialCareerProgress progress)
    {
        var stage = content.Stages.IsDefaultOrEmpty ? null : content.Stages[0];
        var goals = content.Stages.SelectMany(s => s.Goals).Concat(content.OverallGoals)
            .Select(goal => new CareerGoalView(goal.Id, goal.Title, goal.Stars, goal.Predicate, progress.IsComplete(content.Id, goal)))
            .ToImmutableArray();
        return new CareerEventView(content.Id, content.Title, content.Type, content.RequiredGrade,
            content.StarsRequired, content.Prerequisites, stage?.RaceInfo, goals);
    }
}
