// The data-ona-* kinds each Leaflet layer module names for the
// Playwright specs and for the GL popup host (OnaPlotter.UiTests/README.md,
// "DOM hooks"). domHooks.leaflet.js turns options.onaFeature and
// options.onaPopup into the attributes; these tests pin which layer and
// which popup carries which kind, on the modules' real drawing paths.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/domHookKinds.test.mjs

import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert/strict';

// Leaflet stub that records every layer a module creates. Each layer
// answers any method by returning itself (Leaflet's chaining), except
// the few readers the modules branch on; bindPopup / bindTooltip keep
// their options.
let created = [];

function isOptions(a) {
    return a !== null && typeof a === 'object' && !Array.isArray(a);
}

function layer(type, args) {
    const latlng = Array.isArray(args[0]) && typeof args[0][0] === 'number' ? args[0] : [0, 0];
    const state = {
        type,
        options: args.findLast(isOptions) ?? {},
        popupOptions: null,
        tooltipOptions: null,
    };
    const readers = {
        bindPopup: (_content, opts) => { state.popupOptions = opts ?? {}; return proxy; },
        bindTooltip: (_content, opts) => { state.tooltipOptions = opts ?? {}; return proxy; },
        getElement: () => null,
        getLatLng: () => ({ lat: latlng[0], lng: latlng[1] }),
        getLayers: () => [],
        isPopupOpen: () => false,
        hasLayer: () => false,
        getPopup: () => null,
        getTooltip: () => null,
    };
    const proxy = new Proxy(state, {
        get(target, prop) {
            if (prop in target) return target[prop];
            if (prop in readers) return readers[prop];
            if (typeof prop === 'symbol' || prop === 'then') return undefined;
            return () => proxy;
        },
    });
    created.push(proxy);
    return proxy;
}

// Any L.<factory>(...) builds a recorded layer; L.DomEvent and friends
// are no-ops.
const noop = new Proxy({}, { get: () => () => {} });
globalThis.L = new Proxy({}, {
    get(_target, prop) {
        if (prop === 'DomEvent' || prop === 'DomUtil' || prop === 'Util') return noop;
        if (prop === 'latLng') return (lat, lng) => ({ lat, lng });
        if (prop === 'point') return (x, y) => ({ x, y });
        return (...args) => layer(String(prop), args);
    },
});

// Map stub: every method chains; panes exist; zoom 14 shows AIS labels.
const panes = {};
const map = new Proxy({}, {
    get(_target, prop) {
        if (prop === 'getZoom') return () => 14;
        if (prop === 'getPane') return (name) => panes[name];
        if (prop === 'createPane') return (name) => (panes[name] = { style: {} });
        if (prop === 'hasLayer') return () => false;
        if (prop === 'latLngToLayerPoint' || prop === 'latLngToContainerPoint') return () => ({ x: 0, y: 0 });
        if (typeof prop === 'symbol' || prop === 'then') return undefined;
        return () => map;
    },
});

const colors = new Proxy({}, { get: () => '#123456' });
const editModeDeps = {
    getEditModeFlags: () => ({ routeEdit: false, polygonEdit: false, measure: false }),
    editModeAddPoint() {},
};

const popupKinds = () => created.filter(l => l.popupOptions).map(l => l.popupOptions.onaPopup);
const featureKinds = () => created.map(l => l.options.onaFeature).filter(k => k !== undefined);

beforeEach(() => { created = []; });

describe('saved routes (routeLayer.js)', () => {
    it('names the hit line, and both lines open a route popup', async () => {
        const mod = await import('../routeLayer.js');
        mod.init(map, { colors, getDotNetRef: () => null });
        mod.updateRoute('r1', 'Passage', [[54, 11], [54.1, 11.1]], 6.2, null);
        assert.deepEqual(featureKinds(), ['route-hit']);
        assert.deepEqual(popupKinds(), ['route', 'route']);
        mod.dispose();
    });
});

describe('waypoints (waypointLayer.js)', () => {
    async function waypointLayer() {
        const mod = await import('../waypointLayer.js');
        mod.init(map, { colors, getDotNetRef: () => null, getOwnMmsi: () => null, ...editModeDeps });
        return mod;
    }

    it('a waypoint opens a waypoint popup', async () => {
        const mod = await waypointLayer();
        mod.addWaypointMarker('w1', 54, 11, 'Buoy A', '2026-12-20T10:00:00Z', false, false);
        assert.deepEqual(popupKinds(), ['waypoint']);
        mod.dispose();
    });

    it('a cleared MOB opens a waypoint popup', async () => {
        const mod = await waypointLayer();
        mod.addWaypointMarker('m1', 54, 11, 'MOB', '2026-12-20T10:00:00Z', true, false);
        assert.deepEqual(popupKinds(), ['waypoint']);
        mod.dispose();
    });

    it('an active MOB opens the MOB popup', async () => {
        // Its on-chart labels (chartLabel.js) build their spans directly.
        const element = () => ({ style: {}, appendChild() {}, setAttribute() {} });
        globalThis.document = { createElement: element };
        try {
            const mod = await waypointLayer();
            mod.addWaypointMarker('m2', 54, 11, 'MOB', '2026-12-20T10:00:00Z', true, true);
            assert.deepEqual(popupKinds(), ['mob']);
            mod.dispose();
        } finally {
            delete globalThis.document;
        }
    });
});

describe('notes and regions', () => {
    it('a note opens a note popup', async () => {
        const mod = await import('../noteLayer.js');
        mod.init(map, { colors, getDotNetRef: () => null, ...editModeDeps });
        mod.addNoteMarker('n1', 54, 11, 'Anchorage', 'Good holding', '2026-12-20T10:00:00Z');
        assert.deepEqual(popupKinds(), ['note']);
        mod.dispose();
    });

    it('every ring of a region opens a region popup', async () => {
        const mod = await import('../regionLayer.js');
        mod.init(map, { colors, getDotNetRef: () => null, ...editModeDeps });
        const ring = [[54, 11], [54, 11.1], [54.1, 11.1]];
        mod.addRegion('g1', [ring, ring], 'Shoal', 'Keep clear', null);
        assert.deepEqual(popupKinds(), ['region', 'region']);
        mod.dispose();
    });
});

describe('AtoNs and marine POIs', () => {
    it('an AtoN opens an aton popup', async () => {
        const mod = await import('../atonLayer.js');
        mod.init(map);
        mod.setAtons([{ context: 'atons.1', lat: 54, lon: 11, title: 'Buoy', kind: 'lateral' }]);
        assert.deepEqual(popupKinds(), ['aton']);
        mod.dispose();
    });

    it('a POI opens a marine-poi popup', async () => {
        const mod = await import('../marinePoiLayer.js');
        mod.init(map);
        mod.setMarinePois([{ id: 'p1', lat: 54, lon: 11, category: 'marina', name: 'Harbour' }]);
        assert.deepEqual(popupKinds(), ['marine-poi']);
        mod.dispose();
    });
});

describe('AIS targets (aisLayer.js)', () => {
    it('the vessel marker is an ais-target that opens an ais popup', async () => {
        const mod = await import('../aisLayer.js');
        mod.init(map, {
            colors, isSlowClient: false, ...editModeDeps,
            flagUrl: () => '', rotateMarker() {},
        });
        const ok = mod.updateAisTargets({
            seq: 1, baseSeq: -1, nowUtc: '2026-12-20T10:00:00Z', removed: [],
            vessels: [{
                context: 'vessels.urn:mrn:imo:mmsi:211000001',
                lat: 54, lon: 11, rotationRad: 0, markerTone: 'ship',
                static: { name: 'SALTY BREEZE', displayName: 'SALTY BREEZE', shipColor: '#3b82f6', glyphCategory: 'sail' },
            }],
        });
        assert.equal(ok, true);
        const marker = created.find(l => l.options.onaFeature === 'ais-target');
        assert.ok(marker, 'vessel marker drawn');
        assert.equal(marker.popupOptions.onaPopup, 'ais');
        mod.dispose();
    });
});
