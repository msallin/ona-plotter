// Tests for leafletBenchLoader.js (the bench of a Leaflet map, loaded on
// demand). Run with: node --test OnaPlotter/wwwroot/js/leafletBenchLoader.test.js

import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { attachLeafletBench } from './leafletBenchLoader.js';
import { providers } from './benchProviders.js';

const tile = (drawn) => ({ current: true, loaded: true, active: drawn });

/** A Leaflet map with one tile layer and a log of the bench markers on it. */
function fakeMap() {
    const grid = { isLoading() {}, _tiles: { a: tile(false), b: tile(false), c: tile(true) } };
    return {
        grid, onMap: [],
        getPane: () => null,
        createPane: () => ({ style: {} }),
        eachLayer(fn) { fn(grid); },
        on() {},
    };
}

describe('attachLeafletBench', () => {
    let map;
    let bench;
    beforeEach(() => {
        globalThis.L = {
            divIcon: (o) => o,
            marker: () => {
                const m = {
                    bindTooltip(text) { m.label = text; return m; },
                    setTooltipContent(text) { m.label = text; },
                    setLatLng() {}, getElement: () => null,
                    addTo(to) { to.onMap.push(m); return m; },
                    remove() { map.onMap.splice(map.onMap.indexOf(m), 1); },
                };
                return m;
            },
        };
        map = fakeMap();
        bench = attachLeafletBench(map);
    });
    afterEach(() => { bench.dispose(); delete globalThis.L; });

    it('counts a tile as outstanding until the reader is there, then the map\'s', async () => {
        assert.equal(providers.pendingTiles(), 1);
        await import('./leafletBench.js');
        assert.equal(providers.pendingTiles(), 2);
        map.grid._tiles.a.active = map.grid._tiles.b.active = true;
        assert.equal(providers.pendingTiles(), 0);
    });

    it('applies the calls in order, also those made while the scene loads', async () => {
        await Promise.all([
            bench.call('setLabels', ['A', 'B']),
            bench.call('setIcons', [43, -7, 0, 1]),
        ]);
        assert.deepEqual(map.onMap.map((m) => m.label), ['B']);
    });

    it('takes the scene and the reader with the map, and draws nothing after', async () => {
        await bench.call('setIcons', [43, -7, 0, 0]);
        const late = bench.call('setIcons', [43, -7, 0, 0, 44, -7, 0, 0]);
        bench.dispose();
        await late;
        await bench.call('setIcons', [43, -7, 0, 0]);
        assert.deepEqual(map.onMap, []);
        assert.equal(providers.pendingTiles, null);
    });
});
