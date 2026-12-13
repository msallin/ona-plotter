// Tests for the forecast labels on the active route's waypoint tooltips.
// Run with: node --test OnaPlotter/wwwroot/js/activeRouteLayer.test.js
//
// C# pushes one { full, short } label per waypoint (null for none)
// through setActiveRouteWaypointLabels; the layer must put them on the
// drawn tooltips at once (the short form on the always-visible next
// waypoint, the full one on its hover title), keep them across redraws
// of the same route, escape them, and drop them with the route.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Fresh Leaflet stub + module per test (module-scope state lives in the
// layer). Markers record their tooltip content.
async function freshLayer() {
    const markers = [];
    function fakeMarker() {
        const attrs = {};
        const m = {
            tooltip: null,
            attrs,
            getElement: () => ({
                setAttribute(k, v) { attrs[k] = v; },
                removeAttribute(k) { delete attrs[k]; },
            }),
            bindTooltip(content) { m.tooltip = content; return m; },
            setTooltipContent(content) { m.tooltip = content; return m; },
            on() { return m; },
            addTo() { return m; },
            setStyle() {},
        };
        markers.push(m);
        return m;
    }
    const fakePolyline = { addTo: () => fakePolyline, bindPopup: () => fakePolyline, on: () => fakePolyline, setStyle() {} };
    const group = { addTo: () => group, eachLayer() {} };
    globalThis.L = {
        divIcon: () => ({}),
        layerGroup: () => group,
        polyline: () => fakePolyline,
        circleMarker: () => fakeMarker(),
        marker: () => fakeMarker(),
        circle: () => fakePolyline,
        DomEvent: { stopPropagation() {} },
    };
    const mod = await import(`./activeRouteLayer.js?t=${Date.now()}_${Math.random()}`);
    mod.init({ removeLayer() {} }, {
        colors: { bearing: '#000' },
        getDotNetRef: () => null,
        getEditModeFlags: () => ({}),
        editModeAddPoint() {},
    });
    return { mod, markers };
}

const COORDS = [[54.0, 11.0], [54.1, 11.1], [54.2, 11.2]];

// Markers are created in waypoint order with the next waypoint last.
function tooltips(markers) {
    return markers.map(m => m.tooltip);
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
        // The next waypoint's full forecast is its pulse marker's hover title.
        assert.equal(markers[2].attrs.title, '14:20 · 14 kn g20 · 1.2 m');
    });

    it('the next waypoint follows a leg advance', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRouteWaypointLabels([null, { full: 'f2', short: 's2' }, { full: 'f3', short: 's3' }]);
        mod.setActiveRoute(COORDS, 1, '', '', 1.0);
        mod.setActiveRoute(COORDS, 2, '', '', 1.0);

        // The redraw: dots for WP 1 and 2 (full), the pulse marker on WP 3 (short).
        assert.deepEqual(tooltips(markers.slice(-3)), [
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
        assert.equal(markers[1].tooltip, '3<span class="route-wx-label"> · later full</span>');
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

    it('clearing the route drops its labels', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRouteWaypointLabels([{ full: 'a', short: 'a' }, { full: 'b', short: 'b' }, { full: 'c', short: 'c' }]);
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        mod.clearActiveRoute();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);

        assert.deepEqual(tooltips(markers.slice(-3)), ['2', '3', 'WP 1']);
    });

    it('a non-array clears the labels', async () => {
        const { mod, markers } = await freshLayer();
        mod.setActiveRoute(COORDS, 0, '', '', 1.0);
        mod.setActiveRouteWaypointLabels([{ full: 'a', short: 'a' }, { full: 'b', short: 'b' }, { full: 'c', short: 'c' }]);

        mod.setActiveRouteWaypointLabels(null);

        assert.deepEqual(tooltips(markers), ['2', '3', 'WP 1']);
    });
});
