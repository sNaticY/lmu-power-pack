namespace LMUPowerPack.Lmu.Lifecycle;

/// <summary>One dispatch's bounded, volatile observations. Restart never reconstructs proof.</summary>
public sealed class LmuLifecycleCapture : IAsyncDisposable
{
    private readonly ILmuSessionLifecycleObserver _observer;
    private readonly TimeSpan _interval;
    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly List<LmuSessionLifecycleObservation> _observations = [];
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private bool _overflow;
    private bool _disposed;

    public LmuLifecycleCapture(ILmuSessionLifecycleObserver observer,
        TimeSpan? interval = null, int capacity = 21600)
    {
        _observer = observer;
        _interval = interval ?? TimeSpan.FromSeconds(2);
        if (_interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public void Start(CancellationToken ct = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loop is not null) throw new InvalidOperationException("Capture is single-use.");
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _loop = PollAsync(_stop.Token);
        }
    }

    internal void Append(LmuSessionLifecycleObservation observation)
    {
        lock (_sync)
        {
            if (_observations.Count == 0
                && observation.Phase is not (LmuSessionPhase.Qualifying or LmuSessionPhase.Race)) return;
            if (_observations.Count >= _capacity) { _overflow = true; return; }
            _observations.Add(observation);
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                LmuSessionLifecycleObservation observation;
                try { observation = await _observer.ObserveAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    observation = new(LmuSessionPhase.Unknown, null, DateTimeOffset.UtcNow,
                        NavigationStateSessionLifecycleObserver.SourceId, string.Empty, "LifecycleObservationFailed");
                }
                Append(observation);
                await Task.Delay(_interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public QToRaceLifecycleProof BuildProof(QToRaceLifecycleContext context)
    {
        lock (_sync)
            return _overflow
                ? QToRaceLifecycleProof.Unknown(context.QualifyingSession, context.RaceSession,
                    "Lifecycle capture capacity exceeded; observations cannot be discarded.", context)
                : QToRaceLifecycleEvaluator.Evaluate(_observations, context);
    }

    public async Task StopAsync()
    {
        Task? loop;
        lock (_sync) { _stop?.Cancel(); loop = _loop; }
        if (loop is not null) await loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_sync) { _disposed = true; _stop?.Dispose(); _stop = null; }
    }
}
