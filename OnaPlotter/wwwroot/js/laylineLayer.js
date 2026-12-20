// Sailboat tactical laylines: port + starboard tracks projecting from
// the boat (and optionally back from a target waypoint) at the boat's
// upwind tacking angle. Lets the helm see at a glance where each tack
// would carry her, and where the layline crosses an upwind waypoint.
// Colour follows the anchor-ok / mob palette so green = "safe tack"
// (starboard) and red = "other tack" (port) reads consistently with
// the rest of the chart.

import { destPoint } from './geoMath.js';

let mapRef = null;
let colors = null;

let laylineStarboard = null;    // Green polyline from boat
let laylinePort = null;         // Red polyline from boat
let laylineWpStarboard = null;  // Green polyline from waypoint (dimmer)
let laylineWpPort = null;       // Red polyline from waypoint (dimmer)
// Inputs each pair was last drawn from. The boat pair follows every
// fix; the waypoint pair only depends on the waypoint and the wind, so
// it mostly stays put. Unchanged inputs skip the projection math and
// the setLatLngs reproject + repath.
let lastBoatKey = null;
let lastWpKey = null;

export function init(map, deps) {
    mapRef = map;
    colors = deps.colors;
}

// Draw port/starboard laylines from boat position (and optionally from waypoint).
// twdRad = true wind direction (radians, FROM north).
// twaRad = true wind angle (radians, absolute).
export function setLaylines(selfLat, selfLon, twdRad, twaRad, wpLat, wpLon) {
    if (!mapRef) return;

    const lineLen = 5 * 1852; // 5 nm in meters
    const absTwa = Math.abs(twaRad);

    // SignalK convention: TWD is the direction the wind is COMING FROM
    // (radians clockwise from true north). Close-hauled tack bearings
    // are then TWD ± TWA: starboard tack puts wind on the right of the
    // bow (boat's heading is TWA degrees LEFT of the wind origin),
    // port tack puts wind on the left (heading is TWA degrees RIGHT of
    // the wind origin). Worked example: wind from N (TWD=0), TWA=45° ->
    // starboard tack heads 315° (NW), port tack heads 045° (NE).
    const stbdBrg = twdRad - absTwa;
    const portBrg = twdRad + absTwa;

    const boatKey = `${selfLat},${selfLon},${stbdBrg},${portBrg}`;
    if (boatKey !== lastBoatKey || !laylineStarboard) {
        lastBoatKey = boatKey;
        drawBoatLaylines(selfLat, selfLon, stbdBrg, portBrg, lineLen);
    }

    // Waypoint laylines (from waypoint back toward the wind).
    if (wpLat != null && wpLon != null) {
        const wpKey = `${wpLat},${wpLon},${stbdBrg},${portBrg}`;
        if (wpKey !== lastWpKey || !laylineWpStarboard) {
            lastWpKey = wpKey;
            drawWaypointLaylines(wpLat, wpLon, stbdBrg, portBrg, lineLen);
        }
    } else {
        lastWpKey = null;
        if (laylineWpStarboard && mapRef) { mapRef.removeLayer(laylineWpStarboard); laylineWpStarboard = null; }
        if (laylineWpPort && mapRef) { mapRef.removeLayer(laylineWpPort); laylineWpPort = null; }
    }
}

function drawBoatLaylines(selfLat, selfLon, stbdBrg, portBrg, lineLen) {
    const stbdEnd = destPoint(selfLat, selfLon, stbdBrg, lineLen);
    const portEnd = destPoint(selfLat, selfLon, portBrg, lineLen);

    if (laylineStarboard) laylineStarboard.setLatLngs([[selfLat, selfLon], stbdEnd]);
    else {
        laylineStarboard = L.polyline([[selfLat, selfLon], stbdEnd], {
            color: colors.anchorOk, weight: 2, opacity: 0.7, dashArray: '10,6'
        }).addTo(mapRef);
    }

    if (laylinePort) laylinePort.setLatLngs([[selfLat, selfLon], portEnd]);
    else {
        laylinePort = L.polyline([[selfLat, selfLon], portEnd], {
            color: colors.mob, weight: 2, opacity: 0.7, dashArray: '10,6'
        }).addTo(mapRef);
    }
}

function drawWaypointLaylines(wpLat, wpLon, stbdBrg, portBrg, lineLen) {
    const wpStbdEnd = destPoint(wpLat, wpLon, stbdBrg + Math.PI, lineLen);
    const wpPortEnd = destPoint(wpLat, wpLon, portBrg + Math.PI, lineLen);

    if (laylineWpStarboard) laylineWpStarboard.setLatLngs([[wpLat, wpLon], wpStbdEnd]);
    else {
        laylineWpStarboard = L.polyline([[wpLat, wpLon], wpStbdEnd], {
            color: colors.anchorOk, weight: 1.5, opacity: 0.35, dashArray: '6,6'
        }).addTo(mapRef);
    }
    if (laylineWpPort) laylineWpPort.setLatLngs([[wpLat, wpLon], wpPortEnd]);
    else {
        laylineWpPort = L.polyline([[wpLat, wpLon], wpPortEnd], {
            color: colors.mob, weight: 1.5, opacity: 0.35, dashArray: '6,6'
        }).addTo(mapRef);
    }
}

// Recolour the drawn laylines in place after a palette change (colors is
// the mux's live palette object).
export function refreshColors() {
    if (!colors) return;
    for (const line of [laylineStarboard, laylineWpStarboard]) {
        if (line) line.setStyle({ color: colors.anchorOk });
    }
    for (const line of [laylinePort, laylineWpPort]) {
        if (line) line.setStyle({ color: colors.mob });
    }
}

export function clearLaylines() {
    lastBoatKey = null;
    lastWpKey = null;
    if (laylineStarboard && mapRef) { mapRef.removeLayer(laylineStarboard); laylineStarboard = null; }
    if (laylinePort && mapRef) { mapRef.removeLayer(laylinePort); laylinePort = null; }
    if (laylineWpStarboard && mapRef) { mapRef.removeLayer(laylineWpStarboard); laylineWpStarboard = null; }
    if (laylineWpPort && mapRef) { mapRef.removeLayer(laylineWpPort); laylineWpPort = null; }
}

export function dispose() {
    lastBoatKey = null;
    lastWpKey = null;
    laylineStarboard = null;
    laylinePort = null;
    laylineWpStarboard = null;
    laylineWpPort = null;
    mapRef = null;
    colors = null;
}
