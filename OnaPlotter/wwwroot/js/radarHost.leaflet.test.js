// Tests for the Leaflet radar map host: the radar pane, the canvas
// layer's map wiring and sizing, the range rings and the zoom state,
// and the overlay composed on it as leafletInterop.js composes it.
// Leaflet is stubbed with just the factories the host calls.
// Run with: node --test OnaPlotter/wwwroot/js/radarHost.leaflet.test.js

import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';

// Everything the stub L builds, for assertions. What lands on a map
// (canvas layer, ring group) or comes off it is logged in the map's
// `log`, next to its on / off calls.
const built = { layers: [], groups: [] };
const addable = (o) => Object.assign(o, {
    addTo(target) { target.layers?.push(this); target.log?.push('add rings'); this.addedTo = target; return this; },
    setLatLng(ll) { this.latlng = ll; },
});
globalThis.L = {
    Layer: {
        extend(props) {
            function Layer(...args) { this.initialize(...args); built.layers.push(this); }
            Layer.prototype = Object.assign(Object.create(props), {
                // Leaflet registers the layer with the map before
                // onAdd, so a layer whose onAdd threw is still removable.
                addTo(map) { map.log.push('add canvas'); this.addedTo = map; this.onAdd(map); return this; },
                remove() { this.addedTo.log.push('remove canvas'); this.onRemove(this.addedTo); this.removed = true; return this; },
            });
            return Layer;
        },
    },
    latLngBounds: (sw, ne) => ({
        getNorthWest: () => ({ lat: ne[0], lng: sw[1] }),
        getSouthEast: () => ({ lat: sw[0], lng: ne[1] }),
    }),
    DomUtil: { setPosition(el, p) { el.position = p; }, setTransform() {} },
    layerGroup() {
        const g = addable({ layers: [], remove() { this.addedTo?.log?.push('remove rings'); this.removed = true; } });
        built.groups.push(g);
        return g;
    },
    circle: (latlng, opts) => addable({ kind: 'circle', latlng, opts }),
    marker: (latlng, opts) => addable({ kind: 'marker', latlng, opts }),
    divIcon: (o) => o,
};

// What the overlay composed on the host needs besides Leaflet: the
// painter's canvas, the spoke socket and animation frames (run at once).
// noContext: getContext('2d') answers null, as iOS does under canvas
// memory pressure.
const canvasStub = { noContext: false };
globalThis.document = {
    createElement: () => ({
        style: {},
        classes: [],
        get classList() { return { add: (c) => this.classes.push(c) }; },
        getContext: () => (canvasStub.noContext ? null : {
            createImageData: (w, h) => ({ data: new Uint8ClampedArray(w * h * 4), width: w, height: h }),
            clearRect() {},
            putImageData() {},
        }),
    }),
};
class FakeSocket {
    static all = [];
    constructor(url) { this.url = url; this.listeners = {}; FakeSocket.all.push(this); }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    close() { this.closed = true; }
}
globalThis.WebSocket = FakeSocket;
globalThis.requestAnimationFrame = (fn) => { fn(); return 0; };

const host = await import('./radarHost.leaflet.js');
const { canvasGeoLayerProps } = host._internal;
const radar = await import('./radarLayer.js');

beforeEach(() => {
    built.layers.length = 0;
    built.groups.length = 0;
    FakeSocket.all = [];
    radar.tearDownAllRadarOverlays();
    radar.setBoatState(null, null, null);
});

/** Leaflet map stand-in for the pane, the canvas layer and the host.
 *  Listeners are told apart by function and context, as in Leaflet. */
function fakeLeafletMap() {
    const panes = {};
    const events = [];
    const log = [];
    const handlers = {};
    return {
        panes, events, log, handlers,
        zoom: 15,
        getZoom() { return this.zoom; },
        getPane: (name) => panes[name],
        getPanes: () => ({ overlayPane: {}, ...panes }),
        createPane(name) {
            const pane = {
                name, style: {}, children: [],
                appendChild(el) { this.children.push(el); el.parentNode = this; },
                removeChild(el) { this.children = this.children.filter(c => c !== el); el.parentNode = null; },
            };
            panes[name] = pane;
            return pane;
        },
        on(types, fn, ctx) {
            for (const type of types.split(' ')) {
                events.push({ type, fn, on: true });
                log.push(`on ${type}`);
                (handlers[type] ??= []).push({ fn, ctx });
            }
        },
        off(types, fn, ctx) {
            for (const type of types.split(' ')) {
                events.push({ type, fn, on: false });
                log.push(`off ${type}`);
                handlers[type] = (handlers[type] ?? []).filter(h => h.fn !== fn || h.ctx !== ctx);
            }
        },
        emit(type) { for (const h of handlers[type] ?? []) h.fn.call(h.ctx); },
        /** Listener count per event type, empty types left out. */
        listening() {
            return Object.fromEntries(Object.entries(handlers).filter(([, hs]) => hs.length > 0)
                .map(([type, hs]) => [type, hs.length]));
        },
        scale: 1,
        latLngToLayerPoint(ll) {
            // Leaflet rounds layer points to whole pixels.
            const p = { x: Math.round(ll.lng * 1000 * this.scale), y: Math.round(-ll.lat * 1000 * this.scale) };
            p.subtract = (o) => ({ x: p.x - o.x, y: p.y - o.y });
            return p;
        },
    };
}
const fakeCanvas = () => {
    const classes = [];
    return { style: {}, classes, classList: { add: (c) => classes.push(c) } };
};

test('ensureRadarPane creates one pane between the chart overlays and the vector overlays', () => {
    const m = fakeLeafletMap();
    const pane = host.ensureRadarPane(m);
    assert.equal(pane.name, host.RADAR_PANE);
    assert.equal(pane.style.zIndex, '350');
    assert.ok(Number(pane.style.zIndex) > 260 && Number(pane.style.zIndex) < 400);
    assert.equal(pane.style.pointerEvents, 'none');
    assert.equal(host.ensureRadarPane(m), pane, 'idempotent');
});

test('the canvas layer lives in the radar pane and follows pinch zoom', () => {
    const m = fakeLeafletMap();
    m._zoomAnimated = true;
    const canvas = fakeCanvas();
    const layer = Object.create(canvasGeoLayerProps);
    layer.initialize(canvas, 10, 20, 1000);
    layer.onAdd(m);
    assert.equal(canvas.parentNode, m.panes[host.RADAR_PANE]);
    const resets = m.events.filter(e => e.on && e.fn === layer._reset).map(e => e.type);
    // Touch zoom moves the map through `zoom` events with no zoomanim.
    assert.ok(resets.includes('zoom'), 'zoom');
    assert.ok(resets.includes('zoomend') && resets.includes('viewreset'));
    assert.ok(m.events.some(e => e.on && e.type === 'zoomanim'));
    assert.deepEqual(canvas.classes, ['leaflet-zoom-animated'], 'rides the zoom-animation transition');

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
    const layer = Object.create(canvasGeoLayerProps);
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

test('metresPerPixel clamps the latitude like the canvas square', () => {
    const { MAX_MERCATOR_LAT } = host._internal;
    const h = host.createLeafletRadarHost(fakeLeafletMap());
    assert.equal(h.metresPerPixel(90), h.metresPerPixel(MAX_MERCATOR_LAT));
    assert.equal(h.metresPerPixel(-90), h.metresPerPixel(MAX_MERCATOR_LAT));
    assert.ok(h.metresPerPixel(90) > 0.1);
    assert.ok(h.metresPerPixel(60) > h.metresPerPixel(80));
});

test('the canvas square stays finite at the poles: the cosine is taken at the Mercator limit', () => {
    const { MAX_MERCATOR_LAT } = host._internal;
    const halfWidthDeg = (lat) => {
        const layer = Object.create(canvasGeoLayerProps);
        layer.initialize(fakeCanvas(), lat, 20, 1000);
        const b = layer._geoBounds();
        return (b.getSouthEast().lng - b.getNorthWest().lng) / 2;
    };
    const atLimit = 1000 / (111_320 * Math.cos(MAX_MERCATOR_LAT * Math.PI / 180));
    // cos(90 deg) is 6e-17, not 0: unclamped, the square would be ~1e14 degrees wide.
    for (const lat of [90, 89.9999, -90, MAX_MERCATOR_LAT]) {
        assert.ok(Math.abs(halfWidthDeg(lat) - atLimit) < 1e-9, `lat ${lat}`);
    }
    // Below the limit the plain cosine correction applies.
    assert.ok(Math.abs(halfWidthDeg(60) - 1000 / (111_320 * 0.5)) < 1e-9);
});

test('attach puts the canvas in the radar pane at the anchor; detach takes it off', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    const canvas = fakeCanvas();
    h.attach(canvas, 10, 20, 1000);
    assert.equal(built.layers.length, 1);
    assert.equal(canvas.parentNode, m.panes[host.RADAR_PANE]);
    assert.equal(canvas.style.position, 'absolute');
    assert.equal(canvas.style.imageRendering, 'pixelated');
    // 1000 m at the anchor: ~0.009 deg of latitude either side.
    const at = canvas.position;
    assert.deepEqual(at, { x: Math.round((20 - 1000 / (111_320 * Math.cos(10 * Math.PI / 180))) * 1000),
        y: Math.round(-(10 + 1000 / 111_320) * 1000), subtract: at.subtract });

    h.updateAnchor(10.01, 20, 1000);
    assert.notDeepEqual(canvas.position, at);

    h.detach();
    assert.equal(canvas.parentNode, null);
    assert.equal(built.layers[0].removed, true);
    h.detach();     // idempotent
});

/** Ring spec as radarLayer.js builds it. */
const ringSpec = (lat, lon, color = '#94a3b8') => ({
    lat, lon, color,
    rings: [{ radiusM: 926, active: false }, { radiusM: 1852, active: true }],
});

test('setRings draws dashed inner and solid outer rings with labels in the overlay pane', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    h.setRings(ringSpec(10, 20, 'rgba(255, 120, 120, 0.55)'));
    assert.equal(built.groups.length, 1);
    const group = built.groups[0];
    assert.equal(group.addedTo, m);
    const circles = group.layers.filter(l => l.kind === 'circle');
    const labels = group.layers.filter(l => l.kind === 'marker');
    assert.deepEqual(circles.map(c => c.opts), [
        { radius: 926, className: 'radar-ring', color: 'rgba(255, 120, 120, 0.55)', weight: 1, opacity: 0.4,
            dashArray: '4,5', fill: false, interactive: false, pane: 'overlayPane' },
        { radius: 1852, className: 'radar-ring', color: 'rgba(255, 120, 120, 0.55)', weight: 2, opacity: 0.9,
            dashArray: null, fill: false, interactive: false, pane: 'overlayPane' },
    ]);
    assert.ok(circles.every(c => c.latlng[0] === 10 && c.latlng[1] === 20));
    // Labels sit due north on each ring; the unit is wrapped for CSS.
    assert.deepEqual(labels.map(l => l.latlng), [[10 + 926 / 111_320, 20], [10 + 1852 / 111_320, 20]]);
    assert.deepEqual(labels.map(l => l.opts.icon), [
        { className: 'radar-ring-label', html: '0.5<span class="radar-ring-label-unit"> nm</span>',
            iconSize: [60, 18], iconAnchor: [30, 18] },
        { className: 'radar-ring-label radar-ring-label--active',
            html: '1<span class="radar-ring-label-unit"> nm</span>', iconSize: [60, 18], iconAnchor: [30, 18] },
    ]);
    assert.ok(labels.every(l => l.opts.interactive === false && l.opts.keyboard === false
        && l.opts.pane === 'overlayPane'));
});

test('setRings replaces the rings; null removes them; moveRings recentres in place', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    h.moveRings(1, 2);   // no rings yet: nothing to move
    h.setRings(ringSpec(10, 20));
    const first = built.groups[0];
    h.setRings(ringSpec(10, 20));
    assert.equal(first.removed, true);
    assert.equal(built.groups.length, 2);

    const current = built.groups[1];
    h.moveRings(11, 21);
    const circles = current.layers.filter(l => l.kind === 'circle');
    const labels = current.layers.filter(l => l.kind === 'marker');
    assert.ok(circles.every(c => c.latlng[0] === 11 && c.latlng[1] === 21));
    assert.deepEqual(labels.map(l => l.latlng), [[11 + 926 / 111_320, 21], [11 + 1852 / 111_320, 21]]);
    assert.equal(built.groups.length, 2, 'no rebuild');

    h.setRings(null);
    assert.equal(current.removed, true);
    assert.equal(built.groups.length, 2);
    h.setRings(null);   // idempotent
});

test('a ring that formats to nothing gets an empty label', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    h.setRings({ lat: 10, lon: 20, color: '#fff', rings: [{ radiusM: 0, active: true }] });
    assert.equal(built.groups[0].layers.find(l => l.kind === 'marker').opts.icon.html, '');
});

test('detach removes canvas and rings; dispose also drops the zoom listeners', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    h.attach(fakeCanvas(), 10, 20, 1000);
    h.setRings(ringSpec(10, 20));
    h.dispose();
    assert.equal(built.layers[0].removed, true);
    assert.equal(built.groups[0].removed, true);
    assert.equal(m.events.filter(e => !e.on && e.type === 'zoomstart').length, 1);
    m.emit('zoomstart');
    assert.equal(h.isZooming(), false, 'no longer listening');
    h.dispose();    // idempotent
    // The canvas layer's four events plus the two zoom events, once.
    assert.equal(m.events.filter(e => !e.on).length, 6);
});

test('isZooming follows zoomstart .. zoomend', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    assert.equal(h.isZooming(), false);
    m.emit('zoomstart');
    assert.equal(h.isZooming(), true);
    m.emit('zoomend');
    assert.equal(h.isZooming(), false);
});

test('onZoomEnd calls every listener after each zoom; unsubscribe and dispose remove them', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    let a = 0;
    let b = 0;
    m.emit('zoomend'); // no listener yet: nothing to call
    const offA = h.onZoomEnd(() => a++);
    h.onZoomEnd(() => b++);
    m.emit('zoomstart');
    assert.equal(a + b, 0);
    m.emit('zoomend');
    assert.deepEqual([a, b], [1, 1]);
    offA();
    m.emit('zoomend');
    assert.deepEqual([a, b], [1, 2]);
    h.dispose();
    m.emit('zoomend');
    assert.deepEqual([a, b], [1, 2]);
    // Dispose lets the listeners go, not only the map's zoomend handler.
    assert.equal(h._zoomEndListeners.size, 0);
});

test('the Leaflet host implements the map-host interface, and the overlay uses nothing else', async () => {
    const fs = await import('node:fs');
    const hostSource = fs.readFileSync(new URL('./radarHost.leaflet.js', import.meta.url), 'utf8');
    const block = hostSource.slice(hostSource.indexOf('// Map-host interface'), hostSource.indexOf('// Dependency note'));
    const names = [...block.matchAll(/^\/\/ {3}(\w+)\(/gm)].map(m => m[1]);
    assert.deepEqual(names.sort(), ['attach', 'detach', 'dispose', 'isAlive', 'isZooming', 'metresPerPixel',
        'moveRings', 'onZoomEnd', 'setRings', 'updateAnchor'].sort());
    const h = host.createLeafletRadarHost(fakeLeafletMap());
    for (const name of names) assert.equal(typeof h[name], 'function', name);
    const overlaySource = fs.readFileSync(new URL('./radarLayer.js', import.meta.url), 'utf8');
    const used = new Set([...overlaySource.matchAll(/mapHost\.(\w+)/g)].map(m => m[1]));
    for (const name of used) assert.ok(names.includes(name), `radarLayer.js uses mapHost.${name}, not in the interface`);
});

test('metresPerPixel halves per zoom level and shrinks with latitude', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    m.zoom = 0;
    assert.equal(h.metresPerPixel(0), 40_075_016.686 / 256);
    m.zoom = 15;
    // ~4.7 m per pixel at latitude 10, zoom 15.
    assert.ok(Math.abs(h.metresPerPixel(10) - 4.7) < 0.01);
    m.zoom = 16;
    assert.ok(Math.abs(h.metresPerPixel(10) - 2.35) < 0.01);
    assert.ok(h.metresPerPixel(60) < h.metresPerPixel(10));
});

test('isAlive is false once the map lost its panes', () => {
    const m = fakeLeafletMap();
    assert.equal(host.createLeafletRadarHost(m).isAlive(), true);
    // map.remove() wipes _panes: getPanes answers without overlayPane.
    assert.equal(host.createLeafletRadarHost({ ...m, getPanes: () => ({}) }).isAlive(), false);
    assert.equal(host.createLeafletRadarHost({ ...m, getPanes: () => undefined }).isAlive(), false);
    assert.equal(host.createLeafletRadarHost({ on() {} }).isAlive(), false, 'not a map');
});

test('attach replaces a canvas layer whose addTo threw: one layer, one set of listeners', () => {
    const m = fakeLeafletMap();
    const h = host.createLeafletRadarHost(m);
    const on = m.on;
    let failNext = true;
    // The first addTo dies registering zoomanim, after the canvas went
    // into the pane and the reset events were registered.
    m.on = function (types, fn, ctx) {
        if (types === 'zoomanim' && failNext) {
            failNext = false;
            throw new Error('map busy');
        }
        return on.call(this, types, fn, ctx);
    };
    const canvas = fakeCanvas();
    assert.throws(() => h.attach(canvas, 10, 20, 1000), /map busy/);
    h.attach(canvas, 10, 20, 1000);

    assert.equal(built.layers.length, 2);
    assert.equal(built.layers[0].removed, true, 'the half-added layer came off');
    assert.notEqual(built.layers[1].removed, true);
    assert.deepEqual(m.panes[host.RADAR_PANE].children, [canvas], 'the canvas is in the pane once');
    assert.deepEqual(m.listening(), { zoomstart: 1, zoomend: 2, zoom: 1, viewreset: 1, zoomanim: 1 },
        'the host zoom pair plus one canvas layer');

    h.dispose();
    assert.deepEqual(m.listening(), {});
});

/** Start config for the composed overlay. */
const overlayCfg = (radarId) => ({
    radarId, spokeDataUrl: `ws://radar/${radarId}`,
    spokesPerRevolution: 64, maxSpokeLength: 16, range: 1000,
});

test('an overlay enabled on a Leaflet map follows fix, move, range change, fix loss and disable', () => {
    radar.setRangeRingsConfig(true, 2);
    const m = fakeLeafletMap();
    const canvasLayer = ['on zoom', 'on zoomend', 'on viewreset', 'on zoomanim'];
    const canvasLayerOff = ['off zoom', 'off zoomend', 'off viewreset', 'off zoomanim'];
    const take = () => m.log.splice(0);

    // No fix yet: only the host's zoom listeners; nothing on the chart.
    assert.equal(radar.enableRadarOverlay({ map: m }, overlayCfg('e')), true);
    assert.deepEqual(take(), ['on zoomstart', 'on zoomend']);
    assert.equal(built.layers.length, 0);

    // First fix: the canvas goes on the chart, then the rings.
    radar.setBoatState(10, 20, 0);
    assert.deepEqual(take(), ['add canvas', ...canvasLayer, 'add rings']);
    const canvas = built.layers[0]._canvas;
    assert.equal(canvas.parentNode, m.panes[host.RADAR_PANE]);
    assert.deepEqual(canvas.classes, ['radar-overlay']);
    assert.equal(canvas.style.opacity, '0.75');
    const rings = built.groups[0];
    const circles = () => built.groups.at(-1).layers.filter(l => l.kind === 'circle');
    assert.deepEqual(circles().map(c => c.opts.radius), [500, 1000]);

    // A move repositions canvas and rings in place: nothing added or removed.
    const placed = canvas.position;
    radar.setBoatState(10.001, 20, 0);
    assert.deepEqual(take(), []);
    assert.notDeepEqual(canvas.position, placed);
    assert.ok(circles().every(c => c.latlng[0] === 10.001 && c.latlng[1] === 20));

    // A range change rebuilds the rings at the new range; the canvas stays.
    const width = canvas.style.width;
    radar.setRadarRange('e', 2000);
    assert.deepEqual(take(), ['remove rings', 'add rings']);
    assert.equal(rings.removed, true);
    assert.deepEqual(circles().map(c => c.opts.radius), [1000, 2000]);
    assert.notEqual(canvas.style.width, width, 'the canvas covers the new range');

    // Fix lost: canvas and rings leave the chart; the next fix brings them back.
    radar.setBoatState(null, null, 0);
    assert.deepEqual(take(), ['remove canvas', ...canvasLayerOff, 'remove rings']);
    assert.equal(canvas.parentNode, null);
    radar.setBoatState(10, 20, 0);
    assert.deepEqual(take(), ['add canvas', ...canvasLayer, 'add rings']);

    // Disable: canvas, rings, then the host's zoom listeners.
    radar.disableRadarOverlay('e');
    assert.deepEqual(take(), ['remove canvas', ...canvasLayerOff, 'remove rings', 'off zoomstart', 'off zoomend']);
    assert.deepEqual(m.listening(), {}, 'no listener left on the map');
    assert.equal(FakeSocket.all[0].closed, true);
    assert.equal(radar._internal.activeRadarCount(), 0);
    radar.setRangeRingsConfig(true, 4);
});

test('an overlay that cannot get a canvas context drops the Leaflet host it built', () => {
    const m = fakeLeafletMap();
    canvasStub.noContext = true;
    try {
        assert.throws(() => radar.enableRadarOverlay({ map: m }, overlayCfg('n')), TypeError);
    } finally {
        canvasStub.noContext = false;
    }
    assert.deepEqual(m.log, ['on zoomstart', 'on zoomend', 'off zoomstart', 'off zoomend']);
    assert.deepEqual(m.listening(), {});
    assert.equal(radar._internal.activeRadarCount(), 0);
    assert.equal(FakeSocket.all.length, 0);
});
