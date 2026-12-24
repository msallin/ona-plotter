// Night mode dims what lies over the base chart as well: the overlay charts
// (seamarks) and the rain radar. One bright layer left ruins dark adaptation.
// On every engine, and in WebKit above all: it leaves the filter of a pane
// out when nothing in the pane has a size. No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test night-overlays.spec.js --project webkit

import { test, expect, EXPECTED_ENGINE } from './fixtures.js';
import { CORS_HEADERS, collectErrors, openChartWithoutServer } from './helpers.js';
import { openLayersAt } from './editScene.js';
import { MAP_ONLY, installPixelReader, solidPng } from './glPixels.js';
import { encodePng, TILE_SIZE } from '../scripts/make-test-chart.mjs';

// Every layer shows this colour, so by day the chart is one flat colour.
const DAY = [200, 204, 208];
// At night: a seamark, and the rain radar at its half opacity over the base
// chart, which is darker by the wash of app.css. A layer that is not dimmed
// gives another colour.
const NIGHT_SEAMARK = [141, 74, 50];
const NIGHT_RAIN = [101, 53, 36];
const TOLERANCE = 6;

/** A tile with its left half in DAY and its right half clear. */
function halfTile() {
    const rgba = Buffer.alloc(TILE_SIZE * TILE_SIZE * 4);
    for (let i = 0; i < TILE_SIZE * TILE_SIZE; i++) {
        if (i % TILE_SIZE < TILE_SIZE / 2) rgba.set([...DAY, 255], i * 4);
    }
    return encodePng(TILE_SIZE, TILE_SIZE, rgba);
}

/** The share of the map's pixels that show `rgb`. */
async function shareOf(page, map, rgb) {
    const png = (await map.screenshot({ scale: 'css' })).toString('base64');
    await installPixelReader(page);
    return page.evaluate(async ([b64, rgb, tolerance]) => {
        const { d } = await window.__onaSpecPixels.decode(b64);
        let hits = 0;
        for (let i = 0; i < d.length; i += 4) {
            if (rgb.every((v, c) => Math.abs(d[i + c] - v) <= tolerance)) hits++;
        }
        return hits / (d.length / 4);
    }, [png, rgb, TOLERANCE]);
}

test.describe('Night mode over the base chart', () => {
    // A worker would ask for the tiles itself, past page.route.
    test.use({ serviceWorkers: 'block' });

    test('dims the overlay chart and the rain radar', async ({ page }) => {
        const errors = collectErrors(page);
        // The clear half of a seamark tile shows the rain radar over the base chart.
        const served = { seamarks: 0, rain: 0 };
        const serve = (pattern, body, name) => page.route(pattern, (route) => {
            if (name) served[name]++;
            return route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body });
        });
        await serve(/tile\.openstreetmap\.org\//, solidPng(DAY));
        await serve(/tiles\.openseamap\.org\//, halfTile(), 'seamarks');
        await serve(/tilecache\.rainviewer\.com\//, solidPng(DAY), 'rain');
        await openChartWithoutServer(page);
        await (await openLayersAt(page, 'Misc', 'Rain radar')).locator('input').check();
        // Only the map shows; the Night button is pressed from the page.
        await page.addStyleTag({ content: MAP_ONLY });
        const map = page.locator(`[data-ona-map="${EXPECTED_ENGINE}"]`);

        await expect.poll(() => Math.min(served.seamarks, served.rain), { timeout: 20_000 }).toBeGreaterThan(0);
        await expect.poll(() => shareOf(page, map, DAY), { timeout: 20_000 }).toBeGreaterThan(0.9);
        await page.locator('.topbar-night-btn').evaluate((button) => button.click());
        await expect.poll(() => shareOf(page, map, NIGHT_SEAMARK), { timeout: 10_000 }).toBeGreaterThan(0.45);
        await expect.poll(() => shareOf(page, map, NIGHT_RAIN), { timeout: 10_000 }).toBeGreaterThan(0.45);

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
