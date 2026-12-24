// Course line overlay drawn on every position update when the helm is
// navigating an active course. Two layers + a destination affordance:
//   * bearing line (boat -> next WP, dashed)
//   * leg line (last reached WP -> next WP, kept null: a "where I
//     started" stroke is visual noise for the helm, so it's torn down
//     on every redraw rather than populated)
//   * destination marker + helm-configured arrival-radius ring at the
//     destination
//
// No XTE perpendicular tick on the chart: a bar painted from the boat
// to the side of the active leg, in the same red as CPA + MOB
// overlays, reads as "what's the fat red line?" because there is no
// AIS target / X / pin at its end. XTE is surfaced by the classifier
// (Utilities/Xte.cs), the alarm rule and the HUD pill instead.

let mapRef = null;
let colors = null;

let courseLineBearing = null;
// Steady marker at the destination waypoint. Drawn here (not just
// in activeRouteLayer.js) so the "Navigate Here" flow - which
// drops a course destination but never creates a route - still
// gets the active-WP visual cue. When a route IS active the
// activeRouteLayer draws its OWN marker at the same coord with a
// higher zIndex + the "WP N" tooltip; the two stack visibly (helm-
// flagged: "one waypoint two symbols"). The active-route layer
// flips courseMarkerSuppressed via setCourseMarkerSuppressed below
// while it owns a polyline so this layer keeps the marker hidden
// for the route case and only renders for Navigate Here.
let courseLineMarker = null;
let courseMarkerSuppressed = false;
// Helm-configured arrival-radius circle around the destination WP.
// Hidden when ArrivalRadiusMeters <= 0 (the helm explicitly
// disables the APPROACH alarm by setting the radius to 0; the
// route HUD shows a "APPROACH alarm off" banner in that case).
let courseLineArrivalRing = null;

// Per-layer diff caches. setCourseLine is invoked on every SK self-
// delta while a course is active (~1-10 Hz), but the waypoint and
// arrival radius only change on a leg advance or a settings tweak.
// Without the diff, Leaflet rebuilds the polyline LatLng array,
// reprojects the marker, and re-projects the circle's metres->pixels
// radius on every call - measurable CPU on a Pi kiosk when the helm
// is idle in port. Each Leaflet primitive gets the value(s) it
// actually depends on; the bearing line tracks both endpoints, the
// marker tracks the WP only, the arrival ring tracks WP + radius.
let lastBearingSelfLat = null, lastBearingSelfLon = null;
let lastBearingWpLat = null, lastBearingWpLon = null;
let lastMarkerWpLat = null, lastMarkerWpLon = null;
let lastRingWpLat = null, lastRingWpLon = null, lastRingRadius = null;

// Each part's own opacity, and every part's while a Stop Navigation
// waits for the server to clear the course.
const BEARING_OPACITY = 0.7;
const MARKER_OPACITY = 1;
const RING_OPACITY = 0.55;
const STOPPING_OPACITY = 0.3;
// Whether the drawn parts show the stop dim. C# decides it per frame
// (FrameCourseLine.stopping); this caches what was applied so the
// parts are restyled only when it changes.
let drawnStopping = false;
const partOpacity = (own, stopping) => (stopping ? STOPPING_OPACITY : own);

const courseLineMarkerIcon = L.divIcon({
    className: 'active-wp-icon',
    html: '<div class="active-wp-marker"></div>',
    iconSize: [24, 24],
    iconAnchor: [12, 12],
});

export function init(map, deps) {
    mapRef = map;
    colors = deps.colors;
}

// Draw/update course line: bearing line + arrival-radius ring around
// the destination + destination marker. `stopping` draws every part
// dimmed while a Stop Navigation is pending.
export function setCourseLine(selfLat, selfLon, wpLat, wpLon, arrivalRadiusMeters, stopping) {
    if (!mapRef) return;
    const dim = !!stopping;

    // Bearing line: boat to next WP. Skip the setLatLngs rebuild when
    // neither endpoint moved since the last call.
    if (!courseLineBearing) {
        courseLineBearing = L.polyline([[selfLat, selfLon], [wpLat, wpLon]], {
            color: colors.bearing, weight: 2, opacity: partOpacity(BEARING_OPACITY, dim), dashArray: '6,4'
        }).addTo(mapRef);
        lastBearingSelfLat = selfLat; lastBearingSelfLon = selfLon;
        lastBearingWpLat = wpLat; lastBearingWpLon = wpLon;
    } else if (selfLat !== lastBearingSelfLat || selfLon !== lastBearingSelfLon
            || wpLat !== lastBearingWpLat || wpLon !== lastBearingWpLon) {
        courseLineBearing.setLatLngs([[selfLat, selfLon], [wpLat, wpLon]]);
        lastBearingSelfLat = selfLat; lastBearingSelfLon = selfLon;
        lastBearingWpLat = wpLat; lastBearingWpLon = wpLon;
    }

    // Marker at the destination. Skipped when the active-
    // route layer is rendering its own nextWpMarker at the
    // same coord (route case); otherwise rendered for the Navigate
    // Here case where there's a destination but no route. WP position
    // is stable until a leg advance, so the setLatLng only needs to
    // fire on actual change.
    if (courseMarkerSuppressed) {
        if (courseLineMarker && mapRef) {
            mapRef.removeLayer(courseLineMarker);
            courseLineMarker = null;
            lastMarkerWpLat = null; lastMarkerWpLon = null;
        }
    } else if (!courseLineMarker) {
        courseLineMarker = L.marker([wpLat, wpLon], {
            icon: courseLineMarkerIcon,
            zIndexOffset: 800,
            interactive: false,
            opacity: partOpacity(MARKER_OPACITY, dim),
        }).addTo(mapRef);
        lastMarkerWpLat = wpLat; lastMarkerWpLon = wpLon;
    } else if (wpLat !== lastMarkerWpLat || wpLon !== lastMarkerWpLon) {
        courseLineMarker.setLatLng([wpLat, wpLon]);
        lastMarkerWpLat = wpLat; lastMarkerWpLon = wpLon;
    }

    // Arrival-radius ring at the destination. L.circle takes a radius
    // in metres and projects properly across zooms, so the ring
    // always represents the helm-configured "arrived" distance to
    // scale. Radius 0 (or negative) means the helm disabled the
    // APPROACH alarm; tear down the ring in that case so the chart
    // doesn't suggest an alarm that won't fire. setRadius reprojects
    // metres-to-pixels at the current zoom on every call - the
    // heaviest op of the three, so guarding it is the biggest win.
    if (typeof arrivalRadiusMeters === 'number' && arrivalRadiusMeters > 0) {
        if (!courseLineArrivalRing) {
            courseLineArrivalRing = L.circle([wpLat, wpLon], {
                radius: arrivalRadiusMeters,
                color: colors.bearing,
                weight: 1,
                opacity: partOpacity(RING_OPACITY, dim),
                dashArray: '4,4',
                fill: false,
                interactive: false,
            }).addTo(mapRef);
            lastRingWpLat = wpLat; lastRingWpLon = wpLon; lastRingRadius = arrivalRadiusMeters;
        } else if (wpLat !== lastRingWpLat || wpLon !== lastRingWpLon
                || arrivalRadiusMeters !== lastRingRadius) {
            courseLineArrivalRing.setLatLng([wpLat, wpLon]);
            courseLineArrivalRing.setRadius(arrivalRadiusMeters);
            lastRingWpLat = wpLat; lastRingWpLon = wpLon; lastRingRadius = arrivalRadiusMeters;
        }
    } else if (courseLineArrivalRing) {
        mapRef.removeLayer(courseLineArrivalRing);
        courseLineArrivalRing = null;
        lastRingWpLat = null; lastRingWpLon = null; lastRingRadius = null;
    }

    if (dim !== drawnStopping) {
        drawnStopping = dim;
        courseLineBearing.setStyle({ opacity: partOpacity(BEARING_OPACITY, dim) });
        if (courseLineMarker) courseLineMarker.setOpacity(partOpacity(MARKER_OPACITY, dim));
        if (courseLineArrivalRing) courseLineArrivalRing.setStyle({ opacity: partOpacity(RING_OPACITY, dim) });
    }
}

/**
 * Tell the course-line layer to stop drawing its own
 * destination marker. Called by activeRouteLayer when it owns a
 * route polyline (its nextWpMarker covers the same coord with a
 * higher zIndex + a "WP N" tooltip). Cleared when the route ends
 * so Navigate Here continues to get its marker.
 */
export function setCourseMarkerSuppressed(suppress) {
    courseMarkerSuppressed = !!suppress;
    if (courseMarkerSuppressed && courseLineMarker && mapRef) {
        mapRef.removeLayer(courseLineMarker);
        courseLineMarker = null;
        lastMarkerWpLat = null; lastMarkerWpLon = null;
    }
}

export function clearCourseLine() {
    drawnStopping = false;
    if (courseLineBearing && mapRef) { mapRef.removeLayer(courseLineBearing); courseLineBearing = null; }
    if (courseLineMarker && mapRef) { mapRef.removeLayer(courseLineMarker); courseLineMarker = null; }
    if (courseLineArrivalRing && mapRef) { mapRef.removeLayer(courseLineArrivalRing); courseLineArrivalRing = null; }
    lastBearingSelfLat = null; lastBearingSelfLon = null;
    lastBearingWpLat = null; lastBearingWpLon = null;
    lastMarkerWpLat = null; lastMarkerWpLon = null;
    lastRingWpLat = null; lastRingWpLon = null; lastRingRadius = null;
}

// Recolour the drawn parts in place after a palette change (colors is
// the mux's live palette object), keeping each part's opacity.
export function refreshColors() {
    if (courseLineBearing) courseLineBearing.setStyle({ color: colors.bearing });
    if (courseLineArrivalRing) courseLineArrivalRing.setStyle({ color: colors.bearing });
}

export function dispose() {
    drawnStopping = false;
    courseLineBearing = null;
    courseLineMarker = null;
    courseLineArrivalRing = null;
    lastBearingSelfLat = null; lastBearingSelfLon = null;
    lastBearingWpLat = null; lastBearingWpLon = null;
    lastMarkerWpLat = null; lastMarkerWpLon = null;
    lastRingWpLat = null; lastRingWpLon = null; lastRingRadius = null;
    mapRef = null;
    colors = null;
}
