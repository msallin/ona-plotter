// Tests for the active route layer: the forecast labels on its waypoint
// tooltips and the invisible waypoint tap targets.
// Run with: node --test OnaPlotter/wwwroot/js/activeRouteLayer.test.js
//
// C# pushes one { full, short } label per waypoint (null for none)
// through setActiveRouteWaypointLabels; the layer must put them on the
// drawn tooltips at once (the short form on the always-visible next
// waypoint, the full one on its hover title), keep them across redraws
// of the same route, escape them, and drop them with the route.
//
// Each waypoint but the next has a visible, non-interactive dot and an
// invisible hit disc on top that carries the tooltip and the tap.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Fresh Leaflet stub + module per test (module-scope state lives in the
// layer). Markers (circle markers and the next-WP marker) record their
// options, tooltip content, handlers and setStyle calls; polylines record
// their options and setStyle calls. The layer group remembers what was
// added to it so eachLayer walks the drawn route. deps overrides the
// init dependencies (getDotNetRef, getEditModeFlags, editModeAddPoint).
async function freshLayer(deps = {}) {
    const markers = [];
    const polylines = [];
    let groupChildren = [];
    const group = {
        addTo: () => group,
        eachLayer(fn) { groupChildren.forEach(fn); },
    };
    function addable(layer) {
        layer.addTo = (target) => { if (target === group) groupChildren.push(layer); return layer; };
        return layer;
    }
    function fakeMarker(latlng, opts = {}) {
        const attrs = {};
        const m = addable({
            tooltip: null,
            attrs,
            options: opts,
            handlers: {},
            styles: [],
            getElement: () => ({
                setAttribute(k, v) { attrs[k] = v; },
                removeAttribute(k) { delete attrs[k]; },
            }),
            getLatLng: () => ({ lat: latlng[0], lng: latlng[1] }),
            bindTooltip(content) { m.tooltip = content; return m; },
            setTooltipContent(content) { m.tooltip = content; return m; },
            on(type, fn) { m.handlers[type] = fn; return m; },
            setStyle(style) { m.styles.push(style); Object.assign(opts, style); },
            setRadius(r) { opts.radius = r; },
        });
        markers.push(m);
        return m;
    }
    function fakePolyline(latlngs, opts = {}) {
        const p = addable({
            options: opts,
            styles: [],
            popupOptions: null,
            bindPopup(_content, popupOpts) { p.popupOptions = popupOpts; return p; },
            on: () => p,
            setStyle(style) { p.styles.push(style); Object.assign(opts, style); },
        });
        polylines.push(p);
        return p;
    }
    globalThis.L = {
        divIcon: () => ({}),
        layerGroup: () => { groupChildren = []; return group; },
        polyline: fakePolyline,
        circleMarker: fakeMarker,
        marker: fakeMarker,
        DomEvent: { stopPropagation() {} },
    };
    const mod = await import(`./activeRouteLayer.js?t=${Date.now()}_${Math.random()}`);
    // Flat projection: map.pxPerDeg layer pixels per degree, so a test
    // sets the waypoint spacing on screen (and "zooms" by changing it).
    const map = {
        pxPerDeg: 1000,
        handlers: {},
        removeLayer() {},
        on(type, fn) { map.handlers[type] = fn; },
        off(type, fn) { if (map.handlers[type] === fn) delete map.handlers[type]; },
        latLngToLayerPoint(ll) {
            const x = ll[1] * map.pxPerDeg, y = ll[0] * map.pxPerDeg;
            return { x, y, distanceTo: (o) => Math.hypot(o.x - x, o.y - y) };
        },
    };
    mod.init(map, {
        colors: { bearing: '#000' },
        getDotNetRef: () => null,
        getEditModeFlags: () => ({}),
        editModeAddPoint() {},
        ...deps,
    });
    return { mod, markers, polylines, map };
}

const COORDS = [[54.0, 11.0], [54.1, 11.1], [54.2, 11.2]];

// Tooltip owners (hit discs, then the next-WP marker) in creation order:
// waypoint order with the next waypoint last. The visible dots carry none.
function withTooltip(markers) {
    return markers.filter(m => m.tooltip != null);
}
function tooltips(markers) {
    return withTooltip(markers).map(m => m.tooltip);
}

// The hit discs of the drawn route, in waypoint order.
function hitDiscs(markers) {
    return markers.filter(m => m.options.className === 'route-wp-hit');
}

// A dotNetRef stub recording every invokeMethodAsync call.
function recordingDotNetRef() {
    const calls = [];
    return {
        calls,
        invokeMethodAsync(...args) { calls.push(args); return Promise.resolve(); },
    };
}

describe('setActiveRouteWaypointLabels', () => {
    it('without labels the tooltips are the waypoint numbers', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);
        // Dots for WP 1 and 3, then the next-WP marker (WP 2).
        assert.deepEqual(tooltips(markers), ['1', '3', 'WP 2']);
    });

    it('rewrites the drawn tooltips in place, short on the next waypoint', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);

        mod.setActiveRouteWaypointLabels([
            null,
            { full: '14:20 · 14 kn g20 · 1.2 m', short: '14 kn g20' },
            { full: '15:40 · 18 kn g25', short: '18 kn g25' },
        ]);

        assert.deepEqual(tooltips(markers), [
            '1',
            '3<span class="route-wx-label"> · 15:40 · 18 kn g25</span>',
            'WP 2<span class="route-wx-label"> · 14 kn g20</span>',
        ]);
        // The next waypoint's full forecast is its marker's hover title.
        assert.equal(markers[markers.length - 1].attrs.title, '14:20 · 14 kn g20 · 1.2 m');
    });

    it('the next waypoint follows a leg advance', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRouteWaypointLabels([null, { full: 'f2', short: 's2' }, { full: 'f3', short: 's3' }]);
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);
        mod.setActiveRoute(COORDS, 2, '', '', 1.0);

        // The redraw: dots for WP 1 and 2 (full), the next-WP marker on WP 3 (short).
        assert.deepEqual(tooltips(markers).slice(-3), [
            '1', '2<span class="route-wx-label"> · f2</span>', 'WP 3<span class="route-wx-label"> · s3</span>',
        ]);
        assert.equal(markers[markers.length - 1].attrs.title, 'f3');
    });

    it('clearing the labels clears the hover title too', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);
        mod.setActiveRouteWaypointLabels([{ full: 'f1', short: 's1' }]);

        mod.setActiveRouteWaypointLabels([]);

        assert.equal(markers[markers.length - 1].attrs.title, undefined);
    });

    it('labels pushed before the draw apply to it, and survive a redraw', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRouteWaypointLabels([null, null, { full: 'later full', short: 'later' }]);
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);
        assert.equal(withTooltip(markers)[1].tooltip, '3<span class="route-wx-label"> · later full</span>');
        mod.setActiveRoute(COORDS, 2, '', '', 1.0);

        // The redraw (leg advance) made three new markers; WP 3 is now next.
        assert.equal(markers[markers.length - 1].tooltip, 'WP 3<span class="route-wx-label"> · later</span>');
    });

    it('escapes the label', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        mod.setActiveRouteWaypointLabels([{ full: 'f', short: '<b>x</b>' }]);

        assert.equal(markers[markers.length - 1].tooltip,
            'WP 1<span class="route-wx-label"> · &lt;b&gt;x&lt;/b&gt;</span>');
    });

    it('shows the point text on the dots and the next waypoint title', async () => {
        // Imported PredictWind route: each point carries its decoded
        // name, no forecast is on.
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);

        mod.setActiveRouteWaypointLabels([
            { full: null, short: null, point: '2026-12-15 16:00 · TWS 13.9 kn' },
            { full: null, short: null, point: 'Buoy A' },
            null,
        ]);

        assert.deepEqual(tooltips(markers), [
            '1 · 2026-12-15 16:00 · TWS 13.9 kn',
            '3',
            'WP 2 · <span class="route-wp-point-next">Buoy A</span>',
        ]);
        assert.equal(markers[markers.length - 1].attrs.title, 'Buoy A');
    });

    it('puts the point text ahead of the forecast', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);

        mod.setActiveRouteWaypointLabels([
            null,
            { full: '14:20 · 14 kn', short: '14 kn', point: 'Buoy A' },
            { full: '15:40 · 18 kn', short: '18 kn', point: 'Buoy B' },
        ]);

        assert.deepEqual(tooltips(markers), [
            '1',
            '3 · Buoy B<span class="route-wx-label"> · 15:40 · 18 kn</span>',
            'WP 2 · <span class="route-wp-point-next">Buoy A</span><span class="route-wx-label"> · 14 kn</span>',
        ]);
        assert.equal(markers[markers.length - 1].attrs.title, 'Buoy A · 14:20 · 14 kn');
    });

    it('a long point text on the next waypoint is in its tooltip and title, escaped', async () => {
        // Touch screens have no hover: the visible label must carry the
        // point text (app.css cuts it to one line); the title keeps it whole.
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);
        const long = '2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · <1009> hPa';

        mod.setActiveRouteWaypointLabels([{ full: null, short: null, point: long }]);

        const next = markers[markers.length - 1];
        assert.equal(next.tooltip,
            'WP 1 · <span class="route-wp-point-next">2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · &lt;1009&gt; hPa</span>');
        assert.equal(next.attrs.title, long);
    });

    it('escapes the point text', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        mod.setActiveRouteWaypointLabels([null, { full: null, short: null, point: '<img src=x onerror=alert(1)>' }]);

        assert.equal(withTooltip(markers)[0].tooltip, '2 · &lt;img src=x onerror=alert(1)&gt;');
    });

    it('clearing the route drops its labels', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRouteWaypointLabels([{ full: 'a', short: 'a' }, { full: 'b', short: 'b' }, { full: 'c', short: 'c' }]);
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        mod.clearActiveRoute();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        assert.deepEqual(tooltips(markers).slice(-3), ['2', '3', 'WP 1']);
    });

    it('a non-array clears the labels', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);
        mod.setActiveRouteWaypointLabels([{ full: 'a', short: 'a' }, { full: 'b', short: 'b' }, { full: 'c', short: 'c' }]);

        mod.setActiveRouteWaypointLabels(null);

        assert.deepEqual(tooltips(markers), ['2', '3', 'WP 1']);
    });
});

describe('waypoint hit targets', () => {
    it('puts an invisible 18 px disc over every waypoint but the next; the dots are not interactive', async () => {
        const { mod, markers } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

        const discs = hitDiscs(markers);
        assert.equal(discs.length, 2);
        assert.deepEqual(discs.map(d => d.getLatLng()), [
            { lat: 54.0, lng: 11.0 }, { lat: 54.2, lng: 11.2 },
        ]);
        for (const d of discs) {
            assert.equal(d.options.radius, 18);
            assert.equal(d.options.opacity, 0);
            assert.equal(d.options.fillOpacity, 0);
            assert.equal(d.options.interactive, true);
        }
        const dots = markers.filter(m => m.options.radius === 3 || m.options.radius === 5);
        assert.equal(dots.length, 2);
        for (const d of dots) assert.equal(d.options.interactive, false);
    });

    it('a tap on a disc asks .NET to make that waypoint next', async () => {
        const ref = recordingDotNetRef();
        const { mod, markers } = await freshLayer({ getDotNetRef: () => ref });
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

        hitDiscs(markers)[1].handlers.click({ originalEvent: {} });

        assert.deepEqual(ref.calls, [['JumpToRouteWaypoint', 'r1', 2]]);
    });

    it('without a route id (Navigate Here course) the discs take no tap', async () => {
        const { mod, markers } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);

        const discs = hitDiscs(markers);
        assert.equal(discs.length, 2);
        for (const d of discs) assert.equal(d.handlers.click, undefined);
    });

    for (const [flag, mode] of [['routeEdit', 'route'], ['polygonEdit', 'polygon'], ['measure', 'measure']]) {
        it(`in ${flag} mode a tap adds a ${mode} point snapped to the waypoint and never re-routes`, async () => {
            const ref = recordingDotNetRef();
            const added = [];
            const { mod, markers } = await freshLayer({
                getDotNetRef: () => ref,
                getEditModeFlags: () => ({ [flag]: true }),
                editModeAddPoint: (...args) => added.push(args),
            });
            mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

            hitDiscs(markers)[1].handlers.click({ originalEvent: {} });

            assert.deepEqual(added, [[mode, 54.2, 11.2]]);
            assert.deepEqual(ref.calls, []);
        });
    }

    it('the stopping dim and its restore leave the invisible targets alone', async () => {
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        // Next WP 3: a dotted passed leg, the solid planned leg, the hit line.
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0);

        mod.setActiveRouteStoppingPolyline(true);
        mod.setActiveRouteStoppingPolyline(false);

        const hitLine = polylines.filter(p => p.options.className === 'route-hit-line');
        assert.equal(hitLine.length, 1);
        assert.deepEqual(hitLine[0].styles, []);
        const discs = hitDiscs(markers);
        assert.equal(discs.length, 2);
        for (const d of discs) assert.deepEqual(d.styles, []);
    });

    it('the restore puts back each layer\'s own style, dim passed waypoints included', async () => {
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        // Next WP 3: WP 1 and WP 2 are passed (dots at 0.35), the passed
        // leg is dotted at 0.5, the planned leg solid at 0.8.
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0);
        const visible = [
            ...polylines.filter(p => p.options.className !== 'route-hit-line'),
            ...markers.filter(m => m.options.radius === 3),
        ];
        assert.equal(visible.length, 4);
        const before = visible.map(l => [l.options.opacity, l.options.fillOpacity]);

        // A repeated dim must not overwrite the remembered original.
        mod.setActiveRouteStoppingPolyline(true);
        mod.setActiveRouteStoppingPolyline(true);
        for (const l of visible) assert.equal(l.options.opacity, 0.3);
        mod.setActiveRouteStoppingPolyline(false);

        assert.deepEqual(visible.map(l => [l.options.opacity, l.options.fillOpacity]), before);
    });

    it('a restore without a dim changes nothing', async () => {
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0);

        mod.setActiveRouteStoppingPolyline(false);

        for (const l of [...markers, ...polylines]) assert.deepEqual(l.styles, []);
    });

    // The visible layers of the drawn route: legs and waypoint dots.
    const visibleOf = (markers, polylines) => [
        ...polylines.filter(p => p.options.className !== 'route-hit-line'),
        ...markers.filter(m => m.options.radius === 3),
    ];

    it('a route drawn while a stop is pending comes up dimmed', async () => {
        // C# redraws the route (leg advance) with the stop still pending.
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0, true);

        const visible = visibleOf(markers, polylines);
        assert.equal(visible.length, 4);
        for (const l of visible) assert.equal(l.options.opacity, 0.3);
    });

    it('a palette change mid-dim keeps the route dimmed', async () => {
        // Night mode flips while the stop waits for the server: the route
        // is rebuilt in the new colours and stays dimmed.
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0, false);
        mod.setActiveRouteStoppingPolyline(true);
        const markerCount = markers.length, polylineCount = polylines.length;

        mod.refreshActiveRoute();

        const rebuilt = visibleOf(markers.slice(markerCount), polylines.slice(polylineCount));
        assert.equal(rebuilt.length, 4, 'route rebuilt');
        for (const l of rebuilt) assert.equal(l.options.opacity, 0.3);
    });

    it('a palette change after the route was taken off does not bring it back', async () => {
        const { mod, markers, polylines } = await freshLayer();
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0, false);
        mod.clearActiveRoute();
        const markerCount = markers.length, polylineCount = polylines.length;

        mod.refreshActiveRoute();

        assert.equal(markers.length, markerCount);
        assert.equal(polylines.length, polylineCount);
    });

    it('a lifted dim stays lifted through a palette change', async () => {
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 2, 'r1', '', 1.0, true);
        mod.setActiveRouteStoppingPolyline(false);
        const markerCount = markers.length, polylineCount = polylines.length;

        mod.refreshActiveRoute();

        const rebuilt = visibleOf(markers.slice(markerCount), polylines.slice(polylineCount));
        assert.equal(rebuilt.length, 4, 'route rebuilt');
        for (const l of rebuilt) assert.notEqual(l.options.opacity, 0.3);
    });

    it('the hit discs have no stroke, so they reach exactly their radius', async () => {
        const { mod, markers } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

        for (const d of hitDiscs(markers)) assert.equal(d.options.stroke, false);
    });

    it('on a dense route the discs shrink to a third of the gap, never below the dot', async () => {
        // COORDS are ~0.14 deg apart; at 100 px/deg that is ~14 px on screen.
        const { mod, markers, map } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        map.pxPerDeg = 100;
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

        // WP 1 is passed (3 px dot), WP 3 upcoming (5 px dot): 14 / 3 = 4.7.
        assert.deepEqual(hitDiscs(markers).map(d => d.options.radius), [Math.hypot(10, 10) / 3, 5]);
    });

    it('a mid-range gap gives a third of it', async () => {
        // ~0.14 deg at 200 px/deg = ~28 px gap -> ~9.4 px disc.
        const { mod, markers, map } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        map.pxPerDeg = 200;
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);

        for (const d of hitDiscs(markers)) assert.ok(Math.abs(d.options.radius - 9.43) < 0.01, d.options.radius);
    });

    it('a zoom resizes the drawn discs to the new spacing', async () => {
        const { mod, markers, map } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);
        assert.deepEqual(hitDiscs(markers).map(d => d.options.radius), [18, 18]);

        map.pxPerDeg = 100;
        map.handlers.zoomend();

        assert.deepEqual(hitDiscs(markers).map(d => d.options.radius), [Math.hypot(10, 10) / 3, 5]);
    });

    it('a zoom with no route drawn does nothing, and dispose stops listening', async () => {
        const { mod, map } = await freshLayer();
        map.handlers.zoomend();
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);
        mod.clearActiveRoute();
        map.handlers.zoomend();

        mod.dispose();

        assert.equal(map.handlers.zoomend, undefined);
    });

    it('the second click of a double-tap is ignored', async () => {
        const ref = recordingDotNetRef();
        const { mod, markers } = await freshLayer({ getDotNetRef: () => ref });
        mod.setActiveRoute(COORDS, 1, 'r1', '', 1.0);
        const click = hitDiscs(markers)[1].handlers.click;

        click({ originalEvent: { detail: 1 } });
        click({ originalEvent: { detail: 2 } });

        assert.deepEqual(ref.calls, [['JumpToRouteWaypoint', 'r1', 2]]);
    });

    it('a route that comes back past an earlier waypoint gets discs that do not overlap', async () => {
        // Projected (0,0), (120,0), (0,12), (120,12) with WP 2 next: WP 1
        // and WP 3 are 12 px apart but not consecutive. 18 px discs would
        // stack and hand a tap on WP 1 to WP 3; half the gap keeps them apart.
        const { mod, markers } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        const loop = [[0, 0], [0, 0.12], [0.012, 0], [0.012, 0.12]];
        mod.setActiveRoute(loop, 1, 'r1', '', 1.0);

        const radii = hitDiscs(markers).map(d => d.options.radius);
        assert.equal(radii.length, 3);
        for (const r of radii) assert.ok(Math.abs(r - 6) < 1e-9, String(r));
    });

    it('consecutive neighbours keep the line rule while far waypoints leave the full 18 px', async () => {
        // WP 1 - WP 2 are 30 px apart (-> 10), WP 3 is 300 px further on.
        const { mod, markers } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        const coords = [[0, 0], [0, 0.03], [0, 0.33]];
        mod.setActiveRoute(coords, 2, 'r1', '', 1.0);

        assert.deepEqual(hitDiscs(markers).map(d => d.options.radius), [10, 10]);
    });
});

// The data-ona-* kinds the Playwright specs select the drawn route by
// (domHooks.leaflet.js writes them from these options onto the elements).
describe('spec hook kinds', () => {
    it('names both legs, the hit line and the waypoint discs', async () => {
        const { mod, markers, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        // WP 3 next: a passed (dotted) leg, then the planned leg.
        mod.setActiveRoute(COORDS, 2, 'r1', 'Passage', 1.0);

        assert.deepEqual(polylines.map(p => p.options.onaFeature),
            ['active-route-leg', 'active-route-leg', 'active-route-hit']);
        assert.deepEqual(hitDiscs(markers).map(d => d.options.onaFeature),
            ['active-route-wp-hit', 'active-route-wp-hit']);
        // The visible dots and the next-WP marker stay unnamed: no spec selects them.
        const others = markers.filter(m => m.options.className !== 'route-wp-hit');
        assert.ok(others.length > 0);
        for (const m of others) assert.equal(m.options.onaFeature, undefined);
    });

    it('binds the hit line popup as a route popup', async () => {
        const { mod, polylines } = await freshLayer({ getDotNetRef: () => recordingDotNetRef() });
        mod.setActiveRoute(COORDS, 1, 'r1', 'Passage', 1.0);

        const hit = polylines.find(p => p.options.onaFeature === 'active-route-hit');
        assert.ok(hit, 'hit line drawn');
        assert.equal(hit.popupOptions.onaPopup, 'route');
    });
});
