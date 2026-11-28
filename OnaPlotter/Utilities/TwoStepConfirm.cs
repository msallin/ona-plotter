namespace OnaPlotter.Utilities;

/// <summary>
/// Arm-then-confirm gate for destructive keyboard shortcuts (clear MOB,
/// raise anchor). The first press arms the gate and returns false; a
/// second press inside <see cref="Window"/> returns true and disarms.
/// A press after the window expired re-arms instead of confirming, so a
/// stray key minutes later never completes a stale arm. Mirrors the
/// 3 s confirm window of the control-bar buttons.
/// </summary>
public sealed class TwoStepConfirm
{
    /// <summary>Same length as the control-bar confirm countdown.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time;
    // Monotonic timestamp of the pending arm: a wall-clock correction
    // (NTP, GPS time sync) must not stretch or revive the window.
    private long? _armedAt;

    public TwoStepConfirm(TimeProvider time) => _time = time;

    /// <summary>True while an arm is pending and still inside the window.</summary>
    public bool IsArmed => _armedAt is { } at && _time.GetElapsedTime(at) < Window;

    /// <summary>Registers a press. Returns true when this press confirms
    /// an earlier arm; false when it only armed the gate.</summary>
    public bool Press()
    {
        if (IsArmed)
        {
            _armedAt = null;
            return true;
        }
        _armedAt = _time.GetTimestamp();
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
    public void Reset() => _armedAt = null;
}
