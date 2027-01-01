// What a helm does with the keys, and a setting that outlives a reload. No
// SignalK server: none of it needs live data.

import { test, expect, chromiumOnly } from './fixtures.js';
import { fulfillJson, waitForMapReady } from './helpers.js';

test('? and Esc open and close the shortcuts; Enter on the focused Cancel of a delete question deletes nothing', async ({ page }) => {
    const deletes = [];
    await page.route(/\/signalk\/v2\/api\/resources\/waypoints(\/[\w-]+)?$/, route => {
        if (route.request().method() === 'DELETE') deletes.push(route.request().url());
        return fulfillJson(route, 200, {
            w1: { name: 'Anchorage', feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [7.85, 48] } } },
        });
    });
    const menu = (name) => page.locator('.sidebar').getByRole('link', { name, exact: true }).click();

    // The shortcut hints are off on a new device, so '?' does nothing there.
    await page.goto('settings');
    await waitForMapReady(page);
    // A real click, not check({ force: true }), which can skip the @onchange
    // that stores it.
    await page.locator('label.form-check').filter({ hasText: 'keyboard shortcut hints' })
        .locator('input[type="checkbox"]').click();
    await expect.poll(() => page.evaluate(() => localStorage.getItem('ona.showKeyboardHints.v1'))).toBe('true');

    await menu('Chart');
    await waitForMapReady(page);
    // The keys are listened to some steps after the chart is there.
    await page.waitForSelector('html[data-ona-key-shortcuts="on"]');
    await page.keyboard.press('Shift+Slash');
    await expect(page.locator('.shortcuts-overlay')).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.locator('.shortcuts-overlay')).toBeHidden();

    await menu('Resources');
    await page.getByRole('tab', { name: /Waypoints/ }).click();
    await page.getByRole('button', { name: 'Delete', exact: true }).click();

    const question = page.getByRole('alertdialog');
    const cancel = question.getByRole('button', { name: 'Cancel' });
    await expect(cancel).toBeFocused();
    // Tab stays inside the question.
    await page.keyboard.press('Tab');
    await expect(question.getByRole('button', { name: 'Delete', exact: true })).toBeFocused();
    await page.keyboard.press('Tab');
    await expect(cancel).toBeFocused();

    await page.keyboard.press('Enter');

    await expect(question).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Delete', exact: true })).toBeVisible();
    expect(deletes).toEqual([]);
});

test('settings page persists the depth-alarm threshold across reload', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'units.spec.js keeps a limit over a reload on WebKit');
    await page.goto('settings');
    await waitForMapReady(page);

    const depthInput = page.getByLabel('Depth alarm threshold in meters');
    await depthInput.fill('4.5');
    await depthInput.blur();

    // The setting reaches localStorage some time after the field is left.
    await expect.poll(() => page.evaluate(() => Number.parseFloat(localStorage.getItem('ona.depthAlarmThreshold.v1'))))
        .toBe(4.5);

    await page.reload();
    await waitForMapReady(page);
    await expect(depthInput).toHaveValue('4.5');
});
