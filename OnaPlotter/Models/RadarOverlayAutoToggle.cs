namespace OnaPlotter.Models;

/// <summary>
/// What the auto-toggle should do for one radar after a status poll.
/// </summary>
public enum RadarOverlayAction
{
    NoOp,
    Enable,
    Disable,
}

/// <summary>
/// Decides whether to enable, disable, or leave the canvas overlay
/// alone for one radar based on its transmit status, the current
/// overlay state, and whether the user has explicitly turned the
/// overlay off this session.
///
/// Intent: the overlay follows transmit by default (so an operator
/// who hits "Transmit" doesn't need a second click to see the data),
/// but a deliberate untick is sticky for the session. The user can
/// re-tick to clear that sticky bit and re-engage auto behavior.
///
/// Pure function so the Map.razor caller stays a thin loop and the
/// rule itself is unit-testable without bUnit / JS interop.
/// </summary>
public static class RadarOverlayAutoToggle
{
    public static RadarOverlayAction Decide(string? status, bool overlayOn, bool userDisabled)
    {
        // No status means the live state couldn't be read (a /state
        // fetch that failed on flaky wifi, or a provider without
        // one). Leave the overlay as it is: tearing down a radar
        // picture the helm is using on a missed read is worse than
        // keeping an idle canvas until the next known status.
        if (status is null) return RadarOverlayAction.NoOp;
        bool isTransmitting = string.Equals(status, RadarStatus.Transmit, System.StringComparison.OrdinalIgnoreCase);
        if (isTransmitting) return overlayOn || userDisabled ? RadarOverlayAction.NoOp : RadarOverlayAction.Enable;
        // Warming up towards transmit: an open overlay stays open. Its
        // spoke socket keeps the provider's "someone is watching" hold
        // alive and the canvas fills as soon as spokes arrive; closing
        // it would only reopen it a few seconds later.
        if (IsWarming(status)) return RadarOverlayAction.NoOp;
        // Standby / off / any other reported status: tear down the
        // canvas; reconnect attempts on a no-data WebSocket are wasted
        // work, and an empty overlay on the chart is a UX trap (looks
        // like a bug).
        return overlayOn ? RadarOverlayAction.Disable : RadarOverlayAction.NoOp;
    }

    // "warming" is the Radar API name; "preparing" is the provider-side
    // name for the same magnetron warm-up some servers pass through.
    private static bool IsWarming(string status) =>
        string.Equals(status, RadarStatus.Warming, System.StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "preparing", System.StringComparison.OrdinalIgnoreCase);
}
