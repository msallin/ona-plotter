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
// The charts are added at the JS-interop layer (the app's own
// leafletInterop.js module) so we exercise the actual addChartLayer /
// removeChartLayer flow Blazor uses, not a synthetic Leaflet stub.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test osm-attribution.spec.js

import { test, expect, leafletOnly } from './fixtures.js';
import { leafletInterop, openChartWithoutServer } from './helpers.js';

const TILE = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNgAAIAAAUAAeImBZsAAAAASUVORK5CYII=';
// The added chart's own credit says when it is on the map.
const CHART_CREDIT = 'Test chart credit';

test.describe('OSM attribution', () => {
    test.beforeEach(({ page }) => openChartWithoutServer(page));

    async function expectDefaultCredits(attribution) {
        await expect(attribution).toContainText('OpenStreetMap');
        await expect(attribution).toContainText('OpenSeaMap');
    }

    test('OSM + OpenSeaMap shown by default', async ({ page }) => {
        await expectDefaultCredits(page.locator('[data-ona-attribution]'));
    });

    test('OSM + OpenSeaMap stay when a SignalK chart layer is added, and after it is removed', async ({ page }) => {
        leafletOnly('adds charts through leafletInterop.js');
        const attribution = page.locator('[data-ona-attribution]');
        await expectDefaultCredits(attribution);
        const interop = await leafletInterop(page);

        await interop.evaluate((mod, [tile, credit]) =>
            mod.addChartLayer('test-chart', tile, 1, 18, 1.0, null, 0, credit, false), [TILE, CHART_CREDIT]);
        await expect(attribution).toContainText(CHART_CREDIT);
        // OSM is the fallback for any tiles the SignalK chart fails to
        // fetch; OpenSeaMap is the always-on seamark overlay.
        await expectDefaultCredits(attribution);

        await interop.evaluate((mod) => mod.removeChartLayer('test-chart'));
        await expect(attribution).not.toContainText(CHART_CREDIT);
        await expectDefaultCredits(attribution);
    });
});
