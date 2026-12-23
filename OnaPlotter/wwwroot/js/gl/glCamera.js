// Engine A camera math on the renderer side: the per-batch world-to-clip
// matrix from the 7-double camera export C# sends (MapCamera.WriteExport,
// layout CameraExport), and the test handle's camera read.
//
// The matrix is computed in float64 and narrowed only when it is stored
// into the caller's Float32Array: the batch origin minus the camera
// centre must be taken in float64, or absolute world coordinates lose
// several pixels at zoom 18. MapCamera.WriteWorldToClip is the oracle;
// glCamera.test.mjs checks this formula against its values
// (|js - cs| <= 1e-12 * max(1, |cs|), before narrowing).

export const CAM_CENTER_X = 0;
export const CAM_CENTER_Y = 1;
export const CAM_SCALE = 2;
export const CAM_SIN = 3;
export const CAM_COS = 4;
export const CAM_WIDTH = 5;
export const CAM_HEIGHT = 6;
export const CAM_LENGTH = 7;

/**
 * Writes the column-major 4x4 world-to-clip matrix for vertices stored
 * relative to (ox, oy) into `out` (16 elements, Float64Array or
 * Float32Array). Allocation free.
 * Example: camera centred on (0.5, 0.5) at scale 256 (zoom 0), north-up,
 * 256 x 256 px; origin (0.5, 0.5) -> [2, 0, 0, 0, 0, -2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1].
 */
export function worldToClip(cam, ox, oy, out) {
    const dx = ox - cam[CAM_CENTER_X];
    const dy = oy - cam[CAM_CENTER_Y];
    const kx = 2 / cam[CAM_WIDTH];
    const ky = 2 / cam[CAM_HEIGHT];
    const s = cam[CAM_SCALE];
    const a = kx * s * cam[CAM_COS];
    const c = kx * s * cam[CAM_SIN];
    const b = ky * s * cam[CAM_SIN];
    const d = -ky * s * cam[CAM_COS];
    out[0] = a; out[1] = b; out[2] = 0; out[3] = 0;
    out[4] = c; out[5] = d; out[6] = 0; out[7] = 0;
    out[8] = 0; out[9] = 0; out[10] = 1; out[11] = 0;
    out[12] = a * dx + c * dy; out[13] = b * dx + d * dy; out[14] = 0; out[15] = 1;
}

/** Wraps a longitude to [-180, 180) (in range: returned as is). */
function wrapLon(lon) {
    if (lon >= -180 && lon < 180) return lon;
    const w = ((lon + 180) % 360 + 360) % 360 - 180;
    return w === 0 ? 0 : w;
}

/**
 * The test handle's camera read (mapTestHandle.js layout): latitude,
 * wrapped longitude, the 256-px zoom log2(scale / 256) and the bearing up
 * the screen in [0, 360), from a camera export. Allocation free.
 * Example: centre (0.5, 0.5), scale 2^21 (zoom 13), sin 1, cos 0 -> [0, 0, 13, 90].
 */
export function cameraToHandle(cam, out) {
    const y = cam[CAM_CENTER_Y];
    out[0] = Math.atan(Math.sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI;
    out[1] = wrapLon(cam[CAM_CENTER_X] * 360 - 180);
    out[2] = Math.log2(cam[CAM_SCALE] / 256);
    let bearing = Math.atan2(cam[CAM_SIN], cam[CAM_COS]) * 180 / Math.PI;
    if (bearing < 0) bearing += 360;
    out[3] = bearing >= 360 ? 0 : bearing;
}

// Projection.MaxLatitude: the Mercator world's edge.
const MAX_LAT = Math.atan(Math.sinh(Math.PI)) * 180 / Math.PI;

/**
 * Where a camera export draws (lat, lon), in CSS px from the viewport's
 * top-left, written into out[0..2): Projection.ToWorld, then
 * MapCamera.WorldToScreen, on the world copy nearest the camera centre
 * (Projection.UnwrapNear). Allocation free.
 * Example: camera centred on (0.5, 0.5) at scale 256, north-up,
 * 256 x 256 px; (0, 90) -> [192, 128], a quarter world east of centre.
 */
export function cameraScreenPoint(cam, lat, lon, out) {
    const phi = Math.max(-MAX_LAT, Math.min(MAX_LAT, lat)) * Math.PI / 180;
    let x = (lon + 180) / 360;
    const d = x - cam[CAM_CENTER_X];
    x -= Math.sign(d) * Math.round(Math.abs(d));
    const y = 0.5 - Math.asinh(Math.tan(phi)) / (2 * Math.PI);
    const vx = (x - cam[CAM_CENTER_X]) * cam[CAM_SCALE];
    const vy = (y - cam[CAM_CENTER_Y]) * cam[CAM_SCALE];
    const sin = cam[CAM_SIN];
    const cos = cam[CAM_COS];
    out[0] = cam[CAM_WIDTH] / 2 + vx * cos + vy * sin;
    out[1] = cam[CAM_HEIGHT] / 2 - vx * sin + vy * cos;
}

/**
 * Copies the camera into `out` with its centre moved by under half a
 * device pixel so the world's pixel grid lands on device pixels, as
 * Leaflet rounds its map pane's offset: at a whole zoom every tile corner
 * then sits on a device pixel and a tile's texels map 1:1, crisp instead
 * of resampled half a texel off. Only for a camera with no rotation (a
 * turned grid has no pixel alignment to keep); otherwise a plain copy.
 * Example: W 1001 px, ratio 1, centre 0.5 at scale 256: screen x of world
 * 0.5 is 500.5, so the centre moves by half a pixel to land it on 501.
 */
export function snapToDevicePixels(cam, dpr, out) {
    out.set(cam);
    if (cam[CAM_SIN] !== 0) return;
    const k = cam[CAM_SCALE] * dpr;
    const hx = dpr * cam[CAM_WIDTH] / 2;
    const hy = dpr * cam[CAM_HEIGHT] / 2;
    out[CAM_CENTER_X] = (hx - Math.round(hx - cam[CAM_CENTER_X] * k)) / k;
    out[CAM_CENTER_Y] = (hy - Math.round(hy - cam[CAM_CENTER_Y] * k)) / k;
}
