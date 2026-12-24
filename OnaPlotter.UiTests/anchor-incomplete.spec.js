// Anchor dropped without an alarm radius ("not armed"): the helm who
// forgot step 2 must not see a working anchor watch. A stubbed stream
// gives the boat a position and an anchor pin with no maxRadius, the
// state a reload during the gap between Drop and Set radius lands in.
// What the panel does with every answer and every change on the server is in
// MapPageAnchorTests. No SignalK server needed; CI runs it on Chromium and
// WebKit.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test anchor-incomplete.spec.js

import { test, expect } from './fixtures.js';
import { collectErrors, controllableStream, stubSelfDelta, waitForMapReady } from './helpers.js';

const POSITION = { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } };
const PIN = { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } };
const NO_RADIUS = { path: 'navigation.anchor.maxRadius', value: null };
const PANEL = '.anchor-edit-bar[role=dialog]';

const HALF_ARMED = [POSITION, PIN, NO_RADIUS];

const OK = { status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' };

/** Labels of the open bottom-bar menu's visible items that another
 * element covers at their centre (the edit strip, a HUD card). */
async function coveredMenuItems(page) {
    return page.evaluate(() => [...document.querySelectorAll('.ctrl-more-menu .ctrl-more-item')]
        .filter(el => el.getClientRects().length > 0)
        .filter(el => {
            const r = el.getBoundingClientRect();
            return !el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
        })
        .map(el => el.textContent.trim()));
}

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

test('data before the dropped position leaves the Set-radius panel open, and the radius can be set at once', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    // A source's first reading is not live yet, so the depth starts here.
    const depthOf = value => ({ path: 'environment.depth.belowTransducer', value });
    const send = await controllableStream(page, [POSITION, depthOf(10.1)]);
    // The raise each drop starts with.
    await page.route(/navigation\/anchor\/position/, route =>
        route.request().method() === 'PUT' ? route.fulfill(OK) : route.fallback());
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => route.fulfill(OK));
    let radius = null;
    await page.route(/navigation\/anchor\/maxRadius/, route => {
        if (route.request().method() !== 'PUT') return route.continue();
        radius = JSON.parse(route.request().postData()).value;
        return route.fulfill(OK);
    });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');

    // Ticks that carry no anchor yet; the depth shows that they arrived.
    for (const depth of [11.1, 12.2, 13.3]) {
        send([POSITION, depthOf(depth)]);
        await expect(page.locator('body')).toContainText(depth.toFixed(1));
        await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    }

    await page.locator(PANEL + ' .anchor-edit-chips button[role=radio]:not(.anchor-edit-auto)').first().click();
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect.poll(() => radius).toBeGreaterThan(0);
    send([PIN, NO_RADIUS]);
    send([{ path: 'navigation.anchor.maxRadius', value: radius }]);
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'panel closed' })).toHaveCount(0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

for (const [width, height] of [[1280, 800], [390, 844], [1920, 1080]]) {
    test(`${width}x${height}: the bottom-bar menus open above the edit strip`, async ({ page }) => {
        const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
        await page.setViewportSize({ width, height });
        await stubSelfDelta(page, HALF_ARMED);

        await page.goto('map');
        await waitForMapReady(page);
        await expect(page.locator(PANEL)).toBeVisible();

        await page.getByRole('button', { name: 'More', exact: true }).click();
        await expect(page.locator('.ctrl-more-menu')).toBeVisible();
        expect(await coveredMenuItems(page)).toEqual([]);
        await page.getByRole('button', { name: 'More', exact: true }).click();

        // The Add button folds into More on a compact map.
        const add = page.locator('.ctrl-btn', { hasText: /^\s*Add\s*$/ });
        if (await add.isVisible()) {
            await add.click();
            await expect(page.locator('.ctrl-more-menu')).toBeVisible();
            expect(await coveredMenuItems(page)).toEqual([]);
            await page.locator('.ctrl-more-menu .ctrl-more-item', { hasText: /^\s*\S*\s*Route\s*$/ }).click();
        } else {
            await page.getByRole('button', { name: 'More', exact: true }).click();
            await page.locator('.ctrl-more-menu .ctrl-more-item', { hasText: 'Add Route' }).click();
        }
        // The route edit takes the strip from the anchor panel.
        await expect(page.locator('.route-edit-bar:not(.anchor-edit-bar)')).toBeVisible();

        // And a menu still opens above the route's edit bar.
        await page.getByRole('button', { name: 'More', exact: true }).click();
        await expect(page.locator('.ctrl-more-menu')).toBeVisible();
        expect(await coveredMenuItems(page)).toEqual([]);

        await assertBlazorErrorNotVisible();
        if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
    });
}
