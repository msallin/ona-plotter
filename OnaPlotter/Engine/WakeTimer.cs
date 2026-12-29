using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Engine;

/// <summary>
/// The engine's one browser timer (<see cref="IGlBridge.ArmWake"/>): the
/// frame time something is next due at though nothing asks for a frame. The
/// timer may be set for an earlier time than that, never for a later one: a
/// deadline that moves away leaves it alone, and it is set again when it
/// fires. So a deadline that moves with every frame costs no call each time.
/// <para>Delays count from <see cref="IGlBridge.Now"/>, not from a frame's
/// timestamp, which trails it by up to a frame, and are never zero: a
/// deadline just served must not spin.</para>
/// </summary>
internal sealed class WakeTimer(IGlBridge bridge)
{
    // What the browser's timer is set for; null while none runs.
    private double? _armedMs;

    /// <summary>When the next wake is due, in frame time; null for
    /// never.</summary>
    public double? DueMs { get; private set; }

    /// <summary>The next wake is due at <paramref name="due"/>.</summary>
    public void ArmFor(double due)
    {
        DueMs = due;
        if (!(_armedMs <= due)) SetTimer(due);
    }

    /// <summary><see cref="ArmFor"/> with the timer set anew whatever it is
    /// set for: a deadline of another kind takes its place.</summary>
    public void Restart(double due)
    {
        DueMs = due;
        SetTimer(due);
    }

    /// <summary>Nothing is due any more.</summary>
    public void Clear()
    {
        DueMs = null;
        if (_armedMs is null) return;
        _armedMs = null;
        bridge.ClearWake();
    }

    /// <summary>The browser's timer fired at <paramref name="nowMs"/>: true
    /// when the wake is due (<see cref="DueMs"/> stays), else the timer is
    /// set for the rest, as the deadline moved away since or the browser ran
    /// it early.</summary>
    public bool Fired(double nowMs)
    {
        _armedMs = null;
        if (!(nowMs < DueMs)) return true;
        SetTimer(DueMs.Value);
        return false;
    }

    private void SetTimer(double due)
    {
        bridge.ArmWake(Math.Max(1, due - bridge.Now()));
        _armedMs = due;
    }
}
