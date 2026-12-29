namespace OnaPlotter.Utilities;

/// <summary>
/// The arm-then-confirm gate of the destructive controls (clear MOB, raise
/// anchor, stop navigation, delete): the first press arms it and returns
/// false, a second press inside <see cref="Window"/> returns true and
/// disarms. A later press arms again, so a stray one minutes later never
/// completes a stale arm.
/// </summary>
public sealed class TwoStepConfirm : IDisposable
{
    /// <summary>How long an arm holds.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time;
    private readonly Action? _expired;
    private ITimer? _timer;
    // Monotonic timestamp of the pending arm: a wall-clock correction
    // (NTP, GPS time sync) must not stretch or revive the window.
    private long? _armedAt;

    /// <param name="expired">For a control that shows its armed state:
    /// called when an arm runs out unconfirmed, to draw it disarmed.</param>
    public TwoStepConfirm(TimeProvider time, Action? expired = null)
    {
        _time = time;
        _expired = expired;
    }

    /// <summary>True while an arm is pending and still inside the window.</summary>
    public bool IsArmed => _armedAt is { } at && _time.GetElapsedTime(at) < Window;

    /// <summary>Registers a press. Returns true when this press confirms
    /// an earlier arm; false when it only armed the gate.</summary>
    public bool Press()
    {
        bool confirms = IsArmed;
        Reset();
        if (confirms) return true;
        _armedAt = _time.GetTimestamp();
        if (_expired is not null)
            _timer = _time.CreateTimer(static gate => ((TwoStepConfirm)gate!).Expire(), this,
                Window, Timeout.InfiniteTimeSpan);
        return false;
    }

    /// <summary>Gate for a toggle that is only destructive in one
    /// state (anchor watch on, MOB live). Returns true when the action
    /// should run now: always for the harmless direction (which also
    /// drops a stale arm), otherwise only on a confirming press.
    /// <para>Example: Allows(false) -> true (drop anchor, one press);
    /// Allows(true) -> false, then Allows(true) within 3 s -> true.</para></summary>
    public bool Allows(bool destructive)
    {
        if (destructive) return Press();
        Reset();
        return true;
    }

    /// <summary>Drops a pending arm, e.g. when the state it guarded
    /// changed underneath (MOB cleared from another plotter).</summary>
    public void Reset()
    {
        _armedAt = null;
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => Reset();

    // Disarms itself: a timer may fire a moment before the window is over by
    // the timestamp, and the control would go on looking armed.
    private void Expire()
    {
        Reset();
        _expired!();
    }
}
