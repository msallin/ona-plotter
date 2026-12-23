// The kinds the data-ona-* DOM hooks name (OnaPlotter.UiTests/README.md,
// "DOM hooks"): the one spelling the layer modules, the Playwright specs
// and the README table share. Engine-neutral; every engine names the
// same kinds.
//
// When adding a kind:
// 1. Add it here.
// 2. Add its row to the README's kind table (a node test compares them).
// 3. Name it in the layer's options (onaFeature / onaPopup) on every
//    engine, and pin it in that layer's node test.

/** The data-ona-* attribute names themselves, spelt once for every
 *  engine (domHooks.leaflet.js, gl/glChrome.js, gl/glRenderer.js). */
export const ATTR = Object.freeze({
    map: 'data-ona-map',
    attribution: 'data-ona-attribution',
    zoomIn: 'data-ona-zoom-in',
    zoomOut: 'data-ona-zoom-out',
    feature: 'data-ona-feature',
    popup: 'data-ona-popup',
});

/** data-ona-feature values: a map feature drawn as its own element. */
export const FEATURE = Object.freeze({
    ownBoat: 'own-boat',
    aisTarget: 'ais-target',
    routeHit: 'route-hit',
    activeRouteLeg: 'active-route-leg',
    activeRouteHit: 'active-route-hit',
    activeRouteWpHit: 'active-route-wp-hit',
    anchorRing: 'anchor-ring',
});

/** data-ona-popup values: a popup's outer element. */
export const POPUP = Object.freeze({
    ownBoat: 'own-boat',
    ais: 'ais',
    route: 'route',
    waypoint: 'waypoint',
    mob: 'mob',
    note: 'note',
    region: 'region',
    aton: 'aton',
    marinePoi: 'marine-poi',
});

/** data-ona-map values: the running engine, spelt as ?mapEngine= does. */
export const ENGINE = Object.freeze({
    leaflet: 'leaflet',
    gl: 'gl',
    mapLibre: 'maplibre',
});
