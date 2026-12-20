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
