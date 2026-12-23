// Tests for the radar overlay's spoke painting: per-spoke range
// scaling, cell reduction, sweep stamps, sub-rays, sparse fill, range
// changes, centre, angle validation, palette, antenna anchor, the
// heading policy and the stream states reported to C#.
// Spokes go through the real protobuf decoder over a fake socket and
// land in a real ImageData-shaped buffer; a fake map host stands in for
// the chart, so no Leaflet is loaded.
// Run with: node --test OnaPlotter/wwwroot/js/radarLayer.paint.test.js

import { test, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';

// --- Map host / DOM / socket stubs --------------------------------------

// Records what every overlay's map host was asked to show, across the
// overlays of a test: each attach and updateAnchor (anchors), each
// attached canvas (canvases) and each ring set (ringSets; moveRings
// recentres the newest of that host's sets).
const mapRecords = { anchors: [], canvases: [], ringSets: [] };
// Metres per screen pixel at zoom 15 (Web Mercator, 256 px tiles):
// ~4.7 m at latitude 10.
const metresPerPixelZoom15 = (lat) => 40_075_016.686 / 256 * Math.cos(lat * Math.PI / 180) / 2 ** 15;
/** A map host (see radarHost.leaflet.js) that records into mapRecords. */
function fakeMapHost(overrides = {}) {
    let canvas = null;
    let rings = null;
    const host = {
        zooming: false,
        disposed: false,
        attach(el, lat, lon, range) {
            canvas = { el, removed: false };
            mapRecords.canvases.push(canvas);
            mapRecords.anchors.push({ lat, lon, range });
        },
        updateAnchor(lat, lon, range) { mapRecords.anchors.push({ lat, lon, range }); },
        setRings(spec) {
            if (rings) rings.removed = true;
            rings = null;
            if (!spec) return;
            rings = { latlng: [spec.lat, spec.lon], color: spec.color, rings: spec.rings, removed: false };
            mapRecords.ringSets.push(rings);
        },
        // As the Leaflet host: no rings, nothing to move.
        moveRings(lat, lon) {
            if (!rings) return;
            rings.latlng = [lat, lon];
        },
        detach() {
            if (canvas) canvas.removed = true;
            canvas = null;
            host.setRings(null);
        },
        dispose() { host.detach(); host.disposed = true; },
        isAlive: () => true,
        isZooming: () => host.zooming,
        // The overlay's zoom-end listener; endZoom(zoom) changes the
        // pixel size and fires it, as the Leaflet host does on zoomend.
        zoomEnd: null,
        onZoomEnd(fn) {
            host.zoomEnd = fn;
            return () => { if (host.zoomEnd === fn) host.zoomEnd = null; };
        },
        metresPerPixel: metresPerPixelZoom15,
        ...overrides,
    };
    return host;
}
globalThis.requestAnimationFrame = (fn) => { fn(); return 0; };

const contexts = [];
globalThis.document = {
    createElement: () => ({
        style: {},
        // The classes added to the canvas, in order.
        classes: [],
        get classList() { return { add: (c) => this.classes.push(c) }; },
        getContext: () => {
            // `screen` mirrors what the browser would show: only
            // putImageData's dirty rect and clearRect reach it.
            const ctx = {
                createImageData: (w, h) => {
                    ctx.img = { data: new Uint8ClampedArray(w * h * 4), width: w, height: h };
                    ctx.screen = new Uint8ClampedArray(w * h * 4);
                    return ctx.img;
                },
                clearRect(x, y, w, h) {
                    for (let yy = y; yy < y + h; yy++) {
                        ctx.screen.fill(0, (yy * ctx.img.width + x) * 4, (yy * ctx.img.width + x + w) * 4);
                    }
                },
                // The dirty rect (x, y, w, h) of `img` lands offset by
                // (dx, dy) on the canvas, as in the browser.
                putImageData(img, dx, dy, x, y, w, h) {
                    for (let yy = y; yy < y + h; yy++) {
                        const from = (yy * img.width + x) * 4;
                        const to = ((yy + dy) * ctx.img.width + x + dx) * 4;
                        ctx.screen.set(img.data.subarray(from, from + w * 4), to);
                    }
                },
            };
            contexts.push(ctx);
            return ctx;
        },
    }),
};

const sockets = [];
class FakeSocket {
    constructor(url) { this.url = url; this.listeners = {}; sockets.push(this); }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    close() { this.closed = true; }
}
globalThis.WebSocket = FakeSocket;

const radar = await import('./radarLayer.js');
const { overlayFor, ANTENNA_REPOSITION_MIN_MS } = radar._internal;
const { pixelPriority } = await import('./radarPaint.js');
const { STALE_MS, DEAD_SOCKET_MS, THROUGHPUT_REOPEN_MS } = await import('./radarSpokeSocket.js');

// --- Spoke encoding (RadarMessage.spokes = field 2) ---------------------

function varint(n, out) {
    while (n > 127) { out.push((n & 127) | 128); n >>>= 7; }
    out.push(n);
}
function double(v, out) {
    const b = new Uint8Array(new Float64Array([v]).buffer);
    out.push(...b);
}
/** @param {{angle:number, range:number, data:number[], bearing?:number, lat?:number, lon?:number}} s */
function encodeSpoke(s) {
    const b = [0x08];
    varint(s.angle, b);
    if (s.bearing != null) { b.push(0x10); varint(s.bearing, b); }
    b.push(0x18); varint(s.range, b);
    b.push(0x2a); varint(s.data.length, b); b.push(...s.data);
    if (s.lat != null) { b.push(0x31); double(s.lat, b); }
    if (s.lon != null) { b.push(0x39); double(s.lon, b); }
    const out = [0x12];
    varint(b.length, out);
    out.push(...b);
    return out;
}
function sendOn(socket, ...spokes) {
    const bytes = new Uint8Array(spokes.flatMap(encodeSpoke));
    for (const fn of socket.listeners.message) fn({ data: bytes.buffer });
}
function send(...spokes) { sendOn(sockets.at(-1), ...spokes); }
/** Deliver raw frame bytes on the newest socket. */
function sendBytes(bytes) {
    for (const fn of sockets.at(-1).listeners.message) fn({ data: bytes.buffer });
}
/** Fire a socket event the browser would raise (open / close). */
function fire(socket, type, ev = {}) {
    for (const fn of socket.listeners[type] ?? []) fn(ev);
}

// Every socket close (info), silent-socket replacement and slow-link
// drop (warn) logs a line; collect those for the diagnostics tests
// instead of printing them. Any other console output passes through.
const socketLogs = [];
const SOCKET_LOG = /^\[radar\] (spoke socket closed|replacing silent spoke socket|server dropped the spoke stream)/;
for (const level of ['info', 'warn']) {
    const print = console[level];
    console[level] = (...args) => {
        if (SOCKET_LOG.test(String(args[0]))) {
            socketLogs.push({ level, args });
            return;
        }
        print.apply(console, args);
    };
}

/** DotNetObjectReference stand-in recording OnSpokeStreamState calls. */
function fakeHost() {
    const states = [];
    return {
        states,
        invokeMethodAsync(method, radarId, state) {
            // No assert here: the overlay swallows host exceptions.
            states.push(method === 'OnSpokeStreamState' ? `${radarId}:${state}` : `wrong method ${method}`);
            return Promise.resolve();
        },
    };
}
const fullEcho = (len) => new Array(len).fill(4);
const cells = (len, entries = {}) => {
    const d = new Array(len).fill(0);
    for (const [i, v] of Object.entries(entries)) d[Number(i)] = v;
    return d;
};

// --- Legend: 0 none, 1-2 weak blue, 3 green, 4 red, 5 border, 6 doppler, 7 history

const RED = 0xff0000ff;     // little-endian RGBA word of #ff0000ff
const WHITE = 0xffffffff;
const legend = {
    mediumReturn: 3,
    pixels: [
        { type: 'normal', color: '#00000000' },
        { type: 'normal', color: '#0000ffff' },
        { type: 'normal', color: '#0000c0ff' },
        { type: 'normal', color: '#00ff00ff' },
        { type: 'normal', color: '#ff0000ff' },
        { type: 'targetBorder', color: '#ffffffff' },
        { type: 'dopplerApproaching', color: '#ff00ffff' },
        { type: 'history', color: '#808080ff' },
    ],
};

let nextId = 0;
function start(extra = {}, hostOverrides = {}) {
    const radarId = `r${nextId++}`;
    const mapHost = fakeMapHost(hostOverrides);
    radar.enableRadarOverlay({ mapHost }, {
        radarId, spokeDataUrl: 'ws://radar', spokesPerRevolution: 64,
        maxSpokeLength: 16, range: 1000, legend, ...extra,
    });
    const ctx = contexts.at(-1);
    const rec = overlayFor(radarId);
    const screenLit = () => ctx.screen.some((v, i) => i % 4 === 3 && v !== 0);
    const word = (x, y) => (ctx.img.data[(y * ctx.img.width + x) * 4]
        | (ctx.img.data[(y * ctx.img.width + x) * 4 + 1] << 8)
        | (ctx.img.data[(y * ctx.img.width + x) * 4 + 2] << 16)
        | (ctx.img.data[(y * ctx.img.width + x) * 4 + 3] << 24)) >>> 0;
    const lit = (x, y) => ctx.img.data[(y * ctx.img.width + x) * 4 + 3] !== 0;
    const litCount = () => {
        let n = 0;
        for (let i = 3; i < ctx.img.data.length; i += 4) if (ctx.img.data[i]) n++;
        return n;
    };
    return { radarId, rec, ctx, word, lit, litCount, screenLit, mapHost, socket: sockets.at(-1) };
}

beforeEach(() => {
    radar.tearDownAllRadarOverlays();
    radar.setRadarClutterFilter(false);
    radar.setRangeRingsConfig(true, 4);
    radar.setBoatState(null, null, 0);
    radar.setRadarBearingCorrection(0);
    radar.setRadarUseWireBearing(false);
    mapRecords.anchors.length = 0;
    mapRecords.canvases.length = 0;
    mapRecords.ringSets.length = 0;
    socketLogs.length = 0;
});

after(() => radar.tearDownAllRadarOverlays());

// Geometry used by most cases: 64 spokes, maxSpokeLength 16 -> an 8 px
// canvas, radius 4 px, centre (4, 4). 64 spokes >= the 25 px
// circumference, so each spoke paints one ray. Angle 16 = east,
// 48 = west, 0 = north, 32 = south (heading 0).

test('short spoke paints its last cell at the canvas edge for its range', () => {
    // A provider sending 8 of 16 cells at 1000 m: the echo in the last
    // cell is at 1000 m, the canvas edge, not at 8/16 of it.
    const o = start();
    send({ angle: 16, range: 1000, data: cells(8, { 7: 4 }) });
    assert.equal(o.lit(7, 4), true, 'last cell at the east edge');
    assert.equal(o.litCount(), 1);

    // A full-length spoke at the same range puts its last cell at the
    // same radius (west edge pixel 0 mirrors east pixel 7).
    send({ angle: 48, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(0, 4), true);
});

test('cells sharing a pixel reduce by priority, so small echoes survive', () => {
    // 64 spokes, 32 cells -> 16 px canvas, radius 8, 4 cells per pixel.
    const o = start({ maxSpokeLength: 32 });
    send({
        angle: 16, range: 1000,
        data: cells(32, {
            4: 4, 5: 4, 6: 4,             // 3-cell echo, cell 7 empty
            8: 1, 9: 4, 10: 2,            // weak, strong, weak
            12: 4, 13: 5, 14: 4,          // target border inside a return
            16: 7, 17: 1,                 // history loses to a live return
        }),
    });
    assert.equal(o.word(9, 8), RED, '3-cell echo lights its pixel');
    assert.equal(o.word(10, 8), RED, 'strongest normal wins');
    assert.equal(o.word(11, 8), WHITE, 'target border wins');
    assert.equal(o.word(12, 8), 0xffff0000 >>> 0, 'weak live return beats history');
});

test('a zero spoke in the same sweep keeps the echo; the next sweep clears it', () => {
    const o = start({ maxSpokeLength: 32 });
    send({ angle: 16, range: 1000, data: cells(32, Object.fromEntries([...Array(32).keys()].map(i => [i, 4]))) });
    assert.equal(o.lit(8, 8), true);
    assert.equal(o.lit(9, 8), true);
    // Angle 17 shares the two innermost pixels with angle 16.
    send({ angle: 17, range: 1000, data: cells(32) });
    assert.equal(o.lit(8, 8), true, 'same-sweep neighbour does not erase');
    assert.equal(o.lit(9, 8), true);
    // The wire angle wraps (60 -> 16): a new revolution, zeros clear.
    send({ angle: 60, range: 1000, data: cells(32) });
    send({ angle: 16, range: 1000, data: cells(32) });
    assert.equal(o.litCount(), 0);
});

// Sparse geometry: 1024 spokes, 512 cells -> 256 px canvas, radius 128;
// neighbouring spokes are 0.8 px apart at the rim and the gap cap is
// 1024 / 32 = 32 spokes.
/** Lit pixel within one pixel of spoke `index` at the rim. */
function litAtRim(o, index) {
    const theta = index * 2 * Math.PI / 1024 - Math.PI / 2;
    const x = Math.floor(128 + 127.5 * Math.cos(theta));
    const y = Math.floor(128 + 127.5 * Math.sin(theta));
    for (let dy = -1; dy <= 1; dy++) {
        for (let dx = -1; dx <= 1; dx++) {
            const px = x + dx, py = y + dy;
            if (px >= 0 && py >= 0 && px < 256 && py < 256 && o.lit(px, py)) return true;
        }
    }
    return false;
}

test('sparse radar fills the gap between two spokes', () => {
    const o = start({ spokesPerRevolution: 1024, maxSpokeLength: 512, hasSparseSpokes: true });
    send({ angle: 0, range: 1000, data: fullEcho(512) }, { angle: 8, range: 1000, data: fullEcho(512) });
    for (const i of [0, 2, 4, 6, 8]) assert.equal(litAtRim(o, i), true, `index ${i}`);
    assert.equal(litAtRim(o, 12), false);
});

test('sparse fill skips a gap of 1/32 revolution or more', () => {
    const o = start({ spokesPerRevolution: 1024, maxSpokeLength: 512, hasSparseSpokes: true });
    send({ angle: 0, range: 1000, data: fullEcho(512) }, { angle: 32, range: 1000, data: fullEcho(512) });
    assert.equal(litAtRim(o, 16), false);
    send({ angle: 33, range: 1000, data: fullEcho(512) }, { angle: 64, range: 1000, data: fullEcho(512) });
    assert.equal(litAtRim(o, 48), true, 'a 31-spoke gap is filled');
});

test('sparse fill bridges the wrap from the last spoke to spoke 0', () => {
    const o = start({ spokesPerRevolution: 1024, maxSpokeLength: 512, hasSparseSpokes: true });
    send({ angle: 1020, range: 1000, data: fullEcho(512) }, { angle: 4, range: 1000, data: fullEcho(512) });
    assert.equal(litAtRim(o, 0), true);
});

test('a dense radar never fills', () => {
    const o = start({ spokesPerRevolution: 1024, maxSpokeLength: 512 });
    send({ angle: 0, range: 1000, data: fullEcho(512) }, { angle: 8, range: 1000, data: fullEcho(512) });
    assert.equal(litAtRim(o, 4), false);
});

test('a coarse radar paints sub-rays: a full sweep leaves no hole', () => {
    // 64 spokes on a 64 px canvas (radius 32, circumference ~201 px):
    // one ray per spoke would comb the outer rings.
    const o = start({ maxSpokeLength: 128 });
    for (let a = 0; a < 64; a++) send({ angle: a, range: 1000, data: fullEcho(128) });
    const holes = [];
    for (let y = 0; y < 64; y++) {
        for (let x = 0; x < 64; x++) {
            if (Math.hypot(x + 0.5 - 32, y + 0.5 - 32) <= 31 && !o.lit(x, y)) holes.push([x, y]);
        }
    }
    assert.deepEqual(holes, []);
});

test('a wire range change mid-batch clears, rescales and redraws the rings', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    const groupsBefore = mapRecords.ringSets.length;
    send(
        { angle: 16, range: 1000, data: cells(16, { 15: 4 }) },
        { angle: 48, range: 2000, data: cells(16, { 15: 4 }) },
    );
    assert.equal(o.rec.range, 2000);
    assert.equal(o.rec.wireRange, 2000);
    assert.equal(o.lit(7, 4), false, 'the old-scale echo is cleared');
    assert.equal(o.lit(0, 4), true, 'the later spoke paints at the new scale');
    assert.equal(mapRecords.ringSets.length, groupsBefore + 1, 'rings rebuilt once');
    const outer = mapRecords.ringSets.at(-1).rings.at(-1);
    assert.deepEqual(outer, { radiusM: 2000, active: true }, 'outer ring = wire range');
    assert.equal(mapRecords.anchors.at(-1).range, 2000);
});

test('the control range sizes the canvas only until a wire range is known', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    radar.setRadarRange(o.radarId, 1500);
    assert.equal(o.rec.range, 1500, 'honoured before the first spoke');
    assert.equal(mapRecords.ringSets.at(-1).rings.at(-1).radiusM, 1500);

    send({ angle: 16, range: 2000, data: cells(16, { 15: 4 }) });
    const groups = mapRecords.ringSets.length;
    radar.setRadarRange(o.radarId, 3000);
    assert.equal(o.rec.range, 2000, 'ignored once the wire range is known');
    assert.equal(mapRecords.ringSets.length, groups, 'rings untouched');
    assert.equal(o.lit(7, 4), true, 'picture kept');
});

test('a zero spoke at the bow seam keeps the echo of the spoke before it', () => {
    // Spokes 63 and 0 share pixels near the centre; spoke 0 starts a
    // new revolution but is only one spoke later than 63.
    const o = start({ maxSpokeLength: 32 });
    send({ angle: 62, range: 1000, data: fullEcho(32) }, { angle: 63, range: 1000, data: fullEcho(32) });
    const before = o.litCount();
    assert.equal(o.lit(7, 7), true);
    send({ angle: 0, range: 1000, data: cells(32) });
    assert.equal(o.lit(7, 7), true, 'shared pixel kept');
    assert.equal(o.litCount(), before);
    // Half a revolution later the same bearing clears.
    send({ angle: 40, range: 1000, data: cells(32) }, { angle: 62, range: 1000, data: cells(32) },
         { angle: 63, range: 1000, data: cells(32) });
    assert.equal(o.litCount(), 0);
});

test('the spoke sequence starts over before the stamp overflows', () => {
    const o = start();
    send({ angle: 50, range: 1000, data: cells(16) });
    // Next wrap would push sweep * spokes past 2^32.
    o.rec.painter.sweep = 2 ** 32 / 64 - 1;
    send({ angle: 60, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 1);
    send({ angle: 16, range: 1000, data: cells(16) });
    assert.equal(o.rec.painter.sweep, 1);
    // The echo stamped with a huge sequence number still clears one
    // revolution on.
    send({ angle: 60, range: 1000, data: cells(16) });
    assert.equal(o.litCount(), 0);
});

test('same-range spokes of different lengths share one picture', () => {
    // A provider alternating 16- and 8-cell spokes at 1000 m: each spoke
    // maps its own cells onto the same canvas radius, so neither erases
    // the other and the rings stay.
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const groups = mapRecords.ringSets.length;
    send({ angle: 48, range: 1000, data: cells(8, { 7: 4 }) });
    send({ angle: 32, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true, 'long spoke kept');
    assert.equal(o.lit(0, 4), true, 'short spoke painted at the edge');
    assert.equal(o.lit(4, 7), true, 'long spoke after it painted');
    assert.equal(o.litCount(), 3);
    assert.equal(mapRecords.ringSets.length, groups);
});

test('a range change mid-frame discards what the frame painted before it', () => {
    // No own heading: a bearing spoke at 1000 m paints, then a 2000 m
    // spoke without a bearing clears the picture and can't be placed.
    // The blank picture reports noHeading, not live.
    radar.setBoatState(10, 20, null);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 0, bearing: 16, range: 1000, data: cells(16, { 15: 4 }) },
        { angle: 20, range: 2000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.equal(host.states.at(-1), `${o.radarId}:noHeading`);
});

test('a spoke without data is skipped', () => {
    const o = start();
    send({ angle: 16, range: 2000, data: [] });
    assert.equal(o.rec.wireRange, 0);
    assert.equal(o.rec.painter.lastWireAngle, -1);
});

test('a spoke without a range paints at the current geometry', () => {
    const o = start();
    send({ angle: 16, range: 0, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true);
    assert.equal(o.rec.wireRange, 0);
});

test('the polar origin is the exact canvas centre', () => {
    const o = start();
    const first = cells(16, { 0: 4 });
    send(
        { angle: 0, range: 1000, data: first },
        { angle: 16, range: 1000, data: first },
        { angle: 32, range: 1000, data: first },
        { angle: 48, range: 1000, data: first },
    );
    assert.equal(o.lit(4, 4), true, 'east -> cx');
    assert.equal(o.lit(3, 4), true, 'west -> cx - 1');
    assert.equal(o.lit(4, 3), true, 'north -> cy - 1');
    assert.equal(o.lit(3, 3), false, 'no spoke points north-west');
});

test('spokes with an angle outside the revolution are dropped and counted', (t) => {
    const warn = t.mock.method(console, 'warn', () => {});
    const o = start();
    send({ angle: 64, range: 1000, data: cells(16, { 15: 4 }) },
         { angle: 100, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.equal(o.rec.droppedSpokes, 2);
    assert.equal(o.rec.wireRange, 0, 'a dropped spoke never changes the geometry');
    assert.equal(warn.mock.callCount(), 1, 'warned once');
    // The warning names the spoke count the overlay expects and the
    // largest angle seen so far, to tell a wrong spokesPerRevolution.
    assert.deepEqual(warn.mock.calls[0].arguments,
        ['[radar] dropping spokes outside 0..63', o.radarId, 64, 'spokesPerRevolution', 64, 'max angle seen', 64]);
});

test('with the wire bearing in use, an out-of-range bearing is dropped', (t) => {
    t.mock.method(console, 'warn', () => {});
    const o = start({ useWireBearing: true });
    send({ angle: 16, bearing: 64, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.equal(o.rec.droppedSpokes, 1);
});

test('palette: every normal return shows by default', () => {
    const o = start({ maxSpokeLength: 32 });
    send({ angle: 16, range: 1000, data: cells(32, { 4: 1 }) });
    assert.equal(o.word(9, 8), 0xffff0000 >>> 0, 'weak byte 1 paints its legend blue');
});

test('palette: the clutter filter hides bytes below mediumReturn only', () => {
    const o = start({ maxSpokeLength: 32, clutterFilter: true });
    const rgba = o.rec.painter.byteToRgba32;
    assert.equal(rgba[1], 0);
    assert.equal(rgba[2], 0);
    assert.notEqual(rgba[3], 0, 'mediumReturn itself shows');
    assert.notEqual(rgba[5], 0, 'target border untouched');
    assert.notEqual(rgba[6], 0, 'doppler untouched');
    assert.equal(o.rec.painter.bytePriority[1], 0, 'a hidden byte never wins a reduction');
    // Toggle off at runtime.
    radar.setRadarClutterFilter(false);
    assert.notEqual(o.rec.painter.byteToRgba32[1], 0);
});

test('palette: setRadarClutterFilter applies to running and new overlays', () => {
    const a = start();
    radar.setRadarClutterFilter(true);
    assert.equal(a.rec.painter.byteToRgba32[1], 0);
    const b = start();
    assert.equal(b.rec.painter.byteToRgba32[1], 0);
});

test('palette: the fallback palette treats bytes 1-4 as weak', () => {
    const o = start({ legend: undefined, clutterFilter: true });
    assert.equal(o.rec.painter.byteToRgba32[4], 0);
    assert.notEqual(o.rec.painter.byteToRgba32[5], 0);
    assert.equal(o.rec.painter.bytePriority[16], pixelPriority('targetBorder', 16), 'fallback target border');
});

test('palette: a zero-alpha entry is fully transparent', () => {
    const o = start({ legend: { pixels: [{ type: 'normal', color: '#00000000' }, { type: 'normal', color: '#11223300' }] } });
    assert.equal(o.rec.painter.byteToRgba32[1], 0);
    assert.equal(o.rec.painter.bytePriority[1], 0);
});

test('priority order: border > doppler > strong > weak > history > none', () => {
    assert.equal(pixelPriority('normal', 0), 0);
    assert.ok(pixelPriority('targetBorder', 5) > pixelPriority('dopplerApproaching', 6));
    assert.equal(pixelPriority('dopplerReceding', 7), pixelPriority('dopplerApproaching', 6));
    assert.ok(pixelPriority('dopplerApproaching', 6) > pixelPriority('normal', 255));
    assert.ok(pixelPriority('normal', 4) > pixelPriority('normal', 3));
    assert.ok(pixelPriority('normal', 1) > pixelPriority('history', 30));
    assert.equal(pixelPriority('dopplerRain', 60), pixelPriority('history', 30), 'rain loses to live returns');
    assert.equal(pixelPriority('static', 9), pixelPriority('normal', 9), 'unknown type ranks as normal');
});

test('the canvas goes on the chart once, with the radar-overlay class and the overlay opacity', () => {
    radar.setBoatState(10, 20, 0);
    start({ opacity: 0.4 });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    radar.setBoatState(10.001, 20, 0);
    assert.equal(mapRecords.canvases.length, 1);
    const canvas = mapRecords.canvases[0].el;
    assert.deepEqual(canvas.classes, ['radar-overlay']);
    assert.equal(canvas.style.opacity, '0.4');

    // The default opacity when the start config names none.
    start();
    radar.setBoatState(10.002, 20, 0);
    assert.equal(mapRecords.canvases.at(-1).el.style.opacity, '0.75');
});

test('antenna position from the spokes anchors canvas and rings', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    // ~40 m from the boat's reported position.
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }), lat: 10.0002, lon: 20.0003 });
    assert.deepEqual(o.rec.antenna, { lat: 10.0002, lon: 20.0003 });
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10.0002, lon: 20.0003 });
    const ring = mapRecords.ringSets.at(-1);
    assert.deepEqual(ring.latlng, [10.0002, 20.0003]);

    // Sub-metre jitter does not move anything.
    const anchors = mapRecords.anchors.length;
    send({ angle: 17, range: 1000, data: cells(16), lat: 10.000201, lon: 20.0003 });
    assert.equal(mapRecords.anchors.length, anchors);
    assert.deepEqual(o.rec.antenna, { lat: 10.000201, lon: 20.0003 }, 'recorded for the next reposition');
});

test('under way the antenna moves the canvas once per screen pixel, at most four times a second', (t) => {
    // 20 kn is ~10 m/s; spokes report the antenna at radar rate. At
    // zoom 15 one screen pixel is ~4.7 m here.
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    radar.setBoatState(10, 20, 0);
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10, lon: 20 });
    const anchors = mapRecords.anchors.length;
    const ring = mapRecords.ringSets.at(-1);
    const north = (metres) => 10 + metres / 111_320;

    // 2 m: under a pixel, nothing moves.
    clock += 300;
    send({ angle: 17, range: 1000, data: cells(16), lat: north(2), lon: 20 });
    assert.equal(mapRecords.anchors.length, anchors);

    // 6 m: a pixel and more, canvas and rings follow.
    clock += 300;
    send({ angle: 18, range: 1000, data: cells(16), lat: north(6), lon: 20 });
    assert.equal(mapRecords.anchors.length, anchors + 1);
    assert.equal(mapRecords.anchors.at(-1).lat, north(6));
    assert.deepEqual(ring.latlng, [north(6), 20]);

    // Another 6 m inside the window waits for the next frame after it.
    clock += ANTENNA_REPOSITION_MIN_MS - 1;
    send({ angle: 19, range: 1000, data: cells(16), lat: north(12), lon: 20 });
    assert.equal(mapRecords.anchors.length, anchors + 1);
    clock += 1;
    send({ angle: 20, range: 1000, data: cells(16), lat: north(13), lon: 20 });
    assert.equal(mapRecords.anchors.length, anchors + 2);
    assert.equal(mapRecords.anchors.at(-1).lat, north(13));
});

test('a boat fix places the canvas at the latest antenna position', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    radar.setBoatState(10, 20, 0);
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10, lon: 20 });
    const north = (metres) => 10 + metres / 111_320;
    clock += 300;
    send({ angle: 17, range: 1000, data: cells(16), lat: north(6), lon: 20 });
    assert.equal(mapRecords.anchors.at(-1).lat, north(6));
    // Another six metres inside the antenna's rate window: recorded,
    // not placed.
    clock += 100;
    send({ angle: 18, range: 1000, data: cells(16), lat: north(12), lon: 20 });
    assert.equal(mapRecords.anchors.at(-1).lat, north(6));

    radar.setBoatState(north(1), 20, 0);
    assert.equal(mapRecords.anchors.at(-1).lat, north(12));
});

test('a fix under a screen pixel moves neither the canvas nor the rings', () => {
    // Own boat at anchor: fixes jitter by a metre or two at radar rate;
    // at zoom 15 a pixel is ~4.7 m, so nothing may touch the chart.
    const o = start();
    radar.setBoatState(10, 20, 0);
    const anchors = mapRecords.anchors.length;
    const ringSets = mapRecords.ringSets.length;
    const ring = mapRecords.ringSets.at(-1);
    const north = (metres) => 10 + metres / 111_320;
    for (const m of [1, 2, -1.5, 3, 0.5]) radar.setBoatState(north(m), 20, 0);
    assert.equal(mapRecords.anchors.length, anchors, 'canvas not moved');
    assert.equal(mapRecords.ringSets.length, ringSets, 'rings not rebuilt');
    assert.deepEqual(ring.latlng, [10, 20], 'rings not moved');
    // A pixel's worth moves both, to the latest fix.
    radar.setBoatState(north(6), 20, 0);
    assert.equal(mapRecords.anchors.length, anchors + 1);
    assert.equal(mapRecords.anchors.at(-1).lat, north(6));
    assert.deepEqual(ring.latlng, [north(6), 20]);
    // A range change moves the canvas even without a pixel of travel.
    radar.setRadarRange(o.radarId, 2000);
    assert.equal(mapRecords.anchors.at(-1).range, 2000);
});

test('a fresh attach places the canvas once, without a second updateAnchor', () => {
    start();
    radar.setBoatState(10, 20, 0);
    assert.equal(mapRecords.canvases.length, 1);
    assert.equal(mapRecords.anchors.length, 1, 'attach only');
});

test('a host without onZoomEnd still starts the radar, with the sub-pixel gate off', () => {
    const o = start({}, { onZoomEnd: undefined });
    radar.setBoatState(10, 20, 0);
    const anchors = mapRecords.anchors.length;
    radar.setBoatState(10 + 1 / 111_320, 20, 0);
    assert.equal(mapRecords.anchors.length, anchors + 1, 'a metre moves it: no zoom re-check to rely on');
    assert.equal(radar._internal.activeRadarCount() > 0, true);
    radar.disableRadarOverlay(o.radarId);
});

test('disabling the overlay unsubscribes it from the host\'s zoom ends', () => {
    const o = start();
    assert.equal(typeof o.mapHost.zoomEnd, 'function');
    radar.disableRadarOverlay(o.radarId);
    assert.equal(o.mapHost.zoomEnd, null);
});

test('a zoom-in re-checks a placement the sub-pixel gate let stand', () => {
    // 3 m at zoom 15 is under a pixel (4.7 m), but 5 px at zoom 18
    // (0.6 m): once the zoom ends, canvas and rings move to the fix.
    let zoom = 15;
    const o = start({}, {
        metresPerPixel: (lat) => 40_075_016.686 / 256 * Math.cos(lat * Math.PI / 180) / 2 ** zoom,
    });
    radar.setBoatState(10, 20, 0);
    const north = (metres) => 10 + metres / 111_320;
    radar.setBoatState(north(3), 20, 0);
    const anchors = mapRecords.anchors.length;
    assert.equal(mapRecords.anchors.at(-1).lat, 10, 'sub-pixel: not moved');
    zoom = 18;
    o.mapHost.zoomEnd();
    assert.equal(mapRecords.anchors.length, anchors + 1);
    assert.equal(mapRecords.anchors.at(-1).lat, north(3));
    assert.deepEqual(mapRecords.ringSets.at(-1).latlng, [north(3), 20]);
    // A zoom out finds it in place: nothing moves.
    zoom = 14;
    o.mapHost.zoomEnd();
    assert.equal(mapRecords.anchors.length, anchors + 1);
});

test('rings rebuilt between placements centre on the canvas, not the sub-pixel fix', () => {
    const o = start();
    radar.setBoatState(10, 20, 0);
    radar.setBoatState(10 + 2 / 111_320, 20, 0);
    radar.setRangeRingsConfig(true, 3);
    assert.deepEqual(mapRecords.ringSets.at(-1).latlng, [10, 20]);
    assert.equal(mapRecords.anchors.at(-1).lat, 10);
    assert.ok(o.rec.canvasAttached);
});

test('the antenna position object keeps its identity across frames', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    const antenna = o.rec.antenna;
    assert.deepEqual(antenna, { lat: NaN, lon: NaN }, 'none yet');
    send({ angle: 16, range: 1000, data: cells(16), lat: 10.0002, lon: 20.0003 });
    send({ angle: 17, range: 1000, data: cells(16), lat: 10.0003, lon: 20.0003 });
    assert.equal(o.rec.antenna, antenna);
    assert.deepEqual(antenna, { lat: 10.0003, lon: 20.0003 });
    send({ angle: 18, range: 1000, data: cells(16) });
    assert.equal(o.rec.antenna, antenna);
    assert.deepEqual(antenna, { lat: NaN, lon: NaN }, 'dropped back to none');
});

test('every animation frame is requested with the one callback bound at construction', () => {
    // A closure per scheduled frame is garbage at radar rate.
    const requested = [];
    const realRaf = globalThis.requestAnimationFrame;
    globalThis.requestAnimationFrame = (fn) => { requested.push(fn); fn(); return 0; };
    try {
        const o = start();
        radar.setBoatState(10, 20, 0);
        radar.setBoatState(10.001, 20, 0);
        radar.setBoatState(10.002, 20, 0);
        // Spokes a quarter turn apart, so each one paints new pixels.
        send({ angle: 0, range: 1000, data: cells(16, { 15: 4 }) });
        send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
        send({ angle: 32, range: 1000, data: cells(16, { 15: 4 }) });
        const reposition = requested.filter(fn => fn === o.rec._onRepositionFrame).length;
        const paint = requested.filter(fn => fn === o.rec.painter._onPaintFrame).length;
        assert.ok(reposition >= 3, `reposition frames: ${reposition}`);
        assert.ok(paint >= 3, `paint frames: ${paint}`);
        assert.equal(reposition + paint, requested.length, 'no other callback');
    } finally {
        globalThis.requestAnimationFrame = realRaf;
    }
});

test('spokes that stop carrying a position hand the anchor back to own boat', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10.0002, lon: 20.0003 });
    send({ angle: 17, range: 1000, data: cells(16) });
    assert.deepEqual(o.rec.antenna, { lat: NaN, lon: NaN });
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10, lon: 20 });
    const ring = mapRecords.ringSets.at(-1);
    assert.deepEqual(ring.latlng, [10, 20]);
});

test('an antenna position far from own boat is not believed', () => {
    // A stale or simulated radar position ~1 km off.
    radar.setBoatState(10, 20, 0);
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10.009, lon: 20 });
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('without a boat fix the antenna position alone places the canvas', () => {
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10, lon: 20 });
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('without a boat fix, an antenna position that drops out takes canvas and rings off the chart', () => {
    // Only the spokes' antenna position places the picture. When it
    // stops coming nothing says where the picture belongs, so it must
    // not stay pinned where the antenna last was; it comes back with
    // the next position.
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }), lat: 10, lon: 20 });
    const layer = mapRecords.canvases.at(-1);
    const rings = mapRecords.ringSets.at(-1);
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(layer.removed, true, 'canvas off the chart');
    assert.equal(rings.removed, true, 'rings off the chart');
    assert.equal(o.rec.canvasAttached, false);
    assert.equal(o.litCount(), 0, 'the unplaced picture is gone');

    send({ angle: 18, range: 1000, data: cells(16, { 15: 4 }), lat: 10.0001, lon: 20 });
    assert.notEqual(mapRecords.canvases.at(-1), layer, 'a fresh canvas layer');
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10.0001, lon: 20 });
    assert.notEqual(mapRecords.ringSets.at(-1), rings, 'rings rebuilt');
    assert.equal(o.litCount(), 1);
});

test('a (0, 0) or out-of-range antenna position is ignored', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 0, lon: 0 });
    send({ angle: 17, range: 1000, data: cells(16), lat: 91, lon: 20 });
    assert.deepEqual(o.rec.antenna, { lat: NaN, lon: NaN });
    assert.deepEqual({ lat: mapRecords.anchors.at(-1).lat, lon: mapRecords.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('an odd maxSpokeLength still paints the outermost cells', () => {
    // 18 cells -> canvas rounded down to 8 px; the last cell reaches the rim.
    const o = start({ maxSpokeLength: 18 });
    send({ angle: 16, range: 1000, data: cells(18, { 17: 4 }) });
    assert.equal(o.rec.painter.canvasSize, 8);
    assert.equal(o.lit(7, 4), true);
});

test('bytes past a short server legend never take fallback semantics', () => {
    const o = start();
    assert.equal(o.rec.painter.bytePriority[16], pixelPriority('normal', 16), 'not a fallback target border');
    assert.notEqual(o.rec.painter.byteToRgba32[16], 0, 'keeps the fallback colour');
});

test('the wire bearing paints there when the helm opts in', () => {
    const o = start({ useWireBearing: true });
    send({ angle: 0, bearing: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true, 'east, from the bearing');
});

test('the helm bearing trim rotates the picture', () => {
    const o = start();
    radar.setRadarBearingCorrection(90);
    send({ angle: 0, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true, 'bow-up spoke trimmed 90 deg to east');
});

test('the screen shows exactly the painted buffer after every frame', () => {
    // Catches a dirty rect that misses a changed pixel: the stub screen
    // only receives what putImageData uploads.
    const o = start({ spokesPerRevolution: 128, maxSpokeLength: 64, hasSparseSpokes: true });
    let seed = 3;
    const rnd = () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 4294967296; };
    for (let rev = 0; rev < 3; rev++) {
        for (let a = 0; a < 128; a += 1 + ((rnd() * 3) | 0)) {
            const d = cells(64);
            for (let c = 0; c < 64; c++) if (rnd() < 0.2) d[c] = (rnd() * 8) | 0;
            send({ angle: a, range: rev === 2 && a > 64 ? 2000 : 1000, data: d });
            assert.deepEqual(o.ctx.screen, o.ctx.img.data, `rev ${rev} angle ${a}`);
        }
    }
});

test('of two strong returns sharing a pixel the stronger wins, at any legend size', () => {
    // A legend with 255 normal levels (Furuno reports 252): bytes 197
    // and 255 fall on one pixel and the stronger paints.
    const pixels = [{ type: 'normal', color: '#00000000' }];
    for (let i = 1; i < 256; i++) pixels.push({ type: 'normal', color: i === 255 ? '#ff0000ff' : '#00ff00ff' });
    const o = start({ maxSpokeLength: 32, legend: { pixels } });
    send({ angle: 16, range: 1000, data: cells(32, { 4: 197, 5: 255 }) });
    assert.equal(o.word(9, 8), RED);
});

test('pixelPriority matches the RadarSpokeMath.PixelPriority table', () => {
    // Same rows as PixelPriority_RanksLegendEntries in C#.
    const rows = [
        ['normal', 0, 0], ['targetBorder', 0, 0], ['normal', 1, 3], ['normal', 15, 17],
        ['normal', 197, 199], ['normal', 251, 253], ['normal', 255, 257],
        ['dopplerApproaching', 17, 280], ['dopplerReceding', 18, 280], ['targetBorder', 16, 300],
        ['history', 30, 1],
        ['dopplerRain', 60, 1], [undefined, 9, 11], ['static', 9, 11],
    ];
    for (const [type, index, expected] of rows) assert.equal(pixelPriority(type, index), expected, `${type} ${index}`);
});

// --- Heading policy ------------------------------------------------------

test('without a true heading or a wire bearing nothing is painted and noHeading is reported once', () => {
    // A boat publishing only magnetic heading without variation: C#
    // sends null rather than a heading that is off by the variation.
    radar.setBoatState(10, 20, null);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.deepEqual(host.states, [`${o.radarId}:connecting`, `${o.radarId}:noHeading`]);
    assert.equal(o.rec.wireRange, 1000, 'the geometry still follows the wire');
});

test('an undefined heading counts as no heading', () => {
    radar.setBoatState(10, 20, undefined);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.equal(o.rec.socket.state, 'noHeading');
});

// --- Position policy -----------------------------------------------------

test('without a live own fix or an antenna position the overlay reports noFix, and recovers', () => {
    // C# sends no position while the own fix is stale: a picture placed
    // where the boat was would put the echoes in the wrong water.
    radar.setBoatState(null, null, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(host.states.at(-1), `${o.radarId}:noFix`);

    radar.setBoatState(10, 20, 0);
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'noFix', 'live']);
});

test('the spokes\' own antenna position places the picture without an own fix', () => {
    radar.setBoatState(null, null, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, lat: 10, lon: 20, data: cells(16, { 15: 4 }) });
    assert.equal(host.states.at(-1), `${o.radarId}:live`);
});

test('without own heading the wire bearing places the spoke', () => {
    // The server knows a true heading the plotter lacks.
    radar.setBoatState(10, 20, null);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 0, bearing: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true, 'east, from the bearing');
    assert.equal(host.states.at(-1), `${o.radarId}:live`);
});

test('own true heading wins over the wire bearing by default', () => {
    radar.setBoatState(10, 20, Math.PI / 2);
    const o = start();
    send({ angle: 0, bearing: 0, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true, 'bow at 090: angle 0 paints east');
    assert.equal(o.lit(4, 0), false, 'not north from the bearing');
});

test('the wire bearing wins over own heading when the helm opts in', () => {
    radar.setBoatState(10, 20, Math.PI / 2);
    const o = start({ useWireBearing: true });
    send({ angle: 0, bearing: 32, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(4, 7), true, 'south, from the bearing');
    assert.equal(o.lit(7, 4), false);
});

test('losing the heading clears the picture; it repaints when the heading returns', () => {
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true);
    assert.equal(o.screenLit(), true);

    radar.setBoatState(10, 20, null);
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0, 'old picture cleared');
    assert.equal(o.screenLit(), false, 'and off the screen');

    radar.setBoatState(10, 20, 0);
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'noHeading', 'live']);
});

test('without own heading an out-of-range wire bearing is dropped', (t) => {
    t.mock.method(console, 'warn', () => {});
    radar.setBoatState(10, 20, null);
    const o = start();
    send({ angle: 16, bearing: 64, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 0);
    assert.equal(o.rec.droppedSpokes, 1);
    assert.notEqual(o.rec.socket.state, 'noHeading', 'a refused spoke says nothing about heading');
});

test('a spoke skipped for lack of heading drops the sparse-fill anchor', () => {
    radar.setBoatState(10, 20, 0);
    const o = start({ spokesPerRevolution: 1024, maxSpokeLength: 512, hasSparseSpokes: true });
    send({ angle: 0, range: 1000, data: fullEcho(512) });
    radar.setBoatState(10, 20, null);
    send({ angle: 4, range: 1000, data: fullEcho(512) });
    assert.equal(o.rec.painter.lastDisplayIndex, -1);
    radar.setBoatState(10, 20, 0);
    send({ angle: 8, range: 1000, data: fullEcho(512) });
    assert.equal(litAtRim(o, 8), true);
    assert.equal(litAtRim(o, 4), false, 'no fill back across the skipped spoke');
});

test('a heading-only change moves nothing; a position change does', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const anchors = mapRecords.anchors.length;
    const ring = mapRecords.ringSets.at(-1);
    const reposition = { count: 0 };
    const original = o.rec._scheduleReposition.bind(o.rec);
    o.rec._scheduleReposition = () => { reposition.count++; original(); };

    radar.setBoatState(10, 20, 1.2);
    radar.setBoatState(10, 20, null);
    assert.equal(reposition.count, 0);
    assert.equal(mapRecords.anchors.length, anchors);

    radar.setBoatState(10.001, 20, null);
    assert.equal(reposition.count, 1);
    assert.equal(mapRecords.anchors.at(-1).lat, 10.001);
    assert.deepEqual(ring.latlng, [10.001, 20], 'rings follow in the same frame');
});

test('rings carry the radar-ring class and the configured colour', () => {
    radar.setBoatState(10, 20, 0);
    radar.setRadarRingColor('rgba(255, 120, 120, 0.55)');
    try {
        start();
        const set = mapRecords.ringSets.at(-1);
        assert.deepEqual(set.rings, [
            { radiusM: 250, active: false }, { radiusM: 500, active: false },
            { radiusM: 750, active: false }, { radiusM: 1000, active: true },
        ]);
        assert.equal(set.color, 'rgba(255, 120, 120, 0.55)');

        // A new colour (night mode flip) rebuilds the rings.
        const groups = mapRecords.ringSets.length;
        radar.setRadarRingColor('#94a3b8');
        assert.equal(mapRecords.ringSets.length, groups + 1);
        assert.equal(mapRecords.ringSets.at(-1).color, '#94a3b8');
        radar.setRadarRingColor('#94a3b8');
        assert.equal(mapRecords.ringSets.length, groups + 1, 'same colour: no rebuild');
        radar.setRadarRingColor('');
        assert.equal(mapRecords.ringSets.length, groups + 1, 'empty token ignored');
    } finally {
        radar.setRadarRingColor('#94a3b8');
    }
});

// --- Stream state and staleness -----------------------------------------

test('no spoke for 5 s clears the picture and reports stale; the next spoke reports live', () => {
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const t0 = o.rec.socket.lastSpokeAt;
    assert.equal(typeof t0, 'number');

    o.rec.socket.checkStale(t0 + STALE_MS);
    assert.equal(o.lit(7, 4), true, 'within 5 s nothing happens');
    assert.equal(o.rec.socket.state, 'live');

    o.rec.socket.checkStale(t0 + 6000);
    assert.equal(o.litCount(), 0);
    assert.equal(o.screenLit(), false);
    assert.equal(o.rec.socket.state, 'stale');
    o.rec.socket.checkStale(t0 + 7000);

    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'stale', 'live']);
});

test('an open socket that never delivers a spoke goes stale', () => {
    const host = fakeHost();
    const o = start({ host });
    fire(o.socket, 'open');
    o.rec.socket.checkStale(o.rec.socket._openedAt + STALE_MS);
    assert.equal(o.rec.socket.state, 'connecting', 'within 5 s of the open nothing happens');
    o.rec.socket.checkStale(o.rec.socket._openedAt + STALE_MS + 1);
    assert.equal(o.rec.socket.state, 'stale');
});

test('a handshake that never completes goes stale after 5 s and is replaced after 30 s', (t) => {
    // A dead link: the upgrade request goes out, nothing answers, and
    // the browser fires neither `open` nor `close` until its TCP
    // timeout. The helm must see NO DATA and a fresh attempt long
    // before that.
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const host = fakeHost();
    const o = start({ host });
    o.rec.socket.checkStale(clock + STALE_MS);
    assert.equal(o.rec.socket.state, 'connecting', 'within 5 s of the attempt nothing happens');
    o.rec.socket.checkStale(clock + STALE_MS + 1);
    assert.equal(o.rec.socket.state, 'stale');
    o.rec.socket.checkStale(clock + DEAD_SOCKET_MS);
    assert.equal(o.rec.socket.ws, o.socket, 'kept up to the limit');

    const opened = sockets.length;
    clock += DEAD_SOCKET_MS + 1;
    o.rec.socket.checkStale(clock);
    assert.equal(o.socket.closed, true);
    assert.equal(sockets.length, opened + 1, 'no backoff gap');
    assert.equal(o.rec.socket.ws, sockets.at(-1));
    assert.equal(o.rec.socket._retryTimer, null);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'stale', 'connecting']);

    // The replacement's own clock starts at its creation.
    o.rec.socket.checkStale(clock + STALE_MS);
    assert.equal(o.rec.socket.state, 'connecting');
    o.rec.socket.checkStale(clock + STALE_MS + 1);
    assert.equal(o.rec.socket.state, 'stale');
});

test('a handshake that completes late counts silence from the open', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = start();
    clock += STALE_MS + 1;
    o.rec.socket.checkStale(clock);
    assert.equal(o.rec.socket.state, 'stale');
    clock += 20_000;
    fire(o.socket, 'open');
    o.rec.socket.checkStale(clock + DEAD_SOCKET_MS);
    assert.equal(o.rec.socket.ws, o.socket, 'an accepted socket gets its full 30 s');
    o.rec.socket.checkStale(clock + DEAD_SOCKET_MS + 1);
    assert.notEqual(o.rec.socket.ws, o.socket);
});

for (const [name, stop] of [
    ['pause', () => radar.setRadarPaused(true)],
    ['stop', (o) => radar.disableRadarOverlay(o.radarId)],
]) {
    test(`a ${name} while a replacement socket connects leaves no socket or timer`, (t) => {
        let clock = 1000;
        t.mock.method(performance, 'now', () => clock);
        t.mock.timers.enable({ apis: ['setTimeout'] });
        const o = start();
        try {
            clock += STALE_MS + 1;
            o.rec.socket.checkStale(clock);
            clock += DEAD_SOCKET_MS;
            o.rec.socket.checkStale(clock);
            const replacement = o.rec.socket.ws;
            assert.notEqual(replacement, o.socket);

            stop(o);
            assert.equal(replacement.closed, true);
            assert.equal(o.rec.socket.ws, null);
            assert.equal(o.rec.socket._retryTimer, null);
            // The closed replacement's late events and the watchdog
            // open nothing.
            const opened = sockets.length;
            fire(replacement, 'close');
            o.rec.socket.checkStale(clock + 2 * DEAD_SOCKET_MS);
            t.mock.timers.tick(120_000);
            assert.equal(sockets.length, opened);
            assert.equal(o.rec.socket.ws, null);
        } finally {
            radar.setRadarPaused(false);
        }
    });
}

test('a noHeading overlay whose spokes stop goes stale', () => {
    radar.setBoatState(10, 20, null);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.rec.socket.state, 'noHeading');
    o.rec.socket.checkStale(o.rec.socket.lastSpokeAt + 6000);
    assert.equal(o.rec.socket.state, 'stale');
});

test('frames dropped mid-zoom keep a live stream from going stale', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.rec.socket.lastSpokeAt, 1000);
    clock = 5000;
    o.mapHost.zooming = true;
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    o.mapHost.zooming = false;
    assert.equal(o.rec.socket.lastSpokeAt, 5000);
    o.rec.socket.checkStale(1000 + STALE_MS + 1);
    assert.equal(o.rec.socket.state, 'live', 'would be stale counting from the last painted frame');
});

test('a stale socket that stays silent is replaced at once', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const t0 = o.rec.socket.lastSpokeAt;
    o.rec.socket.checkStale(t0 + 6000);
    assert.equal(o.rec.socket.state, 'stale');
    o.rec.socket.checkStale(t0 + DEAD_SOCKET_MS);
    assert.equal(o.rec.socket.ws, o.socket, 'kept up to the limit');

    // A half-open socket never fires `close`.
    const opened = sockets.length;
    o.rec.socket.checkStale(t0 + DEAD_SOCKET_MS + 1);
    assert.equal(o.socket.closed, true);
    assert.equal(sockets.length, opened + 1, 'no backoff gap');
    assert.equal(o.rec.socket.ws, sockets.at(-1));
    assert.equal(o.rec.socket.state, 'connecting');
    // The abandoned socket's late events change nothing.
    fire(o.socket, 'close');
    sendOn(o.socket, { angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.rec.socket.state, 'connecting');
    assert.equal(o.litCount(), 0);
    t.mock.timers.tick(60_000);
    assert.equal(sockets.length, opened + 1, 'no reconnect timer left behind');
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'stale', 'connecting']);

    // The new socket's first spoke paints as usual.
    fire(sockets.at(-1), 'open');
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.rec.socket.state, 'live');
    assert.equal(o.lit(7, 4), true);
});

test('a warming radar keeps a spoke socket attached: each silent socket is replaced without a gap', (t) => {
    // mayara holds an antenna up only while a spoke receiver is
    // attached. A warming radar sends no spokes for minutes; growing
    // reconnect gaps would leave it unwatched just as transmit begins.
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = start();
    for (let round = 0; round < 6; round++) {
        const socket = o.rec.socket.ws;
        fire(socket, 'open');
        clock += STALE_MS + 1;
        o.rec.socket.checkStale(clock);
        assert.equal(o.rec.socket.state, 'stale');
        clock += DEAD_SOCKET_MS;
        o.rec.socket.checkStale(clock);
        assert.equal(socket.closed, true, `round ${round}: silent socket given up`);
        assert.notEqual(o.rec.socket.ws, socket, `round ${round}: replaced in the same step`);
        assert.equal(o.rec.socket.ws, sockets.at(-1));
    }
    assert.equal(o.rec.socket._retryTimer, null);
});

test('a replacement socket the server refuses backs off from the start of the ladder', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = start();
    // Two refusals stretch the ladder to 12 s.
    fire(o.rec.socket.ws, 'close');
    t.mock.timers.tick(3000);
    fire(o.rec.socket.ws, 'close');
    t.mock.timers.tick(6000);
    assert.equal(o.rec.socket._reconnectMs, 12_000);

    // Accepted, then silent: replaced at once.
    fire(o.rec.socket.ws, 'open');
    const openedAt = o.rec.socket._openedAt;
    o.rec.socket.checkStale(openedAt + STALE_MS + 1);
    o.rec.socket.checkStale(openedAt + DEAD_SOCKET_MS + 1);
    const replacement = o.rec.socket.ws;
    assert.notEqual(replacement, null);

    // The replacement fails before opening: 3 s, not 12 s.
    const opened = sockets.length;
    fire(replacement, 'close');
    assert.equal(o.rec.socket.state, 'closed');
    t.mock.timers.tick(2999);
    assert.equal(sockets.length, opened);
    t.mock.timers.tick(1);
    assert.equal(sockets.length, opened + 1);
});

test('a repeated start for a running overlay reports its state again', () => {
    // C# forgets the state of a start it saw fail (an interop timeout),
    // then starts again; JS still holds the overlay.
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const again = radar.enableRadarOverlay({ mapHost: fakeMapHost() }, {
        radarId: o.radarId, spokeDataUrl: 'ws://radar', spokesPerRevolution: 64,
        maxSpokeLength: 16, range: 1000, legend, host,
    });
    assert.equal(again, true);
    assert.equal(overlayFor(o.radarId), o.rec);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'live']);
});

test('a start that throws leaves no overlay or socket behind', () => {
    radar.setBoatState(10, 20, 0);
    const before = radar._internal.activeRadarCount();
    assert.throws(() => start({}, { setRings() { throw new Error('dead map'); } }), /dead map/);
    assert.equal(radar._internal.activeRadarCount(), before);
    assert.equal(sockets.at(-1).closed, true);
});

test('a frame with only refused spokes neither paints nor counts as data', (t) => {
    t.mock.method(console, 'warn', () => {});
    const o = start();
    send({ angle: 99, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.rec.socket.lastSpokeAt, null);
    assert.equal(o.rec.socket.state, 'connecting');
});

// --- Socket diagnostics -------------------------------------------------

test('a server close logs code, reason, lifetime, frames and accepted spokes', (t) => {
    t.mock.method(console, 'warn', () => {});
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    radar.setBoatState(10, 20, 0);
    const o = start();
    clock = 1500;
    fire(o.socket, 'open');
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) },
         { angle: 70, range: 1000, data: cells(16, { 15: 4 }) });
    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    clock = 4000;
    fire(o.socket, 'close', { code: 1011, reason: 'radar gone' });

    assert.equal(socketLogs.length, 1);
    assert.deepEqual(socketLogs[0], {
        level: 'info',
        args: ['[radar] spoke socket closed', o.radarId, 1011, 'radar gone',
            'after', 2500, 'ms,', 2, 'frames,', 2, 'accepted,', 0, 'throughput reconnects'],
    });
});

test('a close before the handshake completes counts its lifetime from the attempt', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = start();
    clock = 1200;
    fire(o.socket, 'close', { code: 1006, reason: '' });
    assert.deepEqual(socketLogs[0].args,
        ['[radar] spoke socket closed', o.radarId, 1006, '', 'after', 200, 'ms,', 0, 'frames,', 0, 'accepted,',
            0, 'throughput reconnects']);
});

test('closes of a replaced or paused socket log nothing', () => {
    const o = start();
    radar.setRadarPaused(true);
    try {
        fire(o.socket, 'close', { code: 1000, reason: '' });
        assert.equal(socketLogs.length, 0);
    } finally {
        radar.setRadarPaused(false);
    }
});

/** Silences the overlay's once-per-socket warnings and replaces the
 *  silent socket of `o`; returns the replace log's arguments. */
function replaceSilent(o) {
    o.rec.socket.checkStale(performance.now() + STALE_MS + 1);
    o.rec.socket.checkStale(performance.now() + DEAD_SOCKET_MS + 1);
    assert.notEqual(o.rec.socket.ws, o.socket, 'replaced');
    const warns = socketLogs.filter(l => l.level === 'warn');
    assert.equal(warns.length, 1);
    return warns[0].args;
}

test('replacing a silent socket logs frames, accepted and dropped spokes and the last refusal', (t) => {
    t.mock.method(console, 'warn', () => {});
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const o = start();
    fire(o.socket, 'open');
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    send({ angle: 2047, range: 1000, data: cells(16, { 15: 4 }) },
         { angle: 70, range: 1000, data: cells(16, { 15: 4 }) });
    send({ angle: 18, range: 1000, data: [] });
    send({ angle: 90, range: 1000, data: cells(16, { 15: 4 }) });
    t.mock.restoreAll();
    t.mock.method(performance, 'now', () => clock);

    const args = replaceSilent(o);
    assert.deepEqual(args, [
        '[radar] replacing silent spoke socket', o.radarId, 'open;',
        'silent', DEAD_SOCKET_MS + 1, 'ms,', 4, 'frames,', 1, 'accepted,', 4, 'dropped; last rejected:',
        'angle out of range (90, spokesPerRevolution 64, max angle seen 2047)',
    ]);
});

test('the replacement socket starts its own counts', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    t.mock.method(console, 'warn', () => {});
    const o = start();
    send({ angle: 70, range: 1000, data: cells(16, { 15: 4 }) });
    t.mock.restoreAll();
    replaceSilent(o);
    socketLogs.length = 0;

    const replacement = sockets.at(-1);
    fire(replacement, 'close', { code: 1006, reason: '' });
    assert.deepEqual(socketLogs[0].args.slice(7, 11), [0, 'frames,', 0, 'accepted,']);
    assert.equal(o.rec.socket.describeLastReject(), 'none');
});

for (const [name, frame, reason, warnings] of [
    ['a frame that does not decode', () => sendBytes(new Uint8Array([0x12, 0x05])), 'decode error', 1],
    ['a frame without spokes', () => sendBytes(new Uint8Array(0)), 'frame without spokes', 0],
    ['a spoke without data', () => send({ angle: 16, range: 1000, data: [] }), 'empty data', 0],
    ['a spoke without a heading', () => {
        radar.setBoatState(10, 20, null);
        send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    }, 'no heading', 0],
]) {
    test(`the replace log names ${name} as the last refusal`, (t) => {
        t.mock.timers.enable({ apis: ['setTimeout'] });
        const warn = t.mock.method(console, 'warn', () => {});
        const o = start();
        frame();
        frame();
        // A bad frame warns once per socket, not per frame.
        assert.equal(warn.mock.callCount(), warnings);
        t.mock.restoreAll();
        assert.equal(replaceSilent(o).at(-1), reason);
    });
}

// --- Slow-link drops (close 1008) --------------------------------------

/** The close signalk-server sends a client that can't keep up. */
const tooSlow = { code: 1008, reason: 'Client cannot keep up with data rate' };

test('a too-slow close after spokes keeps the picture and state and reopens after 500 ms', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    fire(o.socket, 'open');
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    clock = 3000;
    fire(o.socket, 'close', tooSlow);

    assert.equal(o.lit(7, 4), true, 'picture kept');
    assert.equal(o.screenLit(), true);
    assert.equal(o.rec.socket.state, 'live');
    assert.equal(o.rec.socket.throughputReconnects, 1);
    const opened = sockets.length;
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS - 1);
    assert.equal(sockets.length, opened, 'not before 500 ms');
    t.mock.timers.tick(1);
    assert.equal(sockets.length, opened + 1);
    assert.equal(o.rec.socket.ws, sockets.at(-1));
    assert.equal(o.rec.socket.state, 'live', 'the reopen does not report connecting');
    assert.equal(o.lit(7, 4), true);

    send({ angle: 17, range: 1000, data: cells(16, { 15: 4 }) });
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live']);

    // Logged: the close line carries the count; the explanation once.
    assert.equal(socketLogs[0].args.at(-2), 1);
    assert.equal(socketLogs.filter(l => l.level === 'warn').length, 1);
    assert.deepEqual(socketLogs[1].args,
        ['[radar] server dropped the spoke stream: link too slow for the radar data rate (code 1008)', o.radarId]);
});

test('each socket that keeps delivering reopens after 500 ms, without backoff growth', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const o = start();
    for (let i = 1; i <= 5; i++) {
        send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
        const opened = sockets.length;
        fire(sockets.at(-1), 'close', tooSlow);
        t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
        assert.equal(sockets.length, opened + 1, `reopen ${i} after 500 ms`);
    }
    assert.equal(o.rec.socket.throughputReconnects, 5);
    assert.equal(o.rec.socket.state, 'live');
    assert.equal(socketLogs.filter(l => l.level === 'warn').length, 1, 'explained once per overlay');
});

test('a too-slow close with no spoke delivered clears and backs off like any close', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    fire(o.socket, 'open');
    sendBytes(new Uint8Array(0));
    const opened = sockets.length;
    fire(o.socket, 'close', tooSlow);

    assert.equal(o.rec.socket.state, 'closed');
    assert.equal(o.rec.socket.throughputReconnects, 0);
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    assert.equal(sockets.length, opened, 'no quick reopen');
    t.mock.timers.tick(3000 - THROUGHPUT_REOPEN_MS);
    assert.equal(sockets.length, opened + 1, 'the normal 3 s backoff');
    assert.equal(socketLogs.filter(l => l.level === 'warn').length, 0);
});

test('a reopened socket whose spoke never comes goes stale 5 s after the last spoke', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const t0 = o.rec.socket.lastSpokeAt;
    clock += 1000;
    fire(o.socket, 'close', tooSlow);
    clock += THROUGHPUT_REOPEN_MS;
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    fire(sockets.at(-1), 'open');

    o.rec.socket.checkStale(t0 + STALE_MS);
    assert.equal(o.rec.socket.state, 'live');
    o.rec.socket.checkStale(t0 + STALE_MS + 1);
    assert.equal(o.rec.socket.state, 'stale');
    assert.equal(o.litCount(), 0, 'blanked');
    assert.equal(o.screenLit(), false);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'stale']);
});

test('a reopen after a too-slow close that cannot open clears and reports closed', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    t.mock.method(console, 'warn', () => {});
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    fire(o.socket, 'close', tooSlow);
    const Real = globalThis.WebSocket;
    globalThis.WebSocket = class { constructor() { throw new Error('offline'); } };
    try {
        t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    } finally {
        globalThis.WebSocket = Real;
    }
    assert.equal(o.rec.socket.state, 'closed');
    assert.equal(o.litCount(), 0);
    assert.equal(o.screenLit(), false);
});

test('a pause during the 500 ms reopen wait opens nothing', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    fire(o.socket, 'close', tooSlow);
    const opened = sockets.length;
    radar.setRadarPaused(true);
    try {
        t.mock.timers.tick(60_000);
        assert.equal(sockets.length, opened);
        assert.equal(o.rec.socket.state, 'closed');
        assert.equal(o.litCount(), 0);
    } finally {
        radar.setRadarPaused(false);
    }
});

test('a socket close clears the picture and reports closed', () => {
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    fire(o.socket, 'close');
    assert.equal(o.litCount(), 0);
    assert.equal(o.screenLit(), false);
    assert.equal(o.rec.socket.state, 'closed');
    assert.equal(o.rec.socket.ws, null);
    o.rec.socket.checkStale(performance.now() + 60_000);
    assert.equal(o.rec.socket.state, 'closed', 'no socket: the watchdog leaves it alone');
});

test('pause clears and reports closed; resume reports connecting, then live on the first spoke', () => {
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const o = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    radar.setRadarPaused(true);
    try {
        assert.equal(o.litCount(), 0);
        assert.equal(o.screenLit(), false);
        assert.equal(o.rec.socket.state, 'closed');
    } finally {
        radar.setRadarPaused(false);
    }
    assert.equal(o.rec.socket.state, 'connecting');
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.lit(7, 4), true);
    assert.deepEqual(host.states.map(s => s.split(':')[1]),
        ['connecting', 'live', 'closed', 'connecting', 'live']);
});

test('an overlay started while the page is hidden reports closed', () => {
    radar.setRadarPaused(true);
    try {
        const host = fakeHost();
        const o = start({ host });
        assert.deepEqual(host.states, [`${o.radarId}:closed`]);
    } finally {
        radar.setRadarPaused(false);
    }
});

test('stop reports nothing; a stop and start for the same id begins afresh', () => {
    // The C# manager restarts every overlay with a fresh spoke URL when
    // the session token changes: stopRadarOverlay, then
    // startRadarOverlay for the same id, back to back.
    radar.setBoatState(10, 20, 0);
    const host = fakeHost();
    const first = start({ host });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    radar.disableRadarOverlay(first.radarId);
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live']);

    radar.enableRadarOverlay({ mapHost: fakeMapHost() }, {
        radarId: first.radarId, spokeDataUrl: 'ws://radar?token=new', spokesPerRevolution: 64,
        maxSpokeLength: 16, range: 1000, legend, host,
    });
    const second = overlayFor(first.radarId);
    assert.notEqual(second, first.rec);
    assert.equal(sockets.at(-1).url, 'ws://radar?token=new');

    // The old socket closing late, or a frame still in flight on it,
    // touches neither overlay.
    sendOn(first.socket, { angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    fire(first.socket, 'close');
    assert.equal(second.socket.state, 'connecting');

    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(second.socket.state, 'live');
    assert.equal(contexts.at(-1).img.data[(4 * 8 + 7) * 4 + 3] !== 0, true, 'new canvas painted');
    assert.deepEqual(host.states.map(s => s.split(':')[1]), ['connecting', 'live', 'connecting', 'live']);
});

test('a host that throws or rejects never breaks painting', () => {
    radar.setBoatState(10, 20, 0);
    const throwing = { invokeMethodAsync() { throw new Error('disposed'); } };
    const a = start({ host: throwing });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(a.lit(7, 4), true);
    assert.equal(a.rec.socket.state, 'live');

    const rejecting = { invokeMethodAsync: () => Promise.reject(new Error('gone')) };
    const b = start({ host: rejecting });
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(b.lit(7, 4), true);
});
