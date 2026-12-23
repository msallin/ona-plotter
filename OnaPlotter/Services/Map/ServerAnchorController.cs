using OnaPlotter.Models;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Drives the on-map server-anchor visualisation in response to
/// <c>NavigationData</c> deltas. Owns the diff state needed to keep
/// JS interop quiet when nothing meaningful changed (anchor not
/// drawn yet, position and radius unchanged, watchdog not yet armed) and runs the
/// raise-confirmation watchdog.
///
/// <para>It also owns the Set-radius panel's ring preview, so that what
/// is drawn and what the diff state believes is drawn never part: a
/// preview the diff can't see would otherwise stay on the chart when the
/// server answers a Set with the radius it already had. The rule is that
/// the ring shows the server's radius except while a preview is live
/// (then it shows what the panel's Set would send), and every way out of
/// a preview (revert, Set) redraws the server's anchor whether or not it
/// changed.</para>
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the JS module reference is available; per-tick syncs come
/// from <c>HandleDataChanged</c>; raised manually via
/// <see cref="MarkRaisePending"/> when the helm taps the Anchor
/// button so the watchdog window opens at the same moment as the
/// REST round-trip. Disposal is implicit - the wrapped
/// <see cref="IMapAnchorJs"/> is marked disposed by the page, after
/// which interop calls become silent no-ops.
///
/// Threading: Blazor WASM is single-threaded; the controller assumes
/// every public call runs on the renderer's synchronisation context,
/// so the mutable fields don't need locks.
/// </summary>
public sealed class ServerAnchorController
{
    private readonly IMapAnchorJs _anchorJs;
    private readonly Func<bool> _isSignalKConnected;
    private readonly Action<string> _raiseTimeoutWarning;
    private readonly TimeProvider _time;

    /// <summary>How long to wait for a server-confirmation delta after
    /// the helm tapped raise before surfacing a "didn't confirm" warning
    /// and un-dimming the on-map marker. Matches the value the page
    /// used before the extraction.</summary>
    private const int RaiseTimeoutSec = 5;

    /// <summary>Circle geometry for an anchor dropped without a radius.
    /// Never shown as a watch ring (the JS layer hides it while
    /// incomplete); it exists so chip previews have a circle to
    /// resize.</summary>
    public const double PlaceholderRadiusMeters = 30;

    // Diff state.
    private bool _serverAnchorDrawn;
    private double _lastPushedRadius;
    private double _lastPushedLat;
    private double _lastPushedLon;
    private DateTime? _raisePendingUtc;
    /// <summary>Tracks the last-pushed "incomplete" state (pin set
    /// but radius not yet armed). Diffed against the live state on
    /// each tick so we only push the JS toggle when it actually
    /// changes - the JS-side `setAnchorIncomplete` is idempotent
    /// but free is free.</summary>
    private bool _incompletePushed;
    /// <summary>Radius the page is previewing on the ring (a chip tap or
    /// Auto), or null. Held while no anchor is drawn, so an Auto preview
    /// that beats the first draw of a just-dropped anchor is shown with
    /// it.</summary>
    private double? _previewRadius;
    /// <summary>Set by <see cref="InvalidateDrawn"/>: the next sync
    /// pushes position, radius and the incomplete look even if they
    /// match what was pushed last.</summary>
    private bool _redraw;

    /// <summary>Visible state for the page: read-only view of whether
    /// the last sync left a server-anchor visualisation on the map.
    /// Used by the page's <c>ToggleAnchor</c> flow to decide whether
    /// the next tap should raise via REST (anchor on screen) or open
    /// the Drop panel (no anchor).</summary>
    public bool ServerAnchorDrawn => _serverAnchorDrawn;

    /// <summary>True while a raise awaits the server's confirmation (the
    /// "raising" dim).</summary>
    public bool RaisePending => _raisePendingUtc is not null;

    /// <summary>
    /// The watch circle as it should be drawn for <paramref name="data"/>:
    /// the server's anchor and MaxRadius (the placeholder while it isn't
    /// armed) and this controller's raise state; null with no anchor. For
    /// the relative-plot fallback, which must show the anchor watch even
    /// when the chart never took the push (its JS threw, its context is
    /// gone), so it is derived from the wanted state, not from what was
    /// drawn. The radius is the server's, not a SetRadius preview.
    /// </summary>
    public AnchorRing? RingFor(NavigationData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!data.AnchorActive || data.AnchorLatitude is not double lat || data.AnchorLongitude is not double lon)
            return null;
        return new AnchorRing(lat, lon, data.AnchorMaxRadius ?? PlaceholderRadiusMeters,
            Incomplete: data.AnchorIncomplete, Raising: RaisePending);
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public ServerAnchorController(
        IMapAnchorJs anchorJs,
        Func<bool> isSignalKConnected,
        Action<string> raiseTimeoutWarning,
        TimeProvider time)
    {
        _anchorJs = anchorJs ?? throw new ArgumentNullException(nameof(anchorJs));
        _isSignalKConnected = isSignalKConnected ?? throw new ArgumentNullException(nameof(isSignalKConnected));
        _raiseTimeoutWarning = raiseTimeoutWarning ?? throw new ArgumentNullException(nameof(raiseTimeoutWarning));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    /// Arms the raise-confirmation watchdog. Called from the page's
    /// raise path BEFORE <c>AnchorAlarmApi.RaiseAsync</c> awaits so the
    /// helm sees the visual "raising" feedback during the in-flight
    /// PUT (HttpClient.Timeout is 8 s; arming after the response left
    /// the helm with no signal during the wait). The next sync tick
    /// that still sees <c>Data.AnchorActive</c> after
    /// <see cref="RaiseTimeoutSec"/> fires the warning callback.
    /// </summary>
    public void MarkRaisePending() => _raisePendingUtc = UtcNow();

    /// <summary>
    /// Cancels a previously-armed raise watchdog. Called when the PUT
    /// itself fails (network error, 4xx) so the watchdog doesn't fire
    /// a misleading "didn't confirm" warning on top of the failure
    /// toast the page already surfaced.
    /// </summary>
    public void CancelRaisePending() => _raisePendingUtc = null;

    /// <summary>
    /// The renderer lost what it drew: re-draws the server anchor as this
    /// controller last pushed it (position, radius), with the "incomplete"
    /// styling when the radius isn't armed yet and the "raising" dim while
    /// a raise awaits the server, and a live preview on top. Retained
    /// state; nothing is sent while no anchor is drawn. Idempotent.
    /// <para>The swing trail starts afresh. The move-mode handle is the
    /// page's (<c>_anchorMoveActive</c>), which re-applies it after this
    /// call.</para>
    /// <para>For an engine that comes back empty only
    /// (<c>MapEngineResetKind.EngineRecreated</c>): after a context restore
    /// the GL anchor layer still holds the watch, and this call would start
    /// a new one.</para>
    /// </summary>
    public async Task ResetAsync()
    {
        if (!_serverAnchorDrawn) return;
        await _anchorJs.SetAnchorAsync(_lastPushedLat, _lastPushedLon, _lastPushedRadius, _incompletePushed);
        if (_raisePendingUtc is not null) await _anchorJs.SetAnchorRaisingAsync(true);
        if (_previewRadius is { } preview) await _anchorJs.UpdateAnchorRadiusAsync(preview);
    }

    /// <summary>
    /// Shows <paramref name="radiusMeters"/> on the ring as a preview (no
    /// PUT) until <see cref="EndPreviewAsync"/> or a raise. Drawn at once
    /// when the anchor is on the chart, else with the anchor's first draw;
    /// it stays on top of a server radius change, and is dropped when the
    /// anchor is armed or re-dropped.
    /// </summary>
    public async Task PreviewRadiusAsync(double radiusMeters)
    {
        _previewRadius = radiusMeters;
        if (_serverAnchorDrawn) await _anchorJs.UpdateAnchorRadiusAsync(radiusMeters);
    }

    /// <summary>
    /// Ends a live preview (the panel closed, or its Set went through)
    /// and redraws the server's anchor from <paramref name="data"/> now,
    /// even if nothing changed server-side. No-op without a preview.
    /// </summary>
    public async Task EndPreviewAsync(NavigationData data)
    {
        if (_previewRadius is null) return;
        _previewRadius = null;
        InvalidateDrawn();
        await SyncAsync(data);
    }

    /// <summary>
    /// Makes the next <see cref="SyncAsync"/> push the anchor's position,
    /// radius and incomplete look even if they match what it pushed last.
    /// For a change the page drew itself (a committed drag) that the
    /// server may answer with the values it already had.
    /// </summary>
    public void InvalidateDrawn() => _redraw = true;

    /// <summary>
    /// Per-tick sync: draws the server anchor when it first appears,
    /// pushes radius updates, runs the raise-confirmation watchdog,
    /// and tears the visualisation down when the server clears the
    /// anchor.
    /// </summary>
    public async Task SyncAsync(NavigationData data)
    {
        if (data is null) return;

        if (data.AnchorActive)
        {
            // v2.0.0+ two-step intermediate state: position is pinned
            // but the helm hasn't set MaxRadius yet. The JS layer hides
            // the circle and labels the pin "Radius not set"
            // (setAnchorIncomplete); the placeholder only gives the
            // Set-radius panel's chip previews a circle to resize.
            bool incomplete = data.AnchorIncomplete;
            double radius = data.AnchorMaxRadius ?? PlaceholderRadiusMeters;
            // AnchorActive guarantees both coordinates are set.
            double lat = data.AnchorLatitude!.Value;
            double lon = data.AnchorLongitude!.Value;
            // A redraw re-pushes the server's state over whatever the page
            // drew itself.
            bool redraw = _redraw;
            _redraw = false;
            bool showPreview;
            if (!_serverAnchorDrawn)
            {
                // Server anchor just appeared - draw it on the map.
                await _anchorJs.SetAnchorAsync(lat, lon, radius, incomplete);
                _serverAnchorDrawn = true;
                _incompletePushed = incomplete;
                _lastPushedRadius = radius;
                _lastPushedLat = lat;
                _lastPushedLon = lon;
                showPreview = true;
            }
            else
            {
                // Anchor moved on the server while set (helm's move-anchor
                // commit, another plotter, plugin re-drop). Reposition in
                // place so the swing trail survives; the ring the helm
                // watches must sit on the server's anchor, not the old one.
                if (redraw || lat != _lastPushedLat || lon != _lastPushedLon)
                {
                    await _anchorJs.SetAnchorPositionAsync(lat, lon);
                    _lastPushedLat = lat;
                    _lastPushedLon = lon;
                }
                // Armed or re-dropped meanwhile: the preview was picked for
                // the old state and goes for good (the page closes its
                // panel), and the server radius is pushed even if it equals
                // the last one, as a preview may be drawn over it. Otherwise
                // a preview would take the armed look of a watch the server
                // isn't keeping.
                bool armingChanged = incomplete != _incompletePushed;
                if (armingChanged) _previewRadius = null;
                bool radiusPushed = redraw || armingChanged || Math.Abs(radius - _lastPushedRadius) > 0.1;
                if (radiusPushed)
                {
                    // Only update JS if radius actually changed - the JS
                    // layer recomputes the watch ring on every update and
                    // we don't want to thrash that on every tick.
                    await _anchorJs.UpdateAnchorRadiusAsync(radius);
                    _lastPushedRadius = radius;
                }

                // Diff the incomplete state separately. The JS toggle
                // is idempotent but the per-tick churn is wasteful, and
                // diffing makes the wire log easier to read. A redraw
                // re-pushes "incomplete" because that is what hides an
                // amber preview ring again; re-pushing "armed" would only
                // restyle the ring and undo a pending raise's dimmed look.
                if (armingChanged || (redraw && incomplete))
                {
                    await _anchorJs.SetAnchorIncompleteAsync(incomplete);
                    _incompletePushed = incomplete;
                }
                // A live preview goes back on top of a pushed radius, so the
                // ring keeps showing what the open panel's Set would send.
                showPreview = radiusPushed;
            }

            if (showPreview && _previewRadius is double preview)
                await _anchorJs.UpdateAnchorRadiusAsync(preview);

            // Watchdog: if the helm tapped raise and Data.AnchorActive
            // is STILL true beyond the timeout, surface a warning and
            // un-dim the marker so the helm investigates rather than
            // staring at a dimmed-indefinitely anchor.
            //
            // Suppressed while the WebSocket is disconnected - the
            // delta might have been published server-side but the
            // client isn't subscribed to receive it. Re-arm the timer
            // on every disconnected pass so the helm gets a fresh 5 s
            // grace once we reconnect, instead of a false-positive
            // "server didn't confirm" the moment the connection is
            // restored.
            if (_raisePendingUtc is DateTime t)
            {
                if (!_isSignalKConnected())
                {
                    _raisePendingUtc = UtcNow();        // re-arm
                }
                else if ((UtcNow() - t).TotalSeconds > RaiseTimeoutSec)
                {
                    _raisePendingUtc = null;
                    _raiseTimeoutWarning("Anchor raise not confirmed by server - still anchored");
                    await _anchorJs.SetAnchorRaisingAsync(false);
                }
            }
        }
        else if (_serverAnchorDrawn)
        {
            // Server anchor was raised - clear from the map. Also clear
            // any "raising in progress" pending flag (the marker is
            // going away anyway, but the flag should follow truth).
            await _anchorJs.ClearAnchorAsync();
            _serverAnchorDrawn = false;
            _raisePendingUtc = null;
            _incompletePushed = false;
            // A preview belongs to the pin it was picked for.
            _previewRadius = null;
            _redraw = false;
        }
        else
        {
            // Nothing drawn and nothing to draw: the redraw is moot.
            _redraw = false;
        }
    }
}

/// <summary>An anchor watch circle: centre, radius in metres, the
/// "dropped but radius not armed" state and the "raise awaiting the server"
/// state.</summary>
public readonly record struct AnchorRing(
    double Latitude, double Longitude, double RadiusMeters, bool Incomplete, bool Raising);
