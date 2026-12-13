// Weather: the SignalK Weather API surfaces (HUD card, Dashboard
// section, WEATHER alarm, "Forecast here") against a stubbed Weather API
// and a stubbed stream that gives the boat a position. No SignalK server
// needed.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test weather.spec.js

import { test, expect } from '@playwright/test';
import { collectErrors, mockWeather, mockWeatherAbsent, stubSelfDelta, waitForMapReady } from './helpers.js';

const POSITION = [{ path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } }];
// The poller ticks every 10 s; the first forecast follows the first fix.
const FORECAST_WAIT = { timeout: 25_000 };

/** Right-click the chart off-centre (the boat sits in the middle). */
async function openContextMenu(page) {
    const map = page.locator('#mapDiv.leaflet-container');
    await expect(map).toBeVisible({ timeout: 30_000 });
    const box = await map.boundingBox();
    await map.click({ button: 'right', position: { x: box.width * 0.3, y: box.height * 0.35 } });
    await expect(page.locator('.map-context-menu')).toBeVisible();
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

test('no provider plugin: no card, no Dashboard section, nothing but the probe', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    const unexpected = await mockWeatherAbsent(page);
    await stubSelfDelta(page, POSITION);

    await page.goto('map');
    await waitForMapReady(page);
    // Long enough for the boot probe and one more tick with the position.
    await page.waitForTimeout(12_000);

    await expect(page.locator('.hud-wx-card')).toHaveCount(0);
    await openContextMenu(page);
    await expect(page.locator('.ctx-menu-item', { hasText: 'Forecast here' })).toHaveCount(0);
    expect(unexpected, 'weather requests besides _providers').toEqual([]);

    await page.goto('');
    await waitForMapReady(page);
    await expect(page.locator('.dash-weather')).toHaveCount(0);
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

test('provider: the Dashboard lists the coming day 3-hourly', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await mockWeather(page);
    await stubSelfDelta(page, POSITION);

    await page.goto('');
    await waitForMapReady(page);

    await expect(page.locator('.dash-weather .wx-row')).toHaveCount(8, FORECAST_WAIT);
    await expect(page.locator('.dash-weather .wx-footer')).toContainText('OpenMeteo');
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

    await page.goto('map');
    await waitForMapReady(page);
    // The warnings request goes out right after the forecast.
    await expect(page.locator('.hud-wx-summary')).toContainText('kn', FORECAST_WAIT);
    await page.waitForTimeout(1500);

    await expect(page.locator('.alarm-banner', { hasText: 'WEATHER' })).toHaveCount(0);
    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});
