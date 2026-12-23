using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Decides when the Map page reopens the Set-radius panel by itself for
/// an anchor that was dropped without an alarm radius
/// (<c>NavigationData.AnchorIncomplete</c>).
///
/// In helm words: whenever this Map page first sees "anchor down, no
/// alarm radius" (page opened or reloaded, came back from another page,
/// another plotter dropped), the Set-radius panel opens, so step 2 can't
/// be forgotten silently. It opens once per such sighting, not on every
/// data tick, so a helm who closes it isn't fought; closing it for this
/// pin keeps it closed for this pin (the amber HUD card still offers
/// it). A drop at a new spot (more than <see cref="DismissMatchMeters"/>
/// away) counts as a new sighting. While a route or region edit is open,
/// or a raise is in flight, the reopen waits and happens once that ends,
/// if the anchor is still not armed.
///
/// Pure and page-local: one instance per Map page lifetime, called on
/// the renderer's thread (Blazor WASM is single-threaded). A Close is
/// remembered for this Map page visit only and not persisted: leaving
/// the chart and coming back reopens the panel for the same pin. That is
/// deliberate: the reopen is the reminder, and the amber card alone is
/// easy to stop seeing.
/// </summary>
public sealed class AnchorPanelReopenPolicy
{
    /// <summary>Two pins closer than this are the same drop (GPS jitter
    /// on one fix); farther apart is a new drop.</summary>
    public const double DismissMatchMeters = 1.0;

    private (double Lat, double Lon)? _seenPin;
    private bool _pending;
    private (double Lat, double Lon)? _dismissedPin;

    /// <summary>Call once per data tick. Returns true when the page
    /// should open the Set-radius panel now.</summary>
    /// <param name="incomplete">Anchor dropped without a radius.</param>
    /// <param name="lat">Anchor pin latitude (set whenever <paramref name="incomplete"/> is).</param>
    /// <param name="lon">Anchor pin longitude.</param>
    /// <param name="panelOpen">The anchor panel is already on screen
    /// (e.g. the Drop -> Set radius continuation): the sighting is
    /// consumed, nothing to open.</param>
    /// <param name="otherEditOpen">A route / region edit owns the panel
    /// strip: wait.</param>
    /// <param name="raiseInFlight">The helm is raising: wait (the state
    /// is about to end).</param>
    public bool ShouldReopen(bool incomplete, double? lat, double? lon,
        bool panelOpen, bool otherEditOpen, bool raiseInFlight)
    {
        if (!incomplete || lat is not double pinLat || lon is not double pinLon)
        {
            _seenPin = null;
            _pending = false;
            return false;
        }

        if (_seenPin is not { } seen || !SamePin(seen, pinLat, pinLon))
        {
            // New sighting: first incomplete tick on this page, or the
            // pin moved to a new spot while still not armed.
            _seenPin = (pinLat, pinLon);
            _pending = true;
        }

        if (!_pending) return false;
        if (panelOpen)
        {
            _pending = false;
            return false;
        }
        if (otherEditOpen || raiseInFlight) return false;

        _pending = false;
        return _dismissedPin is not { } dismissed || !SamePin(dismissed, pinLat, pinLon);
    }

    /// <summary>The page closed the panel for another edit (route /
    /// region) rather than the helm closing it: the current sighting is
    /// due again, and opens once that edit has ended (the blocked path
    /// of <see cref="ShouldReopen"/>). No-op without a not-armed pin.</summary>
    public void Rearm()
    {
        if (_seenPin is not null) _pending = true;
    }

    /// <summary>The helm closed the Set-radius panel for the pin at
    /// (<paramref name="lat"/>, <paramref name="lon"/>) without setting a
    /// radius: don't reopen it for that pin again on this page.</summary>
    public void MarkDismissed(double lat, double lon) => _dismissedPin = (lat, lon);

    /// <summary>The helm drops anew: the reminder is due for that anchor,
    /// also at the spot of one it was closed for.</summary>
    public void ForgetDismissal() => _dismissedPin = null;

    private static bool SamePin((double Lat, double Lon) pin, double lat, double lon) =>
        GeoMath.HaversineMeters(pin.Lat, pin.Lon, lat, lon) <= DismissMatchMeters;
}
