// Tests for the radar overlay's spoke painting: per-spoke range
// scaling, cell reduction, sweep stamps, sub-rays, sparse fill, range
// changes, centre, angle validation, palette and antenna anchor.
// Spokes go through the real protobuf decoder over a fake socket and
// land in a real ImageData-shaped buffer.
// Run with: node --test OnaPlotter/wwwroot/js/radarLayer.paint.test.js

import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';

// --- Leaflet / DOM / socket stubs ---------------------------------------

const leaflet = { anchors: [], groups: [] };
class FakeGeoLayer {
    constructor(canvas, lat, lon, range) { leaflet.anchors.push({ lat, lon, range }); }
    addTo() { return this; }
    remove() {}
    updateAnchor(lat, lon, range) { leaflet.anchors.push({ lat, lon, range }); }
}
const addable = (o) => Object.assign(o, {
    addTo(group) { group.layers?.push(this); return this; },
    setLatLng(ll) { this.latlng = ll; },
});
globalThis.L = {
    Layer: { extend: () => FakeGeoLayer },
    layerGroup() {
        const g = { layers: [], addTo() { return this; }, remove() { this.removed = true; } };
        leaflet.groups.push(g);
        return g;
    },
    circle: (latlng, opts) => addable({ kind: 'circle', latlng, opts }),
    marker: (latlng, opts) => addable({ kind: 'marker', latlng, opts }),
    divIcon: (o) => o,
};
globalThis.requestAnimationFrame = (fn) => { fn(); return 0; };

const contexts = [];
globalThis.document = {
    createElement: () => ({
        style: {},
        classList: { add() {} },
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
                putImageData(img, _dx, _dy, x, y, w, h) {
                    for (let yy = y; yy < y + h; yy++) {
                        const from = (yy * img.width + x) * 4;
                        ctx.screen.set(img.data.subarray(from, from + w * 4), from);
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
    close() {}
}
globalThis.WebSocket = FakeSocket;

const radar = await import('./radarLayer.js');
const { overlayFor, pixelPriority } = radar._internal;
const map = { on() {}, off() {}, getPanes: () => ({ overlayPane: {} }) };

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
function send(...spokes) {
    const bytes = new Uint8Array(spokes.flatMap(encodeSpoke));
    for (const fn of sockets.at(-1).listeners.message) fn({ data: bytes.buffer });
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
function start(extra = {}) {
    const radarId = `r${nextId++}`;
    radar.enableRadarOverlay({ map }, {
        radarId, spokeDataUrl: 'ws://radar', spokesPerRevolution: 64,
        maxSpokeLength: 16, range: 1000, legend, ...extra,
    });
    const ctx = contexts.at(-1);
    const rec = overlayFor(radarId);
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
    return { radarId, rec, ctx, word, lit, litCount };
}

beforeEach(() => {
    radar.tearDownAllRadarOverlays();
    radar.setRadarClutterFilter(false);
    radar.setRangeRingsConfig(true, 4);
    radar.setBoatState(null, null, 0);
    radar.setRadarBearingCorrection(0);
    radar.setRadarUseWireBearing(false);
    leaflet.anchors.length = 0;
    leaflet.groups.length = 0;
});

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
    const groupsBefore = leaflet.groups.length;
    send(
        { angle: 16, range: 1000, data: cells(16, { 15: 4 }) },
        { angle: 48, range: 2000, data: cells(16, { 15: 4 }) },
    );
    assert.equal(o.rec.range, 2000);
    assert.equal(o.rec.wireRange, 2000);
    assert.equal(o.lit(7, 4), false, 'the old-scale echo is cleared');
    assert.equal(o.lit(0, 4), true, 'the later spoke paints at the new scale');
    assert.equal(leaflet.groups.length, groupsBefore + 1, 'rings rebuilt once');
    const outer = leaflet.groups.at(-1).layers.filter(l => l.kind === 'circle').at(-1);
    assert.equal(outer.opts.radius, 2000, 'outer ring = wire range');
    assert.equal(leaflet.anchors.at(-1).range, 2000);
});

test('the control range sizes the canvas only until a wire range is known', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    radar.setRadarRange(o.radarId, 1500);
    assert.equal(o.rec.range, 1500, 'honoured before the first spoke');
    assert.equal(leaflet.groups.at(-1).layers.filter(l => l.kind === 'circle').at(-1).opts.radius, 1500);

    send({ angle: 16, range: 2000, data: cells(16, { 15: 4 }) });
    const groups = leaflet.groups.length;
    radar.setRadarRange(o.radarId, 3000);
    assert.equal(o.rec.range, 2000, 'ignored once the wire range is known');
    assert.equal(leaflet.groups.length, groups, 'rings untouched');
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
    o.rec.sweep = 2 ** 32 / 64 - 1;
    send({ angle: 60, range: 1000, data: cells(16, { 15: 4 }) });
    assert.equal(o.litCount(), 1);
    send({ angle: 16, range: 1000, data: cells(16) });
    assert.equal(o.rec.sweep, 1);
    // The echo stamped with a huge sequence number still clears one
    // revolution on.
    send({ angle: 60, range: 1000, data: cells(16) });
    assert.equal(o.litCount(), 0);
});

test('a length-only change clears the picture but keeps rings and anchor', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }) });
    const groups = leaflet.groups.length;
    send({ angle: 48, range: 1000, data: cells(8, { 7: 4 }) });
    assert.equal(o.rec.wireLen, 8);
    assert.equal(o.lit(7, 4), false, 'cleared');
    assert.equal(o.lit(0, 4), true, 'short spoke painted at the edge');
    assert.equal(leaflet.groups.length, groups);
});

test('a spoke without data is skipped', () => {
    const o = start();
    send({ angle: 16, range: 2000, data: [] });
    assert.equal(o.rec.wireRange, 0);
    assert.equal(o.rec.lastWireAngle, -1);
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
    const rgba = o.rec.byteToRgba32;
    assert.equal(rgba[1], 0);
    assert.equal(rgba[2], 0);
    assert.notEqual(rgba[3], 0, 'mediumReturn itself shows');
    assert.notEqual(rgba[5], 0, 'target border untouched');
    assert.notEqual(rgba[6], 0, 'doppler untouched');
    assert.equal(o.rec.bytePriority[1], 0, 'a hidden byte never wins a reduction');
    // Toggle off at runtime.
    radar.setRadarClutterFilter(false);
    assert.notEqual(o.rec.byteToRgba32[1], 0);
});

test('palette: setRadarClutterFilter applies to running and new overlays', () => {
    const a = start();
    radar.setRadarClutterFilter(true);
    assert.equal(a.rec.byteToRgba32[1], 0);
    const b = start();
    assert.equal(b.rec.byteToRgba32[1], 0);
});

test('palette: the fallback palette treats bytes 1-4 as weak', () => {
    const o = start({ legend: undefined, clutterFilter: true });
    assert.equal(o.rec.byteToRgba32[4], 0);
    assert.notEqual(o.rec.byteToRgba32[5], 0);
    assert.equal(o.rec.bytePriority[16], 255, 'fallback target border');
});

test('palette: a zero-alpha entry is fully transparent', () => {
    const o = start({ legend: { pixels: [{ type: 'normal', color: '#00000000' }, { type: 'normal', color: '#11223300' }] } });
    assert.equal(o.rec.byteToRgba32[1], 0);
    assert.equal(o.rec.bytePriority[1], 0);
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

test('antenna position from the spokes anchors canvas and rings', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    // ~40 m from the boat's reported position.
    send({ angle: 16, range: 1000, data: cells(16, { 15: 4 }), lat: 10.0002, lon: 20.0003 });
    assert.deepEqual(o.rec.antenna, { lat: 10.0002, lon: 20.0003 });
    assert.deepEqual({ lat: leaflet.anchors.at(-1).lat, lon: leaflet.anchors.at(-1).lon }, { lat: 10.0002, lon: 20.0003 });
    const ring = leaflet.groups.at(-1).layers.find(l => l.kind === 'circle');
    assert.deepEqual(ring.latlng, [10.0002, 20.0003]);

    // Sub-metre jitter does not move anything.
    const anchors = leaflet.anchors.length;
    send({ angle: 17, range: 1000, data: cells(16), lat: 10.000201, lon: 20.0003 });
    assert.equal(leaflet.anchors.length, anchors);
    assert.deepEqual(o.rec.antenna, { lat: 10.0002, lon: 20.0003 });
});

test('spokes that stop carrying a position hand the anchor back to own boat', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10.0002, lon: 20.0003 });
    send({ angle: 17, range: 1000, data: cells(16) });
    assert.equal(o.rec.antenna, null);
    assert.deepEqual({ lat: leaflet.anchors.at(-1).lat, lon: leaflet.anchors.at(-1).lon }, { lat: 10, lon: 20 });
    const ring = leaflet.groups.at(-1).layers.find(l => l.kind === 'circle');
    assert.deepEqual(ring.latlng, [10, 20]);
});

test('an antenna position far from own boat is not believed', () => {
    // A stale or simulated radar position ~1 km off.
    radar.setBoatState(10, 20, 0);
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10.009, lon: 20 });
    assert.deepEqual({ lat: leaflet.anchors.at(-1).lat, lon: leaflet.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('without a boat fix the antenna position alone places the canvas', () => {
    start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 10, lon: 20 });
    assert.deepEqual({ lat: leaflet.anchors.at(-1).lat, lon: leaflet.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('a (0, 0) or out-of-range antenna position is ignored', () => {
    radar.setBoatState(10, 20, 0);
    const o = start();
    send({ angle: 16, range: 1000, data: cells(16), lat: 0, lon: 0 });
    send({ angle: 17, range: 1000, data: cells(16), lat: 91, lon: 20 });
    assert.equal(o.rec.antenna, null);
    assert.deepEqual({ lat: leaflet.anchors.at(-1).lat, lon: leaflet.anchors.at(-1).lon }, { lat: 10, lon: 20 });
});

test('an odd maxSpokeLength still paints the outermost cells', () => {
    // 18 cells -> canvas rounded down to 8 px; the last cell reaches the rim.
    const o = start({ maxSpokeLength: 18 });
    send({ angle: 16, range: 1000, data: cells(18, { 17: 4 }) });
    assert.equal(o.rec.canvasSize, 8);
    assert.equal(o.lit(7, 4), true);
});

test('bytes past a short server legend never take fallback semantics', () => {
    const o = start();
    assert.equal(o.rec.bytePriority[16], pixelPriority('normal', 16), 'not a fallback target border');
    assert.notEqual(o.rec.byteToRgba32[16], 0, 'keeps the fallback colour');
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

test('pixelPriority matches the RadarSpokeMath.PixelPriority table', () => {
    // Same rows as PixelPriority_RanksLegendEntries in C#.
    const rows = [
        ['normal', 0, 0], ['targetBorder', 0, 0], ['normal', 1, 3], ['normal', 15, 17],
        ['normal', 197, 199], ['normal', 255, 199], ['dopplerApproaching', 17, 200],
        ['dopplerReceding', 18, 200], ['targetBorder', 16, 255], ['history', 30, 1],
        ['dopplerRain', 60, 1], [undefined, 9, 11], ['static', 9, 11],
    ];
    for (const [type, index, expected] of rows) assert.equal(pixelPriority(type, index), expected, `${type} ${index}`);
});
