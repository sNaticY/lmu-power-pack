namespace LMUPowerPack.App.Ui.Practice;

/// <summary>
/// Owns one linked operation cancellation source without exposing it. Cancel callers hold a short
/// lease; disposal is deferred until the last lease (including an in-flight Cancel callback)
/// releases, so Cancel/Abandon/Dispose can never touch a disposed source. The source is never
/// disposed while the lifetime gate is held, avoiding cancellation-callback deadlocks.
/// </summary>
internal sealed class PracticeOperationLifetime : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _token;
    private int _leases;
    private bool _disposeRequested;
    private bool _disposed;

    public PracticeOperationLifetime(CancellationToken callerToken)
    {
        _source = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        _token = _source.Token;
    }

    public CancellationToken Token => _token;

    /// <summary>Starts a cancel operation, or returns false once teardown has begun.</summary>
    public bool TryCancel()
    {
        var lease = TryAcquire();
        if (lease is null) return false;
        try
        {
            _source.Cancel();
            return true;
        }
        finally
        {
            lease.Dispose();
        }
    }

    public void Dispose()
    {
        var disposeNow = false;
        lock (_gate)
        {
            if (_disposeRequested) return; // a releasing cancel lease will dispose
            _disposeRequested = true;
            if (_leases == 0)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow) _source.Dispose();
    }

    private IDisposable? TryAcquire()
    {
        lock (_gate)
        {
            if (_disposed || _disposeRequested) return null;
            _leases++;
            return new Lease(this);
        }
    }

    private void Release()
    {
        var disposeNow = false;
        lock (_gate)
        {
            if (_leases == 0) return;
            _leases--;
            if (_leases == 0 && _disposeRequested && !_disposed)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow) _source.Dispose();
    }

    private sealed class Lease : IDisposable
    {
        private PracticeOperationLifetime? _owner;

        public Lease(PracticeOperationLifetime owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release();
        }
    }
}
