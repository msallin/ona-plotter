// The wind forecast on the chart, against a stubbed Weather API: the switch,
// the barbs, the time bar, and that a time on the slider asks the server
// nothing. No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test forecast-overlays.spec.js

import { test, expect } from './fixtures.js';
import {
    fulfillJson, mockWeather, mockWeatherAbsent, resizeTo, stubEmptyServer, stubSelfDelta, waitForMapReady, weatherForecast,
} from './helpers.js';
import { darkChart, editBar, openLayersAt, toggleLayers } from './editScene.js';
import { shareOf, startAt, withoutChrome } from './chartPixels.js';

const HERE = { latitude: 43.2, longitude: -7.6 };
/** --map-wind by day. */
const INK = [30, 58, 138];
/** 15 kn from the north at every hour: a barb that is turned has no pixel of the plain ink. */
const NORTHERLY = weatherForecast(50).map(record => ({ ...record, wind: { speedTrue: 7.7, directionTrue: 0 } }));
const FORECAST_REQUEST = '/weather/forecasts/point';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

const bar = page => page.locator('.forecast-bar');
const time = page => bar(page).locator('.forecast-bar-time');
const slider = page => bar(page).getByRole('slider', { name: 'Forecast time' });

/** Opens the chart; `weather` puts the stub of the Weather API on the page. */
async function openChart(page, weather) {
    await darkChart(page);
    await stubEmptyServer(page);
    const stub = await weather();
    await stubSelfDelta(page, [{ path: 'navigation.position', value: HERE }]);
    // Not following the boat: that chart moves when a panel closes, and a view
    // that moved asks for more forecasts.
    await startAt(page, HERE, 9);
    await page.goto('map');
    await waitForMapReady(page);
    return stub;
}

async function switchWind(page, on) {
    await (await openLayersAt(page, 'Weather', 'Wind forecast')).locator('input').setChecked(on);
    await toggleLayers(page);
    await expect(page.locator('.chart-panel')).toBeHidden();
}

/** The part of the chart in the ink of the barbs. */
const ink = page => withoutChrome(page, () => shareOf(page, page.locator('[data-ona-map] canvas'), INK));

const expectBarbs = page => expect.poll(() => ink(page), { message: 'barbs on the chart', timeout: 20_000 }).toBeGreaterThan(0.0001);
const expectNoBarbs = page => expect.poll(() => ink(page), { message: 'no barbs on the chart' }).toBe(0);

test('the wind is off until switched on, and each hour comes from the same forecast', async ({ page }) => {
    let asked = 0;
    page.on('request', request => { if (request.url().includes(FORECAST_REQUEST)) asked++; });
    await openChart(page, () => mockWeather(page, { forecast: NORTHERLY }));
    await expect(bar(page)).toHaveCount(0);
    await expectNoBarbs(page);

    await switchWind(page, true);
    await expect(time(page)).toHaveText('Now');
    await expect(bar(page).locator('.forecast-bar-loading')).toHaveCount(0, { timeout: 25_000 });
    await expect(bar(page).locator('.forecast-bar-problem')).toHaveCount(0);
    await expectBarbs(page);

    const before = asked;
    // A press in the middle, which only a slider that takes the pointer hears.
    await slider(page).click();
    await expect(slider(page)).toHaveValue('24');
    await slider(page).fill('48');
    // The 48th full hour is 47 to 48 h from this minute.
    await expect(time(page)).toHaveText(/\+4[78] h$/);
    await expect(bar(page)).toHaveClass(/forecast-bar-later/);
    await expect(bar(page).getByRole('button', { name: 'One hour later' })).toBeDisabled();
    await expect(bar(page).locator('.forecast-bar-problem')).toHaveCount(0);
    await expectBarbs(page);
    await bar(page).getByRole('button', { name: 'One hour earlier' }).click();
    await expect(slider(page)).toHaveValue('47');
    await bar(page).getByRole('button', { name: 'Now', exact: true }).click();
    await expect(time(page)).toHaveText('Now');
    expect(asked, 'forecasts asked for by another time').toBe(before);

    await switchWind(page, false);
    await expect(bar(page)).toHaveCount(0);
    await expectNoBarbs(page);
});

test('the switch is remembered, the time is not', async ({ page }) => {
    await openChart(page, () => mockWeather(page, { forecast: NORTHERLY }));
    await switchWind(page, true);
    await slider(page).fill('6');
    await expect(bar(page)).toHaveClass(/forecast-bar-later/);

    await page.reload();
    await waitForMapReady(page);
    await expect(time(page)).toHaveText('Now');
    await expectBarbs(page);
});

test('without a weather provider the bar says what is missing', async ({ page }) => {
    const unexpected = await openChart(page, () => mockWeatherAbsent(page));
    await switchWind(page, true);
    await expect(bar(page).getByRole('status')).toHaveText('Wind needs a weather provider plugin', { timeout: 25_000 });
    await expectNoBarbs(page);
    expect(unexpected, 'forecasts asked of a server without a provider').toEqual([]);
});

test.describe('while a route is edited', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('the time stays clear of the edit tools, and the slider where there is room', async ({ page }) => {
        const route = { name: 'Harbour run', feature: { type: 'Feature', properties: {},
            geometry: { type: 'LineString', coordinates: [[-7.7, 43.2], [-7.6, 43.25], [-7.5, 43.2]] } } };
        await openChart(page, async () => {
            await mockWeather(page, { forecast: NORTHERLY });
            await page.route(/\/api\/resources\/routes$/, r => fulfillJson(r, 200, { r1: route }));
        });
        await switchWind(page, true);
        await slider(page).fill('6');
        await (await openLayersAt(page, 'Routes', route.name)).locator('button[title^="Edit r"]').click();
        await expect(editBar(page)).toBeVisible();

        for (const [width, height, room] of [[390, 844, false], [844, 390, false], [1180, 820, true]]) {
            await resizeTo(page, { width, height });
            await expect(time(page)).toBeVisible();
            await expect(time(page)).toHaveText(/ h$/);
            await expect(slider(page)).toBeVisible({ visible: room });
            const box = await bar(page).boundingBox();
            for (const other of ['.route-edit-bar', '.map-controls', '.route-edit-list']) {
                for (const o of await page.locator(other).filter({ visible: true }).all()) {
                    const b = await o.boundingBox();
                    expect(box.x + box.width <= b.x + 1 || b.x + b.width <= box.x + 1
                        || box.y + box.height <= b.y + 1 || b.y + b.height <= box.y + 1,
                        `the time is clear of ${other} at ${width}x${height}`).toBe(true);
                }
            }
        }
    });
});
