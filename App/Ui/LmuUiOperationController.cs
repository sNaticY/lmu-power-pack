#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Lmu;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LMUPowerPack.App.Ui;

/// <summary>Small operation boundary so UI lifetime semantics can be tested without game services.</summary>
public interface ILmuUiOperations
{
    Task<LmuRun> StartAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning);
    Task<LmuRun> ResumeMonitoringAsync();
    Task CancelAsync();
    Task AbandonAsync(string reason);
}

public sealed class CoordinatorLmuUiOperations(LmuAutomationCoordinator coordinator) : ILmuUiOperations
{
    public Task<LmuRun> StartAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning) => coordinator.StartAsync(request, launchIfNotRunning);
    public Task<LmuRun> ResumeMonitoringAsync() => coordinator.ResumeMonitoringAsync();
    public Task CancelAsync() => coordinator.CancelAsync();
    public Task AbandonAsync(string reason) => coordinator.AbandonAsync(reason);
}

/// <summary>
/// Root-lifetime owner for long-running UI operations. Child panels may mount/unmount as navigation
/// changes; only explicit actions or root shutdown signal cancellation.
/// </summary>
public sealed class LmuUiOperationController : IDisposable, IAsyncDisposable
{
    private readonly ILmuUiOperations _operations;
    private readonly ILogger<LmuUiOperationController> _logger;
    private readonly object _sync = new();
    private Task? _backgroundTask;
    private Task? _shutdownTask;
    private bool _busy;
    private bool _disposed;
    private string? _error;

    public LmuUiOperationController(ILmuUiOperations operations,
        ILogger<LmuUiOperationController>? logger = null)
    {
        _operations = operations;
        _logger = logger ?? NullLogger<LmuUiOperationController>.Instance;
    }

    public event EventHandler? Changed;
    public bool IsBusy { get { lock (_sync) return _busy; } }
    public string? Error { get { lock (_sync) return _error; } }

    public bool Start(LmuWeekendSetupRequest request, bool launchIfNotRunning) =>
        Begin("start run", () => _operations.StartAsync(request, launchIfNotRunning),
            request.TrackAssetId + "/" + request.CarAssetId);
    public bool ResumeMonitoring() => Begin("resume monitoring", _operations.ResumeMonitoringAsync);

    private bool Begin(string operation, Func<Task<LmuRun>> invoke, string? target = null)
    {
        lock (_sync)
        {
            if (_busy || _disposed) return false;
            _busy = true;
            _error = null;
            _backgroundTask = Task.Run(() => ObserveAsync(operation, target, invoke));
        }
        NotifyChanged();
        return true;
    }

    private async Task ObserveAsync(string operation, string? target, Func<Task<LmuRun>> invoke)
    {
        _logger.LogInformation("LMU UI operation {Operation} started (target {Target}).", operation, target);
        try
        {
            var run = await invoke().ConfigureAwait(false);
            _logger.LogInformation("LMU UI operation {Operation} completed with {RunStatus} (run {RunId}).",
                operation, run.Status, run.RunId);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("LMU UI operation {Operation} was canceled.", operation);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LMU UI operation {Operation} failed (target {Target}).", operation, target);
            lock (_sync) _error = $"Run operation failed: {ex.Message}";
        }
        finally
        {
            lock (_sync) { _busy = false; _backgroundTask = null; }
            NotifyChanged();
        }
    }

    public async Task CancelAsync()
    {
        try { await _operations.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LMU UI cancel request failed.");
            lock (_sync) _error = $"Cancel could not be requested: {ex.Message}";
            NotifyChanged();
        }
    }

    public async Task AbandonAsync(string reason)
    {
        try { await _operations.AbandonAsync(reason).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LMU UI abandon request failed for reason {Reason}.", reason);
            lock (_sync) _error = $"Abandon could not be completed: {ex.Message}";
            NotifyChanged();
        }
    }

    /// <summary>Called by Program only during application shutdown, not by navigation children.</summary>
    public Task ShutdownAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            // Start on the thread pool after the state lock is released: cancellation can complete
            // the observed task synchronously, which must not re-enter an unfinished start.
            return _shutdownTask ??= Task.Run(ShutdownCoreAsync);
        }
    }

    private async Task ShutdownCoreAsync()
    {
        Task? task;
        lock (_sync) task = _backgroundTask;
        if (task is null) return;
        await CancelAsync().ConfigureAwait(false);
        await task.ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    // Synchronous fallback for DI/legacy callers. ShutdownCoreAsync never needs the UI context, so
    // blocking here cannot deadlock the Blazor synchronization context.
    public void Dispose() => ShutdownAsync().ConfigureAwait(false).GetAwaiter().GetResult();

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
                    "A Changed subscriber threw; the LMU UI operation outcome is unchanged.");
            }
        }
    }
}
