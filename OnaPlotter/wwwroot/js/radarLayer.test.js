// Tests for the radar overlay's lifecycle in radarLayer.js: teardown,
// pause / resume on page visibility, the watchdog timer and a failing
// map host. A fake map host stands in for the chart, so no Leaflet is
// loaded; the Leaflet host has its own suite (radarHost.leaflet.test.js)
// and the socket policy (backoff, stale, 1008) is pinned in
// __tests__/radarSpokeSocket.test.mjs.
// Run with: node --test OnaPlotter/wwwroot/js/radarLayer.test.js

import { test, after } from 'node:test';
import assert from 'node:assert/strict';

// Reposition frames are never run here; the paint suite covers them.
globalThis.requestAnimationFrame = () => 0;

class FakeSocket {
    static all = [];
    constructor(url) {
        this.url = url;
        this.closed = false;
        this.listeners = {};
        FakeSocket.all.push(this);
    }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    close() {
        this.closed = true;
        // The browser's CloseEvent for a client close without a code.
        for (const fn of this.listeners.close ?? []) fn({ code: 1005, reason: '' });
    }
}
globalThis.WebSocket = FakeSocket;
// Every socket close logs a line (covered in the paint suite); keep it
// out of this suite's output. Any other info passes through.
const printInfo = console.info;
console.info = (...args) => {
    if (args[0] !== '[radar] spoke socket closed') printInfo.apply(console, args);
};
// noContext: getContext('2d') answers null, as iOS does under canvas
// memory pressure.
const canvasStub = { noContext: false };
globalThis.document = {
    createElement: () => ({
        getContext: () => (canvasStub.noContext ? null : {
            createImageData: (w, h) => ({ data: new Uint8ClampedArray(w * h * 4) }),
            clearRect() {},
        }),
    }),
};

const radar = await import('./radarLayer.js');
const { overlayFor } = radar._internal;
after(() => radar.tearDownAllRadarOverlays());

/** Map host (see radarHost.leaflet.js) recording its calls. */
function fakeMapHost(overrides = {}) {
    const calls = [];
    const record = (name) => (...args) => { calls.push([name, ...args]); };
    return {
        calls,
        attach: record('attach'),
        updateAnchor: record('updateAnchor'),
        setRings: record('setRings'),
        moveRings: record('moveRings'),
        detach: record('detach'),
        dispose: record('dispose'),
        isAlive: () => true,
        isZooming: () => false,
        onZoomEnd: () => () => {},
        metresPerPixel: () => 1,
        ...overrides,
    };
}
const deps = () => ({ mapHost: fakeMapHost() });
const cfg = (id) => ({
    radarId: id, spokeDataUrl: `ws://radar/${id}`,
    spokesPerRevolution: 8, maxSpokeLength: 4, range: 1000,
});
const open = () => FakeSocket.all.filter(s => !s.closed);

test('teardown closes every spoke socket and disposes every map host', () => {
    FakeSocket.all = [];
    const a = deps();
    const b = deps();
    radar.enableRadarOverlay(a, cfg('a'));
    radar.enableRadarOverlay(b, cfg('b'));
    assert.equal(open().length, 2);
    radar.tearDownAllRadarOverlays();
    assert.equal(open().length, 0);
    assert.equal(radar._internal.activeRadarCount(), 0);
    for (const host of [a.mapHost, b.mapHost]) {
        assert.deepEqual(host.calls.filter(c => c[0] === 'dispose'), [['dispose']]);
    }
});

test('a second start for the same id keeps the first overlay and leaves the new host unused', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay(deps(), cfg('a'));
    const first = overlayFor('a');
    const unused = deps();
    assert.equal(radar.enableRadarOverlay(unused, cfg('a')), true);
    assert.equal(overlayFor('a'), first);
    assert.equal(FakeSocket.all.length, 1);
    assert.deepEqual(unused.mapHost.calls, []);
    radar.tearDownAllRadarOverlays();
});

test('pause closes sockets without scheduling a reconnect; resume reopens', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay(deps(), cfg('a'));
    radar.setRadarPaused(true);
    assert.equal(open().length, 0);
    assert.equal(FakeSocket.all.length, 1, 'no reconnect while paused');
    radar.setRadarPaused(false);
    assert.equal(open().length, 1);
    assert.equal(FakeSocket.all.length, 2);
    radar.tearDownAllRadarOverlays();
});

test('an overlay enabled while hidden waits for resume', () => {
    FakeSocket.all = [];
    radar.setRadarPaused(true);
    radar.enableRadarOverlay(deps(), cfg('a'));
    assert.equal(FakeSocket.all.length, 0);
    radar.setRadarPaused(false);
    assert.equal(open().length, 1);
    radar.tearDownAllRadarOverlays();
});

test('resume is idempotent', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay(deps(), cfg('a'));
    radar.setRadarPaused(false);
    radar.setRadarPaused(false);
    assert.equal(FakeSocket.all.length, 1);
    radar.tearDownAllRadarOverlays();
});

/** Fire a socket event the browser would raise. */
function fire(socket, type, ev = {}) {
    for (const fn of socket.listeners[type] ?? []) fn(ev);
}

test('the watchdog timer runs only while an overlay exists and marks a silent stream stale', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
    FakeSocket.all = [];
    const states = [];
    const host = { invokeMethodAsync: (_m, id, st) => { states.push(st); return Promise.resolve(); } };
    radar.enableRadarOverlay(deps(), { ...cfg('a'), host });
    const rec = overlayFor('a');
    fire(FakeSocket.all[0], 'open');
    // Opened long ago and silent since.
    rec.socket._openedAt = performance.now() - 10_000;
    t.mock.timers.tick(1000);
    assert.deepEqual(states, ['connecting', 'stale']);

    radar.disableRadarOverlay('a');
    assert.deepEqual(states, ['connecting', 'stale'], 'stop reports nothing');

    // A timer leaked by the stop would make the next overlay's check
    // run twice per second.
    radar.enableRadarOverlay(deps(), cfg('b'));
    let checks = 0;
    overlayFor('b').socket.checkStale = () => { checks++; };
    t.mock.timers.tick(1000);
    assert.equal(checks, 1);
    radar.tearDownAllRadarOverlays();
    t.mock.timers.tick(5000);
    assert.equal(checks, 1, 'none after the last overlay went');
});

test('a ring refresh that throws drops the overlay', (t) => {
    t.mock.method(console, 'warn', () => {});
    FakeSocket.all = [];
    const states = [];
    const host = { invokeMethodAsync: (_m, _id, st) => { states.push(st); return Promise.resolve(); } };
    const failing = { mapHost: fakeMapHost({ setRings() { throw new Error('dead map'); } }) };
    radar.enableRadarOverlay(failing, { ...cfg('a'), host });
    // A boat fix makes the refresh build rings, which throws.
    radar.setBoatState(10, 20, 0);
    try {
        radar.setRangeRingsConfig(true, 4);
        assert.equal(radar._internal.activeRadarCount(), 0);
        assert.equal(open().length, 0, 'its socket is closed');
        assert.equal(states.at(-1), 'dropped', 'C# learns the overlay is gone');
    } finally {
        radar.setBoatState(null, null, null);
        radar.tearDownAllRadarOverlays();
    }
});

test('a ring refresh skips overlays whose map is gone', () => {
    FakeSocket.all = [];
    const dead = fakeMapHost({ isAlive: () => false });
    radar.enableRadarOverlay({ mapHost: dead }, cfg('a'));
    radar.setBoatState(10, 20, 0);
    try {
        const before = dead.calls.length;
        radar.setRangeRingsConfig(true, 3);
        radar.setRadarRingColor('#123456');
        assert.equal(dead.calls.length, before, 'nothing asked of a dead map');
        assert.equal(radar._internal.activeRadarCount(), 1, 'kept for the teardown');
    } finally {
        radar.setRadarRingColor('#94a3b8');
        radar.setBoatState(null, null, null);
        radar.tearDownAllRadarOverlays();
    }
});

test('ring specs carry even fractions of the range, the outer one active, and the ring colour', () => {
    FakeSocket.all = [];
    const d = deps();
    radar.setBoatState(10, 20, 0);
    radar.enableRadarOverlay(d, cfg('a'));
    try {
        radar.setRangeRingsConfig(true, 3);
        const specs = d.mapHost.calls.filter(c => c[0] === 'setRings').map(c => c[1]);
        assert.deepEqual(specs.at(-1), {
            lat: 10, lon: 20, color: '#94a3b8',
            rings: [
                { radiusM: 1000 / 3, active: false },
                { radiusM: 2000 / 3, active: false },
                { radiusM: 1000, active: true },
            ],
        });
        assert.equal(specs.at(-2), null, 'the old rings go first');

        radar.setRangeRingsConfig(false, 3);
        assert.deepEqual(d.mapHost.calls.at(-1), ['setRings', null], 'disabled: removed, none built');
        // Out-of-range counts clamp to 1..8; garbage falls back to 4.
        for (const [count, n] of [[0, 1], [-5, 1], [99, 8], ['x', 4], [2.6, 3]]) {
            radar.setRangeRingsConfig(true, count);
            assert.equal(d.mapHost.calls.at(-1)[1].rings.length, n, String(count));
        }
    } finally {
        radar.setRangeRingsConfig(true, 4);
        radar.setBoatState(null, null, null);
        radar.tearDownAllRadarOverlays();
    }
});

test('an overlay that cannot get a canvas context throws and leaves a passed-in host alone', () => {
    FakeSocket.all = [];
    const d = deps();
    canvasStub.noContext = true;
    try {
        assert.throws(() => radar.enableRadarOverlay(d, cfg('a')), TypeError);
    } finally {
        canvasStub.noContext = false;
    }
    assert.equal(radar._internal.activeRadarCount(), 0);
    assert.equal(FakeSocket.all.length, 0, 'no socket opened');
    assert.deepEqual(d.mapHost.calls, [], 'the host stays its owner\'s');
});

test('destroy runs every teardown step even when one throws, in order', () => {
    FakeSocket.all = [];
    const order = [];
    const d = { mapHost: fakeMapHost({ dispose() { order.push('host'); throw new Error('host gone'); } }) };
    radar.enableRadarOverlay(d, cfg('a'));
    const rec = overlayFor('a');
    const socketDestroy = rec.socket.destroy.bind(rec.socket);
    rec.socket.destroy = () => { order.push('socket'); socketDestroy(); throw new Error('socket gone'); };
    const painterDispose = rec.painter.dispose.bind(rec.painter);
    rec.painter.dispose = () => { order.push('painter'); painterDispose(); };

    assert.throws(() => radar.disableRadarOverlay('a'), /gone/);
    assert.deepEqual(order, ['socket', 'host', 'painter']);
    assert.equal(rec.painter.canvas, null, 'pixel buffers dropped');
    assert.equal(rec.canvasAttached, false);
    radar.tearDownAllRadarOverlays();
});
