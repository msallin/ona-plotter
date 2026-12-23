// Tests for leafletBench.js (the bench scene on a Leaflet map).
// Run with: node --test OnaPlotter/wwwroot/js/leafletBench.test.js

import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { trackRuns, leafletPendingTiles, createLeafletBenchScene, BENCH_PANE, ICON_STRIDE, ICON_HTML } from './leafletBench.js';

// Minimal Leaflet: markers and polylines that record what the scene
// does to them, and a map with panes.
function fakeLeaflet() {
    const created = { markers: [], polylines: [] };
    globalThis.L = {
        divIcon: (opts) => ({ opts }),
        marker(latLng, opts) {
            const rot = { style: { transform: '' } };
            const m = {
                latLng, opts, tooltip: null, tooltipOpts: null, onMap: false, setLatLngCalls: 0,
                bindTooltip(content, o) { this.tooltip = content; this.tooltipOpts = o; return this; },
                setTooltipContent(content) { this.tooltip = content; return this; },
                setLatLng(ll) { this.latLng = ll; this.setLatLngCalls++; return this; },
                addTo() { this.onMap = true; return this; },
                remove() { this.onMap = false; return this; },
                getElement() { return { firstChild: rot }; },
                rot,
            };
            created.markers.push(m);
            return m;
        },
        polyline(latLngs, opts) {
            const p = { latLngs, opts, onMap: false, addTo() { this.onMap = true; return this; }, remove() { this.onMap = false; } };
            created.polylines.push(p);
            return p;
        },
    };
    const panes = new Map();
    const map = {
        getPane: (n) => panes.get(n),
        createPane: (n) => { const p = { style: {} }; panes.set(n, p); return p; },
        panes,
    };
    return { created, map };
}

const icons = (...rows) => rows.flat();

describe('trackRuns', () => {
    it('one run per colour; a segment takes its first point\'s bucket; runs share their joint', () => {
        const runs = trackRuns([0, 0, 1, 0, 2, 0, 3, 0], [5, 5, 7, 7]);
        assert.deepEqual(runs, [
            { bucket: 5, latLngs: [[0, 0], [0, 1], [0, 2]] },
            { bucket: 7, latLngs: [[0, 2], [0, 3]] },
        ]);
    });

    it('the last point\'s bucket colours nothing (no segment starts there)', () => {
        assert.deepEqual(trackRuns([0, 0, 1, 0, 2, 0], [5, 5, 9]).map((r) => r.bucket), [5]);
    });

    it('a single point or none draws nothing', () => {
        assert.deepEqual(trackRuns([0, 0], [1]), []);
        assert.deepEqual(trackRuns([], []), []);
    });

    it('refuses a bucket count that is not one per point', () => {
        assert.throws(() => trackRuns([0, 0, 1, 0], [1]), /one bucket per/);
        assert.throws(() => trackRuns([0, 0, 1], [1, 1]), /one bucket per/);
    });
});

describe('leafletPendingTiles', () => {
    // A map with Leaflet's layer events; tile layers carry _tiles.
    function fakeMap(initial) {
        const handlers = {};
        const layers = [...initial];
        return {
            eachLayer(fn) { for (const l of layers) fn(l); },
            on(type, fn) { handlers[type] = fn; },
            add(layer) { layers.push(layer); handlers.layeradd({ layer }); },
            remove(layer) { layers.splice(layers.indexOf(layer), 1); handlers.layerremove({ layer }); },
        };
    }
    const grid = (tiles) => ({ isLoading: () => false, _tiles: tiles });
    const tile = (current, loaded, active) => ({ current, loaded, active });

    it('counts current tiles not yet drawn at full opacity, on every tile layer', () => {
        const base = grid({ a: tile(true, 1, true), b: tile(true, 1, false), c: tile(true, 0, false), old: tile(false, 0, false) });
        const overlay = grid({ d: tile(true, 1, true) });
        const read = leafletPendingTiles(fakeMap([base, overlay, { getLatLng() {} }]));
        // b is fading in, c is loading; old is a tile of another level.
        assert.equal(read(), 2);
        base._tiles.b.active = true;
        base._tiles.c.loaded = 1;
        base._tiles.c.active = true;
        assert.equal(read(), 0);
    });

    it('follows tile layers added and removed after it was made, and ignores markers', () => {
        const map = fakeMap([]);
        const read = leafletPendingTiles(map);
        const chart = grid({ a: tile(true, 0, false) });
        map.add({ getLatLng() {} });
        map.add(chart);
        map.add(chart);
        assert.equal(read(), 1, 'a layer added twice counts once');
        map.remove(chart);
        assert.equal(read(), 0);
    });
});

describe('createLeafletBenchScene', () => {
    let leaflet;
    beforeEach(() => { leaflet = fakeLeaflet(); });
    afterEach(() => { delete globalThis.L; });

    it('creates its pane once, above the markers and click-through', () => {
        createLeafletBenchScene(leaflet.map);
        createLeafletBenchScene(leaflet.map);
        const pane = leaflet.map.panes.get(BENCH_PANE);
        assert.equal(leaflet.map.panes.size, 1);
        assert.equal(pane.style.zIndex, '610');
        assert.equal(pane.style.pointerEvents, 'none');
    });

    it('draws one turned, labelled marker per icon', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        scene.setLabels(['NORTH STAR 001', 'SEA WIND 002']);
        scene.setIcons(icons([43.2, -7.6, 90, 1], [43.21, -7.61, 180, 0]));
        const [a, b] = leaflet.created.markers;
        assert.equal(ICON_STRIDE, 4);
        assert.deepEqual(a.latLng, [43.2, -7.6]);
        assert.equal(a.tooltip, 'SEA WIND 002');
        assert.equal(a.tooltipOpts.permanent, true);
        assert.equal(a.rot.style.transform, 'rotate(90deg)');
        assert.equal(b.tooltip, 'NORTH STAR 001');
        assert.equal(a.opts.pane, BENCH_PANE);
        assert.equal(a.opts.interactive, false);
    });

    it('a later batch moves the markers it has instead of rebuilding them', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        scene.setLabels(['A', 'B']);
        scene.setIcons(icons([1, 1, 10, 0], [2, 2, 20, 1]));
        scene.setIcons(icons([1.1, 1.1, 15, 0], [2.1, 2.1, 20, 1]));
        assert.equal(leaflet.created.markers.length, 2);
        const [a, b] = leaflet.created.markers;
        assert.deepEqual(a.latLng, [1.1, 1.1]);
        assert.equal(a.rot.style.transform, 'rotate(15deg)');
        assert.equal(b.rot.style.transform, 'rotate(20deg)');
    });

    it('a shorter batch removes the extra markers, a longer one adds only the difference', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        scene.setIcons(icons([1, 1, 0, 0], [2, 2, 0, 0], [3, 3, 0, 0]));
        scene.setIcons(icons([1, 1, 0, 0]));
        assert.deepEqual(leaflet.created.markers.map((m) => m.onMap), [true, false, false]);
        scene.setIcons(icons([1, 1, 0, 0], [2, 2, 0, 0]));
        assert.equal(leaflet.created.markers.length, 4);
    });

    it('new labels relabel the markers already drawn', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        scene.setIcons(icons([1, 1, 0, 0]));
        assert.equal(leaflet.created.markers[0].tooltip, '', 'no label table yet');
        scene.setLabels(['LATE LABEL']);
        assert.equal(leaflet.created.markers[0].tooltip, 'LATE LABEL');
    });

    it('refuses a batch that is not whole icons', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        assert.throws(() => scene.setIcons([1, 2, 3]), /icons come in 4s/);
    });

    it('draws the track in its bucket colours and replaces it on the next call', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        const palette = ['#000', '#111', '#222'];
        scene.setTrack([0, 0, 1, 0, 2, 0], [0, 2, 2], palette);
        assert.deepEqual(leaflet.created.polylines.map((p) => p.opts.color), ['#000', '#222']);
        scene.setTrack([0, 0, 1, 0], [9, 9], palette);
        assert.deepEqual(leaflet.created.polylines.map((p) => p.onMap), [false, false, true]);
        assert.equal(leaflet.created.polylines[2].opts.color, '#222', 'a bucket past the palette takes its last colour');
    });

    it('clear() removes every marker and line', () => {
        const scene = createLeafletBenchScene(leaflet.map);
        scene.setIcons(icons([1, 1, 0, 0]));
        scene.setTrack([0, 0, 1, 0], [0, 0], ['#000']);
        scene.clear();
        assert.ok(leaflet.created.markers.every((m) => !m.onMap));
        assert.ok(leaflet.created.polylines.every((p) => !p.onMap));
    });
});

describe('ICON_HTML', () => {
    it('turns a block box: a transform on an inline span would do nothing', () => {
        assert.match(ICON_HTML, /^<span class="bench-icon-rot" style="display:block;width:24px;height:24px">/);
    });
});
