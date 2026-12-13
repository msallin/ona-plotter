// Pure opacity logic for the Map page's chart stack. Kept separate from
// leafletInterop.js's restackChartOpacities so the ramp can be tested
// without a Leaflet TileLayer, a map or the DOM; that function reads
// each layer's z-index and pane and applies the returned opacities.
//
// Base charts (tilePane) ramp from 1.0 at the bottom of the stack down
// to CHART_STACK_TOP_OPACITY at the top, so the helm reads stacked base
// charts as layers instead of the topmost one hiding the rest. Overlay
// charts (chartOverlayPane: seamarks, depth surveys) are not part of the
// ramp and stay at 1.0: they are transparent by design and carry their
// own alpha, and dimming them would wash out safety information (a
// survey's ~0.6-alpha shoal band would drop to ~0.27 at the top rung).

/** Opacity of the topmost base chart in a stack of two or more. Low
 *  enough to see the chart underneath, high enough that the top layer
 *  stays readable on a 4+ chart stack. */
export const CHART_STACK_TOP_OPACITY = 0.45;

/** Z-index a chart layer gets from addChartLayer before any reorder. */
const DEFAULT_CHART_Z_INDEX = 50;

/**
 * Compute the opacity of every chart layer on the map.
 *
 * @param {{ zIndex?: number, overlay: boolean }[]} layers
 *        One entry per chart layer: its current z-index (the draw order
 *        within its pane) and whether it sits in the overlay pane.
 * @returns {number[]} Opacities in the same order as `layers`.
 *
 * Example: base z50, overlay z51, base z52, base z53
 *       -> [1.0, 1.0, 0.725, 0.45]
 *       (bases ranked 0, 1, 2 of 2: 1.0 - 0.55 * rank / 2).
 */
export function chartStackOpacities(layers) {
    const opacities = layers.map(() => 1.0);
    const bases = [];
    layers.forEach((layer, index) => {
        if (!layer.overlay) bases.push({ index, z: layer.zIndex ?? DEFAULT_CHART_Z_INDEX });
    });
    if (bases.length < 2) return opacities;
    // Stable sort: equal z-indexes keep their insertion order, matching
    // the order Leaflet paints them in.
    bases.sort((a, b) => a.z - b.z);
    const top = bases.length - 1;
    bases.forEach(({ index }, rank) => {
        opacities[index] = 1.0 - (1.0 - CHART_STACK_TOP_OPACITY) * (rank / top);
    });
    return opacities;
}
