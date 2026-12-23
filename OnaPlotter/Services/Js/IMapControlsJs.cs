using Microsoft.JSInterop;
using OnaPlotter.Engine;

namespace OnaPlotter.Services.Js;

/// <summary>
/// Typed C# wrapper over the leafletInterop.js "imperative map state"
/// surface. Covers the global map flags (follow / orientation / night
/// mode / SK base URL), the camera moves (panTo / fitBounds /
/// zoomToTrack), the keyboard-shortcut bridge, the laylines + guard
/// zone push, the per-tick frame channel, and the MOB pin. These are
/// the calls a helm wires from a button or settings flip; they mutate
/// global map state rather than draw a specific resource (those live
/// on <see cref="IMapResourceJs"/>) or a specific layer
/// (<see cref="IMapOverlaysJs"/>).
/// </summary>
public interface IMapControlsJs
{
    /// <summary>Tell the JS side where the SignalK server lives so its
    /// origin-bound URLs (flag images, future direct hits) target the
    /// configured server rather than the page origin.</summary>
    Task SetSignalKBaseUrlAsync(string url);

    /// <summary>Set the map orientation: <c>"north"</c> / <c>"course"</c>
    /// / <c>"head"</c>. North-up is the default; the other two rotate
    /// the chart so the boat icon stays pointing up.</summary>
    Task SetMapOrientationAsync(string mode);

    /// <summary>Toggle follow-boat mode. When on, every position
    /// update re-centres the chart on own boat.</summary>
    Task SetFollowAsync(bool follow);

    /// <summary>Drop the laylines polylines (close-hauled tack
    /// projections). Push happens automatically on every applyFrame
    /// when laylines are enabled, so there's no setLaylines wrapper
    /// here - only the explicit clear on toggle-off.</summary>
    Task ClearLaylinesAsync();

    /// <summary>Master gate for own-ship informational lines (COG
    /// vector + tip + label, tidal current arrow, laylines). Set
    /// false to declutter the chart; the JS side tears the existing
    /// lines down immediately so the helm sees the change without
    /// waiting for the next frame.</summary>
    Task SetShipLinesVisibleAsync(bool enabled);

    /// <summary>Push the range-rings config (enabled + ring count)
    /// to every active radar overlay. Rings are concentric circles
    /// on own boat at evenly-spaced fractions of the radar's current
    /// range, helping the helm read "how far is the sweep showing
    /// me" at a glance. The JS side refreshes each overlay
    /// internally so the rings appear / disappear / re-count on the
    /// next render tick.</summary>
    Task SetRadarRangeRingsAsync(bool enabled, int count);

    /// <summary>Push the helm-configured distance-rings config to the
    /// chart layer. Rings are concentric grey circles on own boat at
    /// <c>baseNm × {1..count}</c>; pure visual scaffolding with no
    /// alarm semantics. Separate from the radar range rings (which
    /// live on the radar overlay and scale with the radar's current
    /// range) - distance rings stay fixed at the helm's chosen radii
    /// and render even without a radar source. The JS side redraws
    /// on the next tick.</summary>
    Task SetDistanceRingsAsync(bool enabled, double baseNm, int count);

    /// <summary>Push the helm's "Trust wire bearing" opt-in to every
    /// active radar overlay so a live toggle takes effect on the next
    /// sweep without needing the helm to disable + re-enable the
    /// overlay. See <see cref="IMapDisplaySettings.RadarUseWireBearing"/>
    /// for what the flag does.</summary>
    Task SetRadarUseWireBearingAsync(bool value);

    /// <summary>Push the helm's "Hide weak radar returns" setting to
    /// every active radar overlay; their palettes change at once and
    /// already painted weak echoes clear as the sweep passes. See
    /// <see cref="IMapDisplaySettings.RadarClutterFilter"/>.</summary>
    Task SetRadarClutterFilterAsync(bool enabled);

    /// <summary>Push the helm's bearing-correction trim (degrees) to
    /// every active radar overlay so the picture re-rotates on the
    /// next sweep. Lets the helm tune visually against the chart with
    /// immediate feedback. See
    /// <see cref="IMapDisplaySettings.RadarBearingCorrectionDeg"/>
    /// for the use case.</summary>
    Task SetRadarBearingCorrectionAsync(double degrees);

    /// <summary>Apply night-mode CSS filter to map tiles + UI chrome.</summary>
    Task SetNightModeAsync(bool enabled);

    /// <summary>The helm's big-type setting for the chart's labels. The
    /// Leaflet chart takes it from the <c>.map-container.big-type</c> CSS
    /// class and needs no call; a map that draws its own labels (the GL
    /// chart) redraws them at the big-type size.</summary>
    Task SetBigTypeAsync(bool enabled);

    /// <summary>Configure how far ahead the COG vectors project, in
    /// minutes. Two distinct values so the helm can shorten target
    /// vectors in busy harbours without losing their own predictor's
    /// reach. Both default to 10 min on first run.</summary>
    Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes);

    /// <summary>One-shot pan to the given lat/lon at the current zoom
    /// level. Distinct from <see cref="SetFollowAsync"/>, which
    /// continuously re-centres.</summary>
    Task PanToAsync(double lat, double lon);

    /// <summary>Shows the boat's first position at <paramref name="zoom"/>,
    /// at once, unless the view was moved since the map opened: the helm, or
    /// a link the page followed, has then chosen what to look at. Follow
    /// stays as it is, and so does a waiting one.</summary>
    Task ShowFirstFixAsync(double lat, double lon, double zoom);

    /// <summary>Zoom + pan to the bounding box of the local own-track
    /// polyline, in the part of the chart <paramref name="insets"/> leaves
    /// (<see cref="HudLayout.FreeAreaAsync"/>). Bound to the keyboard-shortcut
    /// "t".</summary>
    Task ZoomToTrackAsync(FitInsets insets);

    /// <summary>One zoom step (the map's zoom delta, half a level) in or
    /// out. Keyboard +/-.</summary>
    Task ZoomByStepAsync(bool zoomIn);

    /// <summary>Zoom in or out by <paramref name="levels"/> whole zoom
    /// levels. Topbar +/- buttons.</summary>
    Task ZoomByLevelsAsync(bool zoomIn, double levels);

    /// <summary>Pan + zoom to fit the given bounding box, in the part of the
    /// chart <paramref name="insets"/> leaves
    /// (<see cref="HudLayout.FreeAreaAsync"/>). Used by the FocusRoute deep
    /// link.</summary>
    Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets);

    /// <summary>Fly to a place-search result and drop the search pin
    /// there, replacing any previous pin. A null
    /// <paramref name="zoom"/> keeps the current zoom but lifts it to at
    /// least 12.</summary>
    Task FlyToSearchResultAsync(double lat, double lon, double? zoom);

    /// <summary>Remove the search pin; a no-op when none is drawn.</summary>
    Task ClearSearchPinAsync();

    /// <summary>Re-read the <c>--map-*</c> palette after a theme or
    /// night-mode class flip and rebuild the layers whose colour is
    /// fixed at construction.</summary>
    Task RefreshPaletteAsync();

    /// <summary>Wire keyboard shortcuts to the given .NET reference so
    /// JS-side keydown handlers can call back into <c>OnKeyShortcut</c>.
    /// Only <paramref name="keys"/> (lower-cased KeyboardEvent.key values)
    /// are forwarded; everything else stays with the browser. Generic on
    /// the call site's component type so this Services namespace doesn't
    /// need to know about <c>Map</c>.</summary>
    Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class;

    /// <summary>Push a per-tick frame snapshot (position, track
    /// segment, course line, current arrow, laylines). One bridge
    /// crossing per tick instead of N individual interop calls.</summary>
    Task ApplyFrameAsync(object frame);

    /// <summary>Returns the current map centre as <c>[lat, lon]</c>.
    /// Null when the JS side has torn down or when the JS map ref
    /// hasn't initialised yet; callers fall back to the previous
    /// target. Used by the FAB menu's "Create at map centre" actions
    /// to seed the same target fields the long-press context-menu
    /// handlers already write.</summary>
    Task<double[]?> GetMapCenterAsync();

    /// <summary>Hide / show the bottom-centre range-scale chip. The
    /// chip occupies the same vertical column as the active-route
    /// HUD card; we hide the chip while a route is active so they
    /// don't overlap. Called from ActiveRouteController on activate /
    /// deactivate.</summary>
    Task SetRangeScaleHiddenAsync(bool hidden);
}
