// window.__onaMap: the handle the Playwright specs read and move a map
// through, so they never touch the engine's internals. The renderer
// installs one for its live map and removes it with the map.
//
// Contract:
//   cameraInto(out: Float64Array) -> void
//     Writes the camera of the latest drawn frame into out[0..4):
//       out[0]  latitude of the viewport centre, WGS84 degrees;
//       out[1]  longitude of the viewport centre, WGS84 degrees, wrapped
//               to [-180, 180) (the camera itself pans on across the
//               antimeridian);
//       out[2]  the 256-px Web-Mercator zoom, log2(worldWidthCssPx / 256),
//               whatever tile size a chart is drawn with (MapCamera.Zoom);
//       out[3]  the true bearing that points up the screen, degrees
//               clockwise from north in [0, 360): 0 = north-up, 90 = east
//               up (the chart is turned 90 deg counter-clockwise).
//     It allocates nothing: a test may call it on every frame. "Latest
//     drawn frame" is not a target the engine is still animating towards,
//     so a change read here is a change on screen.
//
//   setCamera(lat, lon, zoom, bearingDeg) -> void
//     Moves to this view, in the units cameraInto reports, as one step of
//     a gesture: no animation, no zoom snapping and no end-of-move work.
//     The next frame draws it.
//
//   endCamera() -> void
//     Ends a run of setCamera calls the way a lifted finger ends a
//     gesture: the camera stays where the last call left it and the
//     end-of-move work runs once. Without a run in progress it does
//     nothing.
//
//   panBy(dx, dy) -> void
//     Moves the view dx CSS px right and dy CSS px down in screen axes,
//     whatever the bearing: the point drawn at (centre + (dx, dy)) comes
//     to the centre. A settled move with no animation: the end-of-move
//     work runs, as after a program's pan (not a gesture's: a spec that
//     needs the view to stay put turns follow off first).
//
//   setView(lat, lon, zoom) -> void
//     Centres the view on (lat, lon) at the 256-px zoom, keeping the
//     bearing; settled, no animation, like panBy.
//
//   screenPointOf(lat, lon) -> { x, y }
//     Where the latest drawn frame puts (lat, lon), in client CSS px (the
//     space of getBoundingClientRect and page.mouse.click), on the world
//     copy nearest the view centre: for a spec to tap a feature whose
//     position it knows.
//
//   loseContext() -> boolean, restoreContext() -> boolean
//     Drop and restore the GPU context through WEBGL_lose_context; false
//     when there is no extension or nothing to do.
//
// A move through panBy / setView starts from where the engine's camera
// is, also before a frame drew the last one, so two moves add up. A spec
// reads a move back through cameraInto once the engine drew it
// (expect.poll): cameraInto is the drawn frame, which lags the move.
//
// A test's synthetic fingers are PointerEvents whose pointer ids the
// browser never saw, so setPointerCapture throws for them
// (NotFoundError): the engine tolerates that rather than drop the gesture.

/** Make `handle` the page's window.__onaMap. */
export function installTestHandle(handle) {
    globalThis.__onaMap = handle;
}

/** Remove `handle` if it is still the installed one, so a map torn down
 *  after the next map installed its handle cannot remove the new one. */
export function removeTestHandle(handle) {
    if (globalThis.__onaMap === handle) delete globalThis.__onaMap;
}
