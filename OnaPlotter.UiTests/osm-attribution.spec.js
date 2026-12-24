// OSM + OpenSeaMap fallback-layer guard.
//
// OSM (road tiles) and OpenSeaMap (transparent seamark overlay) stay
// attached to the map as permanent fallback layers, even when the
// helm enables a SignalK chart-tiles base. Two reasons:
//   * OSM fills anywhere the SignalK chart tiles fail to fetch
//     (404, network error, beyond chart bounds). Without this the
//     helm would see a blank rectangle for missing tiles.
//   * OpenSeaMap is the seamark overlay (buoys / lights / marinas)
//     that draws on top of any basemap. The single most useful
//     sailing layer.
//
// Adding a chart must not remove these layers. OSM data IS used (as
// fallback) so its attribution is correctly shown; removing the
// layers would cost a helm using SignalK charts both the seamarks
// AND the fallback for failed tiles. This test pins the contract: OSM
// and OpenSeaMap attributions are always present.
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
import { CORS_HEADERS, openChartWithoutServer } from './helpers.js';

// The added chart's own credit says when it is on the map.
const CHART = { ...gridMetadata(0, 0), name: 'Credited chart', bounds: [-180, -85, 180, 85], attribution: 'Test chart credit' };

test.describe('OSM attribution', () => {
    async function expectDefaultCredits(attribution) {
        await expect(attribution).toContainText('OpenStreetMap');
        await expect(attribution).toContainText('OpenSeaMap');
    }

    test('OSM + OpenSeaMap shown by default', async ({ page }) => {
        await openChartWithoutServer(page);
        await expectDefaultCredits(page.locator('[data-ona-attribution]'));
    });

    test('OSM + OpenSeaMap stay when a SignalK chart layer is added, and after it is removed', async ({ page }) => {
        await page.route(/\/signalk\/chart-tiles\//, (route) =>
            route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng([200, 215, 230, 255]) }));
        await openChartWithoutServer(page, { [CHART.identifier]: CHART });
        const attribution = page.locator('[data-ona-attribution]');
        await expectDefaultCredits(attribution);
        await expect(attribution).not.toContainText(CHART.attribution);

        await (await openLayersAt(page, 'Charts', CHART.name)).locator('input').check();
        await toggleLayers(page);
        await expect(attribution).toContainText(CHART.attribution);
        // OSM is the fallback for any tiles the SignalK chart fails to
        // fetch; OpenSeaMap is the always-on seamark overlay.
        await expectDefaultCredits(attribution);

        await page.locator('.chart-quick-chip', { hasText: CHART.name }).click();
        await expect(attribution).not.toContainText(CHART.attribution);
        await expectDefaultCredits(attribution);
    });
});
