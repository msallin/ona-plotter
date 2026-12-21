// Tests for how leafletInterop.js follows the frame's positionStale flag
// from MapFrameBuilder: C# decides the fix is stale, the renderer only
// dims the boat, drops the COG vector C# no longer sends and marks the
// popup. (clearCurrent / clearLaylines and the north-up rotation are
// covered by leafletInterop.test.js and mapRotation.test.js.)
// Run with: node --test OnaPlotter/wwwroot/js/leafletInterop.freshness.test.js
//
// initMap builds the whole chart, so Leaflet and the DOM are replaced by
// inert stand-ins and only polylines and markers are recorded.

import { afterEach, beforeEach, describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Any property of an inert stand-in is another one and a call returns
// what `call` makes (by default another one), so initMap runs through
// code these tests don't look at.
function inert(call = inert) {
    return new Proxy(function () {}, {
        get(target, key) {
            if (key === 'then') return undefined;   // not a promise
            if (key === Symbol.toPrimitive) return () => 0;
            if (!(key in target)) target[key] = inert();
            return target[key];
        },
        apply: () => call(),
        construct: () => inert(),
    });
}

// The Leaflet map: its methods return the map, so calls chain, and
// removeLayer takes a layer off it.
function stubMap() {
    const m = new Proxy(function () {}, {
        get(target, key) {
            if (key === 'then') return undefined;
            if (key === Symbol.toPrimitive) return () => 0;
            if (!(key in target)) target[key] = inert(() => m);
            return target[key];
        },
    });
    m.removeLayer = (layer) => { layer.onMap = false; return m; };
    return m;
}

// A layer that records its points (setLatLngs), its opacity
// (setOpacity) and whether it is on the map; the rest is inert.
function recordedLayer(latlngs) {
    const layer = new Proxy({ latlngs, opacity: 1, onMap: false }, {
        get(target, key) {
            if (key === 'addTo') return () => { target.onMap = true; return layer; };
            if (key === 'setLatLngs') return (points) => { target.latlngs = points; return layer; };
            if (key === 'setOpacity') return (o) => { target.opacity = o; return layer; };
            if (key in target) return target[key];
            return inert();
        },
    });
    return layer;
}

let polylines = [];
let markers = [];
let map = null;

function recording(list) {
    return (latlngs) => {
        const layer = recordedLayer(latlngs);
        list.push(layer);
        return layer;
    };
}

globalThis.L = inert();
globalThis.L.map = () => map;
globalThis.L.polyline = (...args) => recording(polylines)(...args);
globalThis.L.marker = (...args) => recording(markers)(...args);
globalThis.L.divIcon = (options) => options;
globalThis.document = inert();
globalThis.window = inert();
globalThis.ResizeObserver = inert();
globalThis.MutationObserver = inert();
globalThis.getComputedStyle = () => ({ getPropertyValue: () => '' });

const mod = await import('./leafletInterop.js');
const { buildSelfPopupHtml } = await import('./ownBoatPopup.js');

// A frame as Blazor serialises MapFrameBuilder's FramePayload; the flags
// C# omits when false are absent.
function frame(pos = {}) {
    return {
        pos: {
            lat: 54.0, lon: 11.0, iconTrueRad: 0, cogTrueRad: null, sogMs: null, headingTrueRad: 0,
            readout: { heading: '0°T', cog: '--°' },
            ...pos,
        },
        track: null,
        course: null,
        clearCourse: false,
        current: null,
        laylines: null,
        bearingRef: { suffix: 'T', offsetDeg: 0 },
        rotation: { headUpRad: 0, courseUpRad: null },
    };
}

describe('applyFrame follows positionStale', () => {
    beforeEach(() => {
        polylines = [];
        markers = [];
        map = stubMap();
        mod.initMap('mapDiv', 54.0, 11.0, 12, inert(), false, { speedPalette: [] });
        mod.applyFrame(frame());
    });

    afterEach(() => mod.dispose());

    const boat = () => markers.find(m => m.latlngs?.[0] === 54.0);

    it('dims the boat at its last fix, and a fresh fix restores it', () => {
        mod.applyFrame(frame({ positionStale: true }));
        assert.ok(boat().opacity < 1, 'dimmed');

        mod.applyFrame(frame({ lat: 54.001 }));
        assert.equal(boat().opacity, 1);
    });

    it('marks the popup snapshot', () => {
        mod.applyFrame(frame({ positionStale: true }));
        assert.equal(boat()._onaSelfData.positionStale, true);
        mod.applyFrame(frame());
        assert.equal(boat()._onaSelfData.positionStale, false);
    });

    it('draws no COG vector from a stale fix (C# sends no COG / SOG)', () => {
        mod.applyFrame(frame({ cogTrueRad: 0.5, sogMs: 3 }));
        const vector = polylines.find(p => Array.isArray(p.latlngs) && p.latlngs.length === 2);
        assert.ok(vector, 'COG vector drawn');

        mod.applyFrame(frame({ positionStale: true }));
        assert.deepEqual(vector.latlngs, []);
    });
});

describe('own-boat popup', () => {
    it('marks a stale fix as the last one, not live', () => {
        const stale = buildSelfPopupHtml({ lat: 54, lon: 11, positionStale: true }, null, null, () => '');
        assert.match(stale, /last fix, not live/);
        const live = buildSelfPopupHtml({ lat: 54, lon: 11, positionStale: false }, null, null, () => '');
        assert.doesNotMatch(live, /not live/);
    });
});
