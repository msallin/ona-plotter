// Tests for domHooks.leaflet.js: the data-ona-* attributes the
// Playwright specs select by (OnaPlotter.UiTests/README.md).
// Run with: node --test OnaPlotter/wwwroot/js/domHooks.leaflet.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    installDomHooks, markMap, unmarkMap,
    MAP_ATTR, ATTRIBUTION_ATTR, ZOOM_IN_ATTR, ZOOM_OUT_ATTR, FEATURE_ATTR, POPUP_ATTR,
} from './domHooks.leaflet.js';

// Element stub that counts writes, so a test can tell "already there"
// from "written again".
function element() {
    const attrs = new Map();
    return {
        attrs,
        writes: 0,
        setAttribute(k, v) { this.writes++; attrs.set(k, String(v)); },
        removeAttribute(k) { attrs.delete(k); },
        hasAttribute(k) { return attrs.has(k); },
        getAttribute(k) { return attrs.has(k) ? attrs.get(k) : null; },
    };
}

// Leaflet stub with the four factories the hooks wrap. Each factory
// creates its element the way Leaflet does: a path per _initPath, a
// container per _initLayout, and an icon that a DivIcon reuses when
// _initIcon runs again for setIcon (reuseIcon).
function fakeLeaflet() {
    function SVG() {}
    SVG.prototype._initPath = function (layer) { layer._path = element(); };
    function Marker(options) { this.options = options; }
    Marker.prototype._initIcon = function () {
        if (!(this.reuseIcon && this._icon)) this._icon = element();
    };
    function Tooltip(options) { this.options = options; }
    Tooltip.prototype._initLayout = function () { this._container = element(); };
    function Popup(options) { this.options = options; }
    Popup.prototype._initLayout = function () { this._container = element(); };
    return { SVG, Marker, Tooltip, Popup };
}

function installed() {
    const L = fakeLeaflet();
    installDomHooks(L);
    return L;
}

function drawPath(L, options) {
    const layer = { options };
    new L.SVG()._initPath(layer);
    return layer._path;
}

describe('installDomHooks: vector paths', () => {
    it('writes the kind a layer names', () => {
        const L = installed();
        const path = drawPath(L, { interactive: true, onaFeature: 'route-hit' });
        assert.equal(path.getAttribute(FEATURE_ATTR), 'route-hit');
    });

    it('names a non-interactive layer that asks for a kind', () => {
        // A layer a spec locates by kind needs no tap of its own.
        const L = installed();
        const path = drawPath(L, { interactive: false, onaFeature: 'active-route-leg' });
        assert.equal(path.getAttribute(FEATURE_ATTR), 'active-route-leg');
    });

    it('marks an interactive layer without a kind with an empty value', () => {
        const L = installed();
        assert.equal(drawPath(L, { interactive: true }).getAttribute(FEATURE_ATTR), '');
    });

    it('leaves a non-interactive layer without a kind alone', () => {
        const L = installed();
        assert.equal(drawPath(L, { interactive: false }).hasAttribute(FEATURE_ATTR), false);
    });

    it('marks every new element of a layer added again', () => {
        // Leaflet builds a fresh path on each add (a hidden layer shown again).
        const L = installed();
        const layer = { options: { interactive: true, onaFeature: 'anchor-ring' } };
        const renderer = new L.SVG();
        renderer._initPath(layer);
        const first = layer._path;
        renderer._initPath(layer);
        assert.notEqual(layer._path, first);
        assert.equal(layer._path.getAttribute(FEATURE_ATTR), 'anchor-ring');
    });
});

describe('installDomHooks: markers', () => {
    it('writes the kind once on a new icon', () => {
        const L = installed();
        const m = new L.Marker({ interactive: true, onaFeature: 'ais-target' });
        m._initIcon();
        assert.equal(m._icon.getAttribute(FEATURE_ATTR), 'ais-target');
        assert.equal(m._icon.writes, 1);
    });

    it('writes nothing when setIcon reuses the element', () => {
        // AIS markers call setIcon on a tone change; a DivIcon keeps its div.
        const L = installed();
        const m = new L.Marker({ interactive: true, onaFeature: 'ais-target' });
        m.reuseIcon = true;
        m._initIcon();
        m._initIcon();
        assert.equal(m._icon.writes, 1);
    });

    it('marks a replaced icon element', () => {
        const L = installed();
        const m = new L.Marker({ interactive: true });
        m._initIcon();
        const first = m._icon;
        m._initIcon();
        assert.notEqual(m._icon, first);
        assert.equal(m._icon.getAttribute(FEATURE_ATTR), '');
    });

    it('leaves a non-interactive marker without a kind alone', () => {
        // Chart labels: pointer-events none, never under a tap.
        const L = installed();
        const m = new L.Marker({ interactive: false });
        m._initIcon();
        assert.equal(m._icon.hasAttribute(FEATURE_ATTR), false);
    });
});

describe('installDomHooks: tooltips and popups', () => {
    it('marks an interactive tooltip, not a passive one', () => {
        const L = installed();
        const chip = new L.Tooltip({ interactive: true });
        chip._initLayout();
        const label = new L.Tooltip({ interactive: false });
        label._initLayout();
        assert.equal(chip._container.getAttribute(FEATURE_ATTR), '');
        assert.equal(label._container.hasAttribute(FEATURE_ATTR), false);
    });

    it('writes the popup kind on its outer element', () => {
        const L = installed();
        const p = new L.Popup({ className: 'route-popup', onaPopup: 'route' });
        p._initLayout();
        assert.equal(p._container.getAttribute(POPUP_ATTR), 'route');
    });

    it('marks a popup without a kind with an empty value', () => {
        const L = installed();
        const p = new L.Popup({});
        p._initLayout();
        assert.equal(p._container.getAttribute(POPUP_ATTR), '');
    });
});

describe('installDomHooks: install', () => {
    it('wraps each factory once per L, whichever module copy installs it', async () => {
        // The History page loads its own copy of this module beside the
        // Release bundle's; both install against the one L.
        const L = fakeLeaflet();
        installDomHooks(L);
        const wrapped = L.SVG.prototype._initPath;
        const copy = await import(`./domHooks.leaflet.js?copy=${Date.now()}`);
        copy.installDomHooks(L);
        installDomHooks(L);
        assert.equal(L.SVG.prototype._initPath, wrapped);
        const p = new L.Popup({ onaPopup: 'note' });
        p._initLayout();
        assert.equal(p._container.writes, 1);
    });

    it('skips a factory a Leaflet upgrade removed, with a warning, and hooks the rest', (t) => {
        // The chart must keep drawing; only the specs that select by the
        // missing hook fail.
        const warn = t.mock.method(console, 'warn', () => {});
        const L = fakeLeaflet();
        delete L.Marker.prototype._initIcon;
        installDomHooks(L);
        assert.equal(L.Marker.prototype._initIcon, undefined);
        assert.equal(warn.mock.callCount(), 1);
        assert.match(warn.mock.calls[0].arguments[0], /_initIcon/);
        assert.equal(drawPath(L, { onaFeature: 'route-hit' }).getAttribute(FEATURE_ATTR), 'route-hit');
    });

    it('skips a class a Leaflet upgrade removed without throwing', (t) => {
        // initMap has no fallback: a throw here would cost the helm the chart.
        const warn = t.mock.method(console, 'warn', () => {});
        const L = fakeLeaflet();
        delete L.Tooltip;
        assert.doesNotThrow(() => installDomHooks(L));
        assert.equal(warn.mock.callCount(), 1);
        assert.match(warn.mock.calls[0].arguments[0], /^\[domHooks\] .*_initLayout/);
        const p = new L.Popup({ onaPopup: 'ais' });
        p._initLayout();
        assert.equal(p._container.getAttribute(POPUP_ATTR), 'ais');
    });

    it('passes the factory its argument and this', () => {
        const L = fakeLeaflet();
        let seen = null;
        L.SVG.prototype._initPath = function (layer) { seen = { self: this, layer }; layer._path = element(); };
        installDomHooks(L);
        const renderer = new L.SVG();
        const layer = { options: {} };
        renderer._initPath(layer);
        assert.equal(seen.self, renderer);
        assert.equal(seen.layer, layer);
    });

    it('keeps what the wrapped factory does', () => {
        const L = installed();
        const layer = { options: {} };
        new L.SVG()._initPath(layer);
        assert.ok(layer._path, 'the path Leaflet creates is still created');
    });
});

describe('vendored Leaflet', () => {
    it('is the 1.9.4 whose internals the hooks wrap', () => {
        // installDomHooks wraps SVG#_initPath, Marker#_initIcon and the
        // Tooltip / Popup _initLayout, relying on how 1.9.4 calls them:
        // _initPath on every add, _initLayout once per overlay, setIcon
        // reusing a DivIcon's element. Upgrading Leaflet means checking
        // those again; this test is the reminder.
        const src = readFileSync(new URL('../lib/leaflet/dist/leaflet.js', import.meta.url), 'utf8');
        assert.match(src.slice(0, 200), /Leaflet 1\.9\.4,/);
        for (const factory of ['_initPath:function', '_initIcon:function', '_initLayout:function']) {
            assert.ok(src.includes(factory), `leaflet.js defines ${factory}`);
        }
    });
});

describe('markMap / unmarkMap', () => {
    // A map with Leaflet's controls: the zoom control's container holds
    // its two buttons under Leaflet's documented classes. `buttons` lists
    // the classes present (a future Leaflet could drop one).
    function fakeMap({ attribution = true, zoom = false,
        buttons = ['leaflet-control-zoom-in', 'leaflet-control-zoom-out'] } = {}) {
        const container = element();
        const attributionEl = element();
        const zoomButtons = new Map(buttons.map(cls => [`.${cls}`, element()]));
        return {
            container,
            attributionEl,
            zoomButtons,
            getContainer: () => container,
            attributionControl: attribution ? { getContainer: () => attributionEl } : null,
            zoomControl: zoom
                ? { getContainer: () => ({ querySelector: sel => zoomButtons.get(sel) ?? null }) }
                : null,
        };
    }

    it('marks the container with the engine, and the attribution', () => {
        // The chart page: attribution, no Leaflet zoom control. The value
        // lets a spec tell a GL boot from a silent fall-back to Leaflet.
        const map = fakeMap();
        markMap(map);
        assert.equal(map.container.getAttribute(MAP_ATTR), 'leaflet');
        assert.equal(map.attributionEl.hasAttribute(ATTRIBUTION_ATTR), true);
    });

    it('marks a map without an attribution control', () => {
        const map = fakeMap({ attribution: false });
        markMap(map);
        assert.equal(map.container.hasAttribute(MAP_ATTR), true);
    });

    it('marks the zoom buttons of a map with a zoom control', () => {
        // The History map keeps Leaflet's +/- control.
        const map = fakeMap({ zoom: true });
        markMap(map);
        assert.equal(map.zoomButtons.get('.leaflet-control-zoom-in').hasAttribute(ZOOM_IN_ATTR), true);
        assert.equal(map.zoomButtons.get('.leaflet-control-zoom-out').hasAttribute(ZOOM_OUT_ATTR), true);
        assert.equal(map.zoomButtons.get('.leaflet-control-zoom-in').hasAttribute(ZOOM_OUT_ATTR), false);
    });

    it('marks the rest when a zoom button is missing', () => {
        const map = fakeMap({ zoom: true, buttons: ['leaflet-control-zoom-out'] });
        markMap(map);
        assert.equal(map.container.hasAttribute(MAP_ATTR), true);
        assert.equal(map.zoomButtons.get('.leaflet-control-zoom-out').hasAttribute(ZOOM_OUT_ATTR), true);
    });

    it('unmarks the container the map leaves behind', () => {
        const map = fakeMap();
        markMap(map);
        unmarkMap(map);
        assert.equal(map.container.hasAttribute(MAP_ATTR), false);
    });
});
