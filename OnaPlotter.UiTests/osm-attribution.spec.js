// The credits on the chart. OSM (road tiles) and OpenSeaMap (the seamarks)
// stay attached as fallback layers also when a SignalK chart is on: OSM fills
// where its tiles fail or end, and the seamarks draw over any base. Their
// credits, which ODbL requires on screen, stay with them.
//
// The chart comes from the server's charts; it is switched on in the Layers
// panel and off with its chip in the quick bar.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test osm-attribution.spec.js

import { test, expect } from './fixtures.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { solidPng } from './chartPixels.js';
import { gridMetadata } from './gridChart.js';
import { CORS_HEADERS, openChartWith } from './helpers.js';

// The added chart's own credit says when it is on the map.
const CHART = { ...gridMetadata(0, 0), name: 'Credited chart', bounds: [-180, -85, 180, 85], attribution: 'Test chart credit' };

test('OSM and OpenSeaMap are credited by default, with a SignalK chart added and after it is removed', async ({ page }) => {
    await page.route(/\/signalk\/chart-tiles\//, (route) =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng([200, 215, 230, 255]) }));
    await openChartWith(page, { [CHART.identifier]: CHART });
    // The chart's container and its credits, the latter outside it: the chart
    // page keeps its controls in the unrotated viewport around it, so they
    // stay upright.
    await expect(page.locator('[data-ona-map]')).toHaveCount(1);
    const attribution = page.locator('[data-ona-attribution]');
    await expect(attribution).toHaveCount(1);
    const expectDefaultCredits = async () => {
        await expect(attribution).toContainText('OpenStreetMap');
        await expect(attribution).toContainText('OpenSeaMap');
    };
    await expectDefaultCredits();
    await expect(attribution).not.toContainText(CHART.attribution);

    await (await openLayersAt(page, 'Charts', CHART.name)).locator('input').check();
    await toggleLayers(page);
    await expect(attribution).toContainText(CHART.attribution);
    await expectDefaultCredits();

    await page.locator('.chart-quick-chip', { hasText: CHART.name }).click();
    await expect(attribution).not.toContainText(CHART.attribution);
    await expectDefaultCredits();
});
