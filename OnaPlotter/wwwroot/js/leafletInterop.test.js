// Tests for leafletInterop.js: what the per-tick frame from
// MapFrameBuilder and a palette change leave on the chart.
// Run with: node --test OnaPlotter/wwwroot/js/leafletInterop.test.js
//
// initMap builds the whole chart (controls, panes, DOM listeners), so
// Leaflet and the DOM are replaced by inert stand-ins and only the
// polylines, circle markers and markers are recorded: each one knows
// its style, its icon and whether it is on the map.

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

// A layer that records its style (options, then setStyle), its icon
// (setIcon), where it was put (getLatLng / getRadius) and whether it is
// on the map; the rest of its API is inert.
// Its element holds one <svg> stand-in, replaced (and disconnected) by
// setIcon as Leaflet replaces the icon element.
function recordedLayer(latlng, options) {
    const newSvg = () => ({ style: {}, isConnected: true });
    const state = { options: { ...options }, icon: options?.icon, onMap: false, svg: newSvg() };
    const element = { querySelector: (sel) => (sel === 'svg' ? state.svg : null) };
    const layer = new Proxy(state, {
        get(target, key) {
            // A test sets `fail` to a method name to make that call throw.
            if (key === target.fail) return () => { throw new Error(`${key} failed`); };
            if (key === 'addTo') return () => { target.onMap = true; return layer; };
            if (key === 'setStyle') return (style) => { Object.assign(target.options, style); return layer; };
            if (key === 'setIcon') {
                return (icon) => {
                    target.icon = icon;
                    target.svg.isConnected = false;
                    target.svg = newSvg();
                    return layer;
                };
            }
            if (key === 'getElement') return () => element;
            if (key === 'getLatLng') return () => ({ lat: latlng[0], lng: latlng[1] });
            if (key === 'getRadius') return () => target.options.radius;
            if (key in target) return target[key];
            // Fields the renderer stashes on a layer (_lastLat, _rotSvg)
            // start unset.
            if (typeof key === 'string' && key.startsWith('_')) return undefined;
            return inert();
        },
    });
    return layer;
}

let polylines = [];
let circleMarkers = [];
let circles = [];
let markers = [];
let map = null;
// The --map-* palette getComputedStyle answers with. readMapColors
// keeps the last value for a name it can't read, so every test starts
// from the day palette.
const DAY = {
    '--map-own': '#ec4899',
    '--map-current': '#a78bfa',
    '--map-anchor-ok': '#22c55e',
    '--map-mob': '#ef4444',
    '--map-bearing': '#06b6d4',
    '--map-anchor-drag': '#dc2626',
    '--map-measure': '#e2e8f0',
};
let cssVars = DAY;

function recording(list) {
    return (latlngs, options) => {
        const layer = recordedLayer(latlngs, options);
        list.push(layer);
        return layer;
    };
}

globalThis.L = inert();
globalThis.L.map = () => map;
globalThis.L.polyline = (...args) => recording(polylines)(...args);
globalThis.L.circleMarker = (...args) => recording(circleMarkers)(...args);
globalThis.L.marker = (...args) => recording(markers)(...args);
globalThis.L.circle = (...args) => recording(circles)(...args);
globalThis.L.divIcon = (options) => options;
globalThis.document = inert();
globalThis.window = inert();
globalThis.ResizeObserver = inert();
globalThis.MutationObserver = inert();
globalThis.getComputedStyle = () => ({ getPropertyValue: (name) => cssVars[name] ?? '' });

const mod = await import('./leafletInterop.js');

// The polylines a call creates.
function drawnBy(fn) {
    const before = polylines.length;
    fn();
    return polylines.slice(before);
}

// The own-boat part of a frame (MapFrameBuilder's FramePos): true-north
// angles, plus the popup readout.
function pos(fields) {
    return {
        lat: 54.0, lon: 11.0, iconTrueRad: 0, cogTrueRad: 0, sogMs: 0, headingTrueRad: 0,
        readout: { heading: '0\u00b0T', cog: '0\u00b0T' },
        ...fields,
    };
}

// A frame as Blazor serialises MapFrameBuilder's FramePayload.
function frame(fields) {
    return {
        pos: pos({}),
        track: null,
        course: null,
        clearCourse: false,
        current: null,
        clearCurrent: false,
        laylines: null,
        clearLaylines: false,
        bearingRef: { suffix: 'T', offsetDeg: 0 },
        rotation: { headUpRad: 0, courseUpRad: 0 },
        ...fields,
    };
}

describe('applyFrame', () => {
    // The chart with the boat on it, so a frame draws only what it adds.
    beforeEach(() => {
        polylines = [];
        circleMarkers = [];
        circles = [];
        markers = [];
        cssVars = DAY;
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

    it('a throwing boat marker still lets the frame clear the current arrow', () => {
        // Leaflet throws in the boat marker's move; the rest of the frame
        // is applied, and the failure is logged once for the streak.
        const [arrow] = drawnBy(() => mod.applyFrame(frame({
            current: { lat: 54.0, lon: 11.0, setRad: 1.57, driftMs: 0.5 },
        })));
        const [boat] = markers;
        boat.fail = 'setLatLng';
        const logged = [];
        const realError = console.error;
        console.error = (...args) => logged.push(args);
        try {
            const moved = (lat) => frame({
                pos: pos({ lat }),
                clearCurrent: true,
            });
            mod.applyFrame(moved(54.001));
            mod.applyFrame(moved(54.002));
        } finally {
            console.error = realError;
        }

        assert.equal(arrow.onMap, false, 'arrow removed');
        assert.equal(logged.length, 1, 'logged once per failure streak');
        assert.match(String(logged[0][0]), /\[applyFrame\] pos failed/);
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

    it('a stopping frame draws the course line dimmed, and the next lifts it', () => {
        const course = (stopping) => ({ wpLat: 54.5, wpLon: 11.5, arrivalRadiusMeters: 0, stopping });
        const [bearing] = drawnBy(() => mod.applyFrame(frame({ course: course(true) })));
        assert.equal(bearing.options.opacity, 0.3);

        mod.applyFrame(frame({ course: course(false) }));
        assert.equal(bearing.options.opacity, 0.7);
    });

    describe('refreshPalette', () => {
        // Night mode swaps the --map-* palette for its red-shifted one.
        const night = {
            '--map-own': '#ff6f6f',
            '--map-current': '#ffa07d',
            '--map-anchor-ok': '#ff9a9a',
            '--map-mob': '#ff4d4d',
            '--map-bearing': '#ff9a6b',
            '--map-anchor-drag': '#ff2a2a',
            '--map-measure': '#ffb3b3',
        };
        const underway = () => frame({
            pos: pos({ iconTrueRad: 1, cogTrueRad: 1, sogMs: 3, headingTrueRad: 1 }),
            current: { lat: 54.0, lon: 11.0, setRad: 1.57, driftMs: 0.5 },
            laylines: { lat: 54.0, lon: 11.0, twdRad: 0, twaRad: 0.8, wpLat: 54.1, wpLon: 11.0 },
        });

        it('recolours the current arrow and the laylines in place', () => {
            const drawn = drawnBy(() => mod.applyFrame(underway()));
            const arrow = drawn.find(l => l.options.dashArray === '4,3');
            const laylines = drawn.filter(l => l !== arrow);
            assert.equal(laylines.length, 4, 'boat and waypoint pairs drawn');
            assert.equal(arrow.options.color, DAY['--map-current']);

            cssVars = night;
            mod.refreshPalette();

            assert.equal(arrow.options.color, '#ffa07d');
            assert.deepEqual(laylines.map(l => l.options.color),
                ['#ff9a9a', '#ff4d4d', '#ff9a9a', '#ff4d4d']);
            assert.ok([arrow, ...laylines].every(l => l.onMap), 'nothing torn down');
        });

        it('keeps the course line and recolours it in place', () => {
            const course = { wpLat: 54.5, wpLon: 11.5, arrivalRadiusMeters: 0, stopping: false };
            const [bearing] = drawnBy(() => mod.applyFrame(frame({ course })));
            assert.equal(bearing.options.color, DAY['--map-bearing']);

            cssVars = night;
            mod.refreshPalette();

            assert.equal(bearing.onMap, true, 'not torn down');
            assert.equal(bearing.options.color, '#ff9a6b');
            assert.deepEqual(drawnBy(() => mod.applyFrame(frame({ course }))), [], 'not redrawn');
        });

        it('recolours the anchor, its watch circle and the boat-to-anchor line', () => {
            // Anchored, the boat swung about 1.1 km off a 50 m circle:
            // the circle is red, and stays red in the night palette.
            const markersBefore = circleMarkers.length;
            const line = drawnBy(() => {
                mod.setAnchor(54.01, 11.0, 50);
                mod.applyFrame(frame({}));
            }).find(l => l.options.dashArray === '4,3');
            const pin = circleMarkers[markersBefore];
            const [watch] = circles;
            assert.equal(watch.options.color, DAY['--map-anchor-drag']);

            cssVars = night;
            mod.refreshPalette();

            assert.equal(pin.options.color, '#ff9a9a');
            assert.equal(watch.options.color, '#ff2a2a');
            assert.equal(line.options.color, '#ff9a9a');
        });

        it('recolours the measure line', () => {
            const [segment] = drawnBy(() => mod.measureFromVesselTo(54.05, 11.0))
                .filter(l => l.options.className === 'ona-measure-line');
            assert.equal(segment.options.color, DAY['--map-measure']);

            cssVars = night;
            mod.refreshPalette();

            assert.equal(segment.options.color, '#ffb3b3');
        });

        it('re-applies the own-boat icon kind and its rotation', () => {
            // Heading 1 rad (57.3 deg) when night mode flips: the rebuilt
            // icon shows the same kind and heading at once, not at the
            // next fix.
            mod.applyFrame(underway());
            const [boat] = markers;
            const turned = `rotate(${(1 * 180) / Math.PI}deg)`;
            assert.equal(boat.svg.style.transform, turned);
            const before = boat.svg;

            cssVars = night;
            mod.refreshPalette();

            assert.notEqual(boat.svg, before, 'icon element replaced');
            assert.equal(boat._ownIconKind, 'heading');
            assert.equal(boat._rotRad, 1);
            assert.equal(boat.svg.style.transform, turned);
        });

        it('keeps the ring through a palette change, recoloured and unrotated', () => {
            // No true heading or COG (magnetic without a variation): the
            // boat is a ring. Twilight flips night mode; the rebuilt icon
            // must still be the ring, in the night colour, not an
            // unturned chevron reading 000.
            mod.applyFrame(frame({ pos: pos({ iconTrueRad: null, cogTrueRad: null }) }));
            const [boat] = markers;
            assert.equal(boat._ownIconKind, 'ring');
            assert.match(boat.icon.className, /own-boat-no-heading/);
            assert.match(boat.icon.html, /stroke="#ec4899"/);
            const before = boat.svg;

            cssVars = night;
            mod.refreshPalette();

            assert.notEqual(boat.svg, before, 'icon element replaced');
            assert.equal(boat._ownIconKind, 'ring');
            assert.match(boat.icon.className, /own-boat-no-heading/);
            assert.match(boat.icon.html, /stroke="#ff6f6f"/);
            assert.equal(boat.svg.style.transform, undefined, 'the ring is never rotated');
        });

        it('turns the ring into the chevron at the heading once a true angle arrives', () => {
            mod.applyFrame(frame({ pos: pos({ iconTrueRad: null }) }));
            const [boat] = markers;
            assert.equal(boat._ownIconKind, 'ring');
            mod.applyFrame(frame({ pos: pos({ iconTrueRad: Math.PI / 2 }) }));
            assert.equal(boat._ownIconKind, 'heading');
            assert.equal(boat.svg.style.transform, 'rotate(90deg)');
        });

        it('recolours the own boat, its COG vector and the vector tip', () => {
            mod.applyFrame(underway());
            const [boat] = markers;
            const vector = polylines.find(l => l.options.dashArray === '6,4');
            const [tip] = circleMarkers;
            assert.match(boat.icon.html, /fill="#ec4899"/);

            cssVars = night;
            mod.refreshPalette();

            assert.match(boat.icon.html, /fill="#ff6f6f"/);
            assert.equal(vector.options.color, '#ff6f6f');
            assert.equal(tip.options.color, '#ff6f6f');
            assert.equal(tip.options.fillColor, '#ff6f6f');
        });
    });
});

describe('showFirstFix', () => {
    let views;
    let listeners;

    // A map that keeps its movestart listeners and the views it is set to.
    function open() {
        views = [];
        listeners = [];
        map = stubMap();
        map.setView = (centre, zoom, options) => { views.push({ centre, zoom, options }); return map; };
        map.once = (type, listener) => { if (type === 'movestart') listeners.push(listener); return map; };
        mod.initMap('mapDiv', 0, 0, 3, inert(), false, { speedPalette: [] });
        views = [];
    }

    const moveStarts = () => listeners.splice(0).forEach(listener => listener());

    beforeEach(open);
    afterEach(() => mod.dispose());

    it('shows the position at once on a map nobody moved', () => {
        mod.showFirstFix(48, 7.85, 14);
        assert.deepEqual(views, [{ centre: [48, 7.85], zoom: 14, options: { animate: false } }]);
    });

    it('leaves a map that was moved, until the next one opens', () => {
        moveStarts();
        mod.showFirstFix(48, 7.85, 14);
        assert.deepEqual(views, []);

        mod.dispose();
        open();
        mod.showFirstFix(48, 7.85, 14);
        assert.equal(views.length, 1);
    });
});

describe('a drag while following', () => {
    let drag;
    let told;

    beforeEach(() => {
        told = [];
        map = stubMap();
        map.on = (type, listener) => { if (type === 'dragstart') drag = listener; return map; };
        const page = { invokeMethodAsync: async (...call) => { told.push(call); } };
        mod.initMap('mapDiv', 0, 0, 3, page, false, { speedPalette: [] });
        mod.setFollow(true);
    });
    afterEach(() => mod.dispose());

    const followCalls = () => told.filter(([method]) => method === 'SetFollowFromJs');

    it('ends follow before the first fix, and the page is told once', () => {
        drag();
        drag();
        assert.deepEqual(followCalls(), [['SetFollowFromJs', false]]);
    });

    it('keeps follow once the boat has a position', () => {
        mod.applyFrame(frame({}));
        drag();
        assert.deepEqual(followCalls(), []);
    });
});

describe('the bounds the page is told while following', () => {
    const [WIDTH, HEIGHT] = [1000, 400];
    const PX_PER_DEGREE = 1000;
    let told;

    const px = (x, y) => ({ x, y, add: p => px(x + p.x, y + p.y), distanceTo: p => Math.hypot(x - p.x, y - p.y) });

    // A flat chart: a degree is 1000 px, north up.
    beforeEach(() => {
        told = [];
        let centre = { lat: 48, lng: 7 };
        map = stubMap();
        map.project = p => px((p.lng ?? p[1]) * PX_PER_DEGREE, -(p.lat ?? p[0]) * PX_PER_DEGREE);
        map.unproject = p => ({ lat: -p.y / PX_PER_DEGREE, lng: p.x / PX_PER_DEGREE });
        map.getCenter = () => centre;
        map.getZoom = () => 13;
        const container = inert();
        Object.assign(container.parentElement, { clientWidth: WIDTH, clientHeight: HEIGHT });
        map.getContainer = () => container;
        map.panTo = to => { centre = to; return map; };
        map.getBounds = () => ({
            getWest: () => centre.lng - 0.5, getEast: () => centre.lng + 0.5,
            getSouth: () => centre.lat - 0.2, getNorth: () => centre.lat + 0.2,
        });
    });
    afterEach(() => mod.dispose());

    it('come again each quarter of the view the chart has moved', async (t) => {
        t.mock.timers.enable({ apis: ['setTimeout'] });
        const L = globalThis.L;
        globalThis.L = new Proxy(L, { get: (target, key) => (key === 'point' ? px : target[key]) });
        t.after(() => { globalThis.L = L; });
        const page = { invokeMethodAsync: async (method, ...args) => { if (method === 'OnMapBoundsChanged') told.push(args); } };
        mod.initMap('mapDiv', 48, 7, 13, page, false, { speedPalette: [] });
        t.mock.timers.tick(0);
        assert.equal(told.length, 1);
        mod.setFollow(true);

        // East, in steps of 30 px; a quarter of the shorter side is 100 px.
        const sail = (from, to) => {
            for (let i = from; i <= to; i++) mod.applyFrame(frame({ pos: pos({ lat: 48, lon: 7 + i * 30 / PX_PER_DEGREE }) }));
        };
        sail(1, 3);
        assert.equal(told.length, 1);
        sail(4, 4);
        assert.equal(told.length, 2);
        assert.ok(Math.abs(told[1][5] - 7.12) < 1e-9);
        sail(5, 12);
        assert.equal(told.length, 4);
    });
});
