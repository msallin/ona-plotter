// Night mode dims what lies over the base chart as well: the overlay charts
// (seamarks) and the rain radar. One bright layer left ruins dark adaptation.
// And the rain radar's row, ticked before the chart is there.
// No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test night-overlays.spec.js --project webkit

import { test, expect } from './fixtures.js';
import { CORS_HEADERS, openChartWithoutServer, stubEmptyServer } from './helpers.js';
import { openLayersAt } from './editScene.js';
import { MAP_ONLY, halfPng, shareOf, solidPng } from './chartPixels.js';
import { serveRainRadarIndex } from './rainRadar.js';

// Every layer shows this colour, so by day the chart is one flat colour.
const DAY = [200, 204, 208];
// At night: a seamark, and the rain radar at its half opacity over the base
// chart, which is darker by the wash of app.css. A layer that is not dimmed
// gives another colour.
const NIGHT_SEAMARK = [141, 74, 50];
const NIGHT_RAIN = [101, 53, 36];

test.describe('Night mode over the base chart', () => {
    // A worker would ask for the tiles itself, past page.route.
    test.use({ serviceWorkers: 'block' });

    test('dims the overlay chart and the rain radar', async ({ page }) => {
        // The clear half of a seamark tile shows the rain radar over the base chart.
        const served = { seamarks: 0, rain: 0 };
        const serve = (pattern, body, name) => page.route(pattern, (route) => {
            if (name) served[name]++;
            return route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body });
        });
        await serve(/tile\.openstreetmap\.org\//, solidPng(DAY));
        await serve(/tiles\.openseamap\.org\//, halfPng(DAY), 'seamarks');
        await serveRainRadarIndex(page);
        await serve(/tilecache\.rainviewer\.com\//, solidPng(DAY), 'rain');
        await openChartWithoutServer(page);
        await (await openLayersAt(page, 'Weather', 'Rain radar')).locator('input').check();
        // Only the map shows; the Night button is pressed from the page.
        await page.addStyleTag({ content: MAP_ONLY });
        const map = page.locator('[data-ona-map]');

        await expect.poll(() => Math.min(served.seamarks, served.rain), { timeout: 20_000 }).toBeGreaterThan(0);
        await expect.poll(() => shareOf(page, map, DAY), { timeout: 20_000 }).toBeGreaterThan(0.9);
        await page.locator('.topbar-night-btn').evaluate((button) => button.click());
        await expect.poll(() => shareOf(page, map, NIGHT_SEAMARK), { timeout: 10_000 }).toBeGreaterThan(0.45);
        await expect.poll(() => shareOf(page, map, NIGHT_RAIN), { timeout: 10_000 }).toBeGreaterThan(0.45);
    });
});

test('a rain radar tick before the chart is there does not stay', async ({ page }) => {
    let asked = 0;
    let release;
    const held = new Promise((resolve) => { release = resolve; });
    await page.route(/\/js\/gl\/glInterop[^/]*\.js/, async (route) => {
        asked++;
        await held;
        await route.continue();
    });
    await stubEmptyServer(page);
    await page.goto('map');
    const tick = (await openLayersAt(page, 'Weather', 'Rain radar')).locator('input');
    await expect.poll(() => asked).toBeGreaterThan(0);

    await tick.click();

    await expect(tick).not.toBeChecked();
    release();
});
