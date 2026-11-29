namespace OnaPlotter.Services;

/// <summary>
/// Tracks the last time the user interacted with the app (any page). Consumed by
/// <see cref="Alarms.DeadmanAlarmRule"/> to fire a "still there?" warning
/// after the configured inactivity window. Lives as a DI singleton because
/// the rule needs to read it on every Evaluate tick without plumbing the
/// layout into the alarm layer.
/// </summary>
public sealed class DeadmanTracker
{
    private readonly TimeProvider _time;
    private DateTime _lastUtc;

    public DeadmanTracker(TimeProvider time)
    {
        _time = time;
        _lastUtc = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>UTC time of the most recent user interaction on any
    /// page (any click, tap, key, or pointer event). Defaults to the
    /// moment this service was constructed so a fresh app load doesn't
    /// fire the alarm instantly.</summary>
    public DateTime LastInteractionUtc => _lastUtc;

    /// <summary>Stamps the current time as the latest user interaction.
    /// MainLayout calls this on any input event; the throttle is inside
    /// the caller because a sync property set is cheaper than a no-op
    /// call either way.</summary>
    public void Touch() => _lastUtc = _time.GetUtcNow().UtcDateTime;

    /// <summary>Test / reset seam: force the tracker to a specific
    /// timestamp. Not called in production code.</summary>
    internal void ForceLastInteraction(DateTime utc) => _lastUtc = utc;
}
