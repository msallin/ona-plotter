// Tests for anchorLayer.js alarm-circle colouring.
// Run with: node --test OnaPlotter/wwwroot/js/anchorLayer.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

const colors = { anchorOk: 'green', anchorDrag: 'red' };

// Minimal Leaflet stub: each vector layer records its last style so the
// test can read the colour the helm would see.
function stubLayer(latlng, opts) {
    const layer = {
        latlng: { lat: latlng[0], lng: latlng[1] },
        style: { ...opts },
        radius: opts?.radius ?? 0,
        addTo() { return layer; },
        setStyle(s) { Object.assign(layer.style, s); },
        getLatLng() { return layer.latlng; },
        setLatLng(ll) { layer.latlng = { lat: ll[0], lng: ll[1] }; },
        setLatLngs() {},
        getRadius() { return layer.radius; },
        setRadius(r) { layer.radius = r; },
        tooltip: null,
        bindTooltip(text, o) { layer.tooltip = { text, ...o }; return layer; },
        unbindTooltip() { layer.tooltip = null; return layer; },
        getTooltip() { return layer.tooltip; },
        handlers: {},
        on(event, fn) { layer.handlers[event] = fn; return layer; },
    };
    return layer;
}

async function freshLayer() {
    const created = [];
    globalThis.L = {
        circleMarker: (ll, o) => { const l = stubLayer(ll, o); created.push(['marker', l]); return l; },
        circle: (ll, o) => { const l = stubLayer(ll, o); created.push(['circle', l]); return l; },
        polyline: (ll, o) => { const l = stubLayer([0, 0], o); created.push(['line', l]); return l; },
        marker: (ll, o) => { const l = stubLayer([ll.lat, ll.lng], o); created.push(['handle', l]); return l; },
        divIcon: o => o,
    };
    const mod = await import(`./anchorLayer.js?t=${Date.now()}_${Math.random()}`);
    mod.init({ removeLayer() {} }, { colors });
    const circle = () => created.filter(([k]) => k === 'circle').at(-1)[1];
    const marker = () => created.filter(([k]) => k === 'marker').at(-1)[1];
    const lines = () => created.filter(([k]) => k === 'line').map(([, l]) => l);
    const handle = () => created.filter(([k]) => k === 'handle').at(-1)?.[1];
    return { mod, circle, marker, lines, handle, created };
}

// ~0.0009 deg of latitude is ~100 m north of the anchor.
const ANCHOR = [54.0, 11.0];
const INSIDE = [54.0002, 11.0];
const OUTSIDE = [54.0009, 11.0];

describe('spec hook kind', () => {
    it('names the anchor ring and only the ring', async () => {
        // domHooks.leaflet.js writes onaFeature as data-ona-feature, which
        // active-route-nav.spec.js waits on to know the ring is drawn.
        const { mod, circle, created } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50);
        assert.equal(circle().style.onaFeature, 'anchor-ring');
        // The pin dot is a circle marker beside it, never the ring.
        const pins = created.filter(([k]) => k === 'marker');
        assert.ok(pins.length > 0);
        for (const [, pin] of pins) assert.equal(pin.style.onaFeature, undefined);
    });
});

describe('anchor circle colour', () => {
    it('turns red when the boat leaves the circle', async () => {
        const { mod, circle } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50);
        mod.setBoatPosition(...OUTSIDE);
        assert.equal(circle().style.color, 'red');
    });

    it('re-evaluates inside/outside when the incomplete state clears', async () => {
        // Helm drops the pin, the boat is already dragging outside the
        // circle while the radius dialog is open, then commits a radius.
        // The ring must show red straight away, not the anchorOk restyle.
        const { mod, circle } = await freshLayer();
        mod.setBoatPosition(...OUTSIDE);
        mod.setAnchor(...ANCHOR, 50);
        mod.setBoatPosition(...OUTSIDE);
        assert.equal(circle().style.color, 'red');
        mod.setAnchorIncomplete(true);
        assert.equal(circle().style.opacity, 0);
        mod.setAnchorIncomplete(false);
        assert.equal(circle().style.color, 'red');
        assert.equal(circle().style.opacity, 1);
    });

    it('a later tick outside still restyles after the incomplete state clears', async () => {
        const { mod, circle } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50);
        mod.setBoatPosition(...INSIDE);
        mod.setAnchorIncomplete(true);
        mod.setAnchorIncomplete(false);
        assert.equal(circle().style.color, 'green');
        mod.setBoatPosition(...OUTSIDE);
        assert.equal(circle().style.color, 'red');
    });

    it('shows green inside after the incomplete state clears', async () => {
        const { mod, circle } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50);
        mod.setAnchorIncomplete(true);
        mod.setAnchorIncomplete(false);
        assert.equal(circle().style.color, 'green');
    });
});

// Pin dropped, no alarm radius: the plugin does no drag check, so the
// chart must not show a watch ring, and the pin says why.
describe('incomplete anchor (radius not set)', () => {
    it('hides the circle and labels the pin', async () => {
        const { mod, circle, marker } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        assert.equal(circle().style.opacity, 0);
        assert.equal(circle().style.fillOpacity, 0);
        assert.equal(marker().style.color, '#f59e0b');
        assert.equal(marker().tooltip.text, 'Radius not set');
        assert.equal(marker().tooltip.permanent, true);
    });

    it('a chip preview while incomplete shows an amber ring', async () => {
        const { mod, circle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        mod.updateAnchorRadius(50);
        assert.equal(circle().radius, 50);
        assert.equal(circle().style.opacity, 1);
        assert.equal(circle().style.color, '#f59e0b');
    });

    it('setAnchorIncomplete(true) after a preview hides the ring again', async () => {
        // Helm previews a chip, then closes the panel without Set.
        const { mod, circle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        mod.updateAnchorRadius(50);
        mod.setAnchorIncomplete(true);
        assert.equal(circle().style.opacity, 0);
    });

    it('un-dimming after a failed raise keeps the ring hidden', async () => {
        const { mod, circle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        mod.setAnchorRaising(true);
        mod.setAnchorRaising(false);
        assert.equal(circle().style.opacity, 0);
    });

    it('clearing the incomplete state removes the label and restyles for the boat', async () => {
        const { mod, circle, marker } = await freshLayer();
        mod.setBoatPosition(...OUTSIDE);
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        mod.updateAnchorRadius(50);
        mod.setAnchorIncomplete(false);
        assert.equal(marker().tooltip, null);
        assert.equal(circle().style.opacity, 1);
        assert.equal(circle().style.color, 'red');
    });

    it('a second incomplete push does not bind the label twice', async () => {
        const { mod, marker } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorIncomplete(true);
        const first = marker().tooltip;
        mod.setAnchorIncomplete(true);
        assert.equal(marker().tooltip, first);
    });

    it('setAnchor with incomplete draws the hidden ring in the same call', async () => {
        // Page opened mid-gap: no green watch ring, not even for a frame.
        const { mod, circle, marker } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 30, true);
        assert.equal(circle().style.opacity, 0);
        assert.equal(marker().style.color, '#f59e0b');
        assert.equal(marker().tooltip.text, 'Radius not set');
    });

    it('the boat-anchor line is amber while not armed and green once armed', async () => {
        const { mod, lines } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 30, true);
        const line = lines()[0];
        assert.equal(line.style.color, '#f59e0b');
        mod.setAnchorIncomplete(false);
        assert.equal(line.style.color, 'green');
    });

    it('a line created while not armed starts amber', async () => {
        // Boat fix arrives after the incomplete pin.
        const { mod, lines } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30, true);
        mod.setBoatPosition(...INSIDE);
        assert.equal(lines().at(-1).style.color, '#f59e0b');
    });
});

describe('anchor move handle', () => {
    it('stacks above the own-boat marker so it can be grabbed with the boat on the pin', async () => {
        // At anchor the boat usually lies within a few metres of the pin.
        // Own boat: zIndexOffset 1000; active waypoint: 2000.
        const { mod, handle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30, true);
        mod.setAnchorMoveMode(true);
        assert.equal(handle().style.draggable, true);
        assert.equal(handle().style.zIndexOffset, mod.MOVE_HANDLE_Z_OFFSET);
        assert.ok(mod.MOVE_HANDLE_Z_OFFSET > 2000);
    });

    // Drags the handle to `ll` the way Leaflet does: the handle moves,
    // then its 'drag' event fires.
    function drag(handle, ll) {
        handle.setLatLng(ll);
        handle.handlers.drag({ target: handle });
    }

    it('a drag moves the pin and stashes the dragged spot for Set', async () => {
        const { mod, handle, marker, circle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorMoveMode(true);
        // Nothing dragged yet: Set sends no position.
        assert.equal(mod.getAnchorMovedLatLng(), null);
        drag(handle(), OUTSIDE);
        assert.deepEqual(mod.getAnchorMovedLatLng(), { lat: OUTSIDE[0], lon: OUTSIDE[1] });
        assert.deepEqual(marker().getLatLng(), { lat: OUTSIDE[0], lng: OUTSIDE[1] });
        assert.deepEqual(circle().getLatLng(), { lat: OUTSIDE[0], lng: OUTSIDE[1] });
    });

    it('a server move during move mode drops the drag: Set sends no stale spot', async () => {
        // Another plotter moves the anchor while this one has Move open.
        // The pin and handle jump to the server position; a Set must not
        // send the spot dragged before, or it would put the old anchor
        // back.
        const { mod, handle } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorMoveMode(true);
        drag(handle(), INSIDE);
        mod.setAnchorPosition(...OUTSIDE);
        assert.deepEqual(handle().getLatLng(), { lat: OUTSIDE[0], lng: OUTSIDE[1] });
        assert.equal(mod.getAnchorMovedLatLng(), null);
        // A drag after it is sent as usual.
        drag(handle(), ANCHOR);
        assert.deepEqual(mod.getAnchorMovedLatLng(), { lat: ANCHOR[0], lon: ANCHOR[1] });
    });

    it('a server move with Move open but no drag leaves nothing to send', async () => {
        const { mod } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorMoveMode(true);
        mod.setAnchorPosition(...OUTSIDE);
        assert.equal(mod.getAnchorMovedLatLng(), null);
    });

    for (const order of ['mode off first', 'snap back first']) {
        it(`cancel (${order}) leaves nothing to send and the pin on the server spot`, async () => {
            const { mod, handle, marker } = await freshLayer();
            mod.setAnchor(...ANCHOR, 30);
            mod.setAnchorMoveMode(true);
            drag(handle(), OUTSIDE);
            if (order === 'mode off first') {
                mod.setAnchorMoveMode(false);
                mod.setAnchorPosition(...ANCHOR);
            } else {
                mod.setAnchorPosition(...ANCHOR);
                mod.setAnchorMoveMode(false);
            }
            assert.equal(mod.getAnchorMovedLatLng(), null);
            assert.deepEqual(marker().getLatLng(), { lat: ANCHOR[0], lng: ANCHOR[1] });
        });
    }

    it('a server move outside move mode stashes nothing', async () => {
        const { mod } = await freshLayer();
        mod.setAnchor(...ANCHOR, 30);
        mod.setAnchorPosition(...OUTSIDE);
        assert.equal(mod.getAnchorMovedLatLng(), null);
    });
});

describe('refreshColors', () => {
    it('keeps an incomplete anchor amber and its ring hidden', async () => {
        // The radius isn't set: nothing on the chart may read as a watch,
        // night palette or not.
        const { mod, circle, marker } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50, true);

        mod.refreshColors();

        assert.equal(marker().style.color, '#f59e0b');
        assert.equal(circle().style.opacity, 0);
    });

    it('keeps the watch circle red for a boat outside it', async () => {
        const { mod, circle } = await freshLayer();
        mod.setBoatPosition(...INSIDE);
        mod.setAnchor(...ANCHOR, 50);
        mod.setBoatPosition(...OUTSIDE);

        mod.refreshColors();

        assert.equal(circle().style.color, 'red');
    });
});
