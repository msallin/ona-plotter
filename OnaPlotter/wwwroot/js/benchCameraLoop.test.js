// Tests for benchCameraLoop.js (the bench's scripted camera replay).
// Run with: node --test OnaPlotter/wwwroot/js/benchCameraLoop.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import {
    CAMERA_TABLE_STRIDE, cameraEntryAt, tableFromBytes, createCameraLoop,
    startCameraLoop, stopCameraLoop, setBenchCamera,
} from './benchCameraLoop.js';

// Manual rAF: callbacks queue until frame(ts) runs them.
function fakeFrames() {
    let queue = [];
    let next = 1;
    const callbacks = [];
    return {
        callbacks,
        raf(cb) { const h = next++; callbacks.push(cb); queue.push({ h, cb }); return h; },
        cancelRaf(h) { queue = queue.filter((q) => q.h !== h); },
        frame(ts) { const run = queue; queue = []; for (const q of run) q.cb(ts); },
        get pending() { return queue.length; },
    };
}

// Table of `n` cameras whose fields encode the entry index:
// [i, 100 + i, 13 + i / 10, i * 10].
function table(n) {
    const t = new Float64Array(n * CAMERA_TABLE_STRIDE);
    for (let i = 0; i < n; i++) t.set([i, 100 + i, 13 + i / 10, i * 10], i * CAMERA_TABLE_STRIDE);
    return t;
}

describe('cameraEntryAt', () => {
    it('is floor((elapsed mod period) / step)', () => {
        const cases = [[0, 0], [3.9, 0], [4, 1], [5, 1], [11.9, 2], [12, 0], [25, 0], [27.5, 0], [29, 1]];
        for (const [elapsed, entry] of cases) {
            assert.equal(cameraEntryAt(elapsed, 4, 3), entry, `elapsed ${elapsed}`);
        }
    });

    it('never runs past the last entry, and a clock that steps back reads entry 0', () => {
        // 0.3 * 3 / 0.1 lands a hair under 9 in floating point.
        assert.ok(cameraEntryAt(0.3 * 3 - 1e-15, 0.1, 9) <= 8);
        assert.equal(cameraEntryAt(-5, 4, 3), 0);
    });
});

describe('tableFromBytes', () => {
    it('reads doubles from bytes at any offset (copying out of an unaligned view)', () => {
        const src = new Float64Array([43.2, -7.6, 13, 0, 43.2, -7.59, 13.5, 90]);
        const raw = new Uint8Array(src.byteLength + 3);
        raw.set(new Uint8Array(src.buffer), 3);
        const view = new Uint8Array(raw.buffer, 3, src.byteLength);
        assert.deepEqual([...tableFromBytes(view)], [...src]);
    });

    it('refuses anything but whole cameras', () => {
        assert.throws(() => tableFromBytes(new Uint8Array(0)), /whole number of cameras/);
        assert.throws(() => tableFromBytes(new Uint8Array(24)), /whole number of cameras/);
        assert.throws(() => tableFromBytes([1, 2, 3]), /must be bytes/);
    });
});

// A loop over a fake rAF; `bearing` is what the engine's cameraInto
// would report.
function makeLoop(f, setCamera = () => {}, { bearing = 0, ends = [] } = {}) {
    return createCameraLoop({
        raf: f.raf, cancelRaf: f.cancelRaf, setCamera,
        endCamera: () => ends.push('end'),
        readBearing: () => bearing,
    });
}

describe('createCameraLoop', () => {
    it('applies the entry for each frame\'s time since the loop\'s first frame', () => {
        const f = fakeFrames();
        const applied = [];
        const loop = makeLoop(f, (...c) => applied.push(c));
        loop.start(table(3), 4);
        // First frame at 1000 is t0; 1005 -> entry 1; 1013 -> 13 mod 12 = 1 -> entry 0.
        f.frame(1000);
        f.frame(1005);
        f.frame(1013);
        assert.deepEqual(applied, [[0, 100, 13, 0], [1, 101, 13.1, 10], [0, 100, 13, 0]]);
        assert.deepEqual(loop.stop(), { frames: 3, turned: null, error: null });
    });

    it('a dropped frame skips ahead instead of slowing the script down', () => {
        const f = fakeFrames();
        const lat = [];
        const loop = makeLoop(f, (a) => lat.push(a));
        loop.start(table(10), 4);
        f.frame(0);
        f.frame(33);
        assert.deepEqual(lat, [0, 8]);
        loop.stop();
    });

    it('hands the same callback to rAF on every frame and stops requesting after stop()', () => {
        const f = fakeFrames();
        const loop = makeLoop(f);
        loop.start(table(2), 4);
        for (let t = 0; t < 100; t += 16) f.frame(t);
        assert.equal(new Set(f.callbacks).size, 1);
        assert.equal(loop.running, true);
        loop.stop();
        assert.equal(f.pending, 0);
        assert.equal(loop.running, false);
        assert.equal(loop.stop().frames, 0, 'a second stop drove nothing');
    });

    it('stop() ends the gesture once, and only for a run that started', () => {
        const f = fakeFrames();
        const ends = [];
        const loop = makeLoop(f, () => {}, { ends });
        loop.stop();
        assert.deepEqual(ends, []);
        loop.start(table(2), 4);
        f.frame(0);
        loop.stop();
        loop.stop();
        assert.deepEqual(ends, ['end']);
    });

    it('a restart starts the script over from its own first frame', () => {
        const f = fakeFrames();
        const lat = [];
        const loop = makeLoop(f, (a) => lat.push(a));
        loop.start(table(10), 4);
        f.frame(0);
        f.frame(8);
        loop.start(table(10), 4);
        f.frame(500);
        assert.deepEqual(lat, [0, 2, 0]);
        assert.equal(f.pending, 1, 'one frame requested, not two');
        loop.stop();
    });

    it('records whether the engine turned, read once when the table bearing reaches 90', () => {
        // Entries 0..9 carry bearings 0, 10, ..., 90.
        for (const [bearing, turned] of [[90, true], [0, false]]) {
            const f = fakeFrames();
            let reads = 0;
            const loop = createCameraLoop({
                raf: f.raf, cancelRaf: f.cancelRaf, setCamera: () => {}, endCamera: () => {},
                readBearing: () => { reads++; return bearing; },
            });
            loop.start(table(10), 4);
            for (let t = 0; t <= 80; t += 4) f.frame(t);
            assert.equal(loop.stop().turned, turned);
            assert.equal(reads, 1);
        }
    });

    it('a setCamera that throws ends the loop on that frame and says why', () => {
        const f = fakeFrames();
        let calls = 0;
        const loop = makeLoop(f, () => { if (++calls === 2) throw new Error('map gone'); });
        loop.start(table(4), 4);
        f.frame(0);
        f.frame(4);
        f.frame(8);
        assert.equal(f.pending, 0);
        assert.deepEqual(loop.stop(), { frames: 1, turned: null, error: 'map gone' });
    });

    it('refuses a step that is not positive or a table that is not whole cameras', () => {
        const f = fakeFrames();
        const loop = makeLoop(f);
        assert.throws(() => loop.start(table(2), 0), /step must be > 0/);
        assert.throws(() => loop.start(new Float64Array(3), 4), /whole cameras/);
        assert.throws(() => loop.start([0, 0, 13, 0], 4), /whole cameras/);
        assert.equal(f.pending, 0);
    });
});

describe('browser bindings', () => {
    afterEach(() => {
        stopCameraLoop();
        delete globalThis.__onaMap;
        delete globalThis.requestAnimationFrame;
        delete globalThis.cancelAnimationFrame;
    });

    it('refuse to run on a map without setCamera and endCamera', () => {
        globalThis.__onaMap = { cameraInto() {}, setCamera() {} };
        assert.throws(() => startCameraLoop(new Uint8Array(table(1).buffer), 4), /setCamera \/ endCamera are not installed/);
        assert.throws(() => setBenchCamera(43.2, -7.6, 13, 0), /not installed/);
    });

    it('drive window.__onaMap from the table bytes; a jump is a settled one-step gesture', () => {
        const f = fakeFrames();
        globalThis.requestAnimationFrame = f.raf;
        globalThis.cancelAnimationFrame = f.cancelRaf;
        const seen = [];
        globalThis.__onaMap = {
            setCamera: (...c) => seen.push(c),
            endCamera: () => seen.push('end'),
            cameraInto: (out) => { out[3] = 0; },
        };
        startCameraLoop(new Uint8Array(table(2).buffer), 4);
        f.frame(0);
        f.frame(4);
        assert.deepEqual(seen, [[0, 100, 13, 0], [1, 101, 13.1, 10]]);
        assert.equal(stopCameraLoop().frames, 2);
        assert.equal(seen.at(-1), 'end');
        setBenchCamera(1, 2, 3, 4);
        assert.deepEqual(seen.slice(-2), [[1, 2, 3, 4], 'end']);
    });
});
