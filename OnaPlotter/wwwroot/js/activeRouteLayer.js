// Active route navigation overlay: the route polyline split into
// already-passed (dotted, dim) and future (solid) legs, numbered
// waypoint dots, a pulsing marker at the next waypoint, and a tap-
// targeted popup on the polyline carrying Deactivate / Edit / Delete.
//
// The course line (boat -> next WP bearing + XTE perpendicular tick)
// is drawn separately by courseLineLayer.js - this module owns the
// route geometry, the other owns the live navigational overlay.
//
// Line-style convention used across the chartplotter:
//   - solid  = "planned" (saved route, or future legs of an active route)
//   - dashed = "ship-to-waypoint" (bearing line, current-leg overlay)
//   - dotted = "already passed" (legs of the active route the boat crossed)

import { esc, wireClick, wireDeleteConfirm } from './popupHelpers.js';
import * as courseLineLayerMod from './courseLineLayer.js';
import { FEATURE, POPUP } from './domHookKinds.js';

const activeWpIcon = L.divIcon({
    className: 'active-wp-icon',
    html: '<div class="active-wp-pulse"></div>',
    iconSize: [24, 24],
    iconAnchor: [12, 12]
});

// Largest radius of the invisible tap disc over each waypoint dot: half
// the hit line's 36 px width, so a tap near the line still opens the
// route popup and only a tap on the waypoint itself skips to it.
const WP_HIT_RADIUS_PX = 18;
// Classes of the invisible tap targets; the stopping dim leaves them alone.
const WP_HIT_CLASS = 'route-wp-hit';
const HIT_LINE_CLASS = 'route-hit-line';
// Style of each layer before the stopping dim, so the restore puts it back.
// Weak so a torn-down route's layers don't linger.
const preStopStyles = new WeakMap();

let mapRef = null;
let colors = null;
let getDotNetRef = null;
let getEditModeFlags = null;
let editModeAddPoint = null;

let activeRouteLayer = null;
let nextWpMarker = null;
let activeOverlayHidden = false;
// Per-waypoint text from C# (setActiveRouteWaypointLabels), indexed
// like the route coords: { full, short, point } or null, where full /
// short are the forecast and point the waypoint's own name /
// description from the route. Kept across redraws of the same route,
// dropped with it (clearActiveRoute).
let wpLabels = [];
// Tooltip owner per waypoint index (a dot's hit disc, or for the next
// waypoint the pulse marker, which replaces its dot) so a label update rewrites
// tooltips without redrawing the route.
let wpMarkers = [];
let nextWpIdx = -1;
// Hit discs of the drawn route ({ disc, i, dotRadius }) and its coords,
// so a zoom can resize the discs to the new waypoint spacing.
let hitDiscs = [];
let drawnCoords = null;
// Cached call args so refreshActiveRoute() can re-issue the original
// setActiveRoute with the latest palette after a theme / night-mode
// toggle. The polyline colour is set at L.polyline construction
// time so a palette swap only takes effect on a fresh setActiveRoute
// call - without this cache the active overlay stays the pre-toggle
// hue until the next SK course delta lands.
let lastSetArgs = null;

// Active-route popup: same shape as the regular-route popup but the
// primary action is "Deactivate" (clear the SignalK course) rather
// than "Activate". Edit + Delete keep working on the route resource
// via the same JSInvokables the regular-route popup wires up.
// No ETA row: the HudRouteCard already shows ETA + TTG continuously,
// so a popup duplicate would be redundant chrome taking too much
// space.
function buildActiveRoutePopupHtml(id, name, wpCount, nmTotal) {
    const safeName = esc(name || `Route ${id.substring(0, 6)}`);
    return `
        <div class="route-popup-body">
            <div class="route-popup-title">${safeName}</div>
            <div class="route-popup-meta">${wpCount} WP &middot; ${nmTotal.toFixed(1)} nm &middot; active</div>
            <div class="route-popup-actions">
                <button class="route-deactivate-btn" type="button">Deactivate</button>
                <button class="route-edit-btn" type="button">Edit</button>
                <button class="route-delete-btn" type="button">Delete</button>
            </div>
        </div>`;
}

export function init(map, deps) {
    mapRef = map;
    colors = deps.colors;
    getDotNetRef = deps.getDotNetRef;
    getEditModeFlags = deps.getEditModeFlags;
    editModeAddPoint = deps.editModeAddPoint;
    map.on('zoomend', resizeHitDiscs);
}

// Radius of waypoint i's hit disc at the current zoom, given every
// waypoint's layer point (pts). Never larger than WP_HIT_RADIUS_PX nor
// smaller than the dot itself, and in between:
//   - a third of the gap to a consecutive waypoint: on a dense route (or
//     zoomed out) bigger discs would tile the line, and every tap meant
//     for the route popup would hit a skip; a third leaves at least a
//     third of every leg to the hit line;
//   - half the gap to any other waypoint, so a route that comes back
//     past an earlier waypoint doesn't stack two discs and hand a tap on
//     one waypoint to the other.
// (consecutive gap 120 px -> 18, 30 px -> 10; a non-consecutive WP 12 px
//  away -> 6; gap 6 px on a 5 px dot -> 5)
// O(n^2) over the route, fine for route sizes.
function hitRadiusFor(pts, i, dotRadius) {
    let limit = WP_HIT_RADIUS_PX;
    for (let j = 0; j < pts.length; j++) {
        if (j === i) continue;
        const d = pts[i].distanceTo(pts[j]);
        limit = Math.min(limit, Math.abs(j - i) === 1 ? d / 3 : d / 2);
    }
    return Math.max(dotRadius, limit);
}

// Layer points of the route at the current zoom, projected once per draw
// or zoom.
function projectRoute(coords) {
    return coords.map(c => mapRef.latLngToLayerPoint(c));
}

function resizeHitDiscs() {
    if (!mapRef || !drawnCoords) return;
    const pts = projectRoute(drawnCoords);
    for (const h of hitDiscs) h.disc.setRadius(hitRadiusFor(pts, h.i, h.dotRadius));
}

// applyFrame consults this to decide whether to redraw the course
// line on each tick. Hidden while the helm is editing the active
// route so we don't fight the edit-mode polyline.
export function isOverlayHidden() { return activeOverlayHidden; }

// Draw the active route as two polylines split by progress, plus
// numbered waypoint markers. Already-passed legs are dotted and
// dimmed; future legs (including the current leg from the last
// reached WP to the next) are solid. The dashed bearing line and
// active-leg overlay drawn by setCourseLine sit on top of this.
//
// wpIdx is the index of the next un-reached waypoint, resolved on
// the C# side from SignalK's next-point lat/lon. JS stays a thin
// renderer here - no geometry, no closest-vertex lookup.
//
// routeId is the SignalK resource UUID; passing it enables tap-to-
// skip on each marker (any WP, including passed ones, can be set as
// the new next-WP via the JumpToRouteWaypoint JSInvokable on the C#
// side). Pass an empty string to disable taps - e.g. when the active
// "course" is a single waypoint destination, not a multi-WP route.
// The chart menu's "Make WP N next" row needs nothing from here: C#
// resolves the pressed waypoint from the same geometry.
//
// routeName is shown as the title of the tap-the-line popup
// (Deactivate / Edit / Delete) so the helm doesn't have to read a
// uuid prefix on a moving boat. Pass an empty string for unnamed
// routes - the popup falls back to "Route <first 6 chars of id>".
//
// totalNm is the leg-by-leg route length computed C#-side
// (RouteProgress.TotalDistanceMeters) and shown in the popup meta row.
// `stopping` draws the route dimmed for a pending Stop Navigation.
export function setActiveRoute(coords, wpIdx, routeId, routeName, totalNm, stopping) {
    lastSetArgs = { coords, wpIdx, routeId, routeName, totalNm, stopping: !!stopping };
    removeActiveRouteLayer();
    // Suppress redraw while the helm is editing the active route -
    // any in-flight SyncActiveRouteAsync that races the edit (e.g.
    // a stale data tick that fired between EditRoute clearing the
    // overlay and the suppression flag landing) would otherwise
    // re-establish the active polyline on top of the edit polyline,
    // exactly the visual mess this flag exists to prevent.
    //
    // Defensive log: if the flag stays "true" because a JS-side error
    // tore the C# disposal path apart (setActiveOverlayHidden(false)
    // rejected with JSDisconnectedException, swallowed silently),
    // every subsequent setActiveRoute is a quiet no-op and the helm
    // stares at a chart that won't redraw the active leg. The warning
    // makes that state visible in the console without spamming - it
    // only fires when a setActiveRoute call was actually attempted.
    if (activeOverlayHidden) {
        console.warn('[setActiveRoute] activeOverlayHidden is still true; route render suppressed.');
        return;
    }
    if (!mapRef || !coords || coords.length < 2) return;

    // Defensive bounds-check; C# already clamps but a stray NaN/-1
    // from a future caller must not crash the renderer.
    const idx = Math.max(0, Math.min(coords.length - 1, wpIdx | 0));
    nextWpIdx = idx;
    wpMarkers = new Array(coords.length).fill(null);
    drawnCoords = coords;
    const routePts = projectRoute(coords);
    activeRouteLayer = L.layerGroup().addTo(mapRef);
    // Hide the course-line layer's own pulsing destination marker
    // for the duration of this route - our nextWpMarker (drawn
    // below) covers the same coord with a higher zIndex + a "WP N"
    // tooltip, so two pulses would stack visibly.
    courseLineLayerMod.setCoursePulseSuppressed(true);
    const dotNetRef = getDotNetRef();
    const tappable = !!(routeId && dotNetRef);

    // Already-passed legs: dotted, dim. The two polylines share the
    // boundary point coords[idx-1] so the dotted/solid handover
    // renders without a visual gap. lineCap:'round' turns the 2 px
    // dash into a true round dot, which scans more cleanly than a
    // dash at chartplotter zoom levels.
    if (idx >= 2) {
        L.polyline(coords.slice(0, idx), {
            color: colors.bearing,
            weight: 2,
            opacity: 0.5,
            dashArray: '2,6',
            lineCap: 'round',
            onaFeature: FEATURE.activeRouteLeg,
        }).addTo(activeRouteLayer);
    }

    // Planned (future + current) legs: solid, full weight. Starts at
    // the last reached waypoint when idx > 0 so the current leg is
    // included.
    const futureStart = idx > 0 ? idx - 1 : 0;
    if (futureStart < coords.length - 1) {
        L.polyline(coords.slice(futureStart), {
            color: colors.bearing, weight: 3, opacity: 0.8, onaFeature: FEATURE.activeRouteLeg,
        }).addTo(activeRouteLayer);
    }

    // Tap-target hit polyline covering the whole route. Same trick as
    // routeLayer.js: the visible polylines (2-3 px) are a miserable touch
    // target, so a 36 px transparent sibling carries the popup.
    // Bound only when we have a routeId AND a dotNetRef - a single-
    // waypoint course (no route resource on the server) has nothing
    // for Deactivate / Edit / Delete to act on, so the popup would
    // open onto dead buttons. The Stop button in the bottom bar still
    // works in that case.
    if (tappable) {
        const hitLine = L.polyline(coords, {
            color: colors.bearing, weight: 36, opacity: 0, interactive: true,
            className: HIT_LINE_CLASS, onaFeature: FEATURE.activeRouteHit,
        }).addTo(activeRouteLayer);
        const popupOptions = { className: 'route-popup', maxWidth: 320, autoClose: true, onaPopup: POPUP.route };
        hitLine.bindPopup(() => buildActiveRoutePopupHtml(routeId, routeName, coords.length, totalNm), popupOptions);
        hitLine.on('popupopen', (ev) => {
            // Non-destructive (the route resource stays; only the active
            // course is cleared), so no confirm.
            wireClick(ev.popup, '.route-deactivate-btn', getDotNetRef, 'DeactivateActiveRoute', [], { close: 'before' });
            wireClick(ev.popup, '.route-edit-btn', getDotNetRef, 'EditRouteById', [routeId], { close: 'before' });
            wireDeleteConfirm(ev.popup, '.route-delete-btn', 'DeleteRouteById', routeId, getDotNetRef);
        });
        // Same edit-mode override as the regular-route popup: while
        // the helm is in route-edit / polygon-edit / measure mode, a
        // tap should drop a vertex / measure point rather than open
        // the Deactivate popup.
        hitLine.on('click', (ev) => {
            const flags = getEditModeFlags();
            if (flags.routeEdit || flags.polygonEdit || flags.measure) {
                L.DomEvent.stopPropagation(ev);
                const ll = ev.latlng;
                if (!ll) return;
                // A click ON the active-route polyline is unambiguous:
                // the helm tapped this specific route. Edit-mode
                // dispatch follows the standard priority (route ->
                // polygon -> measure); the measure-first override only
                // applies to empty-map clicks (see
                // leafletInterop.js::map.on('click')).
                if (flags.routeEdit)         editModeAddPoint('route', ll.lat, ll.lng);
                else if (flags.polygonEdit)  editModeAddPoint('polygon', ll.lat, ll.lng);
                else                         editModeAddPoint('measure', ll.lat, ll.lng);
                hitLine.closePopup();
            }
        });
    }

    // Waypoint markers (skip the next WP - it gets the pulsing marker
    // below). Each remaining waypoint is tappable: clicking asks the C#
    // side to jump pointIndex to that WP (the on-the-fly leg-skip gesture).
    for (let i = 0; i < coords.length; i++) {
        const isPassed = i < idx;
        const isNext = i === idx;
        if (isNext) continue;

        const dotRadius = isPassed ? 3 : 5;
        L.circleMarker(coords[i], {
            radius: dotRadius,
            color: colors.bearing,
            fillColor: isPassed ? '#64748b' : colors.bearing,
            fillOpacity: isPassed ? 0.35 : 1,
            weight: isPassed ? 1 : 1.5,
            opacity: isPassed ? 0.35 : 1,
            interactive: false,
        }).addTo(activeRouteLayer);
        // The dot is 3-5 px: a miserable finger target. An invisible disc
        // drawn after it (so on top) carries the tooltip and the tap, the
        // same trick as the hit line; hitRadiusFor keeps the discs of
        // neighbouring WPs apart. No stroke: it would widen the disc.
        // A saved waypoint under a route vertex has its own hit buffer in
        // the same overlay pane: whichever layer was added last wins the
        // tap. The active route is redrawn on every course change, so it
        // is usually on top and the tap offers the skip rather than the
        // waypoint popup.
        const hit = L.circleMarker(coords[i], {
            radius: hitRadiusFor(routePts, i, dotRadius),
            stroke: false,
            opacity: 0,
            fillOpacity: 0,
            interactive: true,
            className: WP_HIT_CLASS,
            onaFeature: FEATURE.activeRouteWpHit,
        });
        hit.bindTooltip(waypointTooltip(i), {
            permanent: false,
            direction: 'right',
            offset: [8, 0],
            className: 'route-wp-tooltip'
        });
        if (tappable) attachJumpHandler(hit, routeId, i);
        hit.addTo(activeRouteLayer);
        wpMarkers[i] = hit;
        hitDiscs.push({ disc: hit, i, dotRadius });
    }

    // Pulsing marker at the next waypoint.
    nextWpMarker = L.marker(coords[idx], {
        icon: activeWpIcon,
        zIndexOffset: 900
    }).addTo(activeRouteLayer);
    nextWpMarker.bindTooltip(waypointTooltip(idx), {
        permanent: true,
        direction: 'right',
        offset: [14, 0],
        className: 'route-wp-tooltip'
    });
    wpMarkers[idx] = nextWpMarker;
    applyNextWpTitle();
    if (lastSetArgs.stopping) dimDrawnRoute(true);
}

// Tooltip HTML for waypoint i: its number ("WP n" on the next one),
// the waypoint's own text (point) when the route has one, and, when C#
// sent one, the forecast for its ETA. The next waypoint's label is
// always on screen, so it stays compact: the short (wind-only) forecast,
// and the point text in a span app.css cuts to one line with an
// ellipsis (a decoded PredictWind name runs to ~70 characters); the full
// text is on its hover title. The other dots show point + full forecast
// on hover / tap. The forecast sits in its own span so app.css can hide
// it on a compact map.
// (2, { full: "14:20 · 14 kn g20", short: "14 kn g20", point: "Buoy A" })
//   -> '3 · Buoy A<span class="route-wx-label"> · 14:20 · 14 kn g20</span>'
//   as next: 'WP 3 · <span class="route-wp-point-next">Buoy A</span><span class="route-wx-label"> · 14 kn g20</span>'
// (The separator sits outside the cut span: an inline-block drops its
// leading space.)
export function waypointTooltip(i) {
    const isNext = i === nextWpIdx;
    const label = wpLabels[i];
    let html = isNext ? `WP ${i + 1}` : `${i + 1}`;
    if (label?.point) {
        html += isNext
            ? ` \u00b7 <span class="route-wp-point-next">${esc(label.point)}</span>`
            : ` \u00b7 ${esc(label.point)}`;
    }
    const text = label ? (isNext ? label.short : label.full) : null;
    return text ? `${html}<span class="route-wx-label"> \u00b7 ${esc(text)}</span>` : html;
}

// The next waypoint's point text and full forecast go on its pulse
// marker's hover title in full, since its visible label cuts the point
// text and carries only the short forecast. A title attribute is plain
// text, so no escaping.
function applyNextWpTitle() {
    const el = nextWpMarker?.getElement?.();
    if (!el) return;
    const label = wpLabels[nextWpIdx];
    const title = [label?.point, label?.full].filter(Boolean).join(' \u00b7 ');
    if (title) el.setAttribute('title', title);
    else el.removeAttribute('title');
}

// Per-waypoint forecast labels, indexed like the route coords: { full,
// short } or null. Rewrites the tooltips of the drawn route in place
// (the next waypoint's included) and is kept for its later redraws.
export function setActiveRouteWaypointLabels(labels) {
    wpLabels = Array.isArray(labels) ? labels : [];
    for (let i = 0; i < wpMarkers.length; i++) {
        const marker = wpMarkers[i];
        if (marker) marker.setTooltipContent(waypointTooltip(i));
    }
    applyNextWpTitle();
}

// Wires a click on a waypoint's hit disc to the C# handler that PUTs
// /activeRoute/pointIndex with the absolute leg index. While the helm
// is in route-edit / polygon-edit / measure mode the tap means "a point
// here" instead, snapped to the waypoint, and never re-routes. Stops
// Leaflet's bubbling so the click doesn't also reach the map's own
// click handler underneath. The second click of a double-tap (a zoom
// gesture, detail 2) is dropped so it doesn't act on the waypoint twice.
function attachJumpHandler(layer, routeId, pointIndex) {
    layer.on('click', (e) => {
        if (e && e.originalEvent) L.DomEvent.stopPropagation(e);
        if (e && e.originalEvent && e.originalEvent.detail > 1) return;
        const flags = getEditModeFlags();
        if (flags.routeEdit || flags.polygonEdit || flags.measure) {
            const ll = layer.getLatLng();
            if (flags.routeEdit)        editModeAddPoint('route', ll.lat, ll.lng);
            else if (flags.polygonEdit) editModeAddPoint('polygon', ll.lat, ll.lng);
            else                        editModeAddPoint('measure', ll.lat, ll.lng);
            return;
        }
        const dotNetRef = getDotNetRef();
        if (!dotNetRef) return;
        dotNetRef.invokeMethodAsync('JumpToRouteWaypoint', routeId, pointIndex)
            .catch(() => {});
    });
}

// The route went away (deactivated, switched, refetched): its forecast
// labels go with it, and a refresh brings nothing back.
export function clearActiveRoute() {
    removeActiveRouteLayer();
    wpLabels = [];
    lastSetArgs = null;
}

function removeActiveRouteLayer() {
    if (activeRouteLayer && mapRef) { mapRef.removeLayer(activeRouteLayer); }
    activeRouteLayer = null;
    nextWpMarker = null;
    wpMarkers = [];
    nextWpIdx = -1;
    hitDiscs = [];
    drawnCoords = null;
    // Hand the destination pulse back to courseLineLayer so a
    // Navigate-Here destination (without an active route) still
    // gets a visible marker.
    courseLineLayerMod.setCoursePulseSuppressed(false);
}

// Re-issue the last setActiveRoute call so the freshly-updated
// `colors` object (handed in via init / refreshed by the mux on a
// palette flip) is picked up by the new L.polyline construction.
// No-op when no active route is set, which is the common case
// (Navigate Here without a route resource, or no course at all).
export function refreshActiveRoute() {
    if (!lastSetArgs || activeOverlayHidden) return;
    const { coords, wpIdx, routeId, routeName, totalNm, stopping } = lastSetArgs;
    setActiveRoute(coords, wpIdx, routeId, routeName, totalNm, stopping);
}

// Toggle the "edit-active-route in progress" suppression flag. While
// hidden, applyFrame skips setCourseLine (so the leg / bearing / XTE
// tick don't keep redrawing on every position update against stale
// pre-edit geometry) and any stray setActiveRoute call during edit
// is a no-op. Also tears down the course-line elements AND the
// active-route layer (numbered WP dots + the pulsing next-WP marker)
// so the helm's view is clean from the moment edit starts.
//
// Tearing down the next-WP marker matters specifically for drag:
// Leaflet stacks markers by zIndexOffset and our active-WP pulse
// sits at 900 vs the route-edit drag handles' 800. With the pulse
// still on the map during edit mode, pointer events on the
// next-WP coordinate hit the (non-draggable) pulse marker first
// and never reach the underlying drag handle - the helm taps
// the WP, nothing happens, and the route edit feels broken.
//
// C# pairs every true with a false when the edit ends, and then
// pushes the overlay again: what it draws meanwhile is dropped.
export function setActiveOverlayHidden(hidden) {
    activeOverlayHidden = !!hidden;
    if (hidden) {
        courseLineLayerMod.clearCourseLine();
        removeActiveRouteLayer();
    }
}

// Visually mark the active route as "stopping" while we wait for the
// SK delta to confirm. Same single-source-of-truth pattern as
// setAnchorRaising: dim the elements (so the helm sees their tap
// landed) but never tear them down - the delta drives the real
// teardown via SyncActiveRouteAsync. Iterates the layer group's
// children with setStyle so polyline + waypoint dots all dim
// together, and the restore puts back each layer's own style (passed
// legs and dots are drawn dim to begin with). The invisible tap targets
// (hit line, waypoint discs) are skipped so neither the dim nor the
// restore paints them in. The pulse marker has no setStyle and is left
// alone. The course line's dim rides on the frame. C# decides the dim;
// the last call's value is kept with the drawing's other arguments so a
// redraw from the cache (palette change) comes up the same.
export function setActiveRouteStoppingPolyline(stopping) {
    if (lastSetArgs) lastSetArgs.stopping = !!stopping;
    dimDrawnRoute(!!stopping);
}

function dimDrawnRoute(stopping) {
    if (!mapRef || !activeRouteLayer) return;
    activeRouteLayer.eachLayer(function (l) {
        const cls = l.options && l.options.className;
        if (cls === WP_HIT_CLASS || cls === HIT_LINE_CLASS) return;
        if (typeof l.setStyle !== 'function') return;
        if (stopping) {
            if (!preStopStyles.has(l)) {
                preStopStyles.set(l, { opacity: l.options.opacity, fillOpacity: l.options.fillOpacity });
            }
            l.setStyle({ opacity: 0.3, fillOpacity: 0.3 });
        } else {
            const original = preStopStyles.get(l);
            if (!original) return;
            l.setStyle(original);
            preStopStyles.delete(l);
        }
    });
}

export function dispose() {
    if (mapRef) mapRef.off('zoomend', resizeHitDiscs);
    activeRouteLayer = null;
    hitDiscs = [];
    drawnCoords = null;
    nextWpMarker = null;
    wpMarkers = [];
    wpLabels = [];
    nextWpIdx = -1;
    activeOverlayHidden = false;
    lastSetArgs = null;
    mapRef = null;
    colors = null;
    getDotNetRef = null;
    getEditModeFlags = null;
    editModeAddPoint = null;
}
