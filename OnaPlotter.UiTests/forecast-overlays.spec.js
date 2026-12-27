// The wind and the tidal current on the chart, against a stubbed Weather API
// and currents plugin: the switches, the barbs and arrows, the time bar, and
// what a time on the slider asks the server for. No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test forecast-overlays.spec.js

import { test, expect } from './fixtures.js';
import {
    controllableStream, fulfillJson, mockCurrents, mockWeather, mockWeatherAbsent, resizeTo, stubEmptyServer, stubSelfDelta, waitForMapReady,
    weatherForecast,
} from './helpers.js';
import { darkChart, editBar, openLayersAt, toggleLayers } from './editScene.js';
import { shareOf, startAt, withoutChrome } from './chartPixels.js';

const HERE = { latitude: 43.2, longitude: -7.6 };
/** --map-wind by day. */
const INK = [30, 58, 138];
/** --map-current-ink by day. */
const CURRENT_INK = [109, 40, 217];
/** 15 kn from the north at every hour: a barb that is turned has no pixel of the plain ink. */
const NORTHERLY = weatherForecast(50).map(record => ({ ...record, wind: { speedTrue: 7.7, directionTrue: 0 } }));
const FORECAST_REQUEST = '/weather/forecasts/point';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

const bar = page => page.locator('.forecast-bar');
const time = page => bar(page).locator('.forecast-bar-time');
const slider = page => bar(page).getByRole('slider', { name: 'Forecast time' });

/** 60 m from an anchor with a 30 m alarm radius. */
const DRAGGING = [
    { path: 'navigation.anchor.position', value: { latitude: 43.2005, longitude: -7.6 } },
    { path: 'navigation.anchor.maxRadius', value: 30 },
    { path: 'navigation.anchor.currentRadius', value: 60 },
];
const ROUTE = { name: 'Harbour run', feature: { type: 'Feature', properties: {},
    geometry: { type: 'LineString', coordinates: [[-7.7, 43.2], [-7.6, 43.25], [-7.5, 43.2]] } } };

/** Opens the chart; `weather` puts the stub of the Weather API on the page, `stream` the Signal K one. */
async function openChart(page, weather, stream = () => stubSelfDelta(page, [{ path: 'navigation.position', value: HERE }])) {
    await darkChart(page);
    await stubEmptyServer(page);
    const stub = await weather();
    await stream();
    // Not following the boat: that chart moves when a panel closes, and a view
    // that moved asks for more forecasts.
    await startAt(page, HERE, 9);
    await page.goto('map');
    await waitForMapReady(page);
    return stub;
}

async function switchForecast(page, name, on) {
    await (await openLayersAt(page, 'Weather', name)).locator('input').setChecked(on);
    await toggleLayers(page);
    await expect(page.locator('.chart-panel')).toBeHidden();
}

async function editRoute(page) {
    await (await openLayersAt(page, 'Routes', ROUTE.name)).locator('button[title^="Edit r"]').click();
    await expect(editBar(page)).toBeVisible();
}

const stubRoute = page => page.route(/\/api\/resources\/routes$/, r => fulfillJson(r, 200, { r1: ROUTE }));

const switchWind = (page, on) => switchForecast(page, 'Wind forecast', on);
const switchCurrent = (page, on) => switchForecast(page, 'Tidal current', on);

/** The part of the chart in the ink of the barbs, or in another one. */
const ink = (page, color = INK) => withoutChrome(page, () => shareOf(page, page.locator('[data-ona-map] canvas'), color));

const expectBarbs = page => expect.poll(() => ink(page), { message: 'barbs on the chart', timeout: 20_000 }).toBeGreaterThan(0.0001);
const expectNoBarbs = page => expect.poll(() => ink(page), { message: 'no barbs on the chart' }).toBe(0);
const expectArrows = page => expect.poll(() => ink(page, CURRENT_INK), { message: 'arrows on the chart', timeout: 20_000 }).toBeGreaterThan(0.0001);
const expectNoArrows = page => expect.poll(() => ink(page, CURRENT_INK), { message: 'no arrows on the chart' }).toBe(0);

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

test('the current shares the time of the wind, and is asked for the hour the slider ends on', async ({ page }) => {
    // It runs only now, so arrows at a later hour would be those of another one.
    let asked;
    await openChart(page, async () => {
        await mockWeather(page, { forecast: NORTHERLY });
        asked = await mockCurrents(page, time => time > Date.now() ? { u: 0, v: 0 } : { u: 0.8, v: 0 });
    });
    await expectNoArrows(page);
    await switchCurrent(page, true);
    await expect(bar(page).locator('.hud-card-name')).toHaveText('Tidal current');
    await expectArrows(page);
    await expect(bar(page).locator('.forecast-bar-problem')).toHaveCount(0);

    await switchWind(page, true);
    await expect(bar(page).locator('.hud-card-name')).toHaveText('Wind and current');
    await expectBarbs(page);

    await expect(bar(page).locator('.forecast-bar-loading')).toHaveCount(0, { timeout: 25_000 });
    const before = asked.length;
    // In one go, as a slow machine may take longer between two steps than the
    // app waits for the next one.
    await slider(page).evaluate(input => {
        for (const step of [2, 3, 4, 5]) {
            input.value = step;
            input.dispatchEvent(new Event('input', { bubbles: true }));
        }
    });
    await expect(slider(page)).toHaveValue('5');
    await expect.poll(() => asked.length).toBe(before + 1);
    const ahead = asked.at(-1) - Date.now();
    expect(ahead, 'the 5th full hour').toBeGreaterThan(3.9 * 3600_000);
    expect(ahead).toBeLessThan(5.01 * 3600_000);
    await expect(bar(page).locator('.forecast-bar-loading')).toHaveCount(0);
    await expect(bar(page).locator('.forecast-bar-problem')).toHaveCount(0);

    await switchWind(page, false);
    await expectNoBarbs(page);
    await bar(page).getByRole('button', { name: 'Now', exact: true }).click();
    await expectArrows(page);
    await switchCurrent(page, false);
    await expect(bar(page)).toHaveCount(0);
    await expectNoArrows(page);
});

test('without the currents plugin the switch and the bar say so', async ({ page }) => {
    await openChart(page, () => mockCurrents(page, null));
    await switchCurrent(page, true);
    await expect(page.getByText('needs the signalk-tidal-currents plugin v0.4.0+')).toBeVisible();
    await expect(bar(page).getByRole('status')).toBeVisible();
    await expectNoArrows(page);
});

test.describe('while a route is edited', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('the time stays clear of the edit tools and a safety chip, and the slider where there is room', async ({ page }) => {
        await openChart(page, async () => {
            await mockWeather(page, { forecast: NORTHERLY });
            await stubRoute(page);
        });
        await switchWind(page, true);
        await slider(page).fill('6');
        await page.locator('.map-controls .ctrl-btn', { hasText: 'More' }).click();
        await page.locator('.ctrl-more-item:has(.ctrl-harbor-label)').click();
        await expect(page.locator('.chart-quick-bar > .harbor-chip')).toBeVisible();
        await editRoute(page);

        const list = page.locator('.route-edit-list');
        const header = list.locator('.route-edit-list-header');
        const sizes = [[390, 844, false], [844, 390, false], [667, 375, false], [568, 320, false], [1180, 820, true]];
        // The list as the chip it starts as on a phone, then opened by the helm.
        for (const open of [false, true]) {
            if (open) await header.click();
            await expect(header).toHaveAttribute('aria-expanded', String(open));
            for (const [width, height, room] of sizes) {
                await resizeTo(page, { width, height });
                await expect(time(page)).toBeInViewport({ ratio: 1 });
                await expect(time(page)).toHaveText(/ h$/);
                await expect(slider(page)).toBeVisible({ visible: room });
                await expect.poll(() => covering(page),
                    { message: `over the time, list ${open ? 'open' : 'closed'}, ${width}x${height}` }).toEqual([]);
            }
        }
    });

    for (const big of [false, true]) {
        test(`the hours ahead are whole beside the control bar${big ? ', in Big screen mode' : ''}`, async ({ page }) => {
            if (big) await page.addInitScript(() => localStorage.setItem('ona.bigType.v1', 'true'));
            await openChart(page, async () => {
                await mockWeather(page, { forecast: NORTHERLY });
                await stubRoute(page);
            });
            await switchWind(page, true);
            await slider(page).fill('47');
            await editRoute(page);

            for (const [width, height] of [[568, 320], [667, 375], [844, 390]]) {
                await resizeTo(page, { width, height });
                await expect(time(page)).toHaveText(/\+4[67] h$/);
                await expect.poll(() => cut(page), { message: `cut off in the time bar, ${width}x${height}` }).toEqual([]);
                await expect.poll(() => covering(page), { message: `over the time bar, ${width}x${height}` }).toEqual([]);
            }
        });
    }

    test('a notch to the left moves the time no further in than the map', async ({ page, browserName }) => {
        test.skip(browserName !== 'chromium', 'only Chromium takes an inset from a test');
        await openChart(page, async () => {
            await mockWeather(page, { forecast: NORTHERLY });
            await stubRoute(page);
        });
        await switchWind(page, true);
        await editRoute(page);
        await resizeTo(page, { width: 844, height: 390 });
        const session = await page.context().newCDPSession(page);
        await session.send('Emulation.setSafeAreaInsetsOverride', { insets: { left: 47, leftMax: 47 } });

        // The map starts beside the notch already: the time keeps the usual edge to it.
        await expect.poll(async () => (await page.locator('.map-container').boundingBox()).x).toBeGreaterThanOrEqual(47);
        await expect.poll(async () =>
            (await bar(page).boundingBox()).x - (await page.locator('.map-container').boundingBox()).x).toBe(12);
    });

    test('the time and what is wrong stay clear under an anchor drag alarm', async ({ page }) => {
        await openChart(page, async () => {
            await mockWeatherAbsent(page);
            await mockCurrents(page, null);
            await stubRoute(page);
        }, () => controllableStream(page, [{ path: 'navigation.position', value: HERE }, ...DRAGGING]));
        await switchWind(page, true);
        await switchCurrent(page, true);
        await expect(bar(page).locator('.forecast-bar-problem')).toHaveCount(2, { timeout: 25_000 });
        await expect(page.locator('.alarm-banner-stack')).toContainText('ANCHOR DRAG');
        await editRoute(page);
        await expect(page.locator('.hud-stack-bc > .anchor-alarm')).toBeVisible();

        for (const [width, height] of [[390, 844], [844, 390], [667, 375], [568, 320]]) {
            await resizeTo(page, { width, height });
            const short = width > height;
            const problems = bar(page).locator(short ? '.forecast-bar-brief' : '.forecast-bar-problem');
            if (short) await expect(problems).toHaveText(['Wind: no source', 'Current: no source']);
            await expect.poll(() => cut(page), { message: `cut off in the time bar, ${width}x${height}` }).toEqual([]);
            for (const text of [time(page), problems.first(), problems.last()])
                await expect(text).toBeInViewport({ ratio: 1 });
            await expect.poll(() => covering(page), { message: `over the time bar, ${width}x${height}` }).toEqual([]);
        }
    });
});

/** The texts of the time bar that are not whole, or reach out of it. */
function cut(page) {
    return page.evaluate(() => {
        const bar = document.querySelector('.forecast-bar').getBoundingClientRect();
        return [...document.querySelectorAll('.forecast-bar-time, .forecast-bar-time > span, .forecast-bar-brief')]
            .filter(el => {
                const b = el.getBoundingClientRect();
                return b.width > 0 && (el.scrollWidth > el.clientWidth + 1 && el.clientWidth > 0
                    || b.left < bar.left || b.right > bar.right + 0.5 || b.top < bar.top - 0.5 || b.bottom > bar.bottom + 0.5);
            })
            .map(el => el.textContent);
    });
}

/** What overlaps the time bar. */
function covering(page) {
    return page.evaluate(() => {
        const bar = document.querySelector('.forecast-bar').getBoundingClientRect();
        const others = '.route-edit-bar, .map-controls, .route-edit-list, .chart-quick-bar > .harbor-chip, '
            + '.hud-safety-strip, .hud-stack-bc > .anchor-alarm, .alarm-banner-stack > *';
        return [...document.querySelectorAll(others)].filter(el => {
            const b = el.getBoundingClientRect();
            return b.width > 0 && b.height > 0 && bar.left < b.right - 1 && b.left < bar.right - 1
                && bar.top < b.bottom - 1 && b.top < bar.bottom - 1;
        }).map(el => el.classList[0]);
    });
}
