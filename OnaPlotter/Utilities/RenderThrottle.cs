namespace OnaPlotter.Utilities;

/// <summary>
/// Leading + trailing throttle for pages that re-render on
/// <c>SignalkClient.OnDataChanged</c>. SignalK deltas land per path, so a
/// well-instrumented boat raises 25-35 events per second; re-rendering a
/// page on each one starves input handling on a tablet. The first
/// <see cref="Request"/> in a quiet period fires immediately; requests
/// inside the interval coalesce into one trailing fire at the end of the
/// interval, so the last value always reaches the screen.
/// <para>
/// One timer serves every trailing fire, so a busy boat costs no allocation
/// per fire. The trailing fire runs on the synchronization context of the
/// request that parked it.
/// </para>
/// <para>
/// Not thread-safe beyond the pending-flag CAS: Blazor WASM delivers
/// requests on one thread, and the CAS keeps a re-entrant caller from
/// parking two trailing fires.
/// </para>
/// </summary>
public sealed class RenderThrottle : IDisposable
{
    private static readonly SendOrPostCallback TrailingCallback = static s => ((RenderThrottle)s!).FireTrailing();

    private readonly TimeSpan _interval;
    private readonly Action _fire;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private ITimer? _timer;
    private SynchronizationContext? _context;
    private long _lastFire;
    private bool _hasFired;
    private int _pending;
    private bool _disposed;

    /// <param name="interval">Minimum spacing between fires.</param>
    /// <param name="fire">Work to run, typically a render request.</param>
    /// <param name="time">Clock and timer, injected so tests drive time.</param>
    /// <param name="logger">Told of a trailing fire that throws: it has no
    /// caller to throw to.</param>
    public RenderThrottle(TimeSpan interval, Action fire, TimeProvider time, ILogger logger)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "Interval must be positive.");
        _interval = interval;
        _fire = fire ?? throw new ArgumentNullException(nameof(fire));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Ask for a fire. Runs now when the interval since the last
    /// fire has elapsed, otherwise schedules a single trailing fire.</summary>
    public void Request()
    {
        if (_disposed) return;
        long now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(_lastFire, now);
        if (!_hasFired || elapsed >= _interval)
        {
            Fire(now);
            return;
        }
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return;
        _context = SynchronizationContext.Current;
        var due = _interval - elapsed;
        if (_timer is null)
        {
            _timer = _time.CreateTimer(static s => ((RenderThrottle)s!).OnTimer(), this, due, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    // A timer calls back outside the requester's context; the fire touches
    // renderer state, so it goes back there.
    private void OnTimer()
    {
        var context = _context;
        if (context is null || context == SynchronizationContext.Current) FireTrailing();
        else context.Post(TrailingCallback, this);
    }

    private void FireTrailing()
    {
        _pending = 0;
        if (_disposed) return;
        try
        {
            Fire(_time.GetTimestamp());
        }
        catch (Exception ex)
        {
            // Thrown out of a timer callback it would end the runtime.
            _logger.LogHandledError("[render] a delayed render failed", ex);
        }
    }

    private void Fire(long now)
    {
        _lastFire = now;
        _hasFired = true;
        _fire();
    }

    /// <summary>Drop any parked trailing fire; later requests are ignored.</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
    }
}
