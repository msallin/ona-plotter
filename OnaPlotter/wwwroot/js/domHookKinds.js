// The kinds the data-ona-* DOM hooks name (OnaPlotter.UiTests/README.md,
// "DOM hooks"): the one spelling the renderer, the Playwright specs and
// the README table share.
//
// When adding a kind:
// 1. Add it here.
// 2. Add its row to the README's kind table (a node test compares them).
// 3. Name it where the popup is drawn (MapPopupHost.razor.cs) and pin it
//    in MapPopupHostTests.

/** The data-ona-* attribute names (gl/glChrome.js, gl/glRenderer.js,
 *  MapPopupHost.razor). */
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

/** data-ona-map values: what draws the map. */
export const ENGINE = Object.freeze({
    leaflet: 'leaflet',
    gl: 'gl',
});
