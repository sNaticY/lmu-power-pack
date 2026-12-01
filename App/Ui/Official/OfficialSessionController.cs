#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.Career;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EventId = LMUPowerPack.Domain.EventId;

namespace LMUPowerPack.App.Ui.Official;

public sealed record OfficialUiState(
    OfficialWorkspace? Workspace,
    bool IsBusy,
    string BusyOperation,
    string Message,
    string Error,
    int WeekendReadyVersion = 0)
{
    public static OfficialUiState Empty { get; } =
        new(null, false, string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// Root-lifetime owner for official long operations. Panels may mount and unmount freely; only
/// explicit actions or shutdown observe results. Duplicate clicks are refused while busy, and a
/// retried operation reuses its RequestId until the boundary reports success, so a commit whose
/// reply was lost replays its original receipt instead of applying twice.
/// </summary>
public sealed class OfficialSessionController : IDisposable, IAsyncDisposable
{
    private static readonly OfficialWorkspace EmptyWorkspace = new(
        new UnconfiguredOfficialContentSource().Resolve(), [], null, 0, null, false, null, null, [], null,
        [], [], [], [], []);

    private readonly IOfficialUiOperations _operations;
    private readonly IOfficialFixtureActions _fixture;
    private readonly Func<Guid> _newRequestId;
    private readonly ILogger<OfficialSessionController> _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, Guid> _requestIds = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _operationCancellation;
    private OfficialWorkspace? _workspace;
    private CareerId? _selected;
    private Task? _backgroundTask;
    private Task? _shutdownTask;
    private bool _busy;
    private bool _disposed;
    private string _busyOperation = string.Empty;
    private string _message = string.Empty;
    private string? _error;
    private int _weekendReadyVersion;

    public OfficialSessionController(IOfficialUiOperations operations, IOfficialFixtureActions fixture,
        Func<Guid>? newRequestId = null, ILogger<OfficialSessionController>? logger = null)
    {
        _operations = operations;
        _fixture = fixture;
        _newRequestId = newRequestId ?? (() => Guid.NewGuid());
        _logger = logger ?? NullLogger<OfficialSessionController>.Instance;
    }

    public event EventHandler? Changed;

    public OfficialUiState State
    {
        get
        {
            lock (_sync)
                return new(_workspace, _busy, _busyOperation, _message, _error ?? string.Empty, _weekendReadyVersion);
        }
    }

    public OfficialWorkspace WorkspaceOrEmpty { get { lock (_sync) return _workspace ?? EmptyWorkspace; } }
    public bool IsBusy { get { lock (_sync) return _busy; } }
    public string Message { get { lock (_sync) return _message; } }
    public string Error { get { lock (_sync) return _error ?? string.Empty; } }

    public bool FixtureAvailable =>
        _fixture.IsAvailable && WorkspaceOrEmpty.Content.IsIntegrationFixture;

    public Task LoadAsync() => Begin("load", ct => _operations.LoadAsync(CurrentSelection(), ct));

    public Task SelectCareerAsync(CareerId careerId)
    {
        lock (_sync)
        {
            if (_busy || _disposed) return Task.CompletedTask;
            _selected = careerId;
            return Begin("select", ct => _operations.LoadAsync(careerId, ct));
        }
    }

    public bool CreateCareer() => BeginOperation("create",
        ct => _operations.CreateCareerAsync(ct));

    public bool BeginAttempt(EventId eventId, IReadOnlyList<SessionKind> sessions) =>
        BeginOperation("bind", ct => _operations.BeginAttemptAsync(RequireCareer(), eventId, sessions, ct));

    public bool StartEligible(bool launchIfNotRunning) =>
        BeginOperation("start", ct => _operations.StartEligibleAsync(RequireCareer(), launchIfNotRunning, ct));

    public bool RefreshSaves() => BeginOperation("refresh", ct =>
        _operations.RefreshSavesAsync(RequireCareer(), RequestId("refresh:" + CareerKey()), ct),
        "refresh:" + CareerKey());

    public bool DecideSave(SessionId sessionId, OfficialSaveDecisionKind decision, string reason) =>
        BeginOperation("decide", ct => _operations.DecideSaveAsync(RequireCareer(), sessionId, decision, reason,
                RequestId($"decide:{CareerKey()}:{sessionId.Value}"), ct),
            $"decide:{CareerKey()}:{sessionId.Value}");

    public bool BeginObservation(SessionId sessionId) => BeginOperation("observe", ct =>
        _operations.BeginObservationAsync(RequireCareer(), sessionId,
            RequestId($"observe:{CareerKey()}:{sessionId.Value}"), ct),
        $"observe:{CareerKey()}:{sessionId.Value}");

    public bool CaptureResume(SessionId sessionId) => BeginOperation("capture", ct =>
        _operations.CaptureResumeAsync(RequireCareer(), sessionId,
            RequestId($"capture:{CareerKey()}:{sessionId.Value}"), ct),
        $"capture:{CareerKey()}:{sessionId.Value}");

    public bool AssessFinality(SessionId sessionId) => BeginOperation("finality", ct =>
        _operations.AssessFinalityAsync(RequireCareer(), sessionId,
            RequestId($"finality:{CareerKey()}:{sessionId.Value}"), ct),
        $"finality:{CareerKey()}:{sessionId.Value}");

    // No retry identity: a game mutation is never automatically replayed after an uncertain reply.
    public bool LoadSavedRace(OfficialSaveLoadIntent intent) =>
        intent.CareerId == CurrentSelection() && BeginOperation("load saved race", ct => _operations.LoadSavedRaceAsync(intent, ct));

    public bool ContinueWeekend(CareerId careerId, AttemptId attemptId) =>
        careerId == CurrentSelection() && BeginOperation("continue weekend", ct => _operations.ContinueWeekendAsync(careerId, attemptId, ct));

    public bool IsLoading { get { lock (_sync) return _busy && _busyOperation is "load saved race" or "continue weekend"; } }

    public async Task CancelLoadingAsync()
    {
        Task? pending;
        lock (_sync)
        {
            if (!_busy || _busyOperation is not ("load saved race" or "continue weekend")) return;
            _operationCancellation?.Cancel();
            pending = _backgroundTask;
        }
        if (pending is not null) await pending.ConfigureAwait(false);
    }

    public bool VerifyReviews() => BeginOperation("verify reviews", ct => _operations.VerifyReviewsAsync(RequireCareer(), ct));

    public bool DecideReview(CareerId careerId, OfficialReviewDecisionRequest request) =>
        careerId == CurrentSelection() && BeginOperation("review decision", ct => _operations.DecideReviewAsync(careerId, request, ct));

    /// <summary>Fixture-only: writes an isolated mid-session save so the refresh path can be exercised.</summary>
    public bool WriteFixtureSave() => BeginOperation("fixture-save", async ct =>
    {
        RequireFixture();
        await _fixture.WriteMidSessionSaveAsync(ct).ConfigureAwait(false);
        return new OfficialOperationResult(await _operations.LoadAsync(CurrentSelection(), ct).ConfigureAwait(false),
            "INTEGRATION FIXTURE · simulated mid-session save written inside the fixture sandbox only. "
            + "Refresh the save list to evaluate it.");
    });

    /// <summary>Fixture-only: writes an isolated resumed result so the capture path can be exercised.</summary>
    public bool WriteFixtureResult() => BeginOperation("fixture-result", async ct =>
    {
        RequireFixture();
        await _fixture.WriteResumedResultAsync(ct).ConfigureAwait(false);
        return new OfficialOperationResult(await _operations.LoadAsync(CurrentSelection(), ct).ConfigureAwait(false),
            "INTEGRATION FIXTURE · simulated resumed result written inside the fixture sandbox only. "
            + "Begin observation first, then capture the branch.");
    });

    /// <summary>Called by Program only during application shutdown. Repeated calls share one task.</summary>
    public Task ShutdownAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            return _shutdownTask ??= Task.Run(ShutdownCoreAsync);
        }
    }

    private async Task ShutdownCoreAsync()
    {
        Task? task;
        lock (_sync) task = _backgroundTask;
        _lifetime.Cancel();
        try
        {
            if (task is not null) await task.ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    // Synchronous fallback for DI/legacy callers; the shutdown work never needs the UI context.
    public void Dispose() => ShutdownAsync().ConfigureAwait(false).GetAwaiter().GetResult();

    private Task Begin(string operation, Func<CancellationToken, Task<OfficialWorkspace>> invoke) =>
        BeginCore(operation, async ct => new OfficialOperationResult(await invoke(ct).ConfigureAwait(false), null), null)
        ?? Task.CompletedTask;

    private bool BeginOperation(string operation, Func<CancellationToken, Task<OfficialOperationResult>> invoke,
        string? clearRequestKey = null) =>
        BeginCore(operation, invoke, clearRequestKey) is not null;

    private Task? BeginCore(string operation, Func<CancellationToken, Task<OfficialOperationResult>> invoke,
        string? clearRequestKey)
    {
        Task task;
        Guid? requestId = null;
        lock (_sync)
        {
            if (_busy || _disposed) return null;
            _busy = true;
            _busyOperation = operation;
            _error = null;
            // The retry identity is allocated before dispatch so a failed first attempt still logs
            // the exact id a later retry will reuse.
            if (clearRequestKey is not null) requestId = RequestId(clearRequestKey);
            var cancellation = _operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            task = Task.Run(() => ObserveAsync(operation, requestId, clearRequestKey, invoke, clearRequestKey, cancellation));
            _backgroundTask = task;
        }
        NotifyChanged();
        return task;
    }

    private async Task ObserveAsync(string operation, Guid? requestId, string? target,
        Func<CancellationToken, Task<OfficialOperationResult>> invoke, string? clearRequestKey,
        CancellationTokenSource cancellation)
    {
        _logger.LogInformation("Official operation {Operation} started (request {RequestId}, target {Target}).",
            operation, requestId, target);
        try
        {
            var result = await invoke(cancellation.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _workspace = result.Workspace;
                _selected = result.Workspace.SelectedCareerId ?? _selected;
                if (result.Message is { Length: > 0 } message) _message = message;
                _error = null;
                if (result.WeekendReady) _weekendReadyVersion++;
                if (clearRequestKey is not null) _requestIds.Remove(clearRequestKey);
            }
            _logger.LogInformation("Official operation {Operation} completed (request {RequestId}): {Message}",
                operation, requestId, result.Message);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Official operation {Operation} was canceled (request {RequestId}).",
                operation, requestId);
            lock (_sync) _message = "The operation was cancelled; no success was recorded.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Official operation {Operation} failed (request {RequestId}, target {Target}).",
                operation, requestId, target);
            lock (_sync) _error = $"{operation} failed: {ex.Message}";
        }
        finally
        {
            lock (_sync)
            {
                _busy = false;
                _busyOperation = string.Empty;
                _backgroundTask = null;
                _operationCancellation = null;
            }
            cancellation.Dispose();
            NotifyChanged();
        }
    }

    private Guid RequestId(string key)
    {
        lock (_sync)
        {
            if (!_requestIds.TryGetValue(key, out var id))
            {
                id = _newRequestId();
                _requestIds[key] = id;
            }
            return id;
        }
    }

    private CareerId RequireCareer() =>
        CurrentSelection() ?? throw new OfficialPersistenceException(
            OfficialPersistenceError.InvalidInput, "Select or create a formal career first.");

    private string CareerKey() => CurrentSelection()?.Value ?? string.Empty;

    private CareerId? CurrentSelection()
    {
        lock (_sync) return _selected;
    }

    private void RequireFixture()
    {
        if (!_fixture.IsAvailable || !WorkspaceOrEmpty.Content.IsIntegrationFixture)
            throw new InvalidOperationException(
                "Fixture actions are only available in the explicitly enabled integration sandbox.");
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception exception)
            {
                _logger.LogWarning(exception,
                    "An OfficialSession Changed subscriber threw; the operation outcome is unchanged.");
            }
        }
    }
}
