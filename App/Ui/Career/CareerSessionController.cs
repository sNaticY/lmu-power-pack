using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LMUPowerPack.App.Ui.Career;

public sealed record CareerSessionState(CareerWorkspace? Workspace, bool IsBusy,
    string Operation, string Message, string Error, CareerOperationStatus? Outcome = null,
    bool ManualResultCheck = false);

/// <summary>Root-lifetime task owner; navigating away never cancels a weekend.</summary>
public sealed class CareerSessionController : IAsyncDisposable, IDisposable
{
    private readonly Func<Guid, CareerId, CancellationToken, Task<CareerOperationResult>> _dispatch;
    private readonly Func<Guid, CareerId, AttemptId, CancellationToken, Task<CareerOperationResult>> _settle;
    private readonly Func<CareerId, AttemptId, CancellationToken, Task<CareerOperationResult>> _record;
    private readonly Func<Guid, NativeBindingRecoveryIntent, CancellationToken, Task<CareerOperationResult>>? _recoverNative;
    private readonly Func<Guid, CareerId, AttemptId, CancellationToken, Task<CareerOperationResult>>? _resumeObservation;
    private readonly CareerWeekendOperations? _weekend;
    private readonly ILogger<CareerSessionController> _logger;
    private readonly bool _manualResultChecks;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, Guid> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CareerWeekendOperationState> _weekendOperations = new(StringComparer.Ordinal);
    private CareerSessionState _state = new(null, false, "", "", "");
    private Task _task = Task.CompletedTask;
    private Task? _shutdownTask;
    private CancellationTokenSource? _operationCancellation;
    private bool _disposed;

    public CareerSessionController(OfficialCareerCoordinator coordinator,
        ILogger<CareerSessionController>? logger = null, CareerWeekendOperations? weekends = null)
        : this(coordinator.BeginWeekendAsync, coordinator.SettleAttemptAsync, coordinator.RecordLifecycleAsync,
            logger, weekends)
    { _manualResultChecks = coordinator.ManualResultChecks;
        _recoverNative = coordinator.RecoverNativeBindingAsync;
        _resumeObservation = coordinator.ResumeWeekendObservationAsync; }

    internal CareerSessionController(
        Func<Guid, CareerId, CancellationToken, Task<CareerOperationResult>> dispatch,
        Func<Guid, CareerId, AttemptId, CancellationToken, Task<CareerOperationResult>> settle,
        Func<CareerId, AttemptId, CancellationToken, Task<CareerOperationResult>> record,
        ILogger<CareerSessionController>? logger = null,
        CareerWeekendOperations? weekends = null)
    { _dispatch = dispatch; _settle = settle; _record = record; _weekend = weekends;
        _logger = logger ?? NullLogger<CareerSessionController>.Instance; }

    public event EventHandler? Changed;
    public CareerSessionState State { get { lock (_sync) return _state; } }
    public bool IsBusy => State.IsBusy;
    public Task Completion { get { lock (_sync) return _task; } }

    public bool StartDispatch(CareerId careerId) => Begin("dispatch:" + careerId.Value,
        (id, ct) => _dispatch(id, careerId, ct), clearOnReturnedResult: true);

    /// <summary>Existing start path: prepare, optional close, then dispatch in one controller task.</summary>
    public bool StartWeekend(FrozenWeekendIntent intent)
    {
        if (_weekend is null) return false;
        var key = "dispatch:" + intent.OperationKey;
        return Begin(key, (id, ct) =>
            _weekend.StartAsync(WeekendOperation(key, id, intent), ct), clearOnReturnedResult: true);
    }

    /// <summary>Close the previewed attempt; no second dispatch is implied.</summary>
    public bool CloseAttempt(CloseAttemptIntent intent) => _weekend is not null
        && Begin("close:" + intent.CareerId.Value + ":" + intent.AttemptId.Value + ":" + intent.ConfirmationFingerprint,
            (id, ct) => _weekend.CloseAsync(id, intent, ct), clearOnReturnedResult: true);

    /// <summary>Close the confirmed attempt and dispatch the frozen replacement weekend.</summary>
    public bool CloseAndStartWeekend(CloseAttemptIntent closeIntent, FrozenWeekendIntent restartIntent)
    {
        if (_weekend is null) return false;
        var key = "dispatch:" + restartIntent.OperationKey + ":close:" + closeIntent.AttemptId.Value
            + ":" + closeIntent.ConfirmationFingerprint;
        return Begin(key, (id, ct) =>
            _weekend.CloseAndStartAsync(WeekendOperation(key, id, restartIntent, closeIntent), ct),
            clearOnReturnedResult: true);
    }

    private CareerWeekendOperationState WeekendOperation(string key, Guid dispatchRequestId,
        FrozenWeekendIntent intent, CloseAttemptIntent? closeIntent = null)
    {
        lock (_sync)
        {
            if (_weekendOperations.TryGetValue(key, out var existing)) return existing;

            // A close-only confirmation is retained only for the exact same operation key. A new
            // target/source must not reuse an old close confirmation; drop any such stale state so
            // its old request id cannot remain in the controller dictionaries.
            foreach (var stale in _weekendOperations
                         .Where(pair => !pair.Value.DispatchAttempted
                             && pair.Value.Intent.CareerId == intent.CareerId
                             && pair.Value.Intent.EventId == intent.EventId
                             && pair.Value.Intent.CarAssetId == intent.CarAssetId)
                         .Select(pair => pair.Key).ToArray())
            {
                _weekendOperations.Remove(stale);
                _requests.Remove(stale);
            }

            // Only an uncertain dispatch may be selected across keys; the frozen target is the
            // narrow identity that lets a retry replay it without closing a newly started attempt.
            var retained = _weekendOperations.FirstOrDefault(pair => pair.Value.DispatchAttempted
                && pair.Value.Intent.CareerId == intent.CareerId
                && pair.Value.Intent.EventId == intent.EventId
                && pair.Value.Intent.CarAssetId == intent.CarAssetId);
            if (retained.Value is { } uncertain)
            {
                _weekendOperations.Remove(retained.Key);
                _requests.Remove(retained.Key);
                _weekendOperations[key] = uncertain;
                // Keep the controller's request identity aligned with the real dispatch id that
                // the service will replay; the old key's id is removed above.
                _requests[key] = uncertain.DispatchRequestId;
                return uncertain;
            }

            _weekendOperations[key] = existing = new(intent, dispatchRequestId, Guid.NewGuid(), closeIntent);
            return existing;
        }
    }

    private async Task RetireConfirmedWeekendStateAsync(string key)
    {
        CareerWeekendOperationState? operation;
        lock (_sync) _weekendOperations.TryGetValue(key, out operation);
        if (operation is null || _weekend is null) return;

        bool confirmed;
        try { confirmed = await _weekend.IsDispatchConfirmedAsync(operation).ConfigureAwait(false); }
        catch (Exception exception)
        {
            // A failed read cannot prove that the start reached observation; retain the state for
            // an explicit retry instead of discarding an uncertain identity.
            _logger.LogWarning(exception, "Could not confirm whether the canceled weekend start reached observation.");
            return;
        }
        if (!confirmed) return;

        lock (_sync)
        {
            _weekendOperations.Remove(key);
            _requests.Remove(key);
        }
    }
    public bool SettleAttempt(CareerId careerId, AttemptId attemptId, StageId? stageId = null, bool fromSessionCheck = false)
    {
        var key = "settle:" + careerId.Value + ":" + attemptId.Value + (stageId is { } stage ? ":" + stage.Value : "");
        return Begin(key, (id, ct) => _settle(id, careerId, attemptId, ct), manualResultCheck: fromSessionCheck);
    }
    public bool RecordLifecycle(CareerId careerId, AttemptId attemptId) => Begin(
        "lifecycle:" + careerId.Value + ":" + attemptId.Value,
        (_, ct) => _record(careerId, attemptId, ct));
    public bool RecoverNativeBinding(NativeBindingRecoveryIntent intent) => _recoverNative is not null
        && Begin("native-recovery:" + intent.CareerId.Value + ":" + intent.ConfirmationFingerprint,
            (id, ct) => _recoverNative(id, intent, ct));
    public bool ResumeObservation(CareerId careerId, AttemptId attemptId) => _resumeObservation is not null
        && Begin("dispatch:observe:" + careerId.Value + ":" + attemptId.Value,
            (id, ct) => _resumeObservation(id, careerId, attemptId, ct), manualResultCheck: _manualResultChecks);

    public async Task PauseObservationAsync(CareerId? expectedCareer = null)
    {
        Task task;
        lock (_sync)
        {
            if (!_state.IsBusy || !_state.Operation.StartsWith("dispatch:", StringComparison.Ordinal)) return;
            if (expectedCareer is { } career && _state.Operation != "dispatch:" + career.Value
                && !_state.Operation.StartsWith("dispatch:" + career.Value + ":", StringComparison.Ordinal)
                && !_state.Operation.StartsWith("dispatch:observe:" + career.Value + ":", StringComparison.Ordinal)) return;
            _operationCancellation?.Cancel();
            task = _task;
        }
        await task.ConfigureAwait(false);
    }

    private bool Begin(string key, Func<Guid, CancellationToken, Task<CareerOperationResult>> action,
        bool clearOnReturnedResult = false, bool manualResultCheck = false)
    {
        lock (_sync)
        {
            if (_disposed || _state.IsBusy) return false;
            if (!_requests.TryGetValue(key, out var id)) _requests[key] = id = Guid.NewGuid();
            _state = _state with { IsBusy = true, Operation = key, Message = "", Error = "", Outcome = null,
                ManualResultCheck = manualResultCheck };
            _operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var cancellation = _operationCancellation;
            _task = Task.Run(() => ObserveAsync(key, id, action, clearOnReturnedResult, cancellation));
        }
        Notify();
        return true;
    }

    private async Task ObserveAsync(string key, Guid id,
        Func<Guid, CancellationToken, Task<CareerOperationResult>> action, bool clearOnReturnedResult,
        CancellationTokenSource cancellation)
    {
        _logger.LogInformation("Career operation {Operation} started (request {RequestId}).", key, id);
        try
        {
            var result = await action(id, cancellation.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _state = _state with { Workspace = result.Workspace,
                    Message = cancellation.IsCancellationRequested ? "Observation paused. You can start another weekend from LMU's main menu." : result.Reason,
                    Outcome = cancellation.IsCancellationRequested ? null : result.Status };
                // Returned dispatch failures are cached by the coordinator; retry uses a new ID.
                // Exceptions retain the old ID to reconcile a possibly committed reservation.
                if (clearOnReturnedResult) { _requests.Remove(key); _weekendOperations.Remove(key); }
            }

            if (cancellation.IsCancellationRequested)
                _logger.LogDebug("Career operation {Operation} stopped after cancellation (request {RequestId}).", key, id);
            else
                _logger.LogInformation("Career operation {Operation} completed with {Status} (request {RequestId}): {Reason}",
                    key, result.Status, id, result.Reason);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await RetireConfirmedWeekendStateAsync(key).ConfigureAwait(false);
            _logger.LogDebug("Career operation {Operation} was canceled (request {RequestId}).", key, id);
            lock (_sync) _state = _state with { Message = "Observation paused. You can start another weekend from LMU's main menu." };
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Career operation {Operation} failed (request {RequestId}).", key, id);
            lock (_sync) _state = _state with { Error = exception.Message };
        }
        finally
        {
            lock (_sync) { _state = _state with { IsBusy = false, Operation = "" }; _operationCancellation = null; }
            cancellation.Dispose();
            Notify();
        }
    }

    private void Notify()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((EventHandler)handler)(this, EventArgs.Empty); }
            catch (Exception exception)
            {
                _logger.LogWarning(exception,
                    "A CareerSession Changed subscriber threw; the operation outcome is unchanged.");
            }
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
        Task task;
        lock (_sync) task = _task;
        _lifetime.Cancel();
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    // Synchronous fallback for DI/legacy callers; shutdown does not need the UI synchronization context.
    public void Dispose() => DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
}
