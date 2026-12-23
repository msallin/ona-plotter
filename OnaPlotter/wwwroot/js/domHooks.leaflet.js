// data-ona-* attributes on Leaflet's DOM: the engine-neutral hooks the
// Playwright specs select by, so no spec names a leaflet-* class. The
// attribute names are a contract every engine meets, listed in
// OnaPlotter.UiTests/README.md ("DOM hooks"); the kinds they carry are
// in domHookKinds.js.
//
//   data-ona-map          the map container, once the map and its input
//                         handlers are attached (markMap / unmarkMap); the
//                         value names the engine ("leaflet")
//   data-ona-attribution  the element showing the chart attributions
//   data-ona-zoom-in      the map's own zoom buttons, where it draws them
//   data-ona-zoom-out     (the History map; the chart page's are the
//                         topbar's, outside the map)
//   data-ona-feature      a map feature drawn as its own DOM element that
//                         takes taps, or that a layer names: the value is
//                         the kind (options.onaFeature), empty when the
//                         layer names none
//   data-ona-popup        a popup's outer element: the value is the kind
//                         (options.onaPopup), empty when the popup names
//                         none
//
// Layer modules name a kind through the options object they already pass
// to Leaflet:
//   L.polyline(coords, { weight: 36, opacity: 0, onaFeature: FEATURE.routeHit })
//   layer.bindPopup(html, { className: 'route-popup', onaPopup: POPUP.route })
// installDomHooks wraps the four Leaflet 1.9 internals that create those
// elements, so the attribute is written once per element, when Leaflet
// creates it: a layer removed and added again gets a new element and the
// attribute with it, and no update or redraw path writes anything.
// Vectors on the canvas renderer (preferCanvas, slow clients) have no
// element of their own and carry no attribute.

import { ATTR, ENGINE } from './domHookKinds.js';

export const MAP_ATTR = ATTR.map;
export const ATTRIBUTION_ATTR = ATTR.attribution;
export const ZOOM_IN_ATTR = ATTR.zoomIn;
export const ZOOM_OUT_ATTR = ATTR.zoomOut;
export const FEATURE_ATTR = ATTR.feature;
export const POPUP_ATTR = ATTR.popup;

// Set on L itself, not in a module variable: the History page imports
// this module outside the Release bundle, so two copies of it can run
// against the one L, and wrapping a wrapper would write twice.
const INSTALLED = '__onaDomHooks';

/** Feature attribute value for a layer's options, or null for none. */
function featureKind(options) {
    if (options.onaFeature !== undefined) return options.onaFeature;
    return options.interactive ? '' : null;
}

// These are Leaflet internals: should an upgrade rename a class or a
// method, the chart must keep working, so that hook is skipped with a
// warning (the specs' collectErrors fails on it) and only the specs that
// select by it fail.
function factoryOf(Class, name) {
    const original = Class?.prototype?.[name];
    if (typeof original === 'function') return original;
    console.warn(`[domHooks] Leaflet has no ${name}; its data-ona-* hook is off`);
    return null;
}

// Runs `after` after Class.prototype[name], with the same `this` and
// argument (each factory wrapped this way takes at most one:
// _initPath(layer)).
function wrapAfter(Class, name, after) {
    const original = factoryOf(Class, name);
    if (!original) return;
    Class.prototype[name] = function (arg) {
        original.call(this, arg);
        after.call(this, arg);
    };
}

/**
 * Wraps Leaflet's element factories once per L: SVG paths, marker icons,
 * tooltips and popups get their data-ona-* attribute as they are created.
 * Interactive layers without a kind get an empty data-ona-feature, so
 * "a tap here lands on a feature" stays answerable for every layer.
 */
export function installDomHooks(L) {
    if (L[INSTALLED]) return;

    wrapAfter(L.SVG, '_initPath', function (layer) {
        const kind = featureKind(layer.options);
        if (kind !== null) layer._path.setAttribute(FEATURE_ATTR, kind);
    });

    // _initIcon also runs on every setIcon (an AIS tone change), where a
    // DivIcon keeps its element: only a new element is marked, told by
    // identity, so the update path touches no DOM.
    const initIcon = factoryOf(L.Marker, '_initIcon');
    if (initIcon) {
        L.Marker.prototype._initIcon = function () {
            const previous = this._icon;
            initIcon.call(this);
            if (this._icon === previous) return;
            const kind = featureKind(this.options);
            if (kind !== null) this._icon.setAttribute(FEATURE_ATTR, kind);
        };
    }

    wrapAfter(L.Tooltip, '_initLayout', function () {
        const kind = featureKind(this.options);
        if (kind !== null) this._container.setAttribute(FEATURE_ATTR, kind);
    });

    wrapAfter(L.Popup, '_initLayout', function () {
        this._container.setAttribute(POPUP_ATTR, this.options.onaPopup ?? '');
    });

    L[INSTALLED] = true;
}

/**
 * Marks `map`'s container and its chrome (the attribution and the zoom
 * buttons, where the map has those controls) for the specs. Call once
 * the map's input handlers are attached: the container attribute is what
 * a spec waits for before it right-clicks or taps.
 */
export function markMap(map) {
    map.getContainer().setAttribute(MAP_ATTR, ENGINE.leaflet);
    const attribution = map.attributionControl;
    if (attribution) attribution.getContainer().setAttribute(ATTRIBUTION_ATTR, '');
    const zoom = map.zoomControl;
    if (zoom) {
        // Leaflet's documented control classes, read once per map; a
        // button missing from a future Leaflet only costs its hook.
        const box = zoom.getContainer();
        box.querySelector('.leaflet-control-zoom-in')?.setAttribute(ZOOM_IN_ATTR, '');
        box.querySelector('.leaflet-control-zoom-out')?.setAttribute(ZOOM_OUT_ATTR, '');
    }
}

/** Clears markMap's container attribute before the map goes away (the
 *  container element outlives the map; the attribution goes with it). */
export function unmarkMap(map) {
    map.getContainer().removeAttribute(MAP_ATTR);
}
