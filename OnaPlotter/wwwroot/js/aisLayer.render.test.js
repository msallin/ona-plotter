// Tests for aisLayer.js drawing name labels from C#'s update payload:
// the label mode C# decides (AisVesselPresentation.Label) through
// updateAisTargets and renderLabel, the overview-zoom gate at init and
// on zoomend, and the harbour / labels-off declutter.
// Run with: node --test OnaPlotter/wwwroot/js/aisLayer.render.test.js
//
// Leaflet is an inert stand-in except for the markers, whose element
// is a small fake DOM node the label slot is appended to.

import { beforeEach, describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Any property of an inert stand-in is another one and any call returns
// one, so the renderer runs through code these tests don't look at.
function inert() {
    return new Proxy(function () {}, {
        get(target, key) {
            if (key === 'then') return undefined;   // not a promise
            if (key === Symbol.toPrimitive) return () => 0;
            if (!(key in target)) target[key] = inert();
            return target[key];
        },
        apply: () => inert(),
        construct: () => inert(),
    });
}

// The slice of a DOM element the label slot uses.
function fakeElement() {
    const el = {
        style: {},
        children: [],
        parentNode: null,
        textContent: '',
        get firstChild() { return el.children[0] ?? null; },
        appendChild(child) {
            if (child.parentNode) child.remove();
            child.parentNode = el;
            el.children.push(child);
            return child;
        },
        remove() {
            if (!el.parentNode) return;
            const siblings = el.parentNode.children;
            siblings.splice(siblings.indexOf(el), 1);
            el.parentNode = null;
        },
        setAttribute() {},
        removeAttribute() {},
        querySelector: () => null,
        classList: { add() {}, remove() {}, toggle() {} },
    };
    return el;
}

// A marker whose element persists; the rest of its API is inert.
function fakeMarker() {
    const element = fakeElement();
    const marker = new Proxy({ element }, {
        get(target, key) {
            if (key === 'getElement') return () => target.element;
            if (key === 'isPopupOpen') return () => false;
            if (key === 'addTo' || key === 'on' || key === 'bindPopup') return () => marker;
            if (key in target) return target[key];
            if (typeof key === 'string' && key.startsWith('_')) return undefined;
            return inert();
        },
    });
    return marker;
}

let zoom = 12;
let zoomEnd = null;
const map = inert();
map.getZoom = () => zoom;
map.on = (type, fn) => { if (type === 'zoomend') zoomEnd = fn; };
map.off = () => {};
map.getPane = () => null;

globalThis.L = inert();
globalThis.L.marker = () => fakeMarker();
globalThis.L.divIcon = (options) => ({ options });
globalThis.document = inert();
globalThis.document.createElement = () => fakeElement();
globalThis.window = inert();

const mod = await import('./aisLayer.js');

// Markers by context, in creation order.
const drawn = new Map();

// The name the vessel's marker shows, or null with no label.
function labelOf(context) {
    const rec = drawn.get(context);
    const slot = rec?.element.children[0];
    return slot ? slot.firstChild.textContent : null;
}

let seq = 0;
// One vessel as AisLayerController sends it; `label` omitted is hidden.
// An object instead of a label string sets wire fields directly (an
// older build's `labelVisible`).
function vessel(context, label, withStatic) {
    const v = {
        context, lat: 54.0, lon: 11.0,
        markerTone: 'ship', vectorTone: 'ship', cpaThreat: 'none', cpaOverlay: 'none',
        lastAisSeen: '2026-01-01T12:00:00Z',
    };
    if (typeof label === 'object') Object.assign(v, label);
    else if (label) v.label = label;
    if (withStatic) {
        v.static = { displayName: context.toUpperCase(), title: context, buddy: false, radar: false };
    }
    return v;
}

// Pushes vessels; the first push of a context carries its identity.
function push(...entries) {
    const update = {
        seq: seq + 1, baseSeq: seq, nowUtc: '2026-01-01T12:00:00Z', removed: [],
        vessels: entries.map(([context, label]) => vessel(context, label, !drawn.has(context))),
    };
    const created = [];
    const realMarker = globalThis.L.marker;
    globalThis.L.marker = () => { const m = realMarker(); created.push(m); return m; };
    try {
        assert.equal(mod.updateAisTargets(update), true, 'update accepted');
    } finally {
        globalThis.L.marker = realMarker;
    }
    seq += 1;
    // Each new vessel creates its marker first.
    let i = 0;
    for (const [context] of entries) {
        if (!drawn.has(context)) drawn.set(context, created[i++]);
    }
}

function initAt(z) {
    mod.dispose();
    drawn.clear();
    seq = -1;     // the first update is a full snapshot (baseSeq -1)
    zoom = z;
    mod.init(map, {
        colors: {}, isSlowClient: false,
        getEditModeFlags: () => ({}), editModeAddPoint() {},
        flagUrl: () => '', rotateMarker() {},
    });
}

describe('AIS labels through updateAisTargets', () => {
    beforeEach(() => initAt(12));

    it('draws a decluttering and an always label at zoom 12', () => {
        push(['beacon', 'always'], ['ship', 'declutter']);
        assert.equal(labelOf('beacon'), 'BEACON');
        assert.equal(labelOf('ship'), 'SHIP');
    });

    it('draws no label C# sends as hidden', () => {
        push(['ghost', undefined]);
        assert.equal(labelOf('ghost'), null);
    });

    it('a later update hides a label and shows it again', () => {
        push(['ship', 'declutter']);
        push(['ship', undefined]);
        assert.equal(labelOf('ship'), null);
        push(['ship', 'declutter']);
        assert.equal(labelOf('ship'), 'SHIP');
    });

    it('starting at zoom 11 keeps only the beacon named', () => {
        initAt(11);
        push(['beacon', 'always'], ['ship', 'declutter']);
        assert.equal(labelOf('beacon'), 'BEACON');
        assert.equal(labelOf('ship'), null);
    });

    it('zooming across 12 relabels on zoomend', () => {
        push(['beacon', 'always'], ['ship', 'declutter']);

        zoom = 11;
        zoomEnd();
        assert.equal(labelOf('ship'), null);
        assert.equal(labelOf('beacon'), 'BEACON');

        zoom = 12.5;
        zoomEnd();
        assert.equal(labelOf('ship'), 'SHIP');
    });

    it('harbour mode and labels off hide the ship, never the beacon', () => {
        push(['beacon', 'always'], ['ship', 'declutter']);

        mod.setHarborMode(true);
        assert.deepEqual([labelOf('beacon'), labelOf('ship')], ['BEACON', null]);
        mod.setHarborMode(false);

        mod.setAisLabelsVisible(false);
        assert.deepEqual([labelOf('beacon'), labelOf('ship')], ['BEACON', null]);
        mod.setAisLabelsVisible(true);
        assert.equal(labelOf('ship'), 'SHIP');
    });

    it('reads an older build\'s labelVisible as a decluttering label', () => {
        // A cached WASM still sends labelVisible beside this module: its
        // labels show and still yield to the declutter.
        push(['old', { labelVisible: true }], ['oldGhost', { labelVisible: false }]);
        assert.equal(labelOf('old'), 'OLD');
        assert.equal(labelOf('oldGhost'), null);

        mod.setHarborMode(true);
        assert.equal(labelOf('old'), null);
        mod.setHarborMode(false);
    });
});
