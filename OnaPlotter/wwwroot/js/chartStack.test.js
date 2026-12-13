// Tests for chartStack.js (chart-stack opacity ramp).
// Run with: node --test OnaPlotter/wwwroot/js/chartStack.test.js
//
// Pinning rationale: a regression that ramps overlay charts dims
// seamarks and depth-survey shoal bands, and one that dims a lone base
// chart makes raster MBTiles look washed out. Neither throws; the only
// signal is a chart that reads worse on the helm.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { chartStackOpacities, CHART_STACK_TOP_OPACITY } from './chartStack.js';

const base = (zIndex) => ({ zIndex, overlay: false });
const overlay = (zIndex) => ({ zIndex, overlay: true });

function assertOpacities(actual, expected) {
    assert.equal(actual.length, expected.length);
    expected.forEach((e, i) => assert.ok(Math.abs(actual[i] - e) < 1e-9,
        `index ${i}: expected ${e}, got ${actual[i]}`));
}

describe('chartStackOpacities: base charts only', () => {
    it('returns nothing for an empty stack', () => {
        assert.deepEqual(chartStackOpacities([]), []);
    });

    it('keeps a single base chart at full opacity', () => {
        assertOpacities(chartStackOpacities([base(50)]), [1.0]);
    });

    it('ramps two base charts to (1.0, top)', () => {
        assertOpacities(chartStackOpacities([base(50), base(51)]), [1.0, CHART_STACK_TOP_OPACITY]);
    });

    it('ramps four base charts linearly from 1.0 to the top opacity', () => {
        assertOpacities(chartStackOpacities([base(50), base(51), base(52), base(53)]),
            [1.0, 1.0 - 0.55 / 3, 1.0 - 0.55 * 2 / 3, 0.45]);
    });

    it('ranks by z-index, not by input order', () => {
        // Helm moved the second-enabled chart to the bottom of the stack.
        assertOpacities(chartStackOpacities([base(51), base(50)]), [CHART_STACK_TOP_OPACITY, 1.0]);
    });

    it('treats a missing z-index as the addChartLayer default of 50', () => {
        assertOpacities(chartStackOpacities([base(51), { overlay: false }]), [CHART_STACK_TOP_OPACITY, 1.0]);
    });

    it('keeps insertion order for equal z-indexes', () => {
        assertOpacities(chartStackOpacities([base(50), base(50)]), [1.0, CHART_STACK_TOP_OPACITY]);
    });
});

describe('chartStackOpacities: overlay charts', () => {
    it('keeps a single base chart and its overlays at full opacity', () => {
        // Use case: NOAA chart with OpenSeaMap seamarks and a USACE
        // depth-survey overlay on top.
        assertOpacities(chartStackOpacities([base(50), overlay(51), overlay(52)]), [1.0, 1.0, 1.0]);
    });

    it('keeps overlays alone at full opacity', () => {
        assertOpacities(chartStackOpacities([overlay(50), overlay(51)]), [1.0, 1.0]);
    });

    it('ramps only the base charts when overlays sit between them in z-order', () => {
        // The overlay's z-index must not take a rung of the base ramp.
        assertOpacities(chartStackOpacities([base(50), overlay(51), base(52), base(53)]),
            [1.0, 1.0, 1.0 - 0.55 / 2, CHART_STACK_TOP_OPACITY]);
    });

    it('keeps an overlay below every base chart at full opacity', () => {
        assertOpacities(chartStackOpacities([overlay(10), base(50), base(51)]),
            [1.0, 1.0, CHART_STACK_TOP_OPACITY]);
    });
});
