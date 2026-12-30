using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Tracks the last time the user interacted with the app (any page). Consumed by
/// <see cref="Alarms.DeadmanAlarmRule"/> to fire a "still there?" warning
/// after the configured inactivity window. Lives as a DI singleton because
/// the rule needs to read it on every Evaluate tick without plumbing the
/// layout into the alarm layer.
/// </summary>
public sealed class DeadmanTracker(TimeProvider time)
{
    // The start counts as one, so that a fresh app load doesn't fire the
    // alarm instantly.
    private ClockMoment _last = ClockMoment.Now(time);

    /// <summary>How long ago the user last touched any page (click, tap, key
    /// or pointer event), whatever became of the wall clock since.</summary>
    public TimeSpan SinceLastInteraction => ClockMoment.Now(time).Since(_last, time);

    /// <summary>Stamps the current time as the latest user interaction.
    /// MainLayout calls this on any input event; the throttle is inside
    /// the caller because a sync property set is cheaper than a no-op
    /// call either way.</summary>
    public void Touch() => _last = ClockMoment.Now(time);
}
