// Tests for the radar overlay's lifecycle: teardown, pause / resume on
// page visibility, reconnect backoff, the stale watchdog timer, the
// radar pane and the canvas layer's map events.
// Run with: node --test OnaPlotter/wwwroot/js/radarLayer.test.js

import { test, after } from 'node:test';
import assert from 'node:assert/strict';

// Captures the CanvasGeoLayer definition so its map wiring can be
// driven with a fake map.
let geoLayerProps = null;
globalThis.L = {
    Layer: { extend: (props) => { geoLayerProps = props; return function () {}; } },
    latLngBounds: (sw, ne) => ({
        getNorthWest: () => ({ lat: ne[0], lng: sw[1] }),
        getSouthEast: () => ({ lat: sw[0], lng: ne[1] }),
    }),
    DomUtil: { setPosition(el, p) { el.position = p; }, setTransform() {} },
};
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
globalThis.document = {
    createElement: () => ({
        getContext: () => ({
            createImageData: (w, h) => ({ data: new Uint8ClampedArray(w * h * 4) }),
            clearRect() {},
        }),
    }),
};

const radar = await import('./radarLayer.js');
const { overlayFor } = radar._internal;
after(() => radar.tearDownAllRadarOverlays());
const map = { on() {}, off() {}, getPanes: () => ({}) };
const cfg = (id) => ({
    radarId: id, spokeDataUrl: `ws://radar/${id}`,
    spokesPerRevolution: 8, maxSpokeLength: 4, range: 1000,
});
const open = () => FakeSocket.all.filter(s => !s.closed);

test('teardown closes every spoke socket', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay({ map }, cfg('a'));
    radar.enableRadarOverlay({ map }, cfg('b'));
    assert.equal(open().length, 2);
    radar.tearDownAllRadarOverlays();
    assert.equal(open().length, 0);
    assert.equal(radar.getActiveRadarCount(), 0);
});

test('pause closes sockets without scheduling a reconnect; resume reopens', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay({ map }, cfg('a'));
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
    radar.enableRadarOverlay({ map }, cfg('a'));
    assert.equal(FakeSocket.all.length, 0);
    radar.setRadarPaused(false);
    assert.equal(open().length, 1);
    radar.tearDownAllRadarOverlays();
});

test('resume is idempotent', () => {
    FakeSocket.all = [];
    radar.enableRadarOverlay({ map }, cfg('a'));
    radar.setRadarPaused(false);
    radar.setRadarPaused(false);
    assert.equal(FakeSocket.all.length, 1);
    radar.tearDownAllRadarOverlays();
});

/** Fire a socket event the browser would raise. */
function fire(socket, type, ev = {}) {
    for (const fn of socket.listeners[type] ?? []) fn(ev);
}

test('backoff keeps doubling while sockets close without a spoke; a frame resets it', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
    FakeSocket.all = [];
    radar.enableRadarOverlay({ map }, cfg('a'));
    const rec = overlayFor('a');
    try {
        // The server accepts the upgrade, then drops the socket: an
        // `open` must not reset the ladder.
        fire(FakeSocket.all[0], 'open');
        FakeSocket.all[0].close();
        assert.equal(rec._reconnectMs, 6000, 'first retry after 3 s, next after 6 s');
        t.mock.timers.tick(3000);
        assert.equal(FakeSocket.all.length, 2);
        fire(FakeSocket.all[1], 'open');
        FakeSocket.all[1].close();
        assert.equal(rec._reconnectMs, 12000);
        t.mock.timers.tick(5999);
        assert.equal(FakeSocket.all.length, 2, 'still waiting');
        t.mock.timers.tick(1);
        assert.equal(FakeSocket.all.length, 3);

        // A frame (even an empty one) proves the stream works.
        fire(FakeSocket.all[2], 'open');
        fire(FakeSocket.all[2], 'message', { data: new ArrayBuffer(0) });
        assert.equal(rec._reconnectMs, null);
        FakeSocket.all[2].close();
        assert.equal(rec._reconnectMs, 6000, 'back at the bottom of the ladder');
    } finally {
        radar.tearDownAllRadarOverlays();
    }
});

test('the backoff is capped at 60 s', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
    FakeSocket.all = [];
    radar.enableRadarOverlay({ map }, cfg('a'));
    const rec = overlayFor('a');
    try {
        for (let i = 0; i < 8; i++) {
            FakeSocket.all.at(-1).close();
            t.mock.timers.tick(60_000);
        }
        assert.equal(rec._reconnectMs, 60_000);
    } finally {
        radar.tearDownAllRadarOverlays();
    }
});

test('the watchdog timer runs only while an overlay exists and marks a silent stream stale', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
    FakeSocket.all = [];
    const states = [];
    const host = { invokeMethodAsync: (_m, id, st) => { states.push(st); return Promise.resolve(); } };
    radar.enableRadarOverlay({ map }, { ...cfg('a'), host });
    const rec = overlayFor('a');
    fire(FakeSocket.all[0], 'open');
    // Opened long ago and silent since.
    rec._openedAt = performance.now() - 10_000;
    t.mock.timers.tick(1000);
    assert.deepEqual(states, ['connecting', 'stale']);

    radar.disableRadarOverlay('a');
    assert.deepEqual(states, ['connecting', 'stale'], 'stop reports nothing');

    // A timer leaked by the stop would make the next overlay's check
    // run twice per second.
    radar.enableRadarOverlay({ map }, cfg('b'));
    let checks = 0;
    overlayFor('b').checkStale = () => { checks++; };
    t.mock.timers.tick(1000);
    assert.equal(checks, 1);
    radar.tearDownAllRadarOverlays();
    t.mock.timers.tick(5000);
    assert.equal(checks, 1, 'none after the last overlay went');
});

test('a ring refresh that throws drops the overlay', (t) => {
    t.mock.method(console, 'warn', () => {});
    FakeSocket.all = [];
    const live = { on() {}, off() {}, getPanes: () => ({ overlayPane: {} }) };
    const states = [];
    const host = { invokeMethodAsync: (_m, _id, st) => { states.push(st); return Promise.resolve(); } };
    radar.enableRadarOverlay({ map: live }, { ...cfg('a'), host });
    // A boat fix makes the refresh build rings; the stub L has no
    // layerGroup, so the build throws.
    radar.setBoatState(10, 20, 0);
    try {
        radar.setRangeRingsConfig(true, 4);
        assert.equal(radar.getActiveRadarCount(), 0);
        assert.equal(open().length, 0, 'its socket is closed');
        assert.equal(states.at(-1), 'dropped', 'C# learns the overlay is gone');
    } finally {
        radar.setBoatState(null, null, null);
        radar.tearDownAllRadarOverlays();
    }
});

/** Leaflet map stand-in for the pane and the canvas layer. */
function fakeLeafletMap() {
    const panes = {};
    const events = [];
    return {
        panes, events,
        getPane: (name) => panes[name],
        createPane(name) {
            const pane = {
                name, style: {}, children: [],
                appendChild(el) { this.children.push(el); el.parentNode = this; },
                removeChild(el) { this.children = this.children.filter(c => c !== el); el.parentNode = null; },
            };
            panes[name] = pane;
            return pane;
        },
        on(types, fn) { events.push(...types.split(' ').map(type => ({ type, fn, on: true }))); },
        off(types, fn) { events.push(...types.split(' ').map(type => ({ type, fn, on: false }))); },
        scale: 1,
        latLngToLayerPoint(ll) {
            // Leaflet rounds layer points to whole pixels.
            const p = { x: Math.round(ll.lng * 1000 * this.scale), y: Math.round(-ll.lat * 1000 * this.scale) };
            p.subtract = (o) => ({ x: p.x - o.x, y: p.y - o.y });
            return p;
        },
    };
}

test('ensureRadarPane creates one pane between the chart overlays and the vector overlays', () => {
    const m = fakeLeafletMap();
    const pane = radar.ensureRadarPane(m);
    assert.equal(pane.name, radar.RADAR_PANE);
    assert.equal(pane.style.zIndex, '350');
    assert.ok(Number(pane.style.zIndex) > 260 && Number(pane.style.zIndex) < 400);
    assert.equal(pane.style.pointerEvents, 'none');
    assert.equal(radar.ensureRadarPane(m), pane, 'idempotent');
});

test('the canvas layer lives in the radar pane and follows pinch zoom', () => {
    const m = fakeLeafletMap();
    m._zoomAnimated = true;
    const classes = [];
    const canvas = { style: {}, classList: { add: (c) => classes.push(c) } };
    const layer = Object.create(geoLayerProps);
    layer.initialize(canvas, 10, 20, 1000);
    layer.onAdd(m);
    assert.equal(canvas.parentNode, m.panes[radar.RADAR_PANE]);
    const resets = m.events.filter(e => e.on && e.fn === layer._reset).map(e => e.type);
    // Touch zoom moves the map through `zoom` events with no zoomanim.
    assert.ok(resets.includes('zoom'), 'zoom');
    assert.ok(resets.includes('zoomend') && resets.includes('viewreset'));
    assert.ok(m.events.some(e => e.on && e.type === 'zoomanim'));
    assert.deepEqual(classes, ['leaflet-zoom-animated'], 'rides the zoom-animation transition');

    layer.onRemove(m);
    assert.equal(canvas.parentNode, null);
    const offs = m.events.filter(e => !e.on && e.fn === layer._reset).map(e => e.type);
    assert.deepEqual(offs.sort(), resets.sort(), 'every reset event unregistered');
});

test('the canvas layer writes its size only when range or zoom changed', () => {
    const m = fakeLeafletMap();
    const writes = [];
    const style = new Proxy({}, { set(o, k, v) { if (k === 'width' || k === 'height') writes.push(k); o[k] = v; return true; } });
    const canvas = { style, classList: { add() {} } };
    const layer = Object.create(geoLayerProps);
    layer.initialize(canvas, 10, 20, 1000);
    layer.onAdd(m);
    assert.deepEqual(writes, ['width', 'height']);
    const first = canvas.position;

    // Same range, moved anchor: position only.
    layer.updateAnchor(10, 20.001, 1000);
    assert.deepEqual(writes, ['width', 'height']);
    assert.notDeepEqual(canvas.position, first);

    // A new range resizes; so does a zoom step.
    layer.updateAnchor(10.001, 20, 2000);
    assert.deepEqual(writes, ['width', 'height', 'width', 'height']);
    m.scale = 2;
    layer._reset();
    assert.equal(writes.length, 6);
});
