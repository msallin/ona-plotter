// Tests for applyFrame in leafletInterop.js: what the per-tick frame
// from MapFrameBuilder leaves on the chart.
// Run with: node --test OnaPlotter/wwwroot/js/leafletInterop.frame.test.js
//
// initMap builds the whole chart (controls, panes, DOM listeners), so
// Leaflet and the DOM are replaced by inert stand-ins and only the
// polylines are recorded: each one knows whether it is on the map.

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

// The Leaflet map: its methods return the map, so calls chain
// (`L.map(...).setView(...)`), and removeLayer takes a layer off it.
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

// A polyline that records its options and whether it is on the map;
// the rest of its API is inert.
function recordedPolyline(options) {
    const line = new Proxy({ options, onMap: false }, {
        get(target, key) {
            if (key === 'addTo') return () => { target.onMap = true; return line; };
            if (key in target) return target[key];
            return inert();
        },
    });
    return line;
}

let polylines = [];
let map = null;

globalThis.L = inert();
globalThis.L.map = () => map;
globalThis.L.polyline = (latlngs, options) => {
    const line = recordedPolyline(options);
    polylines.push(line);
    return line;
};
globalThis.document = inert();
globalThis.window = inert();
globalThis.ResizeObserver = inert();
globalThis.MutationObserver = inert();
globalThis.getComputedStyle = () => ({ getPropertyValue: () => '' });

const mod = await import('./leafletInterop.js');

// The polylines a call creates.
function drawnBy(fn) {
    const before = polylines.length;
    fn();
    return polylines.slice(before);
}

// A frame as Blazor serialises MapFrameBuilder's FramePayload.
function frame(fields) {
    return {
        pos: { lat: 54.0, lon: 11.0, headingRad: 0, cogRad: 0, sogMs: 0, headingTrueRad: 0 },
        track: null,
        course: null,
        clearCourse: false,
        current: null,
        clearCurrent: false,
        laylines: null,
        clearLaylines: false,
        ...fields,
    };
}

describe('applyFrame', () => {
    // The chart with the boat on it, so a frame draws only what it adds.
    beforeEach(() => {
        polylines = [];
        map = stubMap();
        mod.initMap('mapDiv', 54.0, 11.0, 12, inert(), false, { speedPalette: [] });
        mod.applyFrame(frame({}));
    });

    afterEach(() => mod.dispose());

    it('clearCurrent removes the current arrow an earlier frame drew', () => {
        // The tide eases to slack water: the frame after the last one
        // with a current says there is none.
        const [arrow] = drawnBy(() => mod.applyFrame(frame({
            current: { lat: 54.0, lon: 11.0, setRad: 1.57, driftMs: 0.5 },
        })));
        assert.equal(arrow.onMap, true, 'arrow drawn');

        mod.applyFrame(frame({ clearCurrent: true }));
        assert.equal(arrow.onMap, false, 'arrow removed');
    });

    it('a frame between layline pushes keeps the laylines', () => {
        const laylines = drawnBy(() => mod.applyFrame(frame({
            laylines: { lat: 54.0, lon: 11.0, twdRad: 0, twaRad: 0.8, wpLat: null, wpLon: null },
        })));
        assert.equal(laylines.length, 2, 'port and starboard drawn');

        mod.applyFrame(frame({}));
        assert.deepEqual(laylines.map(l => l.onMap), [true, true]);
    });

    it('clearLaylines removes the laylines an earlier frame drew', () => {
        // The true wind direction is no longer known: the frame says no
        // laylines belong on the chart.
        const laylines = drawnBy(() => mod.applyFrame(frame({
            laylines: { lat: 54.0, lon: 11.0, twdRad: 0, twaRad: 0.8, wpLat: 54.1, wpLon: 11.0 },
        })));
        assert.equal(laylines.length, 4, 'boat and waypoint pairs drawn');

        mod.applyFrame(frame({ clearLaylines: true }));
        assert.deepEqual(laylines.map(l => l.onMap), [false, false, false, false]);
    });
});
