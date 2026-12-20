// Course line overlay drawn on every position update when the helm is
// navigating an active course. Two layers + a destination affordance:
//   * bearing line (boat -> next WP, dashed)
//   * leg line (last reached WP -> next WP, kept null: a "where I
//     started" stroke is visual noise for the helm, so it's torn down
//     on every redraw rather than populated)
//   * pulse marker + helm-configured arrival-radius ring at the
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
// Pulsing marker at the destination waypoint. Drawn here (not just
// in activeRouteLayer.js) so the "Navigate Here" flow - which
// drops a course destination but never creates a route - still
// gets the active-WP visual cue. When a route IS active the
// activeRouteLayer pulses its OWN marker at the same coord with a
// higher zIndex + the "WP N" tooltip; the two stack visibly (helm-
// flagged: "one waypoint two symbols"). The active-route layer
// flips coursePulseSuppressed via setCoursePulseSuppressed below
// while it owns a polyline so this layer keeps the marker hidden
// for the route case and only renders for Navigate Here.
let courseLinePulse = null;
let coursePulseSuppressed = false;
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
// pulse tracks the WP only, the arrival ring tracks WP + radius.
let lastBearingSelfLat = null, lastBearingSelfLon = null;
let lastBearingWpLat = null, lastBearingWpLon = null;
let lastPulseWpLat = null, lastPulseWpLon = null;
let lastRingWpLat = null, lastRingWpLon = null, lastRingRadius = null;

// Each part's own opacity, and every part's while a Stop Navigation
// waits for the server to clear the course.
const BEARING_OPACITY = 0.7;
const PULSE_OPACITY = 1;
const RING_OPACITY = 0.55;
const STOPPING_OPACITY = 0.3;
// The stop dim belongs to the drawn course line: held until C# lifts
// it or clears the line, so a part drawn meanwhile (the ring for a new
// radius, the pulse once the active route lets it go) comes up dimmed.
let stopping = false;
const partOpacity = (own) => (stopping ? STOPPING_OPACITY : own);

const courseLinePulseIcon = L.divIcon({
    className: 'active-wp-icon',
    html: '<div class="active-wp-pulse"></div>',
    iconSize: [16, 16],
    iconAnchor: [8, 8],
});

export function init(map, deps) {
    mapRef = map;
    colors = deps.colors;
}

// Draw/update course line: bearing line + arrival-radius ring around
// the destination + destination pulse.
export function setCourseLine(selfLat, selfLon, wpLat, wpLon, arrivalRadiusMeters) {
    if (!mapRef) return;

    // Bearing line: boat to next WP. Skip the setLatLngs rebuild when
    // neither endpoint moved since the last call.
    if (!courseLineBearing) {
        courseLineBearing = L.polyline([[selfLat, selfLon], [wpLat, wpLon]], {
            color: colors.bearing, weight: 2, opacity: partOpacity(BEARING_OPACITY), dashArray: '6,4'
        }).addTo(mapRef);
        lastBearingSelfLat = selfLat; lastBearingSelfLon = selfLon;
        lastBearingWpLat = wpLat; lastBearingWpLon = wpLon;
    } else if (selfLat !== lastBearingSelfLat || selfLon !== lastBearingSelfLon
            || wpLat !== lastBearingWpLat || wpLon !== lastBearingWpLon) {
        courseLineBearing.setLatLngs([[selfLat, selfLon], [wpLat, wpLon]]);
        lastBearingSelfLat = selfLat; lastBearingSelfLon = selfLon;
        lastBearingWpLat = wpLat; lastBearingWpLon = wpLon;
    }

    // Pulse marker at the destination. Skipped when the active-
    // route layer is rendering its own pulsing nextWpMarker at the
    // same coord (route case); otherwise rendered for the Navigate
    // Here case where there's a destination but no route. WP position
    // is stable until a leg advance, so the setLatLng only needs to
    // fire on actual change.
    if (coursePulseSuppressed) {
        if (courseLinePulse && mapRef) {
            mapRef.removeLayer(courseLinePulse);
            courseLinePulse = null;
            lastPulseWpLat = null; lastPulseWpLon = null;
        }
    } else if (!courseLinePulse) {
        courseLinePulse = L.marker([wpLat, wpLon], {
            icon: courseLinePulseIcon,
            zIndexOffset: 800,
            interactive: false,
            opacity: partOpacity(PULSE_OPACITY),
        }).addTo(mapRef);
        lastPulseWpLat = wpLat; lastPulseWpLon = wpLon;
    } else if (wpLat !== lastPulseWpLat || wpLon !== lastPulseWpLon) {
        courseLinePulse.setLatLng([wpLat, wpLon]);
        lastPulseWpLat = wpLat; lastPulseWpLon = wpLon;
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
                opacity: partOpacity(RING_OPACITY),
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
}

/**
 * Tell the course-line layer to stop drawing its own pulsing
 * destination marker. Called by activeRouteLayer when it owns a
 * route polyline (its nextWpMarker covers the same coord with a
 * higher zIndex + a "WP N" tooltip). Cleared when the route ends
 * so Navigate Here continues to get its pulse.
 */
export function setCoursePulseSuppressed(suppress) {
    coursePulseSuppressed = !!suppress;
    if (coursePulseSuppressed && courseLinePulse && mapRef) {
        mapRef.removeLayer(courseLinePulse);
        courseLinePulse = null;
        lastPulseWpLat = null; lastPulseWpLon = null;
    }
}

export function clearCourseLine() {
    stopping = false;
    if (courseLineBearing && mapRef) { mapRef.removeLayer(courseLineBearing); courseLineBearing = null; }
    if (courseLinePulse && mapRef) { mapRef.removeLayer(courseLinePulse); courseLinePulse = null; }
    if (courseLineArrivalRing && mapRef) { mapRef.removeLayer(courseLineArrivalRing); courseLineArrivalRing = null; }
    lastBearingSelfLat = null; lastBearingSelfLon = null;
    lastBearingWpLat = null; lastBearingWpLon = null;
    lastPulseWpLat = null; lastPulseWpLon = null;
    lastRingWpLat = null; lastRingWpLon = null; lastRingRadius = null;
}

// Recolour the drawn parts in place after a palette change (colors is
// the mux's live palette object), keeping each part's opacity.
export function refreshColors() {
    if (courseLineBearing) courseLineBearing.setStyle({ color: colors.bearing });
    if (courseLineArrivalRing) courseLineArrivalRing.setStyle({ color: colors.bearing });
}

// Dim/restore opacity. Called by setActiveRouteStopping in the mux
// so the helm sees their "Stop Navigation" tap landed without us
// optimistically tearing the lines down (the SK delta drives the
// real teardown). With no course line drawn there is nothing to dim.
export function setStoppingDim(dim) {
    stopping = !!dim && courseLineBearing !== null;
    if (courseLineBearing) {
        try { courseLineBearing.setStyle({ opacity: partOpacity(BEARING_OPACITY) }); } catch (_) { }
    }
    if (courseLinePulse) {
        try { courseLinePulse.setOpacity(partOpacity(PULSE_OPACITY)); } catch (_) { }
    }
    if (courseLineArrivalRing) {
        try { courseLineArrivalRing.setStyle({ opacity: partOpacity(RING_OPACITY) }); } catch (_) { }
    }
}

export function dispose() {
    stopping = false;
    courseLineBearing = null;
    courseLinePulse = null;
    courseLineArrivalRing = null;
    lastBearingSelfLat = null; lastBearingSelfLon = null;
    lastBearingWpLat = null; lastBearingWpLon = null;
    lastPulseWpLat = null; lastPulseWpLon = null;
    lastRingWpLat = null; lastRingWpLon = null; lastRingRadius = null;
    mapRef = null;
    colors = null;
}
