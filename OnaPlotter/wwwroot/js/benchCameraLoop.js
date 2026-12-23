// Bench camera loop (plan WP-F6b): replays BenchScript's scripted
// pan / zoom / rotate loop from the packed camera table
// (BenchScript.PackCameraTable) on every animation frame, through the
// engine-neutral window.__onaMap.setCamera (mapTestHandle.js). C# hands
// the table over once; no C# call is made per frame, so the loop costs
// the same on every engine and the engine's own camera write is what the
// frame sampler measures.
//
// Table layout: CAMERA_TABLE_STRIDE doubles per entry,
// [lat, lon, zoom, bearingDeg, ...], entry i being the camera at
// i * stepMs into the loop; the table covers one whole pattern and
// repeats. On the frame with rAF timestamp ts the loop applies entry
// floor(((ts - t0) mod period) / stepMs), t0 being the first frame's
// timestamp, so a dropped frame skips ahead rather than slowing the
// script down: every engine sees the same camera at the same time.
//
// The per-frame callback allocates nothing: one bound callback, the
// table and a counter.
//
// The loop is one gesture: every frame is a setCamera step and stop()
// ends it with endCamera, so the engine settles (and runs its end-of-move
// work) once, as when a finger lifts.

export const CAMERA_TABLE_STRIDE = 4;

// Entry of `table` for the frame `elapsedMs` after the loop's first
// frame. Example: stepMs 4 over a 3-entry table (period 12 ms):
// 0 -> 0, 5 -> 1, 11.9 -> 2, 12 -> 0, 25 -> 0.
export function cameraEntryAt(elapsedMs, stepMs, entries) {
    const periodMs = stepMs * entries;
    const inPeriod = elapsedMs % periodMs;
    // Floating-point modulo can land a hair under the period; the last
    // entry is the right one there.
    return Math.min(entries - 1, Math.floor((inPeriod < 0 ? 0 : inPeriod) / stepMs));
}

// The table as doubles from the bytes C# sends (a Uint8Array whose
// offset need not be 8-byte aligned, so it is copied once).
// Example: the 32 bytes of [43.2, -7.6, 13, 0] -> Float64Array [43.2, -7.6, 13, 0].
export function tableFromBytes(bytes) {
    if (!(bytes instanceof Uint8Array)) throw new Error('bench: camera table must be bytes');
    const stride = CAMERA_TABLE_STRIDE * Float64Array.BYTES_PER_ELEMENT;
    if (bytes.length === 0 || bytes.length % stride !== 0) {
        throw new Error(`bench: camera table of ${bytes.length} bytes is not a whole number of cameras`);
    }
    return new Float64Array(bytes.slice().buffer);
}

// Bearing the loop checks the engine turned to (out[3] of cameraInto):
// read once, on the first frame whose table bearing reaches it, so a
// north-up engine is told apart from a turning one at the cost of one
// camera read per run.
export const TURN_CHECK_DEG = 90;

// deps: { raf(cb) -> handle, cancelRaf(handle), setCamera(lat, lon, zoom, bearingDeg),
//         endCamera(), readBearing() -> degrees }
// stop() returns { frames, turned, error }: frames driven; turned true /
// false once the rotation phase was reached (null before); error the
// message of a setCamera that threw, which ends the loop on that frame
// (null when none did), so a run never measures a chart that silently
// stopped moving.
export function createCameraLoop({ raf, cancelRaf, setCamera, endCamera, readBearing }) {
    let handle = null;
    let table = null;
    let stepMs = 0;
    let entries = 0;
    let t0 = NaN;
    let frames = 0;
    let turned = null;
    let error = null;

    function onFrame(ts) {
        if (Number.isNaN(t0)) t0 = ts;
        const i = cameraEntryAt(ts - t0, stepMs, entries) * CAMERA_TABLE_STRIDE;
        try {
            if (turned === null && table[i + 3] >= TURN_CHECK_DEG) turned = readBearing() !== 0;
            setCamera(table[i], table[i + 1], table[i + 2], table[i + 3]);
        } catch (err) {
            error = String(err?.message ?? err);
            handle = null;
            return;
        }
        frames++;
        handle = raf(onFrame);
    }

    return {
        // Starts replaying `cameras` (a Float64Array in the table layout)
        // at `step` ms per entry from the next animation frame.
        start(cameras, step) {
            if (!(step > 0)) throw new Error(`bench: camera table step must be > 0 ms: ${step}`);
            if (!(cameras instanceof Float64Array) || cameras.length === 0
                || cameras.length % CAMERA_TABLE_STRIDE !== 0) {
                throw new Error('bench: camera table must hold whole cameras');
            }
            if (handle !== null) cancelRaf(handle);
            table = cameras;
            stepMs = step;
            entries = cameras.length / CAMERA_TABLE_STRIDE;
            t0 = NaN;
            frames = 0;
            turned = null;
            error = null;
            handle = raf(onFrame);
        },
        // Stops the loop and ends the gesture (endCamera), so the map
        // settles where the last frame left it.
        stop() {
            if (handle !== null) cancelRaf(handle);
            const wasRun = table !== null;
            handle = null;
            table = null;
            const out = { frames, turned, error };
            frames = 0;
            turned = null;
            error = null;
            if (wasRun) endCamera();
            return out;
        },
        get running() { return handle !== null; },
    };
}

let loop = null;
const bearing = new Float64Array(4);

function handleOrThrow() {
    const map = globalThis.__onaMap;
    if (typeof map?.setCamera !== 'function' || typeof map?.endCamera !== 'function') {
        throw new Error('bench: window.__onaMap.setCamera / endCamera are not installed');
    }
    return map;
}

// Interop: replay the table C# packed (bytes of a Float64Array) at
// `stepMs` per entry until stopCameraLoop. Throws when the live map has
// no setCamera, so a run on an engine without one fails at once instead
// of measuring a still chart.
export function startCameraLoop(tableBytes, stepMs) {
    handleOrThrow();
    loop ??= createCameraLoop({
        raf: (cb) => requestAnimationFrame(cb),
        cancelRaf: (h) => cancelAnimationFrame(h),
        setCamera: (lat, lon, zoom, deg) => globalThis.__onaMap.setCamera(lat, lon, zoom, deg),
        endCamera: () => globalThis.__onaMap?.endCamera?.(),
        readBearing: () => {
            globalThis.__onaMap.cameraInto(bearing);
            return bearing[3];
        },
    });
    loop.start(tableFromBytes(tableBytes), stepMs);
}

// { frames, turned, error } of the run (see createCameraLoop); a stop
// without a run reports nothing driven.
export function stopCameraLoop() {
    return loop ? loop.stop() : { frames: 0, turned: null, error: null };
}

// One camera jump outside the loop (the scene's starting view, the zoom
// jump): a one-step gesture, settled at once.
export function setBenchCamera(lat, lon, zoom, bearingDeg) {
    const map = handleOrThrow();
    map.setCamera(lat, lon, zoom, bearingDeg);
    map.endCamera();
}
