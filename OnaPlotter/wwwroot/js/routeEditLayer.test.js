// Tests for routeEditLayer.js: how many Leaflet layers loading and
// editing a route creates. Leaflet is stubbed with the surface the
// module touches and every created / removed layer is counted.
//
// Pins that opening a long route (an imported GPX track) for editing
// costs one marker per waypoint and at most one leg label per leg,
// built once. Leg labels are Leaflet tooltips, each of which forces
// a page layout, so the count of created labels is the cost.
//
// Run with: node --test OnaPlotter/wwwroot/js/routeEditLayer.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

function fakeLayer(kind, counts) {
    counts[kind]++;
    return {
        kind,
        handlers: {},
        on(evt, fn) { this.handlers[evt] = fn; return this; },
        addTo(container) { container.addLayer(this); return this; },
        setLatLngs() { counts.setLatLngs++; return this; },
        setLatLng() { counts.tooltipMoves++; return this; },
        setContent() { return this; },
    };
}

// Fresh module instance per test (module-scope edit state) with its
// own Leaflet stub.
async function freshLayer() {
    const counts = {
        marker: 0, polyline: 0, tooltip: 0, layerGroup: 0,
        setLatLngs: 0, tooltipMoves: 0, removed: 0,
    };
    const layerGroup = () => {
        counts.layerGroup++;
        const group = {
            layers: new Set(),
            addLayer(l) { this.layers.add(l); },
            removeLayer(l) { counts.removed++; this.layers.delete(l); },
            addTo() { return this; },
            count(kind) { return [...this.layers].filter(l => l.kind === kind).length; },
        };
        counts.group = group;
        return group;
    };
    globalThis.L = {
        layerGroup,
        marker: () => fakeLayer('marker', counts),
        polyline: () => fakeLayer('polyline', counts),
        tooltip: () => fakeLayer('tooltip', counts),
        divIcon: () => ({}),
    };
    globalThis.requestAnimationFrame = () => 0;
    const mod = await import(`./routeEditLayer.js?t=${Date.now()}_${Math.random()}`);
    mod.init({ removeLayer() {} }, { colors: { current: '#000' }, pointToSegmentPixels: () => 0 });
    return { mod, counts };
}

// [lat, lon] pairs along a parallel, ~70 m apart.
function route(n) {
    return Array.from({ length: n }, (_, i) => [60.0, 23.4 + i * 0.00125]);
}

describe('loadRouteForEdit', () => {
    it('builds one marker per waypoint and one label per leg, once', async () => {
        // Hand-planned route: labels on every leg.
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(10));

        assert.equal(counts.marker, 10);
        assert.equal(counts.polyline, 2, 'dashed line + hit line');
        assert.equal(counts.tooltip, 9, 'no label is created twice');
        assert.equal(counts.removed, 0);
        assert.equal(counts.group.count('tooltip'), 9);
        assert.deepEqual(mod.getEditRouteState().coords, route(10));
    });

    it('labels every leg up to the limit', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(mod.MAX_LEG_LABELS + 1));
        assert.equal(counts.tooltip, mod.MAX_LEG_LABELS);
    });

    it('skips leg labels above the limit', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(mod.MAX_LEG_LABELS + 2));
        assert.equal(counts.marker, mod.MAX_LEG_LABELS + 2);
        assert.equal(counts.tooltip, 0);
    });

    it('opens a 4000-waypoint GPX import with linear work', async () => {
        // Track-only GPX thinned to 10 m keeps thousands of vertices.
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(4000));
        assert.equal(counts.marker, 4000);
        assert.equal(counts.polyline, 2);
        assert.equal(counts.setLatLngs, 0, 'polyline is built once, not redrawn per vertex');
        assert.equal(counts.tooltip, 0);
    });

    it('copies the input so later edits do not write into the caller array', async () => {
        const { mod } = await freshLayer();
        const input = route(3);
        mod.loadRouteForEdit(input);
        mod.reverseEditRoute();
        assert.deepEqual(input, route(3));
    });

    it('handles empty and single-point routes', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit([]);
        assert.equal(counts.marker, 0);
        assert.equal(counts.polyline, 0);
        mod.loadRouteForEdit(route(1));
        assert.equal(counts.marker, 1);
        assert.equal(counts.polyline, 0);
        assert.equal(counts.tooltip, 0);
    });
});

describe('leg labels on edits', () => {
    it('appending a waypoint adds one label and keeps the rest', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(5));
        mod.addEditWaypoint(60.0, 23.5);
        assert.equal(counts.tooltip, 5);
        assert.equal(counts.removed, 0);
        assert.equal(counts.group.count('tooltip'), 5);
    });

    it('removing a waypoint drops one label and reuses the others', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(5));
        mod.removeRouteEditWaypoint(4);
        assert.equal(counts.tooltip, 4, 'no label recreated');
        assert.equal(counts.group.count('tooltip'), 3);
    });

    it('removing a waypoint moves only the labels whose leg changed', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(5));
        const movesAfterLoad = counts.tooltipMoves;
        mod.removeRouteEditWaypoint(3);
        // Legs 0 and 1 keep their vertices; only leg 2 now spans 2 -> 4.
        assert.equal(counts.tooltip, 4);
        assert.equal(counts.group.count('tooltip'), 3);
        assert.equal(counts.tooltipMoves - movesAfterLoad, 1);
    });

    it('dropping back to the limit labels every leg again', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(mod.MAX_LEG_LABELS + 2));
        mod.removeRouteEditWaypoint(0);
        assert.equal(counts.group.count('tooltip'), mod.MAX_LEG_LABELS);
    });

    it('crossing the limit by appending removes every label', async () => {
        const { mod, counts } = await freshLayer();
        mod.loadRouteForEdit(route(mod.MAX_LEG_LABELS + 1));
        mod.addEditWaypoint(61.0, 24.0);
        assert.equal(counts.group.count('tooltip'), 0);
    });
});

// Origins: each vertex's index in the route as loaded (-1 = added in
// this session). C# maps the source route's point names and
// descriptions onto the saved geometry by these, so every edit that
// reorders, adds or removes vertices must keep them in step with the
// coords.
describe('origins', () => {
    // Map / Leaflet surface the leg-insert path needs on top of the
    // shared stub: identity projection, pass-through latLng.
    async function editable(n) {
        const ctx = await freshLayer();
        globalThis.L.latLng = (lat, lng) => ({ lat, lng });
        globalThis.L.DomEvent = { stopPropagation() {} };
        ctx.mod.init(
            { removeLayer() {}, latLngToLayerPoint: ll => ll },
            { colors: { current: '#000' }, pointToSegmentPixels: () => 0 });
        ctx.mod.loadRouteForEdit(route(n));
        return ctx;
    }

    const origins = (mod) => mod.getEditRouteState().origins;

    it('a loaded route maps every vertex to itself', async () => {
        const { mod } = await editable(4);
        assert.deepEqual(origins(mod), [0, 1, 2, 3]);
        assert.deepEqual(mod.getEditRouteState().coords, route(4));
    });

    it('an appended waypoint has no origin', async () => {
        const { mod } = await editable(3);
        mod.addEditWaypoint(60.1, 23.5);
        assert.deepEqual(origins(mod), [0, 1, 2, -1]);
    });

    it('a vertex inserted on a leg has no origin and shifts the rest', async () => {
        // pointToSegmentPixels is 0 for every leg, so leg 0 wins and
        // the new vertex lands at index 1.
        const { mod, counts } = await editable(3);
        const hitLine = [...counts.group.layers].find(l => l.kind === 'polyline' && l.handlers.click);
        hitLine.handlers.click({ latlng: { lat: 60.05, lng: 23.401 } });
        assert.deepEqual(origins(mod), [0, -1, 1, 2]);
        assert.equal(mod.getEditRouteState().coords.length, 4);
    });

    it('removing a vertex drops its origin', async () => {
        const { mod } = await editable(4);
        mod.removeRouteEditWaypoint(1);
        assert.deepEqual(origins(mod), [0, 2, 3]);
    });

    it('reversing reverses the origins with the coords', async () => {
        const { mod } = await editable(3);
        mod.addEditWaypoint(60.1, 23.5);
        mod.reverseEditRoute();
        assert.deepEqual(origins(mod), [-1, 2, 1, 0]);
    });

    it('dragging a vertex keeps its origin', async () => {
        const { mod, counts } = await editable(3);
        const marker = [...counts.group.layers].filter(l => l.kind === 'marker')[1];
        marker.handlers.drag({ target: { getLatLng: () => ({ lat: 60.2, lng: 23.6 }) } });
        assert.deepEqual(origins(mod), [0, 1, 2]);
        assert.deepEqual(mod.getEditRouteState().coords[1], [60.2, 23.6]);
    });

    it('there is no state without an edit, and none is left for the next', async () => {
        const { mod, counts } = await editable(3);
        const hitLine = [...counts.group.layers].find(l => l.kind === 'polyline' && l.handlers.click);
        hitLine.handlers.click({ latlng: { lat: 60.05, lng: 23.401 } });
        mod.stopRouteEdit();
        assert.equal(mod.getEditRouteState(), null);
        mod.startRouteEdit();
        assert.deepEqual(mod.getEditRouteState(), { coords: [], origins: [] });
        assert.equal(mod.consumeSuppressNextMapClick(), false);
    });

    it('a fresh route numbers nothing from a source', async () => {
        const { mod } = await freshLayer();
        mod.startRouteEdit();
        mod.addEditWaypoint(60.0, 23.4);
        mod.addEditWaypoint(60.1, 23.5);
        assert.deepEqual(origins(mod), [-1, -1]);
    });
});
