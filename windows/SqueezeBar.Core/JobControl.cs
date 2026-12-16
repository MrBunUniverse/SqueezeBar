namespace SqueezeBar.Core;

/// <summary>Pause/cancel switch shared between the UI and a running encode. Safe to use from any thread.</summary>
public sealed class JobControl : IDisposable
{
    readonly object _gate = new();
    readonly CancellationTokenSource _cts = new();
    bool _paused;
    bool _cancelled;
    bool _disposed;

    /// <summary>Cancelled together with the job; pass it to async platform APIs.</summary>
    public CancellationToken Token => _cts.Token;

    public bool IsPaused { get { lock (_gate) return _paused; } }
    public bool IsCancelled { get { lock (_gate) return _cancelled; } }

    public void Pause()
    {
        lock (_gate) { if (!_cancelled && !_disposed) _paused = true; }
    }

    public void Resume()
    {
        lock (_gate) { _paused = false; Monitor.PulseAll(_gate); }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _cancelled = true;
            _paused = false;
            Monitor.PulseAll(_gate);
            if (_disposed) return;
        }
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Blocks the calling thread while paused. Returns false once the job has been cancelled, meaning the caller should stop.
    /// Only call this from encode threads, never from the UI thread.
    /// </summary>
    public bool Checkpoint()
    {
        lock (_gate)
        {
            while (_paused && !_cancelled && !_disposed) Monitor.Wait(_gate);
            return !_cancelled && !_disposed;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _paused = false;
            Monitor.PulseAll(_gate);
        }
        _cts.Dispose();
    }
}
