using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Practice;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Practice;

/// <summary>
/// Explicit Practice-session application service. It builds a Practice-only weekend from the
/// authored event content and reviewed machine profile, verifies fresh LIVE LMU ownership of the
/// exact season/track/car, then delegates to an independent coordinator whose in-memory state is
/// separate from the formal domain, with a shared live-operation lease. It never launches LMU,
/// never creates a formal binding and never awards anything.
/// </summary>
public sealed class PracticeSessionService : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan AvailabilityMaxAge = TimeSpan.FromMinutes(2);

    private readonly IDispatchProfileSource _profile;
    private readonly ILmuAvailabilityVerifier _availability;
    private readonly LmuAutomationCoordinator _coordinator;
    private readonly Func<CancellationToken, Task<string?>>? _formalActivityGuard;
    private readonly CareerCapabilities _capabilities;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SessionKind _sessionKind;
    private readonly object _sync = new();

    private PracticeOperationLifetime? _operation;
    private TaskCompletionSource? _startCompletion;
    private Task? _shutdownTask;
    private bool _startInProgress;
    private bool _coordinatorStarted;
    private bool _disposed;
    private int _controlDrain;

    /// <summary>Deterministic test hook. Production never sets this.</summary>
    internal Func<Task>? ControlDrainBarrier { get; set; }

    public PracticeSessionService(
        IDispatchProfileSource profile,
        ILmuAvailabilityVerifier availability,
        LmuAutomationCoordinator coordinator,
        Func<CancellationToken, Task<string?>>? formalActivityGuard = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(profile, availability, coordinator, CareerCapabilities.Current,
            formalActivityGuard, utcNow)
    {
    }

    /// <summary>Composition seam for the central production or isolated capability.</summary>
    internal PracticeSessionService(
        IDispatchProfileSource profile,
        ILmuAvailabilityVerifier availability,
        LmuAutomationCoordinator coordinator,
        CareerCapabilities capabilities,
        Func<CancellationToken, Task<string?>>? formalActivityGuard = null,
        Func<DateTimeOffset>? utcNow = null,
        SessionKind sessionKind = SessionKind.Practice)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _availability = availability ?? throw new ArgumentNullException(nameof(availability));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _formalActivityGuard = formalActivityGuard;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _sessionKind = sessionKind;
        _coordinator.Changed += CoordinatorChanged;
    }

    /// <summary>TRUE only when the central capability allows dispatch.</summary>
    public bool IsEnabled => _capabilities.DispatchEnabled;

    public bool IsBusy { get { lock (_sync) return _startInProgress || _controlDrain > 0; } }

    /// <summary>Current-process Practice display state only; never restored.</summary>
    public LmuRun? Current => _coordinator.Current;

    public Task<LmuRun> CheckResultAsync(CancellationToken ct = default) => _coordinator.CheckStandaloneResultAsync(ct);

    /// <summary>Forwards in-memory Practice transitions.
    /// Preflight-only state is represented by <see cref="StartAsync"/> returning, not by a run.</summary>
    public event EventHandler<LmuRun>? Changed;

    public Task<string?> CheckFormalActivityAsync(CancellationToken ct = default) =>
        _formalActivityGuard?.Invoke(ct) ?? Task.FromResult<string?>(null);

    public Task<PracticeSessionRunResult> StartAsync(PracticeSessionConfiguration configuration,
        EventContent content, DispatchProfile? profile, CancellationToken ct = default) =>
        StartCoreAsync(configuration, content, profile, ct, useAuthoredProfile: true);

    private async Task<PracticeSessionRunResult> StartCoreAsync(PracticeSessionConfiguration configuration,
        EventContent content, DispatchProfile? authoredProfile, CancellationToken ct,
        bool useAuthoredProfile = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!IsEnabled)
            return Blocked("Practice is disabled by the central dispatch capability; no profile, ownership read, bridge probe or mutation is allowed.");
        if (configuration.AiDifficulty is < 75 or > 100)
            return Blocked("Practice AI difficulty must be within 75–100.");
        if (configuration.Length <= TimeSpan.Zero
            || Math.Round(configuration.Length.TotalMinutes) <= 0
            || Math.Round(configuration.Length.TotalMinutes) > int.MaxValue)
            return Blocked("Practice length must be a positive duration that encodes to at least one whole minute.");
        if (!TryBeginStart(ct, out var operation, out var startBlockedReason))
            return Blocked(startBlockedReason);

        try
        {
            operation.Token.ThrowIfCancellationRequested();

            if (_formalActivityGuard is not null)
            {
                var formalBlock = await _formalActivityGuard(operation.Token).ConfigureAwait(false);
                operation.Token.ThrowIfCancellationRequested();
                if (formalBlock is not null)
                    return Blocked(formalBlock);
            }

            var profile = useAuthoredProfile ? authoredProfile : _profile.Current;
            if (profile is null)
                return Blocked(_profile.Reason is { Length: > 0 } reason
                    ? reason
                    : "The reviewed dispatch profile is missing.");
            if (!DispatchProfile.IsSupportedVersion(profile.ProfileVersion))
                return Blocked($"The reviewed profile version '{profile.ProfileVersion}' is not supported by this build.");
            if (profile.ReviewedMapping is null)
                return Blocked("The reviewed dispatch profile has no exact LMU mapping.");

            var mapping = content.ForCar(string.IsNullOrWhiteSpace(profile.ReviewedMapping.CarAssetId)
                ? content.Execution.CarAssetId : profile.ReviewedMapping.CarAssetId).ResolveExecutionMapping(profile.ReviewedMapping);
            if (!mapping.IsReady)
                return Blocked("Explicit reviewed execution mapping is not ready: "
                    + string.Join("; ", mapping.Issues.Select(issue => issue.Code + ": " + issue.Detail)), mapping: mapping);
            if (content.Execution.Sessions.IsDefaultOrEmpty)
                return Blocked("The reviewed execution profile has no session conditions for a Practice run.", mapping: mapping);

            var carAssetId = configuration.CarAssetId ?? content.Execution.CarAssetId;
            if (string.IsNullOrWhiteSpace(carAssetId)) return Blocked("Choose a car before starting practice.");
            var availabilityRequest = new LmuAvailabilityRequest(Guid.NewGuid(), content.Execution.Season,
                content.Execution.TrackAssetId, carAssetId, configuration.CarAssetId is null ? null : "GT3");
            var seasonBlock = await _coordinator.PrepareSeasonAsync(availabilityRequest.SeasonId,
                operation.Token).ConfigureAwait(false);
            if (seasonBlock is not null) return Blocked(seasonBlock, mapping: mapping);
            var proof = await _availability.VerifyPreDispatchAsync(
                availabilityRequest, operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            if (!ExactVerified(proof, availabilityRequest))
                return Blocked("LIVE LMU did not verify the exact season/track/car ownership: "
                    + AvailabilityFailureReason(proof), availability: proof, mapping: mapping);

            var request = BuildRequest(configuration, carAssetId, content);
            lock (_sync)
            {
                if (operation.Token.IsCancellationRequested)
                    return Blocked("Practice start was cancelled during preflight; no run was created.");
                _coordinatorStarted = true;
            }

            // Launch is deliberately hard-coded false. Practice never starts LMU or Steam.
            // Revalidate proof freshness under the shared live-operation lease before setup.
            var run = await _coordinator.StartStandaloneAsync(request, _sessionKind,
                token => Task.FromResult(AdmissionBlock(proof, availabilityRequest, token)),
                operation.Token).ConfigureAwait(false);
            return new(MapStatus(run), ReasonFor(run), run, proof, mapping);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !CoordinatorStarted())
        {
            // Only preflight cancellation is known to precede any game mutation.
            return Blocked(CancellationReason());
        }
        catch (LmuAutomationPreAdmissionException exception)
        {
            return Blocked(exception.Message);
        }
        finally
        {
            TaskCompletionSource? completion;
            lock (_sync)
            {
                _startInProgress = false;
                completion = _startCompletion;
                _startCompletion = null;
                _operation = null;
                _coordinatorStarted = false;
            }
            operation.Dispose();
            completion?.TrySetResult();
        }
    }

    public async Task CancelAsync(CancellationToken ct = default)
    {
        BeginControl();
        try
        {
            PracticeOperationLifetime? operation;
            lock (_sync) operation = _operation;
            if (ControlDrainBarrier is { } barrier) await barrier().ConfigureAwait(false);

            // The captured lifetime is linked into the coordinator's operation token. Never forward
            // a delayed Cancel to whatever the coordinator happens to be running now.
            operation?.TryCancel();
        }
        finally
        {
            EndControl();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            return new ValueTask(_shutdownTask ??= Task.Run(ShutdownCoreAsync));
        }
    }

    private async Task ShutdownCoreAsync()
    {
        PracticeOperationLifetime? operation;
        Task completion;
        lock (_sync)
        {
            operation = _operation;
            completion = _startCompletion?.Task ?? Task.CompletedTask;
        }

        try
        {
            operation?.TryCancel();
            await completion.ConfigureAwait(false);
        }
        finally
        {
            _coordinator.Changed -= CoordinatorChanged;
        }
    }

    // Synchronous fallback for DI/legacy callers; the operation itself only uses background continuations.
    public void Dispose() => DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();

    private bool TryBeginStart(CancellationToken callerToken, out PracticeOperationLifetime operation,
        out string blockedReason)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                operation = null!;
                blockedReason = "The Practice service is disposed.";
                return false;
            }
            if (_startInProgress)
            {
                operation = null!;
                blockedReason = "A Practice start is already in progress; wait for it to finish or cancel it before starting another.";
                return false;
            }
            if (_controlDrain > 0)
            {
                operation = null!;
                blockedReason = "A Practice cancel control is still completing; retry after it finishes.";
                return false;
            }

            operation = new PracticeOperationLifetime(callerToken);
            _operation = operation;
            _startCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startInProgress = true;
            _coordinatorStarted = false;
            blockedReason = string.Empty;
            return true;
        }
    }

    private void BeginControl()
    {
        lock (_sync) _controlDrain++;
    }

    private void EndControl()
    {
        lock (_sync) _controlDrain--;
    }

    private string CancellationReason()
    {
        return "Practice start was cancelled during preflight; no run was created.";
    }

    private bool CoordinatorStarted()
    {
        lock (_sync) return _coordinatorStarted;
    }

    private string? AdmissionBlock(LmuAvailabilitySnapshot proof, LmuAvailabilityRequest issued,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ExactVerified(proof, issued)
            ? null
            : "The LIVE ownership proof expired or no longer matches before the run could start; no run was persisted and the bridge was not contacted.";
    }

    private void CoordinatorChanged(object? sender, LmuRun run) => Changed?.Invoke(this, run);

    private bool ExactVerified(LmuAvailabilitySnapshot proof, LmuAvailabilityRequest issued) =>
        proof.IsVerified
        && proof.Purpose == LmuAvailabilityPurpose.PreDispatchRecheck
        && proof.Request.RequestId != Guid.Empty
        && proof.Request.RequestId == issued.RequestId
        && proof.Request.SeasonId == issued.SeasonId
        && proof.Request.TrackAssetId == issued.TrackAssetId
        && proof.Request.CarAssetId == issued.CarAssetId
        && proof.IsUsableAt(_utcNow(), AvailabilityMaxAge);

    private LmuWeekendSetupRequest BuildRequest(PracticeSessionConfiguration configuration, string carAssetId, EventContent content)
    {
        var execution = content.Execution;
        var reviewedSession = execution.Sessions.FirstOrDefault(session => session.Kind == SessionKind.Qualifying)
            ?? execution.Sessions.First();
        return new LmuWeekendSetupRequest(
            execution.Season,
            execution.TrackAssetId,
            carAssetId,
            execution.CarClass,
            execution.GridClasses.ToArray(),
            configuration.Solo ? 0 : execution.ParticipantCountExpectation,
            configuration.Solo ? 95 : configuration.AiDifficulty ?? execution.Ai.EffectiveValue,
            [
                new LmuWeekendSession(
                    _sessionKind,
                    configuration.Solo ? Enumerable.Repeat(new LmuWeatherNode(LmuSkyCover.Clear, 0), 5).ToArray() : reviewedSession.Weather,
                    configuration.Solo ? new LmuRoadState(LmuTrackRubber.Natural, LmuStandingWater.Dry) : reviewedSession.Road,
                    configuration.Length,
                    configuration.Solo ? LmuRaceStartTime.Afternoon : reviewedSession.StartTime)
            ],
            configuration.Solo ? 1 : execution.WearMultiplier, execution.GridMode, Solo: configuration.Solo)
            { Rules = configuration.Solo ? null : execution.Rules };
    }

    private static PracticeSessionRunStatus MapStatus(LmuRun run) => run.Status switch
    {
        LmuRunStatus.AwaitingResult => PracticeSessionRunStatus.Loaded,
        LmuRunStatus.EvidenceCaptured => PracticeSessionRunStatus.Completed,
        LmuRunStatus.Failed => PracticeSessionRunStatus.Failed,
        _ => PracticeSessionRunStatus.Failed
    };

    private static string ReasonFor(LmuRun run) => run.Status switch
    {
        LmuRunStatus.AwaitingResult => "Practice loaded. Click Drive yourself in LMU, then return to check the result.",
        LmuRunStatus.EvidenceCaptured =>
            "Practice finished. No progress, evidence archive, formal binding or settlement was saved.",
        _ => $"Practice run {run.RunId} did not complete: {run.Detail ?? run.Status.ToString()}."
    };

    private static string AvailabilityFailureReason(LmuAvailabilitySnapshot snapshot) =>
        snapshot.Issues.IsDefaultOrEmpty
            ? "the proof is not usable (stale, not verified, or context mismatch)."
            : string.Join("; ", snapshot.Issues.Select(issue => issue.Code + ": " + issue.Detail));

    private static PracticeSessionRunResult Blocked(string reason,
        LmuAvailabilitySnapshot? availability = null, ExecutionMapping? mapping = null) =>
        new(PracticeSessionRunStatus.Blocked, reason, null, availability, mapping);
}
