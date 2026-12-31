// Weather: the SignalK Weather API surfaces (HUD card, Dashboard
// section, WEATHER alarm, "Forecast here") against a stubbed Weather API
// and a stubbed stream that gives the boat a position. No SignalK server
// needed. WebKit, the iPad's engine, shows the card, Forecast here and the
// Dashboard; the rest is Chromium's.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test weather.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { atEachViewport, CORS_HEADERS, expectWeather, mockWeather, mockWeatherAbsent, resizeTo, stubSelfDelta, twoFrames, waitForMapReady } from './helpers.js';

const POSITION = [{ path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } }];

/** Opens the chart with the stubbed provider's forecast on it. */
async function openChartWithForecast(page, provider = {}) {
    await mockWeather(page, provider);
    await stubSelfDelta(page, POSITION);
    await page.clock.install();
    await page.goto('map');
    await waitForMapReady(page);
    await expectWeather(page, 'kn');
}

/** Goes to the Dashboard within the app, which keeps its provider and forecast. */
async function goToDashboard(page) {
    await page.evaluate(() => window.Blazor.navigateTo(''));
    await expect(page.locator('.dashboard-section-summary').first()).toBeVisible();
}

/** Opens "Forecast here" from the chart's menu and returns its sheet. */
async function openForecastHere(page) {
    await openContextMenu(page);
    await page.locator('.ctx-menu-item', { hasText: 'Forecast here' }).click();
    const sheet = page.locator('.wx-here-card');
    await expect(sheet.locator('.wx-row')).toHaveCount(8);
    return sheet;
}

async function expectSheetInsideMap(page, sheet) {
    const mapBox = await page.locator('.map-container').boundingBox();
    const sheetBox = await sheet.boundingBox();
    expect(sheetBox.x >= mapBox.x && sheetBox.x + sheetBox.width <= mapBox.x + mapBox.width,
        'Forecast here sheet inside the map').toBe(true);
}

/** Right-click the chart off-centre (the boat sits in the middle). */
async function openContextMenu(page) {
    const map = page.locator('[data-ona-map]');
    await expect(map).toBeVisible({ timeout: 30_000 });
    const box = await map.boundingBox();
    await map.click({ button: 'right', position: { x: box.width * 0.3, y: box.height * 0.35 } });
    await expect(page.locator('.map-context-menu')).toBeVisible();
}

/**
 * Every wind cell under `scope` draws its arrow (8 compass points in the
 * stubbed forecast) clear of the speed: a square box inside the cell,
 * at least 2 px left of the digits.
 */
async function expectArrowsBesideSpeeds(scope) {
    const cells = await scope.locator('.wx-wind').evaluateAll(els => els
        .filter(el => el.getBoundingClientRect().width > 0)
        .map(el => {
            const cell = el.getBoundingClientRect();
            const arrow = el.querySelector('svg.wx-arrow')?.getBoundingClientRect();
            const kn = el.querySelector('.wx-kn').getBoundingClientRect();
            return {
                kn: el.querySelector('.wx-kn').textContent,
                square: !!arrow && Math.abs(arrow.width - arrow.height) < 0.5,
                inside: !!arrow && arrow.left >= cell.left - 0.5 && arrow.right <= cell.right + 0.5,
                gap: arrow ? kn.left - arrow.right : -1,
            };
        }));
    expect(cells.length, 'wind cells').toBeGreaterThan(0);
    for (const c of cells) {
        expect(c.square && c.inside, `arrow beside ${c.kn} kn is a square in its cell`).toBe(true);
        expect(c.gap, `gap between the arrow and ${c.kn} kn`).toBeGreaterThanOrEqual(2);
    }
}

function warning(type, hoursFromNow = 6) {
    return {
        startTime: new Date(Date.now() - 3600_000).toISOString(),
        endTime: new Date(Date.now() + hoursFromNow * 3600_000).toISOString(),
        details: 'Southwest 8 to severe gale 9 later.',
        source: 'MetService',
        type,
    };
}

test('no provider plugin: no card, no Dashboard section, nothing but the probe', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const unexpected = await mockWeatherAbsent(page);
    await stubSelfDelta(page, POSITION);
    await page.clock.install();
    const probe = page.waitForResponse(/\/weather\/_providers/);

    await page.goto('map');
    await waitForMapReady(page);
    await probe;
    await expect(page.locator('.hud-position')).toContainText('43');
    await twoFrames(page);
    // The app's next look, now with a provider list and a position.
    await page.clock.fastForward(10_000);

    await expect(page.locator('.hud-wx-card')).toHaveCount(0);
    await openContextMenu(page);
    await expect(page.locator('.ctx-menu-item', { hasText: 'Forecast here' })).toHaveCount(0);

    await goToDashboard(page);
    await expect(page.locator('.dash-weather')).toHaveCount(0);
    expect(unexpected, 'weather requests besides _providers').toEqual([]);
});

test('provider: HUD card, Forecast here and Dashboard show the forecast, no WEATHER banner', async ({ page }) => {
    const warnings = page.waitForResponse(/\/weather\/warnings/);
    await openChartWithForecast(page);

    await test.step('the HUD card expands on a tap', async () => {
        const card = page.locator('.hud-stack-br .hud-wx-card');
        await expect(card.locator('.hud-wx-summary')).toContainText('14 kn');
        await expect(card.locator('.wx-row')).toHaveCount(0);

        await card.click();
        await expect(card).toHaveAttribute('aria-expanded', 'true');
        await expect(card.locator('.wx-row')).toHaveCount(5);
        // The 3 h record carries an 18.3 m/s (36 kn) gust: warn band.
        await expect(card.locator('.wx-gust.wx-strong')).toHaveCount(1);
        await expectArrowsBesideSpeeds(card);

        await card.click();
        await expect(card.locator('.wx-row')).toHaveCount(0);
    });

    await test.step('Forecast here opens the forecast for the tapped position', async () => {
        const sheet = await openForecastHere(page);
        await expect(sheet.locator('.wx-card-title')).toContainText("'N");
        await expectArrowsBesideSpeeds(sheet);
        // The sheet stays on the chart, whatever the table's width.
        await expectSheetInsideMap(page, sheet);
        await expect(page.locator('.map-context-menu')).toHaveCount(0);

        await sheet.locator('button', { hasText: 'Close' }).click();
        await expect(sheet).toHaveCount(0);

        // Escape closes it too, like every other overlay on the chart.
        await openForecastHere(page);
        await page.keyboard.press('Escape');
        await expect(sheet).toHaveCount(0);
    });

    await test.step('no WEATHER banner for a provider without warnings (open-meteo 400)', async () => {
        expect((await warnings).status()).toBe(400);
        await twoFrames(page);
        // The alarms are looked at once a second.
        await page.clock.runFor(2_000);
        await twoFrames(page);
        await expect(page.locator('.alarm-banner', { hasText: 'WEATHER' })).toHaveCount(0);
    });

    await test.step('the Dashboard lists the coming day 3-hourly', async () => {
        await goToDashboard(page);
        await expect(page.locator('.dash-weather .wx-row')).toHaveCount(8);
        await expect(page.locator('.dash-weather .wx-footer')).toContainText('OpenMeteo');
        await expectArrowsBesideSpeeds(page.locator('.dash-weather'));
    });
});

// "offline" is one more thing in the smallest card: it and the summary keep
// every word whole on the smallest maps.
const OFFLINE_VIEWPORTS = [
    { name: 'a desktop', width: 1280, height: 800 },
    { name: 'a 320 px phone', width: 320, height: 568 },
    { name: 'a phone in landscape', width: 568, height: 320 },
];

test('the provider unreachable: the collapsed card says offline on a desktop and on the smallest phones', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    await page.setViewportSize(OFFLINE_VIEWPORTS[0]);
    await openChartWithForecast(page);
    const card = page.locator('.hud-wx-card');
    await expect(card.locator('.hud-wx-offline')).toHaveCount(0);

    await page.route(/\/weather\/forecasts\/point/, route => route.fulfill({
        status: 400, contentType: 'application/json', headers: CORS_HEADERS,
        body: JSON.stringify({ statusCode: 400, state: 'FAILED', message: 'fetching / parsing weather data!' }),
    }));
    await page.clock.fastForward('31:00');
    // The jump ages the fix too, and that alarm covers the card on a phone.
    await page.locator('.alarm-banner', { hasText: 'POSITION LOST' }).locator('.alarm-dismiss').click();

    // With the provider gone a reload would lose the forecast, so a failed
    // size only closes the card again.
    const closeCard = async () => {
        const open = page.locator('.hud-wx-card[aria-expanded="true"]');
        if (await open.count()) await open.click();
    };
    await atEachViewport(page, OFFLINE_VIEWPORTS, async () => {
        await expect(card.locator('.hud-wx-offline')).toBeVisible();
        const { outer, map, parts } = await card.evaluate(el => {
            const box = e => { const { left, right, top, bottom } = e.getBoundingClientRect(); return { left, right, top, bottom }; };
            const text = e => { const range = document.createRange(); range.selectNodeContents(e); return box(range); };
            return {
                outer: box(el),
                map: box(el.closest('.map-container')),
                parts: [...el.querySelectorAll('.hud-wx-title > *')].map(text),
            };
        });
        const inside = (a, b) => a.left >= b.left && a.right <= b.right && a.top >= b.top && a.bottom <= b.bottom;
        const apart = (a, b) => a.right <= b.left || b.right <= a.left || a.bottom <= b.top || b.bottom <= a.top;
        expect(inside(outer, map), 'card inside the map').toBe(true);
        expect(parts.every(part => inside(part, outer)), 'every part inside the card').toBe(true);
        expect(parts.every((a, i) => parts.slice(i + 1).every(b => apart(a, b))), 'no part over another').toBe(true);

        await card.click();
        await expect(card.locator('.wx-message')).toContainText('Offline, forecast from');
        await card.click();
        await expect(card.locator('.wx-message')).toHaveCount(0);
    }, closeCard);
});

test.describe('on a phone', () => {
    test.use({ viewport: { width: 360, height: 740 }, hasTouch: true, isMobile: true });

    test('Forecast here and the Dashboard table fit without a sideways scroll', async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        await openChartWithForecast(page);

        await test.step('Forecast here on a 360 px phone', async () => {
            const sheet = await openForecastHere(page);
            await expectArrowsBesideSpeeds(sheet);
            await expectSheetInsideMap(page, sheet);
            // The title wraps inside the sheet instead of running off it, and
            // the whole table shows without a sideways scroll.
            const title = await sheet.locator('.wx-card-title').evaluate(el => el.scrollWidth <= el.clientWidth);
            expect(title, 'title fits the sheet').toBe(true);
            const table = await sheet.locator('.wx-table').evaluate(el => [el.scrollWidth, el.clientWidth]);
            expect(table[0], 'table width fits the sheet').toBeLessThanOrEqual(table[1]);
        });

        await test.step('Dashboard on a 375 px phone', async () => {
            await resizeTo(page, { width: 375, height: 667 });
            await goToDashboard(page);
            // Phones start with the Weather section folded, but only once the
            // page knows it is on one: a click before that would close it.
            const summary = page.locator('.dashboard-section-summary', { hasText: 'Weather' });
            await expect(page.locator('details:not([open])', { has: summary })).toHaveCount(1);
            await summary.click();
            const table = page.locator('.dash-weather .wx-table').first();
            await expect(table.locator('.wx-row')).toHaveCount(8);

            await expectArrowsBesideSpeeds(page.locator('.dash-weather'));
            const [scroll, client] = await table.evaluate(el => [el.scrollWidth, el.clientWidth]);
            expect(scroll, 'table width fits the page').toBeLessThanOrEqual(client);
        });
    });
});

test('active warning: WEATHER banner, snoozed per warning', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    await openChartWithForecast(page, { provider: 'OpenWeather', warnings: [warning('Gale warning')] });

    const banner = page.locator('.alarm-banner', { hasText: 'WEATHER' });
    await expect(banner).toContainText('Gale warning: Southwest 8');
    await expect(banner).toContainText('MetService');
    await expect(banner).toHaveClass(/alarm-banner-warn/);

    await banner.locator('.alarm-snooze', { hasText: 'Snooze' }).click();
    await expect(banner).toHaveCount(0);
    await expect(page.locator('.snooze-chip-label', { hasText: 'Gale warning' })).toBeVisible();
});
