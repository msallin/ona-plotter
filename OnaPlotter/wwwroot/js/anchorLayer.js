// Anchor watch overlay: pin, alarm circle, dashed line from boat to
// anchor, and a swing-arc trail of recent boat positions. Two states
// drive the colour:
//   * boat inside the alarm circle -> green ("anchorOk")
//   * boat outside the alarm circle -> red ("anchorDrag")
// A third state, "incomplete" (pin dropped, no alarm radius yet),
// paints the pin amber with a permanent "Radius not set" label and
// hides the circle: a ring would read as a watch radius that does not
// exist. The ring shows only while the Set-radius panel previews a chip.
// The "raising" flag from the C# side dims everything while we wait
// for the server's cleared-anchor delta to land, so the helm sees
// their tap took effect without us optimistically tearing things down
// (which would mask a server-side raise failure).

import { haversineMeters } from './geoMath.js';
import { FEATURE } from './domHookKinds.js';

const ANCHOR_TRAIL_MINUTES = 60;
const ANCHOR_TRAIL_SAMPLE_MS = 10_000;

let mapRef = null;
let colors = null;          // MapColors-shaped object from the mux

let anchorMarker = null;
let anchorCircle = null;
// Radius line (boat -> anchor). Turn the visual feedback "where is the
// anchor / how much rode is out" into a first-class affordance instead
// of only showing the watch circle.
let anchorRadiusLine = null;
// "Incomplete" state: helm dropped the pin (server has the position)
// but hasn't set the alarm radius yet. Tracked here so setBoatPosition
// keeps the pin pulsing and doesn't flip the circle to the green
// "inside the alarm circle" colour the moment the radius arrives - the
// helm needs to see ON THE CHART that step 2 is still pending.
let anchorIncomplete = false;
// True while the Set-radius panel previews a chip on an incomplete
// anchor: the otherwise-hidden ring is drawn amber so the helm sees
// the radius they are about to commit.
let anchorPreviewing = false;
// Amber of the incomplete state, shared by the pin and the preview ring.
const INCOMPLETE_COLOR = '#f59e0b';
const INCOMPLETE_HIDDEN_RING = { opacity: 0, fillOpacity: 0 };
const INCOMPLETE_PREVIEW_RING = {
    color: INCOMPLETE_COLOR, fillColor: INCOMPLETE_COLOR,
    opacity: 1, fillOpacity: 0.04, weight: 1.5, dashArray: '2,8'
};
// Swing-arc history: own-boat positions sampled while the anchor is
// set, trimmed to ANCHOR_TRAIL_MINUTES so the captain sees at a glance
// how much water the boat has actually covered on this tide cycle.
const anchorTrail = [];
let anchorTrailLayer = null;

// Latest known own-boat position. Pushed from the mux on every
// updatePosition tick so the trail and the radius overlay can stay
// in sync without the module reaching back into leafletInterop state.
let selfLat = 0, selfLon = 0;

// 0/0 is the "no fix yet" sentinel the mux never sends for a real fix.
function hasBoatFix() {
    return !!(selfLat && selfLon);
}

// Cached inside/outside bucket from the previous setBoatPosition.
// Anchor-circle restyle (the green<->red flip) only needs to fire on
// the transition; without this cache every tick at anchor wrote a
// setStyle({color, fillColor}) that re-emitted the same value and
// invalidated the SVG/canvas layer for no visible change.
let _lastInside = null;

// Cache key for the boat<->anchor dashed line endpoints. Reset on
// clearAnchor / dispose so a fresh watch redraws on the first fix
// rather than incorrectly believing the previous endpoints are still
// valid. Declared at module top so clearAnchor can reset it without
// tripping the no-use-before-define lint rule.
let _lastRadiusLineKey = null;

// Manual-move state. The helm taps "Move" in the anchor panel, which
// drops a draggable handle on top of the pin; dragging it repositions
// the pin + watch circle + radius line live (visual preview only - the
// PUT to navigation.anchor.position happens C#-side when the helm taps
// Set). `anchorMoveHandle` is the L.marker carrying the drag (a plain
// L.circleMarker has no built-in dragging, so we overlay a real marker
// rather than swap the pin out). `anchorMovedLatLng` holds the latest
// dragged position for C# to read on commit; null when move mode is off
// or nothing was dragged since the pin was last placed.
let anchorMoveHandle = null;
let anchorMovedLatLng = null;
// Leaflet stacks markers by screen y plus zIndexOffset. The highest
// other offsets are the own boat (1000) and the active waypoint (2000);
// overlapping markers differ in screen y by about an icon height, so
// 10000 keeps the handle on top of either.
export const MOVE_HANDLE_Z_OFFSET = 10000;

// Min boat-tail movement (m) within the sample window before we
// repaint the trail polyline. GPS noise at rest is bounded ~0.5 m;
// updating the trail head and re-emitting setLatLngs on sub-half-
// metre jitter rebuilds an N-point polyline (N grows to ~360 over
// an hour at 10 s sampling) for a visual delta of zero pixels at
// the zoom levels where the anchor circle is on screen. The next
// sample event (>= ANCHOR_TRAIL_SAMPLE_MS) bypasses this gate so
// the trail still extends on real motion.
const ANCHOR_TRAIL_TAIL_EPSILON_M = 0.5;

export function init(map, deps) {
    mapRef = map;
    colors = deps.colors;
}

// Mux pushes the latest own-boat position on every updatePosition
// tick so trail sampling, alarm-state evaluation and the boat<->anchor
// line all read from a single fresh snapshot.
export function setBoatPosition(lat, lon) {
    selfLat = lat;
    selfLon = lon;
    restyleForBoatPosition();
    updateAnchorTrail(lat, lon);
}

// Recolours the alarm circle green / red for the boat inside / outside
// it. Skipped while the anchor is incomplete: the circle isn't armed
// yet, setAnchorIncomplete owns the styling in that state.
function restyleForBoatPosition() {
    if (!anchorMarker || !anchorCircle || anchorIncomplete) return;
    const all = anchorMarker.getLatLng();
    const dist = haversineMeters(selfLat, selfLon, all.lat, all.lng);
    const inside = dist <= anchorCircle.getRadius();
    // Only restyle on the bucket transition. setStyle is not a no-op
    // when the value matches: Leaflet's vector path writes every style
    // attribute and invalidates the renderer layer even when the paint
    // is identical, and at anchor `inside` stays true for hours.
    if (inside === _lastInside) return;
    _lastInside = inside;
    const acColor = inside ? colors.anchorOk : colors.anchorDrag;
    anchorCircle.setStyle({ color: acColor, fillColor: acColor });
}

// `incomplete` draws the "dropped, radius NOT set" look in the same
// call, so a page opened mid-gap never paints the green watch ring for a
// frame before the separate setAnchorIncomplete call lands.
export function setAnchor(lat, lon, radiusM, incomplete = false) {
    // Swallow calls that hit after the Map page unmounted. Blazor's
    // OnDataChanged handler dispatches asynchronously, so an in-flight
    // HandleDataChanged can land here after DisposeAsync -> dispose()
    // already nulled `mapRef`. Without this guard the next addTo()
    // throws "can't access property addLayer" through the console
    // every time the user switches from Map to Dashboard.
    if (!mapRef) return;
    clearAnchor();
    anchorMarker = L.circleMarker([lat, lon], {
        radius: 5, color: colors.anchorOk, fillColor: colors.anchorOk, fillOpacity: 1
    }).addTo(mapRef);
    anchorCircle = L.circle([lat, lon], {
        radius: radiusM, color: colors.anchorOk, fillColor: colors.anchorOk,
        fillOpacity: 0.06, weight: 2, dashArray: '6,4', onaFeature: FEATURE.anchorRing,
    }).addTo(mapRef);
    // Seed the trail with the current boat position so the first segment
    // renders without waiting for ANCHOR_TRAIL_SAMPLE_MS.
    if (hasBoatFix()) anchorTrail.push({ lat: selfLat, lon: selfLon, t: Date.now() });
    redrawAnchorRadiusOverlay(lat, lon, radiusM);
    if (incomplete) setAnchorIncomplete(true);
}

// Colour of the boat-to-anchor line and the swing trail: amber while
// the anchor is not armed, so nothing on the chart reads as a watch.
function overlayColor() {
    return anchorIncomplete ? INCOMPLETE_COLOR : colors.anchorOk;
}

function restyleOverlays() {
    const color = overlayColor();
    if (anchorRadiusLine) anchorRadiusLine.setStyle({ color });
    if (anchorTrailLayer) anchorTrailLayer.setStyle({ color });
}

// Recolour the drawn anchor in place after a palette change (colors is
// the mux's live palette object): pin, watch circle (green inside, red
// outside), boat-to-anchor line and swing trail. The incomplete amber is
// not a palette colour and stays.
export function refreshColors() {
    if (!colors) return;
    restyleOverlays();
    if (!anchorMarker || !anchorCircle || anchorIncomplete) return;
    anchorMarker.setStyle({ color: colors.anchorOk, fillColor: colors.anchorOk });
    const circleColor = _lastInside === false ? colors.anchorDrag : colors.anchorOk;
    anchorCircle.setStyle({ color: circleColor, fillColor: circleColor });
}

export function clearAnchor() {
    anchorIncomplete = false;
    anchorPreviewing = false;
    _lastInside = null;
    _lastRadiusLineKey = null;
    anchorMovedLatLng = null;
    if (!mapRef) {
        anchorMarker = null; anchorCircle = null; anchorTrailLayer = null;
        anchorTrail.length = 0; anchorRadiusLine = null; anchorMoveHandle = null;
        return;
    }
    if (anchorMoveHandle) { mapRef.removeLayer(anchorMoveHandle); anchorMoveHandle = null; }
    if (anchorMarker) {
        if (typeof anchorMarker.unbindTooltip === 'function') anchorMarker.unbindTooltip();
        mapRef.removeLayer(anchorMarker);
        anchorMarker = null;
    }
    if (anchorCircle) { mapRef.removeLayer(anchorCircle); anchorCircle = null; }
    if (anchorTrailLayer) { mapRef.removeLayer(anchorTrailLayer); anchorTrailLayer = null; }
    if (anchorRadiusLine) { mapRef.removeLayer(anchorRadiusLine); anchorRadiusLine = null; }
    anchorTrail.length = 0;
}

// Visually mark the anchor as "dropped, alarm radius NOT set" (the
// two-step flow's intermediate state). The plugin does no drag check
// here, so the chart must not suggest a watch: the pin turns amber and
// carries a permanent "Radius not set" label, and the circle is hidden
// (C# still gives it a placeholder radius so chip previews have a
// circle to resize). The label is needed because the Set-radius panel
// can be absent (page reload, another plotter dropped the anchor).
// Calling it with true again also ends a chip preview (ring hidden).
//
// Idempotent: safe to call with the same value, safe to call when no
// anchor is set (the toggles fall through to no-op).
export function setAnchorIncomplete(incomplete) {
    anchorIncomplete = !!incomplete;
    anchorPreviewing = false;
    if (!mapRef || !anchorMarker || !anchorCircle) return;
    restyleOverlays();
    if (anchorIncomplete) {
        anchorMarker.setStyle({ color: INCOMPLETE_COLOR, fillColor: INCOMPLETE_COLOR, weight: 2 });
        if (typeof anchorMarker.bindTooltip === 'function'
            && !(typeof anchorMarker.getTooltip === 'function' && anchorMarker.getTooltip())) {
            anchorMarker.bindTooltip('Radius not set', {
                permanent: true, direction: 'top', className: 'anchor-incomplete-tip'
            });
        }
        anchorCircle.setStyle(INCOMPLETE_HIDDEN_RING);
    } else {
        // Restore the fully-armed look, then colour the circle for
        // where the boat is right now. The cached inside/outside bucket
        // is stale (the incomplete styling overwrote the colour), so
        // drop it; otherwise a boat already outside keeps the anchorOk
        // restyle until it crosses the line again.
        if (typeof anchorMarker.unbindTooltip === 'function') anchorMarker.unbindTooltip();
        anchorMarker.setStyle({ color: colors.anchorOk, fillColor: colors.anchorOk, weight: 1 });
        anchorCircle.setStyle({
            color: colors.anchorOk, fillColor: colors.anchorOk,
            opacity: 1, fillOpacity: 0.06, weight: 2, dashArray: '6,4'
        });
        _lastInside = null;
        if (hasBoatFix()) restyleForBoatPosition();
    }
}

// Visually mark the anchor as "raising" while we wait for the server's
// cleared-anchor delta to land. Dims the marker + watch-circle + radius
// line so the helm sees the action took effect without us optimistically
// hiding the marker (which would mask a server-side raise failure and
// race the next SyncServerAnchorAsync tick). The setStyle calls fall
// through to no-op when a layer is null, so it's safe to call before
// or after setAnchor / clearAnchor.
export function setAnchorRaising(raising) {
    if (!mapRef) return;
    if (anchorMarker) {
        anchorMarker.setStyle(raising
            ? { opacity: 0.35, fillOpacity: 0.4 }
            : { opacity: 1.0, fillOpacity: 1.0 });
    }
    if (anchorCircle) {
        // An incomplete anchor keeps its ring hidden (or its amber
        // preview look): un-dimming must not paint a watch radius
        // that does not exist.
        if (anchorIncomplete) {
            anchorCircle.setStyle(anchorPreviewing ? INCOMPLETE_PREVIEW_RING : INCOMPLETE_HIDDEN_RING);
        } else {
            anchorCircle.setStyle(raising
                ? { opacity: 0.35, fillOpacity: 0.02, dashArray: '4,6' }
                : { opacity: 1.0, fillOpacity: 0.06, dashArray: '6,4' });
        }
    }
    if (anchorRadiusLine) {
        anchorRadiusLine.setStyle(raising
            ? { opacity: 0.3 }
            : { opacity: 0.7 });
    }
}

export function updateAnchorRadius(radiusM) {
    if (anchorCircle) anchorCircle.setRadius(radiusM);
    // On an incomplete anchor a radius push is a Set-radius chip
    // preview: show the otherwise-hidden ring in amber.
    if (anchorCircle && anchorIncomplete) {
        anchorPreviewing = true;
        anchorCircle.setStyle(INCOMPLETE_PREVIEW_RING);
    }
    if (anchorMarker) {
        const ll = anchorMarker.getLatLng();
        redrawAnchorRadiusOverlay(ll.lat, ll.lng, radiusM);
    }
}

// Reposition the pin, watch circle and radius line to a new anchor
// position without tearing the overlay down (clearAnchor + setAnchor
// would drop the swing trail and flash the layer). Used for a server
// move and the manual-move revert path (helm cancels). No-op when no
// anchor is drawn.
//
// In move mode the handle follows and the drag is dropped: the pin now
// sits where the server watches, so the next Set sends nothing unless
// the helm drags again. It never sends the spot dragged before the
// server moved the anchor, and the order of a cancel's two calls
// doesn't matter.
export function setAnchorPosition(lat, lon) {
    if (!mapRef || !anchorMarker) return;
    placeAnchorOverlay(lat, lon);
    if (anchorMoveHandle) {
        anchorMoveHandle.setLatLng([lat, lon]);
        anchorMovedLatLng = null;
    }
}

function placeAnchorOverlay(lat, lon) {
    anchorMarker.setLatLng([lat, lon]);
    if (anchorCircle) anchorCircle.setLatLng([lat, lon]);
    const r = anchorCircle ? anchorCircle.getRadius() : 0;
    redrawAnchorRadiusOverlay(lat, lon, r);
}

// Toggle manual-move mode. When enabled, overlay a draggable handle
// on the pin; dragging it moves the pin + circle + radius line live so
// the helm sees where the anchor will land before committing. The
// dragged position is stashed in `anchorMovedLatLng` for C# to read on
// Set; it stays null until the first drag. When disabled, the handle is
// removed and the stash cleared; callers that disable WITHOUT committing
// also call setAnchorPosition to snap the visuals back to the server
// position.
//
// Idempotent: re-enabling while already on is a no-op; disabling when
// off falls through cleanly.
export function setAnchorMoveMode(enable) {
    if (!mapRef) return;
    if (enable) {
        if (anchorMoveHandle || !anchorMarker) return;
        const ll = anchorMarker.getLatLng();
        anchorMovedLatLng = null;
        anchorMoveHandle = L.marker(ll, {
            draggable: true,
            keyboard: false,
            // Above every other chart marker: the own-boat marker
            // (1000) sits on the pin whenever the boat lies close to
            // its anchor and would otherwise take the drag.
            zIndexOffset: MOVE_HANDLE_Z_OFFSET,
            icon: L.divIcon({
                className: 'anchor-move-handle',
                html: '<div class="anchor-move-handle-dot"></div>',
                iconSize: [30, 30],
                iconAnchor: [15, 15],
            }),
        }).addTo(mapRef);
        anchorMoveHandle.on('drag', (e) => {
            const p = e.target.getLatLng();
            anchorMovedLatLng = { lat: p.lat, lon: p.lng };
            placeAnchorOverlay(p.lat, p.lng);
        });
    } else {
        if (anchorMoveHandle) { mapRef.removeLayer(anchorMoveHandle); anchorMoveHandle = null; }
        anchorMovedLatLng = null;
    }
}

// Latest dragged position during move mode as {lat, lon}, or null when
// move mode is off or nothing was dragged since the pin was last placed
// (move mode on, or a server move). C# reads this on Set to decide
// whether to PUT a new navigation.anchor.position.
export function getAnchorMovedLatLng() {
    return anchorMovedLatLng;
}

// Boat<->anchor dashed line. Mutate-in-place via setLatLngs so the 1 Hz
// position update doesn't rebuild the SVG path each tick. Guards
// against missing fix and against NaN sensor glitches (a divide-by-zero
// upstream would otherwise leave the polyline in an invalid state and
// break subsequent setLatLngs calls).
//
// Endpoint cache (_lastRadiusLineKey, declared at module top): anchor
// lat/lon is static for the watch and selfLat/selfLon usually re-
// arrives identical (or jitters within sub-metre GPS noise).
// setLatLngs reprojects + rewrites the SVG/canvas command stream on
// every call regardless of input - the cache collapses the per-tick
// no-op to a single equality check.
function redrawAnchorRadiusOverlay(anchorLat, anchorLon, _radiusM) {
    if (!mapRef) return;
    if (!Number.isFinite(selfLat) || !Number.isFinite(selfLon)
        || !Number.isFinite(anchorLat) || !Number.isFinite(anchorLon)) {
        if (anchorRadiusLine) { mapRef.removeLayer(anchorRadiusLine); anchorRadiusLine = null; }
        _lastRadiusLineKey = null;
        return;
    }

    // Round to 1e-6 (~11 cm at the equator). Below the displayable
    // delta at any zoom where the anchor circle fits on the chart, so
    // a skipped redraw is invisible. Real motion above the noise floor
    // exceeds this and gets a fresh polyline.
    const key = Math.round(selfLat * 1e6) + ','
              + Math.round(selfLon * 1e6) + ','
              + Math.round(anchorLat * 1e6) + ','
              + Math.round(anchorLon * 1e6);
    if (anchorRadiusLine && _lastRadiusLineKey === key) return;
    _lastRadiusLineKey = key;

    if (!anchorRadiusLine) {
        anchorRadiusLine = L.polyline(
            [[selfLat, selfLon], [anchorLat, anchorLon]],
            { color: overlayColor(), weight: 1.5, opacity: 0.7, dashArray: '4,3', interactive: false }
        ).addTo(mapRef);
    } else {
        anchorRadiusLine.setLatLngs([[selfLat, selfLon], [anchorLat, anchorLon]]);
    }
}

function updateAnchorTrail(lat, lon) {
    if (!mapRef) return;  // page unmounted; skip rather than dereference a null map.
    if (!anchorMarker) {
        // Anchor not set: tear down any residual trail.
        if (anchorTrailLayer) { mapRef.removeLayer(anchorTrailLayer); anchorTrailLayer = null; }
        anchorTrail.length = 0;
        return;
    }

    // Track whether the trail array structure or any visible coord
    // changed this call; setLatLngs is skipped when it didn't, because
    // re-emitting the same N-point polyline still triggers a vector-
    // layer repaint on Leaflet.
    let trailChanged = false;
    // The drawn polyline's own latlng array, mirrored op for op below so
    // a fix moves one point instead of reconverting up to 360. Null when
    // it is out of step with anchorTrail (or not drawn): rebuild.
    const drawn = anchorTrailLayer && anchorTrailLayer.getLatLngs().length === anchorTrail.length
        ? anchorTrailLayer.getLatLngs()
        : null;

    const now = Date.now();
    const last = anchorTrail[anchorTrail.length - 1];
    if (!last || now - last.t >= ANCHOR_TRAIL_SAMPLE_MS) {
        anchorTrail.push({ lat, lon, t: now });
        if (drawn) drawn.push(L.latLng(lat, lon));
        trailChanged = true;
    } else if (haversineMeters(last.lat, last.lon, lat, lon) >= ANCHOR_TRAIL_TAIL_EPSILON_M) {
        // Within the sample window - update the latest point so the
        // trail head follows the boat smoothly. Gated on a 0.5 m
        // epsilon so GPS-noise jitter at rest doesn't rebuild the
        // polyline on every tick (next real sample event at
        // ANCHOR_TRAIL_SAMPLE_MS will pick up any motion below the
        // epsilon as part of a fresh point anyway).
        last.lat = lat; last.lon = lon;
        if (drawn) drawn[drawn.length - 1] = L.latLng(lat, lon);
        trailChanged = true;
    }

    // Drop points outside the rolling window.
    const cutoff = now - ANCHOR_TRAIL_MINUTES * 60_000;
    while (anchorTrail.length > 0 && anchorTrail[0].t < cutoff) {
        anchorTrail.shift();
        if (drawn) drawn.shift();
        trailChanged = true;
    }

    // Keep the radius line chasing the boat as it drifts. The anchor
    // position itself is static (set once) but the line endpoint
    // shifts each tick. redrawAnchorRadiusOverlay caches its own
    // latlng key so the per-tick path is a no-op when the boat
    // hasn't moved.
    if (anchorMarker) {
        const a = anchorMarker.getLatLng();
        const r = anchorCircle ? anchorCircle.getRadius() : 0;
        redrawAnchorRadiusOverlay(a.lat, a.lng, r);
    }

    if (!trailChanged) return;
    if (anchorTrail.length < 2) return;
    if (!anchorTrailLayer) {
        anchorTrailLayer = L.polyline(anchorTrail.map(p => [p.lat, p.lon]), {
            color: overlayColor(), weight: 2, opacity: 0.55,
            dashArray: '2,4', interactive: false
        }).addTo(mapRef);
    } else if (drawn) {
        anchorTrailLayer.redraw();
    } else {
        anchorTrailLayer.setLatLngs(anchorTrail.map(p => [p.lat, p.lon]));
    }
}

export function dispose() {
    anchorMarker = null;
    anchorCircle = null;
    anchorTrailLayer = null;
    anchorRadiusLine = null;
    anchorMoveHandle = null;
    anchorMovedLatLng = null;
    anchorTrail.length = 0;
    selfLat = 0; selfLon = 0;
    _lastInside = null;
    _lastRadiusLineKey = null;
    mapRef = null;
    colors = null;
}
