// Tests for bench.js pure cores (frame sampler, long-animation-frame
// recorder, input-to-photon probe, camera comparison, event-timing
// filter, memory and frame-cost readers).
// Run with: node --test OnaPlotter/wwwroot/js/bench.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
    createFrameSampler, createInputToPhotonProbe, cameraReflects,
    gestureEvents, appendGestureDurations, measureUaMemory, readTextureBytes,
    readFrameCost, frameCapacity, FRAME_STRIDE, MAX_FRAME_RATE_HZ, RUN_SLACK_MS,
    loafCapacity, appendLongAnimationFrames, LOAF_STRIDE,
    startLongAnimationFrames, stopLongAnimationFrames, startEventTiming, stopEventTiming,
    sameCamera, createFullFrameWaiter, createConsoleErrorCounter, readJsHeapBytes,
    setTextureBytesProvider, setPendingTilesProvider, sampleMemory, coldStartOf,
    measureInputToPhoton,
} from './bench.js';
import { CAMERA_LENGTH } from './mapTestHandle.js';

// Manual rAF: callbacks queue until frame(ts) runs them, like a browser
// frame. Time is the shared `clock.t`, advanced by the test.
function fakeFrames() {
    const clock = { t: 0 };
    let queue = [];
    let next = 1;
    const callbacks = [];
    return {
        clock,
        callbacks,
        raf(cb) { const h = next++; callbacks.push(cb); queue.push({ h, cb }); return h; },
        cancelRaf(h) { queue = queue.filter((q) => q.h !== h); },
        // Advance to `t` and run the callbacks queued before this frame.
        frame(t) {
            clock.t = t;
            const run = queue;
            queue = [];
            for (const q of run) q.cb(t);
        },
        get pending() { return queue.length; },
    };
}

// The sampler's bytes back as doubles.
const doubles = (bytes) => [...new Float64Array(bytes.buffer, bytes.byteOffset, bytes.byteLength / 8)];

describe('createFrameSampler', () => {
    it('records [timestamp, frame cost] per frame as the bytes of one Float64Array', () => {
        const f = fakeFrames();
        const costs = [3.5, 2, NaN];
        const s = createFrameSampler({ ...f, frameCost: () => costs.shift() });
        s.start(1000);
        f.frame(1000);
        f.frame(1016.5);
        f.frame(1050);
        const { samples: bytes, truncated } = s.stop();
        assert.ok(bytes instanceof Uint8Array);
        assert.equal(truncated, false);
        assert.equal(bytes.byteLength, 3 * FRAME_STRIDE * 8);
        assert.deepEqual(doubles(bytes), [1000, 3.5, 1016.5, 2, 1050, NaN]);
    });

    it('without a frame cost source every cost is NaN', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(1000);
        f.frame(5);
        assert.deepEqual(doubles(s.stop().samples), [5, NaN]);
    });

    it('hands the same callback to rAF on every frame', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(1000);
        for (let t = 0; t < 100; t += 16) f.frame(t);
        s.stop();
        assert.ok(f.callbacks.length > 5);
        assert.ok(f.callbacks.every((cb) => cb === f.callbacks[0]));
    });

    it('writes every run into one buffer sized from the run duration', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(1000);
        f.frame(1);
        const first = s.stop().samples;
        assert.equal(first.buffer.byteLength, frameCapacity(1000) * FRAME_STRIDE * 8);
        s.start(500);
        f.frame(2);
        assert.equal(s.stop().samples.buffer, first.buffer);
    });

    it('a run past its declared duration stops recording when the buffer is full and says so', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(10);
        const capacity = frameCapacity(10);
        for (let i = 0; i < capacity + 5; i++) f.frame(i);
        assert.equal(s.running, false);
        assert.equal(f.pending, 0);
        const result = s.stop();
        assert.equal(result.samples.byteLength, capacity * FRAME_STRIDE * 8);
        assert.equal(result.truncated, true);
    });

    it('a run that fills its buffer exactly is not truncated; a restart clears the flag', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(10);
        for (let i = 0; i < frameCapacity(10); i++) f.frame(i);
        assert.equal(s.stop().truncated, false);
        s.start(10);
        for (let i = 0; i < frameCapacity(10) + 1; i++) f.frame(i);
        s.start(10);
        f.frame(1);
        assert.equal(s.stop().truncated, false);
    });

    it('stops requesting frames after stop()', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(1000);
        f.frame(0);
        s.stop();
        assert.equal(f.pending, 0);
        assert.equal(s.running, false);
    });

    it('restart clears the previous samples', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(1000);
        f.frame(10);
        f.frame(20);
        s.start(1000);
        f.frame(500);
        f.frame(520);
        assert.deepEqual(doubles(s.stop().samples).filter((_, i) => i % FRAME_STRIDE === 0), [500, 520]);
        assert.equal(f.pending, 0);
    });

    it('a run is handed over once: a second stop() returns nothing and no flag', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(10);
        for (let i = 0; i < frameCapacity(10) + 2; i++) f.frame(i);
        const first = s.stop();
        assert.equal(first.truncated, true);
        assert.ok(first.samples.byteLength > 0);

        const second = s.stop();
        assert.equal(second.samples.byteLength, 0);
        assert.equal(second.truncated, false);
    });

    it('stop() without start returns no bytes', () => {
        const s = createFrameSampler(fakeFrames());
        assert.equal(s.stop().samples.byteLength, 0);
    });

    it('rejects a run without a positive duration', () => {
        const s = createFrameSampler(fakeFrames());
        assert.throws(() => s.start(0), /duration/);
        assert.throws(() => s.start(undefined), /duration/);
    });
});

describe('frameCapacity', () => {
    it('covers the fastest display for the whole run and its slack plus the first frame', () => {
        assert.equal(MAX_FRAME_RATE_HZ, 240);
        assert.equal(RUN_SLACK_MS, 5000);
        assert.equal(frameCapacity(60_000), 15_601);
        assert.equal(frameCapacity(1), 1202);
    });

    it('a 60 s run at 240 Hz that stops a second late is not truncated', () => {
        const f = fakeFrames();
        const s = createFrameSampler(f);
        s.start(60_000);
        for (let t = 0; t <= 61_000; t += 1000 / 240) f.frame(t);
        assert.equal(s.stop().truncated, false);
    });
});

describe('readFrameCost', () => {
    it('reads the registered provider', () => {
        assert.equal(readFrameCost(() => 4.25), 4.25);
        assert.equal(readFrameCost(() => 0), 0);
    });

    it('is NaN with no provider or a non-duration answer', () => {
        assert.ok(Number.isNaN(readFrameCost(null)));
        assert.ok(Number.isNaN(readFrameCost(() => undefined)));
        assert.ok(Number.isNaN(readFrameCost(() => -1)));
        assert.ok(Number.isNaN(readFrameCost(() => Infinity)));
    });
});

describe('long animation frames', () => {
    it('capacity is one entry per 50 ms of run plus one', () => {
        assert.equal(loafCapacity(60_000), 1201);
        assert.throws(() => loafCapacity(0), /duration/);
    });

    it('appends [startTime, duration, blockingDuration] per entry', () => {
        const out = new Float64Array(3 * LOAF_STRIDE);
        let n = appendLongAnimationFrames([{ startTime: 5000, duration: 80, blockingDuration: 30 }], out, 0);
        n = appendLongAnimationFrames([{ startTime: 6000, duration: 120, blockingDuration: 70 }], out, n);
        assert.equal(n, 2 * LOAF_STRIDE);
        assert.deepEqual([...out.subarray(0, n)], [5000, 80, 30, 6000, 120, 70]);
    });

    it('drops entries past the end of the buffer', () => {
        const out = new Float64Array(LOAF_STRIDE);
        const e = { startTime: 1, duration: 60, blockingDuration: 10 };
        assert.equal(appendLongAnimationFrames([e, e, e], out, 0), LOAF_STRIDE);
    });
});

describe('cameraReflects', () => {
    const cam = (lat, lon, zoom) => Float64Array.of(lat, lon, zoom, 0);

    it('pan reacts to any centre change, not to zoom', () => {
        assert.equal(cameraReflects('pan', cam(1, 2, 13), cam(1, 2.0000001, 13)), true);
        assert.equal(cameraReflects('pan', cam(1, 2, 13), cam(1.0000001, 2, 13)), true);
        assert.equal(cameraReflects('pan', cam(1, 2, 13), cam(1, 2, 14)), false);
        assert.equal(cameraReflects('pan', cam(1, 2, 13), cam(1, 2, 13)), false);
    });

    it('pinch reacts to zoom change, not to centre', () => {
        assert.equal(cameraReflects('pinch', cam(1, 2, 13), cam(1, 2, 13.01)), true);
        assert.equal(cameraReflects('pinch', cam(1, 2, 13), cam(5, 5, 13)), false);
    });

    it('rejects an unknown kind', () => {
        assert.throws(() => cameraReflects('rotate', cam(0, 0, 1), cam(0, 0, 1)), /unknown input kind/);
    });
});

describe('gestureEvents', () => {
    const opts = { movePx: 40, pinchHalfSpanPx: 60 };

    it('pan is one pointer moving right', () => {
        const g = gestureEvents('pan', 100, 200, opts);
        assert.deepEqual(g.down, [{ type: 'pointerdown', pointerId: 1, x: 100, y: 200 }]);
        assert.deepEqual(g.move, [{ type: 'pointermove', pointerId: 1, x: 140, y: 200 }]);
        assert.deepEqual(g.up, [{ type: 'pointerup', pointerId: 1, x: 140, y: 200 }]);
    });

    it('pinch is two pointers spreading symmetrically about the centre', () => {
        const g = gestureEvents('pinch', 100, 200, opts);
        assert.deepEqual(g.down.map((e) => e.x), [40, 160]);
        assert.deepEqual(g.move.map((e) => e.x), [0, 200]);
        assert.deepEqual(g.move.map((e) => e.pointerId), [1, 2]);
        assert.ok(g.up.every((e) => e.type === 'pointerup'));
    });

    it('rejects an unknown kind', () => {
        assert.throws(() => gestureEvents('rotate', 0, 0, opts), /unknown input kind/);
    });
});

// Drives the probe with a fake engine whose camera moves `lagFrames`
// frames after it sees a pointermove; frames are 16 ms apart.
async function runProbe({ kind = 'pan', lagFrames = 1, samples = 1, timeoutMs = 1000, neverMoves = false }) {
    const f = fakeFrames();
    const dispatched = [];
    const cameraBuffers = new Set();
    let center = { lat: 43.2, lng: -7.6 };
    let zoom = 13;
    let movesAtFrame = null;
    let frameNo = 0;
    const probe = createInputToPhotonProbe({
        dispatch: (e) => {
            dispatched.push(e.type);
            if (e.type === 'pointermove' && movesAtFrame === null && !neverMoves) movesAtFrame = frameNo + lagFrames;
        },
        raf: f.raf,
        now: () => f.clock.t,
        readCamera: (out) => {
            cameraBuffers.add(out);
            out[0] = center.lat;
            out[1] = center.lng;
            out[2] = zoom;
            out[3] = 0;
        },
    });
    const done = probe.run(kind, 0, 0, { samples, timeoutMs });
    // Pump frames until the probe resolves; the engine updates its camera
    // at the start of the frame it was scheduled for.
    let result;
    done.then((r) => { result = r; });
    for (let i = 0; i < 1000 && result === undefined; i++) {
        await Promise.resolve();
        frameNo++;
        if (movesAtFrame !== null && frameNo >= movesAtFrame) {
            center = { lat: center.lat, lng: center.lng + 0.001 };
            zoom += 0.1;
            movesAtFrame = null;
        }
        f.frame(f.clock.t + 16);
        await new Promise((r) => setImmediate(r));
    }
    return { result, dispatched, callbacks: f.callbacks, cameraBuffers };
}

describe('createInputToPhotonProbe', () => {
    it('measures to the frame after the one that reflects the move', async () => {
        // Move dispatched at t=0; camera reflects it in frame 1 (t=16);
        // the sample is the next frame's callback (t=32).
        const { result } = await runProbe({ lagFrames: 1 });
        assert.deepEqual(result, [32]);
    });

    it('a slower engine reads as a longer latency', async () => {
        const { result } = await runProbe({ lagFrames: 3 });
        assert.deepEqual(result, [64]);
    });

    it('pinch is judged on zoom', async () => {
        const { result } = await runProbe({ kind: 'pinch', lagFrames: 2 });
        assert.deepEqual(result, [48]);
    });

    it('a camera that never moves is a timeout (null), and the gesture is still released', async () => {
        const { result, dispatched } = await runProbe({ neverMoves: true, timeoutMs: 100 });
        assert.deepEqual(result, [null]);
        assert.deepEqual(dispatched, ['pointerdown', 'pointermove', 'pointerup']);
    });

    it('hands the same callback to rAF on every frame of a run', async () => {
        const { callbacks } = await runProbe({ samples: 4, lagFrames: 2 });
        assert.ok(callbacks.length >= 12);
        assert.ok(callbacks.every((cb) => cb === callbacks[0]));
    });

    it('reads the camera into its own two buffers for the whole run', async () => {
        const { cameraBuffers } = await runProbe({ samples: 4, lagFrames: 2 });
        assert.equal(cameraBuffers.size, 2);
        for (const b of cameraBuffers) {
            assert.ok(b instanceof Float64Array);
            assert.equal(b.length, CAMERA_LENGTH);
        }
    });

    it('a throwing camera read rejects the run instead of hanging it', async () => {
        const f = fakeFrames();
        let reads = 0;
        const probe = createInputToPhotonProbe({
            dispatch: () => {},
            raf: f.raf,
            now: () => f.clock.t,
            readCamera: () => { if (++reads > 1) throw new Error('camera gone'); },
        });
        const done = probe.run('pan', 0, 0, { samples: 1 });
        f.frame(16);
        await assert.rejects(done, /camera gone/);
        // The probe is free for the next run.
        assert.deepEqual(await probe.run('pan', 0, 0, { samples: 0 }), []);
    });

    it('refuses a second run while one is in progress', async () => {
        const f = fakeFrames();
        const probe = createInputToPhotonProbe({
            dispatch: () => {}, raf: f.raf, now: () => f.clock.t, readCamera: () => {},
        });
        probe.run('pan', 0, 0, { samples: 1 });
        await assert.rejects(probe.run('pan', 0, 0, { samples: 1 }), /already running/);
    });

    it('runs the requested number of samples, each a full down-move-up gesture', async () => {
        const { result, dispatched } = await runProbe({ samples: 3, lagFrames: 1 });
        assert.equal(result.length, 3);
        assert.deepEqual(dispatched, [
            'pointerdown', 'pointermove', 'pointerup',
            'pointerdown', 'pointermove', 'pointerup',
            'pointerdown', 'pointermove', 'pointerup',
        ]);
    });
});

describe('appendGestureDurations', () => {
    it('appends gesture input and drops other event types', () => {
        const entries = [
            { name: 'pointermove', duration: 24 },
            { name: 'keydown', duration: 8 },
            { name: 'touchstart', duration: 40 },
            { name: 'click', duration: 30 },
        ];
        const out = [7];
        appendGestureDurations(entries, out);
        assert.deepEqual(out, [7, 24, 40]);
    });

    it('an empty batch appends nothing', () => {
        const out = [];
        appendGestureDurations([], out);
        assert.deepEqual(out, []);
    });
});

describe('measureUaMemory', () => {
    it('returns bytes on a cross-origin isolated page with the API', async () => {
        const perf = { measureUserAgentSpecificMemory: async () => ({ bytes: 123456 }) };
        assert.equal(await measureUaMemory(perf, true), 123456);
    });

    it('is null when not isolated, without the API, or when it rejects', async () => {
        const ok = { measureUserAgentSpecificMemory: async () => ({ bytes: 1 }) };
        assert.equal(await measureUaMemory(ok, false), null);
        assert.equal(await measureUaMemory({}, true), null);
        assert.equal(await measureUaMemory(undefined, true), null);
        const failing = { measureUserAgentSpecificMemory: async () => { throw new Error('SecurityError'); } };
        assert.equal(await measureUaMemory(failing, true), null);
    });
});

describe('readTextureBytes', () => {
    it('reads the registered provider', () => {
        assert.equal(readTextureBytes(() => 64 * 1024 * 1024), 67108864);
        assert.equal(readTextureBytes(() => 0), 0);
        assert.equal(readTextureBytes(() => 1024.6), 1025, 'whole bytes');
    });

    it('is null with no provider or a non-byte answer', () => {
        assert.equal(readTextureBytes(null), null);
        assert.equal(readTextureBytes(() => undefined), null);
        assert.equal(readTextureBytes(() => -1), null);
        assert.equal(readTextureBytes(() => NaN), null);
    });
});

describe('pinch direction', () => {
    const opts = { movePx: 40, pinchHalfSpanPx: 60 };

    it('-1 squeezes from the wider spacing back to the narrow one', () => {
        const g = gestureEvents('pinch', 100, 200, opts, -1);
        assert.deepEqual(g.down.map((e) => e.x), [0, 200]);
        assert.deepEqual(g.move.map((e) => e.x), [40, 160]);
        assert.deepEqual(g.up.map((e) => e.x), [40, 160]);
    });

    it('rejects a direction other than 1 or -1', () => {
        assert.throws(() => gestureEvents('pinch', 0, 0, opts, 0), /pinch direction/);
    });

    // A fake engine that zooms 0.1 in on a spread and out on a squeeze,
    // one frame after the move, clamped to [0, maxZoom] the way a real
    // map clamps: a pinch past the limit leaves the zoom unchanged.
    async function runClampedPinch({ samples, zoom, maxZoom }) {
        const f = fakeFrames();
        const down = new Map();
        const moved = new Map();
        let pending = null;
        const probe = createInputToPhotonProbe({
            dispatch: (e) => {
                if (e.type === 'pointerdown') down.set(e.pointerId, e.x);
                if (e.type === 'pointermove') moved.set(e.pointerId, e.x);
                if (e.type === 'pointermove' && moved.size === 2) {
                    const spanBefore = Math.abs(down.get(2) - down.get(1));
                    const spanAfter = Math.abs(moved.get(2) - moved.get(1));
                    pending = spanAfter > spanBefore ? 0.1 : -0.1;
                }
                if (e.type === 'pointerup') { down.clear(); moved.clear(); }
            },
            raf: f.raf,
            now: () => f.clock.t,
            readCamera: (out) => { out[0] = 0; out[1] = 0; out[2] = zoom; out[3] = 0; },
        });
        let result;
        probe.run('pinch', 0, 0, { samples, timeoutMs: 100 }).then((r) => { result = r; });
        for (let i = 0; i < 2000 && result === undefined; i++) {
            await Promise.resolve();
            if (pending !== null) {
                zoom = Math.min(maxZoom, Math.max(0, zoom + pending));
                pending = null;
            }
            f.frame(f.clock.t + 16);
            await new Promise((r) => setImmediate(r));
        }
        return result;
    }

    it('alternating spread and squeeze never parks the camera at max zoom', async () => {
        // Start just under the max: a probe that only spread would hit
        // the clamp on its second sample and time out from then on.
        const result = await runClampedPinch({ samples: 6, zoom: 17.95, maxZoom: 18 });
        assert.equal(result.length, 6);
        assert.ok(result.every((v) => v !== null), `timeouts: ${JSON.stringify(result)}`);
    });
});

// A PerformanceObserver whose browser delivered `delivered` to the
// callback and still holds `queued` (takeRecords) when the run stops.
function installFakeObserver(type, delivered, queued) {
    const created = [];
    class FakeObserver {
        static supportedEntryTypes = [type];
        constructor(cb) { this.cb = cb; this.disconnected = false; created.push(this); }
        observe() { this.cb({ getEntries: () => delivered }); }
        takeRecords() { const q = queued; queued = []; return q; }
        disconnect() { this.disconnected = true; }
    }
    globalThis.PerformanceObserver = FakeObserver;
    return created;
}

describe('stopping the observers', () => {
    it('stopLongAnimationFrames keeps the entries still queued at stop', () => {
        const created = installFakeObserver('long-animation-frame',
            [{ startTime: 5000, duration: 80, blockingDuration: 30 }],
            [{ startTime: 9000, duration: 120, blockingDuration: 70 }]);
        try {
            startLongAnimationFrames(60_000);
            const bytes = stopLongAnimationFrames();
            assert.deepEqual(doubles(bytes), [5000, 80, 30, 9000, 120, 70]);
            assert.equal(created[0].disconnected, true);
        } finally {
            delete globalThis.PerformanceObserver;
        }
    });

    it('stopEventTiming keeps the gesture entries still queued at stop', () => {
        installFakeObserver('event',
            [{ name: 'pointermove', duration: 24 }],
            [{ name: 'pointerup', duration: 40 }, { name: 'keydown', duration: 90 }]);
        try {
            startEventTiming();
            assert.deepEqual(stopEventTiming(), [24, 40]);
        } finally {
            delete globalThis.PerformanceObserver;
        }
    });

    it('without the APIs: no observer, LoAF reads as unsupported (null)', () => {
        startLongAnimationFrames(1000);
        assert.equal(stopLongAnimationFrames(), null);
        startEventTiming();
        assert.equal(stopEventTiming(), null, 'no Event Timing reads as not recorded, not as no slow input');
    });
});

describe('settling between samples', () => {
    // A fake engine whose camera reacts one frame after a move and then
    // keeps drifting for `driftFrames` frames after the release (inertia
    // or a zoom snap), the way Leaflet and a GL engine with inertia do.
    async function runDrifting({ driftFrames, samples = 2, settleMs = 100 }) {
        const f = fakeFrames();
        let lon = 0;
        let reactAt = null;
        let driftLeft = 0;
        let frameNo = 0;
        const moveFrames = [];
        const probe = createInputToPhotonProbe({
            dispatch: (e) => {
                if (e.type === 'pointermove') { reactAt = frameNo + 1; moveFrames.push(frameNo); }
                if (e.type === 'pointerup') driftLeft = driftFrames;
            },
            raf: f.raf,
            now: () => f.clock.t,
            readCamera: (out) => { out[0] = 0; out[1] = lon; out[2] = 13; out[3] = 0; },
        });
        let result;
        probe.run('pan', 0, 0, { samples, timeoutMs: 1000, settleMs }).then((r) => { result = r; });
        for (let i = 0; i < 2000 && result === undefined; i++) {
            await Promise.resolve();
            frameNo++;
            if (reactAt !== null && frameNo >= reactAt) { lon += 0.001; reactAt = null; }
            else if (driftLeft > 0) { lon += 0.0001; driftLeft--; }
            f.frame(f.clock.t + 16);
            await new Promise((r) => setImmediate(r));
        }
        return { result, moveFrames };
    }

    it('starts the next sample only after the camera stood still for settleMs', async () => {
        // 30 frames (480 ms) of drift after the first release: without
        // settling, the second sample's move would land while the camera
        // still drifts and the drift would read as its reflection.
        const { result, moveFrames } = await runDrifting({ driftFrames: 30, settleMs: 100 });
        assert.deepEqual(result, [32, 32]);
        // Release at frame 2, 30 frames of drift, then 100 ms (7 frames of
        // 16 ms) of stillness before the second move.
        assert.ok(moveFrames[1] - moveFrames[0] >= 2 + 30 + 6, `moves at frames ${JSON.stringify(moveFrames)}`);
    });

    it('a camera that never comes to rest does not stall the run past settleTimeoutMs', async () => {
        const f = fakeFrames();
        let lon = 0;
        const probe = createInputToPhotonProbe({
            dispatch: () => {},
            raf: f.raf,
            now: () => f.clock.t,
            // Moves on every read: always reflects, never still.
            readCamera: (out) => { lon += 1; out[0] = 0; out[1] = lon; out[2] = 13; out[3] = 0; },
        });
        let result;
        probe.run('pan', 0, 0, { samples: 2, settleMs: 400, settleTimeoutMs: 160 }).then((r) => { result = r; });
        for (let i = 0; i < 100 && result === undefined; i++) {
            f.frame(f.clock.t + 16);
            await new Promise((r) => setImmediate(r));
        }
        assert.equal(result?.length, 2);
    });
});

describe('sameCamera', () => {
    it('compares centre, zoom and bearing exactly', () => {
        const a = new Float64Array([43.2, -7.6, 13, 0]);
        assert.equal(sameCamera(a, new Float64Array([43.2, -7.6, 13, 0])), true);
        for (let i = 0; i < CAMERA_LENGTH; i++) {
            const b = Float64Array.from(a);
            b[i] += 1e-9;
            assert.equal(sameCamera(a, b), false, `field ${i}`);
        }
    });
});

describe('createFullFrameWaiter', () => {
    async function pump(f, until, frames = 100) {
        for (let i = 0; i < frames && !until(); i++) {
            f.frame(f.clock.t + 16);
            await new Promise((r) => setImmediate(r));
        }
    }

    it('resolves at the frame after the first one with no tile in flight', async () => {
        const f = fakeFrames();
        const pending = [3, 1, 0];
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: () => pending.shift() ?? 0 });
        let ms;
        w.wait(1000).then((v) => { ms = v; });
        await pump(f, () => ms !== undefined);
        // Frames at 16 (3), 32 (1), 48 (0: full), resolved on the next: 64.
        assert.equal(ms, 64);
    });

    it('without a reader the first frame is the full frame', async () => {
        const f = fakeFrames();
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: null });
        let ms;
        w.wait(1000).then((v) => { ms = v; });
        await pump(f, () => ms !== undefined);
        assert.equal(ms, 32);
    });

    it('times out as null while tiles stay in flight', async () => {
        const f = fakeFrames();
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: () => 5 });
        let ms;
        w.wait(100).then((v) => { ms = v; });
        await pump(f, () => ms !== undefined);
        assert.equal(ms, null);
    });

    it('a throwing reader rejects the wait; one wait at a time; positive timeouts only', async () => {
        const f = fakeFrames();
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: () => { throw new Error('boom'); } });
        const first = w.wait(100);
        await assert.rejects(w.wait(100), /already running/);
        f.frame(16);
        await assert.rejects(first, /boom/);
        await assert.rejects(w.wait(0), /timeout must be > 0/);
    });

    it('hands the same callback to rAF on every frame', async () => {
        const f = fakeFrames();
        const pending = [1, 1, 1, 0];
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: () => pending.shift() ?? 0 });
        let ms;
        w.wait(1000).then((v) => { ms = v; });
        await pump(f, () => ms !== undefined);
        assert.ok(f.callbacks.length >= 4);
        assert.equal(new Set(f.callbacks).size, 1);
    });
});

describe('createConsoleErrorCounter', () => {
    function fakeWindow() {
        const listeners = new Map();
        return {
            listeners,
            addEventListener(type, fn) { listeners.set(type, fn); },
            removeEventListener(type, fn) { if (listeners.get(type) === fn) listeners.delete(type); },
            fire(type) { listeners.get(type)?.(); },
        };
    }

    it('counts console.error calls, uncaught errors and unhandled rejections, and keeps printing', () => {
        const printed = [];
        const con = { error: (...a) => printed.push(a.join(' ')) };
        const original = con.error;
        const win = fakeWindow();
        const c = createConsoleErrorCounter({ console: con, target: win });
        c.start();
        con.error('tile', 404);
        win.fire('error');
        win.fire('unhandledrejection');
        assert.equal(c.stop(), 3);
        assert.deepEqual(printed, ['tile 404']);
        assert.equal(con.error, original, 'console.error restored');
        assert.equal(win.listeners.size, 0, 'listeners removed');
    });

    it('a restart counts from zero; stop without start is 0', () => {
        const con = { error: () => {} };
        const c = createConsoleErrorCounter({ console: con, target: fakeWindow() });
        assert.equal(c.stop(), 0);
        c.start();
        con.error('x');
        c.start();
        con.error('y');
        assert.equal(c.stop(), 1);
    });
});

describe('readJsHeapBytes', () => {
    it('reads Chromium\'s usedJSHeapSize and is null elsewhere', () => {
        assert.equal(readJsHeapBytes({ memory: { usedJSHeapSize: 42e6 } }), 42e6);
        assert.equal(readJsHeapBytes({}), null);
        assert.equal(readJsHeapBytes(undefined), null);
        assert.equal(readJsHeapBytes({ memory: { usedJSHeapSize: NaN } }), null);
    });
});

describe('engine providers', () => {
    it('are shared by every copy of the module (an engine bundle and the runner\'s import)', async () => {
        // A query string makes node load a second, independent instance,
        // as the Release bundle does by inlining bench.js into an engine.
        const copy = await import('./bench.js?engine-bundle');
        try {
            copy.setTextureBytesProvider(() => 1234);
            assert.equal((await sampleMemory()).textureBytes, 1234);
            setTextureBytesProvider(null);
            assert.equal((await copy.sampleMemory()).textureBytes, null);
        } finally {
            setTextureBytesProvider(null);
            setPendingTilesProvider(null);
        }
    });
});

describe('coldStartOf', () => {
    it('is the mark time for a page loaded at the bench URL', () => {
        const url = 'http://boat.local/signalk-onaplotter/history?bench=loop';
        assert.equal(coldStartOf(1830, url, url), 1830);
    });

    it('is null after an in-app navigation to the bench URL, or without a mark', () => {
        const bench = 'http://boat.local/signalk-onaplotter/history?bench=loop';
        assert.equal(coldStartOf(1830, 'http://boat.local/signalk-onaplotter/settings', bench), null);
        assert.equal(coldStartOf(null, bench, bench), null);
        assert.equal(coldStartOf(1830, null, bench), null);
    });
});

describe('stopping a run that was abandoned', () => {
    it('a frame-cost reader that throws ends the sampling and says why', () => {
        const f = fakeFrames();
        let n = 0;
        const s = createFrameSampler({ ...f, frameCost: () => { if (++n === 3) throw new Error('engine gone'); return 1; } });
        s.start(1000);
        for (let t = 0; t < 100; t += 16) f.frame(t);
        assert.equal(f.pending, 0);
        const out = s.stop();
        assert.equal(out.error, 'engine gone');
        assert.equal(out.samples.byteLength, 2 * FRAME_STRIDE * 8);
        s.start(1000);
        assert.equal(s.stop().error, null, 'a restart clears the error');
    });

    it('cancel() ends a full-frame wait with null and leaves the waiter free', async () => {
        const f = fakeFrames();
        const w = createFullFrameWaiter({ raf: f.raf, now: () => f.clock.t, pendingTiles: () => 5 });
        const first = w.wait(10_000);
        w.cancel();
        assert.equal(await first, null);
        f.frame(16);
        assert.equal(f.pending, 0, 'a frame after cancel schedules nothing');
        const second = w.wait(100);
        f.frame(32);
        w.cancel();
        assert.equal(await second, null);
    });

    it('cancel() lifts the probe\'s fingers and resolves the samples taken so far', async () => {
        const f = fakeFrames();
        const dispatched = [];
        const probe = createInputToPhotonProbe({
            dispatch: (e) => dispatched.push(e.type),
            raf: f.raf,
            now: () => f.clock.t,
            readCamera: (out) => { out.fill(0); },
        });
        const run = probe.run('pinch', 0, 0, { samples: 5 });
        probe.cancel();
        const result = await run;
        assert.equal(result.length, 5);
        assert.ok(result.every((v) => v === undefined || v === null));
        assert.deepEqual(dispatched.slice(-2), ['pointerup', 'pointerup']);
        f.frame(16);
        assert.equal(f.pending, 0);
        await probe.run('pan', 0, 0, { samples: 0 });
    });
});

describe('measureInputToPhoton', () => {
    // Runs one pan and returns the event types each target received. Every
    // pointer move changes the camera, whichever target it reaches.
    async function panOn({ hasCanvas }, t) {
        const received = { canvas: [], element: [] };
        let moves = 0;
        const target = (name) => ({
            dispatchEvent(e) {
                received[name].push(e.type);
                if (e.type === 'pointermove') moves++;
            },
        });
        const canvas = target('canvas');
        const element = {
            ...target('element'),
            querySelector: (s) => (hasCanvas && s === '.ona-gl-canvas' ? canvas : null),
            getBoundingClientRect: () => ({ left: 0, top: 0, width: 200, height: 100 }),
        };
        const globals = {
            document: { getElementById: () => element },
            window: { __onaMap: { cameraInto: (out) => out.fill(moves) } },
            PointerEvent: class { constructor(type) { this.type = type; } },
            requestAnimationFrame: (cb) => setImmediate(cb),
        };
        for (const [name, value] of Object.entries(globals)) {
            const before = Object.getOwnPropertyDescriptor(globalThis, name);
            Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
            t.after(() => {
                if (before) Object.defineProperty(globalThis, name, before);
                else delete globalThis[name];
            });
        }
        await measureInputToPhoton('map', 'pan', { samples: 1, timeoutMs: 50, settleMs: 0 });
        return received;
    }

    it('puts the finger on Engine A\'s canvas', async (t) => {
        const { canvas, element } = await panOn({ hasCanvas: true }, t);
        assert.equal(canvas[0], 'pointerdown');
        assert.equal(canvas.at(-1), 'pointerup');
        assert.deepEqual(element, []);
    });

    it('puts the finger on the map element of an engine without one', async (t) => {
        const { canvas, element } = await panOn({ hasCanvas: false }, t);
        assert.equal(element[0], 'pointerdown');
        assert.equal(element.at(-1), 'pointerup');
        assert.deepEqual(canvas, []);
    });
});
