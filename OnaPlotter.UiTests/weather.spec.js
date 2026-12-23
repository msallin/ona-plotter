// Weather: the SignalK Weather API surfaces (HUD card, Dashboard
// section, WEATHER alarm, "Forecast here") against a stubbed Weather API
// and a stubbed stream that gives the boat a position. No SignalK server
// needed.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test weather.spec.js

import { test, expect } from './fixtures.js';
import { CORS_HEADERS, collectErrors, mockWeather, mockWeatherAbsent, stubSelfDelta, twoFrames, waitForMapReady } from './helpers.js';

const POSITION = [{ path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } }];
// The poller ticks every 10 s; the first forecast follows the first fix.
const FORECAST_WAIT = { timeout: 25_000 };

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

// A server that does run lends the page neither its AIS targets nor its
// notifications: the CPA and MOB alarms they raise stay on top by design and
// would cover the menu on a phone.
test.beforeEach(async ({ page }) => {
    await page.route(/\/signalk\/v1\/api\/vessels\/?(\?.*)?$/, route => route.fulfill({
        status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: '{}',
    }));
    await page.route(/\/signalk\/v2\/api\/notifications\/?(\?.*)?$/, route => (route.request().method() === 'GET'
        ? route.fulfill({ status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: '{}' })
        : route.fallback()));
});

test('no provider plugin: no card, no Dashboard section, nothing but the probe', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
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

    await page.goto('');
    await waitForMapReady(page);
    await expect(page.locator('.dash-weather')).toHaveCount(0);
    expect(unexpected, 'weather requests besides _providers').toEqual([]);
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('provider: the HUD card shows the forecast and expands on a tap', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page);
    await stubSelfDelta(page, POSITION);

    await page.goto('map');
    await waitForMapReady(page);

    const card = page.locator('.hud-stack-br .hud-wx-card');
    await expect(card.locator('.hud-wx-summary')).toContainText('14 kn', FORECAST_WAIT);
    await expect(card.locator('.wx-row')).toHaveCount(0);

    await card.click();
    await expect(card).toHaveAttribute('aria-expanded', 'true');
    await expect(card.locator('.wx-row')).toHaveCount(5);
    // The 3 h record carries an 18.3 m/s (36 kn) gust: warn band.
    await expect(card.locator('.wx-gust.wx-strong')).toHaveCount(1);
    await expectArrowsBesideSpeeds(card);

    await card.click();
    await expect(card.locator('.wx-row')).toHaveCount(0);
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('provider: Forecast here opens the forecast for the tapped position', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page);
    await stubSelfDelta(page, POSITION);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.hud-wx-summary')).toContainText('kn', FORECAST_WAIT);

    await openContextMenu(page);
    await page.locator('.ctx-menu-item', { hasText: 'Forecast here' }).click();

    const sheet = page.locator('.wx-here-card');
    await expect(sheet.locator('.wx-row')).toHaveCount(8);
    await expect(sheet.locator('.wx-card-title')).toContainText('°N');
    await expectArrowsBesideSpeeds(sheet);
    // The sheet stays on the chart, whatever the table's width.
    const mapBox = await page.locator('.map-container').boundingBox();
    const sheetBox = await sheet.boundingBox();
    expect(sheetBox.x >= mapBox.x && sheetBox.x + sheetBox.width <= mapBox.x + mapBox.width,
        'Forecast here sheet inside the map').toBe(true);
    await expect(page.locator('.map-context-menu')).toHaveCount(0);

    await sheet.locator('button', { hasText: 'Close' }).click();
    await expect(sheet).toHaveCount(0);

    // Escape closes it too, like every other overlay on the chart.
    await openContextMenu(page);
    await page.locator('.ctx-menu-item', { hasText: 'Forecast here' }).click();
    await expect(sheet.locator('.wx-row')).toHaveCount(8);
    await page.keyboard.press('Escape');
    await expect(sheet).toHaveCount(0);
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test.describe('on a 360 px phone', () => {
    test.use({ viewport: { width: 360, height: 740 }, hasTouch: true, isMobile: true });

    test('Forecast here fits the chart; only the table scrolls', async ({ page }) => {
        const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
        await mockWeather(page);
        await stubSelfDelta(page, POSITION);

        await page.goto('map');
        await waitForMapReady(page);
        await expect(page.locator('.hud-wx-summary')).toContainText('kn', FORECAST_WAIT);
        await openContextMenu(page);
        await page.locator('.ctx-menu-item', { hasText: 'Forecast here' }).click();

        const sheet = page.locator('.wx-here-card');
        await expect(sheet.locator('.wx-row')).toHaveCount(8);
        await expectArrowsBesideSpeeds(sheet);
        const mapBox = await page.locator('.map-container').boundingBox();
        const sheetBox = await sheet.boundingBox();
        expect(sheetBox.x >= mapBox.x && sheetBox.x + sheetBox.width <= mapBox.x + mapBox.width,
            'Forecast here sheet inside the map').toBe(true);
        // The title wraps inside the sheet instead of running off it, and
        // the whole table shows without a sideways scroll.
        const title = await sheet.locator('.wx-card-title').evaluate(el => el.scrollWidth <= el.clientWidth);
        expect(title, 'title fits the sheet').toBe(true);
        const table = await sheet.locator('.wx-table').evaluate(el => [el.scrollWidth, el.clientWidth]);
        expect(table[0], 'table width fits the sheet').toBeLessThanOrEqual(table[1]);
        await assertBlazorErrorNotVisible();
        if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
    });
});

test.describe('on a 375 px phone', () => {
    test.use({ viewport: { width: 375, height: 667 }, hasTouch: true, isMobile: true });

    test('the Dashboard forecast table fits without a sideways scroll', async ({ page }) => {
        const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
        await mockWeather(page);
        await stubSelfDelta(page, POSITION);

        await page.goto('');
        await waitForMapReady(page);
        // Phones start with the Weather section folded.
        const summary = page.locator('.dashboard-section-summary', { hasText: 'Weather' });
        await expect(summary).toBeVisible(FORECAST_WAIT);
        if (!(await page.locator('.dash-weather').isVisible())) await summary.click();
        const table = page.locator('.dash-weather .wx-table').first();
        await expect(table.locator('.wx-row')).toHaveCount(8, FORECAST_WAIT);

        await expectArrowsBesideSpeeds(page.locator('.dash-weather'));
        const [scroll, client] = await table.evaluate(el => [el.scrollWidth, el.clientWidth]);
        expect(scroll, 'table width fits the page').toBeLessThanOrEqual(client);
        await assertBlazorErrorNotVisible();
        if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
    });
});

test('provider: the Dashboard lists the coming day 3-hourly', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page);
    await stubSelfDelta(page, POSITION);

    await page.goto('');
    await waitForMapReady(page);

    await expect(page.locator('.dash-weather .wx-row')).toHaveCount(8, FORECAST_WAIT);
    await expect(page.locator('.dash-weather .wx-footer')).toContainText('OpenMeteo');
    await expectArrowsBesideSpeeds(page.locator('.dash-weather'));
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('active warning: WEATHER banner, snoozed per warning', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page, { provider: 'OpenWeather', warnings: [warning('Gale warning')] });
    await stubSelfDelta(page, POSITION);

    await page.goto('map');
    await waitForMapReady(page);

    const banner = page.locator('.alarm-banner', { hasText: 'WEATHER' });
    await expect(banner).toContainText('Gale warning: Southwest 8', FORECAST_WAIT);
    await expect(banner).toContainText('MetService');
    await expect(banner).toHaveClass(/alarm-banner-warn/);

    await banner.locator('.alarm-snooze', { hasText: 'Snooze' }).click();
    await expect(banner).toHaveCount(0);
    await expect(page.locator('.snooze-chip-label', { hasText: 'Gale warning' })).toBeVisible();
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('provider without warnings (open-meteo 400): no WEATHER banner', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page);
    await stubSelfDelta(page, POSITION);
    await page.clock.install();
    const answered = page.waitForResponse(/\/weather\/warnings/);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.hud-wx-summary')).toContainText('kn', FORECAST_WAIT);
    expect((await answered).status()).toBe(400);
    await twoFrames(page);
    // The alarms are looked at once a second.
    await page.clock.runFor(2_000);
    await twoFrames(page);

    await expect(page.locator('.alarm-banner', { hasText: 'WEATHER' })).toHaveCount(0);
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});
