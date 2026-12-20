// Anchor dropped without an alarm radius ("not armed"): the helm who
// forgot step 2 must not see a working anchor watch. A stubbed stream
// gives the boat a position and an anchor pin with no maxRadius, the
// state a reload during the gap between Drop and Set radius lands in.
// No SignalK server needed.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test anchor-incomplete.spec.js
// Manual, like the other feature specs: CI runs only smoke, actions and
// fuzz, on Chromium and WebKit, and this spec has only been run on Chromium.

import { test, expect } from '@playwright/test';
import { collectErrors, stubSelfDelta, waitForMapReady } from './helpers.js';

/** Like stubSelfDelta, but returns `send(values)` so a test can push
 * later deltas (another plotter dropping or arming the anchor). */
async function controllableStream(page, initial) {
    let socket = null;
    const pending = [];
    const frame = values => JSON.stringify({
        context: 'vessels.self',
        updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
    });
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        socket = ws;
        ws.onMessage(() => { /* ignore subscribe messages */ });
        setTimeout(() => {
            ws.send(frame(initial));
            for (const v of pending.splice(0)) ws.send(frame(v));
        }, 100);
    });
    return values => (socket ? socket.send(frame(values)) : pending.push(values));
}

const POSITION = { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } };
const PIN = { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } };
const PANEL = '.anchor-edit-bar[role=dialog]';

const HALF_ARMED = [
    { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } },
    { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } },
    { path: 'navigation.anchor.maxRadius', value: null },
];

test('reload mid-gap: panel reopens, card and button say not armed, Close keeps the card', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await stubSelfDelta(page, HALF_ARMED);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'incomplete');

    // The Set-radius panel reopened by itself, with a way out.
    const panel = page.locator('.anchor-edit-bar[role=dialog]');
    await expect(panel).toBeVisible();
    await expect(panel.locator('.anchor-edit-set')).toBeVisible();
    const close = panel.locator('button', { hasText: 'Close' });
    await expect(close).toBeVisible();

    const card = page.locator('.anchor-panel.anchor-incomplete');
    await expect(card).toContainText('NOT active');

    const bar = page.locator('.ctrl-btn.ctrl-btn-warn');
    await expect(bar).toContainText('Not armed');
    await expect(page.locator('.ctrl-btn', { hasText: 'Anchored' })).toHaveCount(0);

    // The pin is labelled on the chart.
    await expect(page.locator('.leaflet-tooltip.anchor-incomplete-tip')).toHaveText('Radius not set');

    await close.click();
    await expect(panel).toHaveCount(0);
    await expect(card).toBeVisible();

    // The card is the way back to step 2.
    await card.click();
    await expect(panel).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('phone: the More menu row reads Raise Anchor (not armed)', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 390, height: 844 });
    await stubSelfDelta(page, HALF_ARMED);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'incomplete');

    const close = page.locator('.anchor-edit-bar[role=dialog] button', { hasText: 'Close' });
    if (await close.count()) await close.click();

    await page.getByRole('button', { name: 'More', exact: true }).click();
    const row = page.locator('.ctrl-more-item.ctrl-more-warn');
    await expect(row).toContainText('Raise Anchor (not armed)');

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('radius set elsewhere closes a first-arm panel with a toast', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN]);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator(PANEL)).toBeVisible();

    send([{ path: 'navigation.anchor.maxRadius', value: 40 }]);
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'Alarm radius was set elsewhere - panel closed' })).toBeVisible();
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    await expect(page.locator('.anchor-panel.anchor-incomplete')).toHaveCount(0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('an idle Drop panel switches to Set radius when another plotter drops', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await expect(page.locator(PANEL)).toContainText('Drop anchor');

    send([PIN, { path: 'navigation.anchor.maxRadius', value: null }]);
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    await expect(page.locator(PANEL + ' .anchor-edit-set')).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('a route edit takes the strip, the Set-radius panel returns after it', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, HALF_ARMED);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator(PANEL)).toBeVisible();

    // From the chart's context menu (top of the map, clear of the panel).
    const map = page.locator('#mapDiv.leaflet-container');
    const box = await map.boundingBox();
    await map.click({ button: 'right', position: { x: box.width * 0.3, y: box.height * 0.3 } });
    await page.locator('.ctx-menu-item', { hasText: 'Add Route' }).click();
    await expect(page.locator('.anchor-edit-bar')).toHaveCount(0);
    await expect(page.locator('.route-edit-bar')).toHaveCount(1);
    await expect(page.locator('.ctrl-btn.ctrl-btn-warn')).toContainText('Not armed');

    await page.locator('.route-edit-bar button', { hasText: 'Cancel' }).click();
    // The reminder is re-checked on the next data tick (deltas flow at
    // about 1 Hz on a live server).
    send([POSITION]);
    await expect(page.locator(PANEL)).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('an Adjust panel on an armed anchor stays open when the radius changes elsewhere', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN, { path: 'navigation.anchor.maxRadius', value: 40 }]);

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    await page.locator('.anchor-panel.anchor-panel-tappable').click();
    await expect(page.locator(PANEL)).toBeVisible();

    send([{ path: 'navigation.anchor.maxRadius', value: 50 }]);
    await page.waitForTimeout(500);
    await expect(page.locator(PANEL)).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});
