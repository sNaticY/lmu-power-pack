#nullable enable
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>
/// The complete identity frozen when the player starts or confirms a weekend action. Later reads
/// may update the view, but dispatch uses these values rather than the current mutable selection.
/// </summary>
public sealed record FrozenWeekendIntent(
    CareerId CareerId,
    EventId EventId,
    string CarAssetId,
    long WorkspaceRevision = 0,
    CareerId? ExpectedActiveCareerId = null,
    AttemptId? ExpectedActiveAttemptId = null)
{
    public string OperationKey => CareerId.Value + ":" + EventId.Value + ":" + CarAssetId
        + (ExpectedActiveCareerId is { } activeCareer ? ":source:" + activeCareer.Value : "")
        + (ExpectedActiveAttemptId is { } activeAttempt ? ":attempt:" + activeAttempt.Value : "");

    public FrozenWeekendIntent WithExpectedSource(WeekendStartDecision decision) => this with
    {
        ExpectedActiveCareerId = decision.ActiveCareerId,
        ExpectedActiveAttemptId = decision.ActiveAttemptId
    };
}

/// <summary>
/// Small per-operation state for a two-phase close/dispatch retry. It is deliberately concrete:
/// it only remembers the frozen identities and whether each durable stage was attempted.
/// </summary>
public sealed class CareerWeekendOperationState(
    FrozenWeekendIntent intent,
    Guid dispatchRequestId,
    Guid closeRequestId,
    CloseAttemptIntent? closeIntent = null)
{
    public FrozenWeekendIntent Intent { get; } = intent;
    public Guid DispatchRequestId { get; } = dispatchRequestId;
    public Guid CloseRequestId { get; } = closeRequestId;
    public CloseAttemptIntent? CloseIntent { get; internal set; } = closeIntent;
    internal bool CloseCompleted { get; set; }
    internal bool DispatchAttempted { get; set; }
}

public enum WeekendStartDecisionKind
{
    Ready,
    RestartWithoutSave,
    CloseRequired,
}

/// <summary>Read-only preparation result: the component only displays it or opens confirmation.</summary>
public sealed record WeekendStartDecision(
    WeekendStartDecisionKind Kind,
    string Message,
    CareerId? ActiveCareerId = null,
    AttemptId? ActiveAttemptId = null,
    long? NativeSessionId = null,
    CloseAttemptPreview? ClosePreview = null);

/// <summary>
/// Narrow orchestration for the existing close/restart/start entries. The controller owns the
/// background task, busy state and request ids; this service only performs the multi-step durable
/// work and never calls back into the controller, Razor, DOM or translations.
/// </summary>
public sealed class CareerWeekendOperations
{
    private readonly Func<CareerId?, CancellationToken, Task<CareerWorkspace>> _load;
    private readonly Func<CareerId, AttemptId, CancellationToken, Task<CloseAttemptPreview>> _previewClose;
    private readonly Func<Guid, CloseAttemptIntent, CancellationToken, Task<CareerOperationResult>> _closeAttempt;
    private readonly Func<Guid, CareerId, EventId, string, CancellationToken, Task<CareerOperationResult>> _dispatch;
    private readonly Func<CareerId, CancellationToken, Task<CareerResumeState>> _resumeState;
    private readonly Func<long, CancellationToken, Task<CareerContinueLiveState>>? _liveState;

    public CareerWeekendOperations(OfficialCareerCoordinator coordinator, ILmuReadOnlyHttp? live = null)
        : this(coordinator.LoadAsync, coordinator.PreviewCloseAttemptAsync, coordinator.CloseAttemptAsync,
            (requestId, careerId, eventId, car, ct) =>
                coordinator.BeginWeekendAsync(requestId, careerId, eventId, car, ct),
            coordinator.GetResumeStateAsync,
            live is null ? null : (nativeId, ct) => CareerContinueLiveState.InspectAsync(live, nativeId, ct))
    {
    }

    internal CareerWeekendOperations(
        Func<CareerId?, CancellationToken, Task<CareerWorkspace>> load,
        Func<CareerId, AttemptId, CancellationToken, Task<CloseAttemptPreview>> previewClose,
        Func<Guid, CloseAttemptIntent, CancellationToken, Task<CareerOperationResult>> closeAttempt,
        Func<Guid, CareerId, EventId, string, CancellationToken, Task<CareerOperationResult>> dispatch,
        Func<CareerId, CancellationToken, Task<CareerResumeState>> resumeState,
        Func<long, CancellationToken, Task<CareerContinueLiveState>>? liveState = null)
    {
        _load = load;
        _previewClose = previewClose;
        _closeAttempt = closeAttempt;
        _dispatch = dispatch;
        _resumeState = resumeState;
        _liveState = liveState;
    }

    /// <summary>Inspects the active weekend and keeps a close action available when no save exists.</summary>
    public async Task<WeekendStartDecision> PrepareStartAsync(FrozenWeekendIntent intent,
        CancellationToken ct = default)
    {
        var workspace = await _load(null, ct).ConfigureAwait(false);
        if (workspace.ActiveCareerId is not { } activeCareerId)
            return new(WeekendStartDecisionKind.Ready, "Ready to start the selected weekend.");

        var active = (await _load(activeCareerId, ct).ConfigureAwait(false)).Selected;
        if (active?.Summary.ActiveAttemptId is not { } attempt)
            return new(WeekendStartDecisionKind.Ready, "Ready to start the selected weekend.");

        var nativeSessionId = active.Execution?.NativeSessionId;
        if (active.Series is not null && active.Binding is null
            && activeCareerId == intent.CareerId && active.Summary.ActiveEventId == intent.EventId)
            return new(WeekendStartDecisionKind.Ready, "Ready to start the next series round.");
        var resumeState = await _resumeState(activeCareerId, ct).ConfigureAwait(false);
        var hasUnsettledResults = active.Execution?.Sessions.Any(session => session.EvidenceSha256 is not null
            && !active.Receipts.Any(receipt => receipt.SessionId == session.SessionId)) == true;
        if (!hasUnsettledResults && (active.Execution?.RunStatus is "Failed" or "Abandoned"
            || resumeState.AttemptId == attempt && !resumeState.HasMatchedSave && active.Series is null))
            return new(WeekendStartDecisionKind.RestartWithoutSave,
                "No saved race is available; the previous attempt can be closed and restarted automatically.",
                activeCareerId, attempt, nativeSessionId);

        var preview = await _previewClose(activeCareerId, attempt, ct).ConfigureAwait(false);
        if (hasUnsettledResults && preview.Intent is not null)
            preview = preview with { Reason = "This weekend has results awaiting settlement. You can settle them in Results or abandon the weekend." };
        return new(WeekendStartDecisionKind.CloseRequired, preview.Reason, activeCareerId, attempt,
            nativeSessionId, preview);
    }

    /// <summary>
    /// Re-inspects at execution time, then closes the previous attempt when that is the only safe
    /// path and dispatches the frozen weekend in one controller-owned task. A retry after an
    /// exception resumes the attempted stage with the same request identities.
    /// </summary>
    public async Task<CareerOperationResult> StartAsync(CareerWeekendOperationState operation,
        CancellationToken ct = default)
    {
        var intent = operation.Intent;
        if (operation.DispatchAttempted)
            return await DispatchAsync(operation, ct).ConfigureAwait(false);

        if (operation.CloseIntent is { } frozenClose && !operation.CloseCompleted)
        {
            var replayedClose = await _closeAttempt(operation.CloseRequestId, frozenClose, ct).ConfigureAwait(false);
            if (!replayedClose.IsSuccess) return replayedClose;
            operation.CloseCompleted = true;
            return await DispatchAsync(operation, ct).ConfigureAwait(false);
        }
        if (operation.CloseCompleted)
            return await DispatchAsync(operation, ct).ConfigureAwait(false);

        WeekendStartDecision decision;
        try
        {
            decision = await PrepareStartAsync(intent, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return await BlockedAsync(operation.DispatchRequestId, intent,
                "The previous weekend could not be inspected. Nothing was changed. " + ex.Message, null, ct)
                .ConfigureAwait(false);
        }

        if (decision.Kind == WeekendStartDecisionKind.CloseRequired)
            return await BlockedAsync(operation.DispatchRequestId, intent, decision.Message,
                decision.ActiveAttemptId, ct).ConfigureAwait(false);

        if (decision.Kind == WeekendStartDecisionKind.RestartWithoutSave)
        {
            if (decision.ActiveCareerId != intent.ExpectedActiveCareerId
                || decision.ActiveAttemptId != intent.ExpectedActiveAttemptId)
                return await BlockedAsync(operation.DispatchRequestId, intent,
                    "The active attempt changed after the start check. Refresh and confirm before closing it.",
                    decision.ActiveAttemptId, ct).ConfigureAwait(false);

            if (decision.ActiveCareerId is not { } activeCareerId
                || decision.ActiveAttemptId is not { } activeAttemptId)
                return await BlockedAsync(operation.DispatchRequestId, intent,
                    "The previous attempt changed before it could be closed.", null, ct).ConfigureAwait(false);

            if (_liveState is { } inspect)
            {
                var live = await inspect(decision.NativeSessionId ?? 0, ct).ConfigureAwait(false);
                if (live.Location != CareerContinueLocation.Idle)
                {
                    var reason = live.Location == CareerContinueLocation.CurrentWeekend
                        ? "Return to LMU's main menu before starting a new weekend. Your current race has not been changed."
                        : live.Reason;
                    return await BlockedAsync(operation.DispatchRequestId, intent, reason, activeAttemptId, ct)
                        .ConfigureAwait(false);
                }
            }

            var preview = await _previewClose(activeCareerId, activeAttemptId, ct).ConfigureAwait(false);
            if (preview.Intent is not { } closeIntent)
                return await BlockedAsync(operation.DispatchRequestId, intent, preview.Reason, activeAttemptId, ct)
                    .ConfigureAwait(false);

            operation.CloseIntent = closeIntent;
            var closed = await _closeAttempt(operation.CloseRequestId, closeIntent, ct).ConfigureAwait(false);
            if (!closed.IsSuccess) return closed;
            operation.CloseCompleted = true;
            return await DispatchAsync(operation, ct).ConfigureAwait(false);
        }

        // A normal start must not turn a newly appeared active attempt into an automatic close.
        if (intent.ExpectedActiveCareerId is not null || intent.ExpectedActiveAttemptId is not null)
            return await BlockedAsync(operation.DispatchRequestId, intent,
                "The previous attempt is no longer active. Refresh and start again.", null, ct)
                .ConfigureAwait(false);

        return await DispatchAsync(operation, ct).ConfigureAwait(false);
    }

    private async Task<CareerOperationResult> DispatchAsync(CareerWeekendOperationState operation,
        CancellationToken ct)
    {
        operation.DispatchAttempted = true;
        return await _dispatch(operation.DispatchRequestId, operation.Intent.CareerId,
            operation.Intent.EventId, operation.Intent.CarAssetId, ct).ConfigureAwait(false);
    }

    /// <summary>Closes one attempt and leaves the only follow-up work to the controller.</summary>
    public Task<CareerOperationResult> CloseAsync(Guid requestId, CloseAttemptIntent intent,
        CancellationToken ct = default) => _closeAttempt(requestId, intent, ct);

    /// <summary>
    /// Read-only confirmation used only after an uncertain cancellation. An existing native execution
    /// for the frozen target means the dispatch reached observation and the start operation is no
    /// longer a retry candidate; absence keeps it available for replay.
    /// </summary>
    public async Task<bool> IsDispatchConfirmedAsync(CareerWeekendOperationState operation,
        CancellationToken ct = default)
    {
        if (!operation.DispatchAttempted) return false;
        var workspace = await _load(operation.Intent.CareerId, ct).ConfigureAwait(false);
        var selected = workspace.Selected;
        return workspace.ActiveCareerId == operation.Intent.CareerId
            && selected?.Summary.ActiveEventId?.Value == operation.Intent.EventId.Value
            && selected.Summary.ActiveAttemptId is not null
            && selected.Execution is { NativeSessionId: > 0 };
    }

    /// <summary>Close and dispatch are one durable sequence; a failed close never dispatches.</summary>
    public async Task<CareerOperationResult> CloseAndStartAsync(CareerWeekendOperationState operation,
        CancellationToken ct = default)
    {
        if (operation.DispatchAttempted)
            return await DispatchAsync(operation, ct).ConfigureAwait(false);

        if (!operation.CloseCompleted)
        {
            if (operation.CloseIntent is not { } closeIntent)
                return await BlockedAsync(operation.DispatchRequestId, operation.Intent,
                    "The close confirmation is unavailable. Refresh and confirm again.", null, ct)
                    .ConfigureAwait(false);

            var closed = await _closeAttempt(operation.CloseRequestId, closeIntent, ct).ConfigureAwait(false);
            if (!closed.IsSuccess) return closed;
            operation.CloseCompleted = true;
        }

        return await DispatchAsync(operation, ct).ConfigureAwait(false);
    }

    private async Task<CareerOperationResult> BlockedAsync(Guid requestId, FrozenWeekendIntent intent,
        string reason, AttemptId? attemptId, CancellationToken ct)
    {
        var workspace = await _load(intent.CareerId, ct).ConfigureAwait(false);
        return new(CareerOperationStatus.Blocked, reason, requestId, intent.CareerId, attemptId, null, workspace);
    }
}
