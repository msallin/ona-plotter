// Bake-off measurement probes. Engine-neutral: it reads
// the camera only through window.__onaMap.cameraInto (mapTestHandle.js)
// and never touches an engine's internals, so every engine is measured
// by the same code.
//
// This module only COLLECTS raw samples. Every statistic (p50 / p5 fps,
// frame work, long frames, latency percentiles) is computed in C#
// (Services/Bench/BenchStats.cs) so the numbers of all engines come out
// of one tested implementation, and the result JSON (BenchResult.cs,
// schema ona-bench/1) is assembled there.
//
// Per-frame paths (the frame sampler's rAF callback, the probe's rAF
// state machine) allocate nothing: one bound callback each, writing into
// buffers allocated when the run starts.
//
// Interop surface:
//   startFrameSampler(durationMs)        -> void
//   stopFrameSampler()                   -> { samples: Uint8Array (byte[] in C#), truncated: boolean, error }
//                                           (BenchFrameSamples): FRAME_STRIDE doubles per frame,
//                                           [rafTimestampMs, frameCostMs | NaN, ...]; truncated when the
//                                           run outlasted its declared duration and frames were dropped;
//                                           error the message of a frame-cost reader that threw, or null
//   startLongAnimationFrames(durationMs) -> void
//   stopLongAnimationFrames()            -> Uint8Array | null (null: browser has no LoAF):
//                                           LOAF_STRIDE doubles per entry, [startTime, duration, blockingDuration, ...]
//   measureInputToPhoton(el, kind, opts) -> Promise<(number|null)[]>  ms per sample, null = timeout
//   inputDispatch()                      -> 'standard' | 'legacy' | 'pointer-only'  how fingers are made
//   startEventTiming() / stopEventTiming() -> void / number[] | null  durations of trusted input, ms
//                                           (null: the browser has no Event Timing)
//   markFirstFullFrame(timeoutMs)        -> Promise<void>  once per page load, after IMapEngineHealth.FirstFrame
//   stopAll()                            -> void      stops whatever a run left going
//   coldStartMs()                        -> number|null  navigation start to the first full frame
//   measureFullFrame(timeoutMs)          -> Promise<number|null>  ms to the next full frame
//   measureCameraJump(lat, lon, zoom, bearingDeg, timeoutMs) -> Promise<number|null>  jump, then the same
//   sampleMemory()                       -> Promise<{ uaSpecificBytes, jsHeapBytes, textureBytes }>
//   startConsoleErrors() / stopConsoleErrors() -> void / number  console errors and uncaught failures
//   environment(elementId)               -> { userAgent, serviceWorkerServed, widthPx, heightPx, dpr, depthBits }
//   downloadText(fileName, text)         -> void      saves text as a file
//   startCameraLoop / stopCameraLoop / setBenchCamera  (benchCameraLoop.js)
//   setTextureBytesProvider(fn | null)   -> void      engine registers a () => bytes reader
//   setFrameCostProvider(fn | null)      -> void      engine registers a () => ms reader
//   setPendingTilesProvider(fn | null)   -> void      engine registers a () => count reader
//   release*Provider(fn)                 -> void      engine withdraws a reader on teardown
//
// The engine providers live in benchProviders.js, which the engines
// import instead of this module: bench.js holds the runner's state, so it
// must load as one copy (js/bench.js, imported by C#) and stay out of the
// Release bundle (scripts/__tests__/bundleInterop.test.mjs checks it).
//
// The byte arrays are views over Float64Arrays in platform byte order
// (little-endian on every browser and in WASM); C# reads them with
// MemoryMarshal.Cast<byte, double> (BenchStats.AsDoubles). All timestamps
// are performance.now() milliseconds, so frames and long animation frames
// share one clock.
//
// The pure cores (createFrameSampler, createInputToPhotonProbe,
// cameraReflects, ...) take their browser dependencies as arguments so
// node:test drives them with fakes (bench.test.js).

import { CAMERA_LAT, CAMERA_LON, CAMERA_ZOOM, CAMERA_BEARING, CAMERA_LENGTH } from './mapTestHandle.js';
import { createGestureDispatcher, touchFactoryFor } from './benchTouch.js';

import { setBenchCamera, stopCameraLoop } from './benchCameraLoop.js';
import { providers } from './benchProviders.js';

export { startCameraLoop, stopCameraLoop, setBenchCamera } from './benchCameraLoop.js';

// performance.mark set at the engine's first full frame after the load.
export const FIRST_FRAME_MARK = 'ona-bench-first-full-frame';

// Input kinds measured separately (the thresholds and the display-
// prediction hedge are per gesture).
export const INPUT_KINDS = Object.freeze(['pan', 'pinch']);

const DEFAULT_PROBE = Object.freeze({
    samples: 20,
    // A sample whose camera never moves within this window is a timeout
    // (null), reported as a count rather than a huge latency.
    timeoutMs: 1000,
    // Pointer displacement per synthetic move, CSS px. Large enough that
    // every engine's drag / pinch threshold is crossed in one event.
    movePx: 40,
    // Half the initial finger spacing of the pinch pair, CSS px.
    pinchHalfSpanPx: 60,
    // After a gesture is released the next sample waits until the camera
    // has not changed for this long: inertia, a zoom snap or a zoom
    // animation still playing would otherwise move the camera inside the
    // next sample's window and read as an instant response. Leaflet keeps
    // a pinch's snap animation running for 250 ms, refusing a new pinch,
    // while its reported camera already sits still, so the quiet time
    // has to outlast that.
    settleMs: 400,
    // Inertia that never comes to rest within this window does not stall
    // the run; the next sample starts anyway.
    settleTimeoutMs: 3000,
});

// ---------------------------------------------------------------- frames

// Doubles per frame sample: [rafTimestampMs, frameCostMs].
export const FRAME_STRIDE = 2;

// Fastest display the sampler sizes its buffer for (gaming monitors;
// iPad ProMotion is 120). A run that outlasts its declared duration
// stops recording when the buffer is full rather than growing it, and
// says so (truncated), so its numbers are never read as the whole run.
export const MAX_FRAME_RATE_HZ = 240;

// Room past the declared duration: the sampler starts before the camera
// table crosses over and stops on the runner's next 1 Hz tick after the
// duration, so a run sampled at the full rate never reads as truncated.
export const RUN_SLACK_MS = 5000;

// Frame samples a run of `durationMs` (plus RUN_SLACK_MS) can produce,
// plus the first frame. Example: 60 s -> 65 s x 240 Hz + 1 = 15 601.
export function frameCapacity(durationMs) {
    if (!(durationMs > 0)) throw new Error(`bench: run duration must be > 0 ms: ${durationMs}`);
    return Math.ceil(((durationMs + RUN_SLACK_MS) * MAX_FRAME_RATE_HZ) / 1000) + 1;
}

// The engine's work for its last frame, ms; NaN when no provider is
// registered or it answers something that is not a duration.
export function readFrameCost(provider) {
    if (provider === null) return NaN;
    const v = provider();
    return Number.isFinite(v) && v >= 0 ? v : NaN;
}

// rAF sampler: between start(durationMs) and stop() records, per frame,
// the rAF timestamp and frameCost() (the engine's work for its last
// frame, NaN without a provider) into one Float64Array sized for the run.
// Example: frames at 1000 and 1016.7 with costs 3.1 and 2.9 ->
// { samples: the bytes of [1000, 3.1, 1016.7, 2.9], truncated: false }.
// deps: { raf(cb) -> handle, cancelRaf(handle), frameCost() -> ms | NaN }
export function createFrameSampler({ raf, cancelRaf, frameCost = () => NaN }) {
    let handle = null;
    let buf = new Float64Array(0);
    let n = 0;
    let truncated = false;
    let error = null;

    // A frame-cost reader that throws ends the sampling on that frame
    // with its message, so the run fails instead of reading its samples
    // as the whole run.
    function onFrame(ts) {
        if (n + FRAME_STRIDE > buf.length) {
            truncated = true;
            handle = null;
            return;
        }
        let cost;
        try {
            cost = frameCost();
        } catch (err) {
            error = String(err?.message ?? err);
            handle = null;
            return;
        }
        buf[n] = ts;
        buf[n + 1] = cost;
        n += FRAME_STRIDE;
        handle = raf(onFrame);
    }

    return {
        start(durationMs) {
            const capacity = frameCapacity(durationMs) * FRAME_STRIDE;
            if (handle !== null) cancelRaf(handle);
            // Reused across runs of the same or a shorter length.
            if (buf.length < capacity) buf = new Float64Array(capacity);
            n = 0;
            truncated = false;
            error = null;
            handle = raf(onFrame);
        },
        // The samples as bytes, a view over the sampler's buffer (valid
        // until the next start()), and whether frames were dropped. A run
        // is handed over once: a second stop() (a retried interop call)
        // returns no samples and no flag rather than the same run again.
        stop() {
            if (handle !== null) cancelRaf(handle);
            handle = null;
            const out = {
                samples: new Uint8Array(buf.buffer, 0, n * Float64Array.BYTES_PER_ELEMENT),
                truncated,
                error,
            };
            n = 0;
            truncated = false;
            error = null;
            return out;
        },
        get running() { return handle !== null; },
    };
}

// ------------------------------------------------- long animation frames

// Doubles per Long Animation Frame entry: [startTime, duration, blockingDuration].
export const LOAF_STRIDE = 3;

// The browser reports frames longer than this as long animation frames,
// so a run holds at most durationMs / LOAF_MIN_MS of them.
const LOAF_MIN_MS = 50;

// Entries a run of `durationMs` can produce. Example: 60 s -> 1201.
export function loafCapacity(durationMs) {
    if (!(durationMs > 0)) throw new Error(`bench: run duration must be > 0 ms: ${durationMs}`);
    return Math.ceil(durationMs / LOAF_MIN_MS) + 1;
}

// Append the PerformanceLongAnimationFrameTiming entries of one observer
// batch to `out` from index `n`; returns the new n. Entries past the
// buffer's end are dropped: only a run past its declared duration gets
// there, and the frame sampler flags that run truncated.
// Example: [{ startTime: 5000, duration: 80, blockingDuration: 30 }] -> out[n..n+3) = [5000, 80, 30].
export function appendLongAnimationFrames(entries, out, n) {
    for (let i = 0; i < entries.length && n + LOAF_STRIDE <= out.length; i++) {
        const e = entries[i];
        out[n] = e.startTime;
        out[n + 1] = e.duration;
        out[n + 2] = e.blockingDuration;
        n += LOAF_STRIDE;
    }
    return n;
}

// ------------------------------------------------------- input-to-photon

// True when the camera read after the input differs from the one read
// before it in the quantity the gesture drives: the centre for a pan,
// the zoom for a pinch. Cameras are cameraInto() layouts
// (mapTestHandle.js). Exact comparison on purpose: any engine response,
// however small, is the first photon of that input.
export function cameraReflects(kind, before, after) {
    if (kind === 'pinch') return before[CAMERA_ZOOM] !== after[CAMERA_ZOOM];
    if (kind === 'pan') {
        return before[CAMERA_LAT] !== after[CAMERA_LAT] || before[CAMERA_LON] !== after[CAMERA_LON];
    }
    throw new Error(`unknown input kind: ${kind}`);
}

// Pointer events of one synthetic gesture, centred on (cx, cy). A pan is
// one finger moving movePx right; a pinch is two fingers on a horizontal
// line moving movePx apart each (pinchDirection 1, the default: zoom in)
// or together from that wider spacing (-1: zoom out). `move` is the
// measured step: the clock starts as its first event is dispatched.
export function gestureEvents(kind, cx, cy, opts, pinchDirection = 1) {
    const { movePx, pinchHalfSpanPx } = opts;
    if (kind === 'pan') {
        return {
            down: [{ type: 'pointerdown', pointerId: 1, x: cx, y: cy }],
            move: [{ type: 'pointermove', pointerId: 1, x: cx + movePx, y: cy }],
            up: [{ type: 'pointerup', pointerId: 1, x: cx + movePx, y: cy }],
        };
    }
    if (kind === 'pinch') {
        if (pinchDirection !== 1 && pinchDirection !== -1) {
            throw new Error(`pinch direction must be 1 or -1: ${pinchDirection}`);
        }
        const near = pinchHalfSpanPx;
        const far = near + movePx;
        const h = pinchDirection === 1 ? near : far;
        const g = pinchDirection === 1 ? far : near;
        return {
            down: [
                { type: 'pointerdown', pointerId: 1, x: cx - h, y: cy },
                { type: 'pointerdown', pointerId: 2, x: cx + h, y: cy },
            ],
            move: [
                { type: 'pointermove', pointerId: 1, x: cx - g, y: cy },
                { type: 'pointermove', pointerId: 2, x: cx + g, y: cy },
            ],
            up: [
                { type: 'pointerup', pointerId: 1, x: cx - g, y: cy },
                { type: 'pointerup', pointerId: 2, x: cx + g, y: cy },
            ],
        };
    }
    throw new Error(`unknown input kind: ${kind}`);
}

// Probe phases, one per kind of frame the state machine waits for.
const WAITING = 0;     // the move is dispatched; waiting for a camera that reflects it
const PRESENTING = 1;  // the reflecting frame ran; this callback is the one after it
const SETTLING = 2;    // the up events are dispatched; waiting for the camera to come to rest

// True when two cameras (cameraInto layouts) are the same view.
export function sameCamera(a, b) {
    return a[CAMERA_LAT] === b[CAMERA_LAT] && a[CAMERA_LON] === b[CAMERA_LON]
        && a[CAMERA_ZOOM] === b[CAMERA_ZOOM] && a[CAMERA_BEARING] === b[CAMERA_BEARING];
}

function dispatchAll(dispatch, events) {
    for (let i = 0; i < events.length; i++) dispatch(events[i]);
}

// Input-to-photon probe. One sample: dispatch the gesture's down events,
// read the camera, start the clock, dispatch the move pair, then on each
// animation frame read the camera again. The first frame whose camera
// reflects the move is the frame that draws it; the sample is the time
// of the rAF callback AFTER that frame (the earliest point at which the
// reflecting frame has been presented), minus the dispatch time. Up
// events close the gesture, and the next sample starts only once the
// camera has stood still for settleMs, so a release (inertia, a zoom
// snap and its animation) never lands inside the next sample's window.
//
// Pinch samples alternate spread (zoom in) and squeeze (zoom out), so the
// camera oscillates around its start zoom and never parks at the max or
// min zoom, where a pinch would leave the zoom unchanged and every later
// sample would time out.
//
// Every frame of a run goes through one bound callback (onFrame) and two
// preallocated camera buffers.
//
// deps: { dispatch(evt), raf(cb), now(), readCamera(out: Float64Array) }
export function createInputToPhotonProbe(deps) {
    const { dispatch, raf, now, readCamera } = deps;
    const before = new Float64Array(CAMERA_LENGTH);
    const after = new Float64Array(CAMERA_LENGTH);

    // The run in progress.
    let kind = null;
    let spread = null;
    let squeeze = null;
    let timeoutMs = 0;
    let settleMs = 0;
    let settleTimeoutMs = 0;
    let out = null;
    let index = 0;
    let phase = WAITING;
    let t0 = 0;
    // While settling: when the release went out, and since when the
    // camera has read the same (`before` holds that camera).
    let releasedAt = 0;
    let stillSince = 0;
    let resolveRun = null;
    let rejectRun = null;

    const gestureOf = (i) => (i % 2 === 0 ? spread : squeeze);

    function beginSample() {
        const g = gestureOf(index);
        dispatchAll(dispatch, g.down);
        readCamera(before);
        t0 = now();
        dispatchAll(dispatch, g.move);
        phase = WAITING;
        raf(onFrame);
    }

    function endSample(latency) {
        out[index] = latency;
        dispatchAll(dispatch, gestureOf(index).up);
        readCamera(before);
        releasedAt = now();
        stillSince = releasedAt;
        phase = SETTLING;
        raf(onFrame);
    }

    function nextSampleOrFinish() {
        index++;
        if (index < out.length) {
            beginSample();
            return;
        }
        const resolve = resolveRun;
        const result = out;
        finishRun();
        resolve(result);
    }

    function step() {
        if (phase === WAITING) {
            if (now() - t0 > timeoutMs) {
                endSample(null);
                return;
            }
            readCamera(after);
            if (cameraReflects(kind, before, after)) phase = PRESENTING;
            raf(onFrame);
            return;
        }
        if (phase === PRESENTING) {
            endSample(now() - t0);
            return;
        }
        const t = now();
        readCamera(after);
        if (!sameCamera(before, after)) {
            before.set(after);
            stillSince = t;
        }
        if (t - stillSince >= settleMs || t - releasedAt >= settleTimeoutMs) {
            nextSampleOrFinish();
            return;
        }
        raf(onFrame);
    }

    function finishRun() {
        resolveRun = null;
        rejectRun = null;
        out = null;
    }

    // A throwing engine (readCamera, dispatch) ends the run with that
    // error instead of leaving its promise pending forever. A frame
    // after cancel() does nothing.
    function onFrame() {
        if (out === null) return;
        try {
            step();
        } catch (err) {
            const reject = rejectRun;
            finishRun();
            reject(err);
        }
    }

    return {
        // Abandons the run in progress: lifts its fingers, schedules
        // nothing more and resolves it with the samples taken so far
        // (the rest null).
        cancel() {
            if (out === null) return;
            const resolve = resolveRun;
            const result = out;
            if (phase !== SETTLING) dispatchAll(dispatch, gestureOf(index).up);
            finishRun();
            resolve(result);
        },
        run(runKind, cx, cy, options = {}) {
            if (resolveRun !== null) return Promise.reject(new Error('bench: an input probe is already running'));
            const opts = { ...DEFAULT_PROBE, ...options };
            kind = runKind;
            spread = gestureEvents(runKind, cx, cy, opts, 1);
            squeeze = runKind === 'pinch' ? gestureEvents(runKind, cx, cy, opts, -1) : spread;
            timeoutMs = opts.timeoutMs;
            settleMs = opts.settleMs;
            settleTimeoutMs = opts.settleTimeoutMs;
            out = new Array(opts.samples);
            index = 0;
            if (out.length === 0) return Promise.resolve([]);
            return new Promise((resolve, reject) => {
                resolveRun = resolve;
                rejectRun = reject;
                try {
                    beginSample();
                } catch (err) {
                    finishRun();
                    reject(err);
                }
            });
        },
    };
}

// ------------------------------------------------------------ full frame

// Waiter for the next full frame: the frame after the first one on which
// the engine reports no tile outstanding for its view (pendingTiles() ===
// 0), so the picture it presented had every tile it needs, drawn in full
// (or failed for good). "Outstanding" is the engine's contract (see
// setPendingTilesProvider): it counts from the moment the camera or the
// context changes, so the frames before the engine has asked for its
// tiles do not read as full.
// Resolves the ms from wait() to that frame's successor, or null when it
// did not come within timeoutMs. Without a reader (pendingTiles null)
// every frame counts as full: the engine's first frame is its full frame.
// cancel() ends a wait with null at once (the run was abandoned).
// Example: wait at t=0, pending 3, 1, 0 on frames 16, 32, 48 -> 64.
// One bound callback per frame; nothing allocated while waiting.
// deps: { raf(cb), now(), pendingTiles: (() => number) | null }
export function createFullFrameWaiter({ raf, now, pendingTiles }) {
    let t0 = 0;
    let timeoutMs = 0;
    let full = false;
    let resolveWait = null;
    let rejectWait = null;

    function settle(value, err) {
        const resolve = resolveWait;
        const reject = rejectWait;
        resolveWait = null;
        rejectWait = null;
        if (err !== undefined) reject(err);
        else resolve(value);
    }

    function onFrame() {
        if (resolveWait === null) return;
        try {
            const t = now();
            if (full) {
                settle(t - t0);
                return;
            }
            if (t - t0 > timeoutMs) {
                settle(null);
                return;
            }
            if (pendingTiles === null || !(pendingTiles() > 0)) full = true;
            raf(onFrame);
        } catch (err) {
            settle(null, err);
        }
    }

    return {
        wait(timeout) {
            if (resolveWait !== null) return Promise.reject(new Error('bench: a full-frame wait is already running'));
            if (!(timeout > 0)) return Promise.reject(new Error(`bench: timeout must be > 0 ms: ${timeout}`));
            t0 = now();
            timeoutMs = timeout;
            full = false;
            return new Promise((resolve, reject) => {
                resolveWait = resolve;
                rejectWait = reject;
                raf(onFrame);
            });
        },
        cancel() {
            if (resolveWait !== null) settle(null);
        },
    };
}

// --------------------------------------------------------- console errors

// Counter of console.error calls plus uncaught errors and unhandled
// rejections between start() and stop() (the context-loss row's "no
// console errors"). console.error keeps printing: the counter wraps it
// and puts the original back on stop.
// deps: { console, target: EventTarget (window) }
export function createConsoleErrorCounter({ console: con, target }) {
    let count = 0;
    let original = null;
    const onFailure = () => { count++; };

    return {
        start() {
            if (original !== null) this.stop();
            count = 0;
            original = con.error;
            const forward = original;
            con.error = function countedError(...args) {
                count++;
                return forward.apply(this, args);
            };
            target.addEventListener('error', onFailure);
            target.addEventListener('unhandledrejection', onFailure);
        },
        stop() {
            if (original !== null) {
                con.error = original;
                original = null;
                target.removeEventListener('error', onFailure);
                target.removeEventListener('unhandledrejection', onFailure);
            }
            const n = count;
            count = 0;
            return n;
        },
    };
}

// ---------------------------------------------------------- event timing

// Event types whose PerformanceEventTiming durations are kept: the
// gesture input of a chart. Synthetic (untrusted) events are never
// reported by the browser, so this only sees real fingers and mice.
export const TIMED_EVENT_TYPES = Object.freeze(new Set([
    'pointerdown', 'pointermove', 'pointerup',
    'touchstart', 'touchmove', 'touchend',
    'mousedown', 'mousemove', 'mouseup', 'wheel',
]));

// Append the durations of the gesture entries of one observer batch to `out`.
// Example: [{ name: 'pointermove', duration: 24 }, { name: 'keydown', duration: 8 }] -> out gains 24.
export function appendGestureDurations(entries, out) {
    for (let i = 0; i < entries.length; i++) {
        const e = entries[i];
        if (TIMED_EVENT_TYPES.has(e.name)) out.push(e.duration);
    }
}

// ----------------------------------------------------------------- memory

// performance.measureUserAgentSpecificMemory() needs a cross-origin
// isolated page (Chromium only). Returns bytes, or null where the API is
// missing, not allowed or rejects.
export async function measureUaMemory(perf, isolated) {
    if (!isolated || typeof perf?.measureUserAgentSpecificMemory !== 'function') return null;
    try {
        const r = await perf.measureUserAgentSpecificMemory();
        return typeof r?.bytes === 'number' ? r.bytes : null;
    } catch {
        return null;
    }
}

// Chromium's non-standard performance.memory.usedJSHeapSize: the JS heap
// in bytes, available without cross-origin isolation (desktop and Pi
// Chromium), null elsewhere (Safari, Firefox).
export function readJsHeapBytes(perf) {
    const v = perf?.memory?.usedJSHeapSize;
    return Number.isFinite(v) && v >= 0 ? v : null;
}

// Read the engine's texture bytes through its registered provider; null
// when none is registered or it returns something that is not a byte
// count. Whole bytes: C# reads the count as a long, which a fractional
// JSON number would fail.
export function readTextureBytes(provider) {
    if (typeof provider !== 'function') return null;
    const v = provider();
    return Number.isFinite(v) && v >= 0 ? Math.round(v) : null;
}

// -------------------------------------------------------- browser bindings


const readPendingTiles = () => {
    const fn = providers.pendingTiles;
    if (fn === null) return 0;
    const v = fn();
    return Number.isFinite(v) && v > 0 ? v : 0;
};

let frameSampler = null;
let eventObserver = null;
let eventDurations = null;
let loafObserver = null;
let loafBuffer = new Float64Array(0);
let loafCount = 0;
let fullFrameWaiter = null;
let consoleErrors = null;
let activeProbe = null;

const supportsEntryType = (type) => typeof PerformanceObserver !== 'undefined'
    && PerformanceObserver.supportedEntryTypes?.includes(type) === true;

export function startFrameSampler(durationMs) {
    frameSampler ??= createFrameSampler({
        raf: (cb) => requestAnimationFrame(cb),
        cancelRaf: (h) => cancelAnimationFrame(h),
        frameCost: () => readFrameCost(providers.frameCost),
    });
    frameSampler.start(durationMs);
}

export function stopFrameSampler() {
    return frameSampler ? frameSampler.stop() : { samples: new Uint8Array(0), truncated: false };
}

export function startLongAnimationFrames(durationMs) {
    if (loafObserver) loafObserver.disconnect();
    loafObserver = null;
    loafCount = 0;
    if (!supportsEntryType('long-animation-frame')) return;
    const capacity = loafCapacity(durationMs) * LOAF_STRIDE;
    if (loafBuffer.length < capacity) loafBuffer = new Float64Array(capacity);
    loafObserver = new PerformanceObserver((list) => {
        loafCount = appendLongAnimationFrames(list.getEntries(), loafBuffer, loafCount);
    });
    loafObserver.observe({ type: 'long-animation-frame', buffered: false });
}

// Entries the browser has queued but not yet delivered to the callback
// (it batches them) are taken before disconnecting, so the last long
// frames of a run are not lost.
export function stopLongAnimationFrames() {
    if (!loafObserver) return null;
    loafCount = appendLongAnimationFrames(loafObserver.takeRecords(), loafBuffer, loafCount);
    loafObserver.disconnect();
    loafObserver = null;
    const out = new Uint8Array(loafBuffer.buffer, 0, loafCount * Float64Array.BYTES_PER_ELEMENT);
    loafCount = 0;
    return out;
}

// How the probe makes its fingers in this browser: 'standard' or
// 'legacy' touch events beside the pointer events, or 'pointer-only'
// (see benchTouch.js).
export function inputDispatch() {
    return touchFactoryFor(window, document)?.kind ?? 'pointer-only';
}

// Synthetic gestures at the centre of `elementId` (the engine's map
// element), as touch pointers plus the matching touch events, the way an
// iPad finger arrives (benchTouch.js). They are dispatched on Engine A's
// canvas, where its listeners are, else on the map element.
export function measureInputToPhoton(elementId, kind, options = {}) {
    if (!INPUT_KINDS.includes(kind)) throw new Error(`unknown input kind: ${kind}`);
    const el = document.getElementById(elementId);
    if (!el) throw new Error(`bench: no element #${elementId}`);
    const map = window.__onaMap;
    if (typeof map?.cameraInto !== 'function') throw new Error('bench: window.__onaMap.cameraInto is not installed');
    const rect = el.getBoundingClientRect();
    const dispatch = createGestureDispatcher(el.querySelector('.ona-gl-canvas') ?? el, (e) => new PointerEvent(e.type, {
        bubbles: true,
        cancelable: true,
        composed: true,
        pointerId: e.pointerId,
        pointerType: 'touch',
        isPrimary: e.pointerId === 1,
        clientX: e.x,
        clientY: e.y,
        buttons: e.type === 'pointerup' ? 0 : 1,
    }), touchFactoryFor(window, document));
    const probe = createInputToPhotonProbe({
        dispatch,
        raf: (cb) => requestAnimationFrame(cb),
        now: () => performance.now(),
        readCamera: (out) => map.cameraInto(out),
    });
    activeProbe = probe;
    return probe.run(kind, rect.left + rect.width / 2, rect.top + rect.height / 2, options)
        .finally(() => { if (activeProbe === probe) activeProbe = null; });
}

export function startEventTiming() {
    if (eventObserver) eventObserver.disconnect();
    eventObserver = null;
    eventDurations = null;
    if (!supportsEntryType('event')) return;
    eventDurations = [];
    const out = eventDurations;
    eventObserver = new PerformanceObserver((list) => {
        appendGestureDurations(list.getEntries(), out);
    });
    // 16 ms is the API's minimum threshold; shorter events are not reported.
    eventObserver.observe({ type: 'event', durationThreshold: 16, buffered: false });
}

// Like stopLongAnimationFrames, takes the queued entries first. Null when
// the browser has no Event Timing, [] when it has but no slow input came.
export function stopEventTiming() {
    if (eventObserver) {
        appendGestureDurations(eventObserver.takeRecords(), eventDurations);
        eventObserver.disconnect();
    }
    eventObserver = null;
    const out = eventDurations;
    eventDurations = null;
    return out;
}

// Waits for the engine's first full frame after the load (see
// createFullFrameWaiter) and marks it as the cold-start time. Called once the engine has
// raised IMapEngineHealth.FirstFrame; a second call keeps the first mark.
// A first full frame that does not come within timeoutMs leaves no mark,
// so coldStartMs reads null rather than a timeout.
export async function markFirstFullFrame(timeoutMs) {
    if (performance.getEntriesByName(FIRST_FRAME_MARK, 'mark').length > 0) return;
    const ms = await waiter().wait(timeoutMs);
    if (ms !== null && performance.getEntriesByName(FIRST_FRAME_MARK, 'mark').length === 0) {
        performance.mark(FIRST_FRAME_MARK);
    }
}

// The cold start: the first-full-frame mark's time, which counts from
// performance.timeOrigin, the navigation start. Only a page loaded at the
// bench URL itself has one: after an in-app navigation to it the mark
// would count the whole earlier session, so it reads null.
// Example: mark at 1830 ms, loaded at ".../history?bench=loop" and still
// there -> 1830; loaded at ".../settings" -> null.
export function coldStartOf(markStartTime, loadedUrl, currentUrl) {
    if (markStartTime === null || loadedUrl !== currentUrl) return null;
    return markStartTime;
}

export function coldStartMs() {
    const m = performance.getEntriesByName(FIRST_FRAME_MARK, 'mark')[0];
    const nav = performance.getEntriesByType('navigation')[0];
    return coldStartOf(m ? m.startTime : null, nav?.name ?? null, location.href);
}

// ms to the next full frame (createFullFrameWaiter), or null.
export function measureFullFrame(timeoutMs) {
    return waiter().wait(timeoutMs);
}

// Jumps the camera and times the first full frame of the new view from
// the jump itself (the zoom-jump row): one call, so no interop round trip
// sits between the change and the clock.
export function measureCameraJump(lat, lon, zoom, bearingDeg, timeoutMs) {
    setBenchCamera(lat, lon, zoom, bearingDeg);
    return waiter().wait(timeoutMs);
}

// Stops everything a run may have left going: the camera loop (the
// gesture ended), the frame sampler, the observers, an input probe (its
// fingers lifted) and a full-frame wait, and puts console.error back.
// Idempotent; the runner calls it when a run ends however it ends, and the
// C# wrapper before it lets go of the module, so a page left mid-run
// keeps nothing of the bench running.
export function stopAll() {
    stopCameraLoop();
    if (frameSampler) frameSampler.stop();
    stopLongAnimationFrames();
    stopEventTiming();
    activeProbe?.cancel();
    activeProbe = null;
    fullFrameWaiter?.cancel();
    stopConsoleErrors();
}

function waiter() {
    fullFrameWaiter ??= createFullFrameWaiter({
        raf: (cb) => requestAnimationFrame(cb),
        now: () => performance.now(),
        pendingTiles: readPendingTiles,
    });
    return fullFrameWaiter;
}

// The engine providers' registration (set*/release*Provider) is in
// benchProviders.js, re-exported here.
export {
    setTextureBytesProvider, releaseTextureBytesProvider,
    setFrameCostProvider, releaseFrameCostProvider,
    setPendingTilesProvider, releasePendingTilesProvider,
} from './benchProviders.js';

export function startConsoleErrors() {
    consoleErrors ??= createConsoleErrorCounter({ console, target: window });
    consoleErrors.start();
}

export function stopConsoleErrors() {
    return consoleErrors ? consoleErrors.stop() : 0;
}

// What the result records about the page: the browser, whether a
// service worker served this navigation (the SW-warm cold start;
// PerformanceNavigationTiming.workerStart is 0 when none did, read from
// the navigation entry so a worker that took control after the load does
// not count), the map element's size, and the depth buffer's bits of a GL
// engine's live map (its handle's depthBits; null for an engine without).
export function environment(elementId) {
    const el = document.getElementById(elementId);
    if (!el) throw new Error(`bench: no element #${elementId}`);
    const rect = el.getBoundingClientRect();
    const nav = performance.getEntriesByType('navigation')[0];
    return {
        userAgent: navigator.userAgent,
        serviceWorkerServed: (nav?.workerStart ?? 0) > 0,
        widthPx: rect.width,
        heightPx: rect.height,
        dpr: window.devicePixelRatio || 1,
        depthBits: Number.isInteger(window.__onaMap?.depthBits) ? window.__onaMap.depthBits : null,
    };
}

// Saves `text` as a file through a temporary link (desktop download; on
// the iPad, Safari's download sheet).
export function downloadText(fileName, text) {
    const url = URL.createObjectURL(new Blob([text], { type: 'application/json' }));
    try {
        const a = document.createElement('a');
        a.href = url;
        a.download = fileName;
        a.rel = 'noopener';
        document.body.appendChild(a);
        a.click();
        a.remove();
    } finally {
        // The click starts the download synchronously; revoking on the
        // next task keeps Safari from cancelling it.
        setTimeout(() => URL.revokeObjectURL(url), 0);
    }
}

export async function sampleMemory() {
    return {
        uaSpecificBytes: await measureUaMemory(performance, globalThis.crossOriginIsolated === true),
        jsHeapBytes: readJsHeapBytes(performance),
        textureBytes: readTextureBytes(providers.textureBytes),
    };
}
