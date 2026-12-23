// window.__onaMap: the engine-neutral handle tests and the bench read a
// map through (plan WP-F2, Appendix D; documented on IMapTestApi). Every
// engine installs one for its live map and removes it with the map, so
// bench.js and the Playwright specs never touch an engine's internals.
//
// Contract, per engine:
//   cameraInto(out: Float64Array) -> void
//     Writes the camera of the engine's latest drawn frame into
//     out[0..CAMERA_LENGTH), returns nothing and allocates nothing of its
//     own (the bench calls it on every frame while it probes input):
//       out[CAMERA_LAT]     latitude of the viewport centre, WGS84 degrees;
//       out[CAMERA_LON]     longitude of the viewport centre, WGS84 degrees,
//                           wrapped to [-180, 180) (an engine that pans
//                           across the antimeridian keeps an unwrapped
//                           centre; the handle folds it);
//       out[CAMERA_ZOOM]    the 256-px Web-Mercator zoom,
//                           log2(worldWidthCssPx / 256), whatever tile size
//                           the engine draws with. Per engine:
//                             Leaflet   map.getZoom()        (EPSG:3857 world
//                                       is 256 * 2^zoom px)
//                             Engine A  MapCamera.Zoom = log2(scale / 256),
//                                       scale = CameraExport[Scale], CSS px
//                                       per world unit (the whole world)
//                             MapLibre  map.getZoom() + 1    (its world is
//                                       512 * 2^zoom px, so its own zoom
//                                       reads one lower)
//       out[CAMERA_BEARING] the true bearing that points up the screen,
//                           degrees clockwise from north in [0, 360);
//                           0 = north-up, 90 = east up (the chart is turned
//                           90 deg counter-clockwise).
//     "Latest drawn frame" is the camera the most recent rendered frame
//     used, not a target the engine is still animating towards, so a
//     change read here is a change on screen.
//
//   setCamera(lat, lon, zoom, bearingDeg) -> void
//     The inverse of cameraInto, for the bench camera loop
//     (benchCameraLoop.js), which calls it once per animation frame:
//     move to this view, in the units cameraInto reports (WGS84 degrees,
//     the 256-px Web-Mercator zoom, the bearing that points up), as ONE
//     STEP OF A GESTURE: no animation, no zoom snapping (the loop's zoom
//     is fractional all the way), and none of the end-of-move work a
//     settled camera triggers (bounds reports to C#, tile pruning, label
//     placement on settle, moveend-style callbacks). Those run once, on
//     endCamera, as they do once when a finger lifts. A run of calls is
//     what a helm's pinch-and-drag costs, so every engine is measured
//     doing the same work. The engine draws the view on its next frame.
//     It returns nothing and allocates nothing of its own beyond what the
//     engine's own camera write costs.
//     An engine that cannot rotate this map (the History page on
//     Leaflet, which is north-up only) ignores bearingDeg; its cameraInto
//     then keeps reporting 0, and the loop records the run as not turned
//     (BenchResult.cameraTurned).
//
//   endCamera() -> void
//     Ends a run of setCamera calls the way a gesture ends: the camera
//     settles where the last call left it and the end-of-move work runs
//     once. A call without a run in progress does nothing.
//
// The bench's synthetic fingers (benchTouch.js) are PointerEvents whose
// pointer ids the browser never saw, so setPointerCapture throws for
// them (NotFoundError): an engine that captures pointers must tolerate
// that failure rather than drop the gesture.
//
//   panBy(dx, dy) -> void
//     Moves the view dx CSS px right and dy CSS px down in screen axes,
//     whatever the bearing: the point drawn at (centre + (dx, dy)) comes
//     to the centre. A settled move with no animation: the end-of-move
//     work runs, as after a program's pan (not a gesture's: whether it
//     breaks follow is the engine's rule for a programmatic move; a spec
//     that needs the view to stay put turns follow off first). Leaflet
//     pans by whole container pixels.
//
//   setView(lat, lon, zoom) -> void
//     Centres the view on (lat, lon) at the 256-px zoom, keeping the
//     bearing; settled, no animation, like panBy.
//
//   screenPointOf(lat, lon) -> { x, y }
//     Where the engine's latest drawn frame puts (lat, lon), in client
//     CSS px (the space of getBoundingClientRect and page.mouse.click),
//     on the world copy nearest the view centre. For a spec to tap a
//     feature it knows the position of, also on an engine that draws it
//     on a canvas. Allocates its answer (tests only).
//
//   loseContext() -> boolean, restoreContext() -> boolean
//     Engines with a GPU context only (Engine A): drop and restore it
//     through WEBGL_lose_context; false when there is no extension or
//     nothing to do. Absent on Leaflet.
//
// A move through panBy / setView starts from where the engine's camera
// is, also before a frame drew the last one, so two moves add up on every
// engine. A spec reads a move back through cameraInto once the engine drew
// it (expect.poll): cameraInto is the drawn frame, which lags the move.

export const CAMERA_LAT = 0;
export const CAMERA_LON = 1;
export const CAMERA_ZOOM = 2;
export const CAMERA_BEARING = 3;
export const CAMERA_LENGTH = 4;

/** Make `handle` the page's window.__onaMap. */
export function installTestHandle(handle) {
    globalThis.__onaMap = handle;
}

/** Remove `handle` if it is still the installed one, so a map torn down
 *  after the next map installed its handle cannot remove the new one. */
export function removeTestHandle(handle) {
    if (globalThis.__onaMap === handle) delete globalThis.__onaMap;
}

/**
 * Longitude folded into [-180, 180).
 * Example: 190 -> -170; 180 -> -180; -180 -> -180; 540 -> -180; -190 -> 170.
 */
export function wrapLongitude(lon) {
    // In range is returned as is: the fold's arithmetic would cost the
    // last digits of an ordinary longitude (-7.6 -> -7.599999999999994).
    if (lon >= -180 && lon < 180) return lon;
    const w = ((lon + 180) % 360 + 360) % 360 - 180;
    // -0 and 0 are the same meridian; keep the result a plain 0.
    return w === 0 ? 0 : w;
}

const DEG = Math.PI / 180;

/**
 * `lon` shifted by whole turns to lie within half a turn of `centreLon`:
 * the world copy a view centred there draws.
 * Example: (-7.6, 352.4) -> 352.4; (170, -170) -> -190; (10, 0) -> 10.
 */
export function nearLongitude(lon, centreLon) {
    return lon + 360 * Math.round((centreLon - lon) / 360);
}

/**
 * A screen offset (dx, dy), CSS px in screen axes, as the offset in the
 * axes of a map turned so `bearingDeg` points up (the chart turned
 * bearingDeg counter-clockwise; MapCamera.ScreenVectorToWorld's
 * rotation), written into out[0..2). screenFromMap is its inverse.
 * Example: bearing 90 (east up), screen up (0, -1) -> map (1, 0), east.
 */
export function mapFromScreen(dx, dy, bearingDeg, out) {
    const sin = Math.sin(bearingDeg * DEG);
    const cos = Math.cos(bearingDeg * DEG);
    out[0] = dx * cos - dy * sin;
    out[1] = dx * sin + dy * cos;
}

/**
 * A map-axes offset (vx, vy) as the screen offset on a map turned so
 * `bearingDeg` points up (MapCamera.WorldToScreen's rotation), written
 * into out[0..2).
 * Example: bearing 90 (east up), map east (1, 0) -> screen (0, -1), up.
 */
export function screenFromMap(vx, vy, bearingDeg, out) {
    const sin = Math.sin(bearingDeg * DEG);
    const cos = Math.cos(bearingDeg * DEG);
    out[0] = vx * cos + vy * sin;
    out[1] = -vx * sin + vy * cos;
}

/**
 * The bearing a Leaflet container is turned by on screen now: its
 * computed --map-rot (mapRotation.js; a registered angle, so mid-transition
 * it is the angle drawn, not the target), else `bearingDeg()` (a container
 * never turned: the History map, a north-up chart).
 * Example: --map-rot transitioning from 0 to 90deg, halfway -> 45.
 */
function shownBearing(map, bearingDeg) {
    const style = globalThis.getComputedStyle?.(map.getContainer());
    const deg = parseFloat(style?.getPropertyValue('--map-rot') ?? '');
    return Number.isFinite(deg) ? deg : bearingDeg();
}

/**
 * Test handle for a Leaflet map. `bearingDeg()` is the map's rotation in
 * the contract's convention (mapRotation.rotationBearing on the chart
 * page; the History map is north-up). `rotate(deg)`, when given, turns
 * the map for setCamera (mapRotation.setRotation on the chart page);
 * without it setCamera ignores the bearing (History is north-up only).
 * Leaflet's default CRS (EPSG:3857) draws a 256 * 2^zoom px world, so its
 * getZoom() is already the 256-px zoom. Its view state is what the latest
 * frame drew while panning, pinching or wheeling (each step writes the
 * transform at once); only a CSS zoom or rotation transition (a zoom
 * button, a large course change) reports its end state while the
 * transition plays, which Leaflet does not expose.
 * getCenter() allocates a LatLng per call; that is Leaflet's cost, not
 * the handle's.
 * Example: a map centred on 43.2 N 7.6 W (getCenter lng 352.4 after a
 * pan round the world) at zoom 13.5, north-up -> [43.2, -7.6, 13.5, 0].
 */
export function leafletTestHandle(map, bearingDeg = () => 0, rotate = null) {
    const camera = leafletCamera(map, rotate);
    const turned = [0, 0];
    return {
        cameraInto(out) {
            const c = map.getCenter();
            out[CAMERA_LAT] = c.lat;
            out[CAMERA_LON] = wrapLongitude(c.lng);
            out[CAMERA_ZOOM] = map.getZoom();
            out[CAMERA_BEARING] = bearingDeg();
        },
        setCamera: camera.setCamera,
        endCamera: camera.endCamera,
        // The chart page turns Leaflet's whole container (mapRotation.js):
        // its pixel axes are the map's, so a screen offset is turned into
        // them, and a container point out of them about the container's
        // centre, which the turn leaves at the centre of its client box.
        // Leaflet pans by whole container pixels.
        panBy(dx, dy) {
            mapFromScreen(dx, dy, shownBearing(map, bearingDeg), turned);
            map.panBy([turned[0], turned[1]], { animate: false });
        },
        setView(lat, lon, zoom) {
            map.setView([lat, lon], zoom, { animate: false });
        },
        screenPointOf(lat, lon) {
            const p = map.latLngToContainerPoint([lat, nearLongitude(lon, map.getCenter().lng)]);
            const size = map.getSize();
            screenFromMap(p.x - size.x / 2, p.y - size.y / 2, shownBearing(map, bearingDeg), turned);
            const box = map.getContainer().getBoundingClientRect();
            return { x: box.left + box.width / 2 + turned[0], y: box.top + box.height / 2 + turned[1] };
        },
    };
}

// The step data Leaflet's own TouchZoom moves the map with: a pinch step,
// fractional zoom. Leaflet copies it into each event and never writes it.
const GESTURE_STEP = Object.freeze({ pinch: true, round: false });

/**
 * setCamera / endCamera for a Leaflet map (see the contract above), on
 * the path Leaflet's own pinch takes:
 * - the first call of a run stops any animation and starts a move
 *   (zoomstart, movestart, once);
 * - each call is a gesture step, map._move with the pinch flag: the map
 *   fires zoom and move, tile layers and vector renderers scale what they
 *   have and load a new tile level only when it changes, and nothing
 *   prunes or reports bounds;
 * - endCamera ends the move (zoomend, moveend), where tiles are pruned
 *   and topped up and the page's moveend handlers run, once.
 * The zoom is clamped to the map's range but never snapped. An unchanged
 * centre and zoom (the rotation phase) skips the move, so Leaflet only
 * turns. The centre is one L.LatLng reused for every call: Leaflet keeps
 * the reference only as its last centre and reads it back cloned; the
 * next call rewrites it and moves the map in the same synchronous step.
 * Leaflet's private _stop / _moveStart / _move / _moveEnd are its pinch
 * handler's API in 1.9.4, the vendored version.
 * Example: setCamera(43.2, -7.59, 14.25, 30) on the chart page -> centre
 * 43.2 N 7.59 W, zoom 14.25, the chart turned so 030 points up.
 */
export function leafletCamera(map, rotate = null) {
    let centre = null;
    let moving = false;
    let lastLat = NaN;
    let lastLon = NaN;
    let lastZoom = NaN;
    return {
        setCamera(lat, lon, zoom, bearingDeg) {
            if (!moving) {
                map._stop();
                map._moveStart(true, false);
                moving = true;
            }
            const z = Math.max(map.getMinZoom(), Math.min(map.getMaxZoom(), zoom));
            if (lat !== lastLat || lon !== lastLon || z !== lastZoom) {
                lastLat = lat;
                lastLon = lon;
                lastZoom = z;
                centre ??= L.latLng(lat, lon);
                centre.lat = lat;
                centre.lng = lon;
                map._move(centre, z, GESTURE_STEP);
            }
            if (rotate !== null) rotate(bearingDeg);
        },
        endCamera() {
            if (!moving) return;
            moving = false;
            map._moveEnd(true);
        },
    };
}
