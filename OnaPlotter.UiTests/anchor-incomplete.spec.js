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

/** Start a new route from the bottom bar's Add menu. */
async function startRouteFromAddMenu(page) {
    await page.locator('.ctrl-btn', { hasText: /^\s*Add\s*$/ }).click();
    await page.locator('.ctrl-more-menu .ctrl-more-item', { hasText: /^\s*\S*\s*Route\s*$/ }).click();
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
    await expect.poll(() => page.evaluate(() => localStorage.getItem('ona.anchor.incompleteSince.v1'))).not.toBeNull();

    send([{ path: 'navigation.anchor.maxRadius', value: 40 }]);
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'Alarm radius was set elsewhere - panel closed' })).toBeVisible();
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    await expect(page.locator('.anchor-panel.anchor-incomplete')).toHaveCount(0);
    // The drop stamp is cleared through the store's one-step
    // compare-and-remove (keyValueStore.js).
    await expect.poll(() => page.evaluate(() => localStorage.getItem('ona.anchor.incompleteSince.v1'))).toBeNull();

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

    await startRouteFromAddMenu(page);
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
    // The HUD refresh follows the panel-close decision on the same tick.
    const radiusCell = page.locator('.anchor-info-row > div', { has: page.locator('.hud-label', { hasText: /^Radius$/ }) });
    await expect(radiusCell.locator('.hud-value')).toContainText('50');
    await expect(page.locator(PANEL)).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('a Set in flight survives a route edit: the reopened panel stays busy, the late success closes it quietly', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN]);
    let release;
    const held = new Promise(r => { release = r; });
    let puts = 0;
    await page.route(/navigation\/anchor\/maxRadius/, async route => {
        if (route.request().method() !== 'PUT') return route.continue();
        puts++;
        await held;
        await route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
    });

    await page.goto('map');
    await waitForMapReady(page);
    const panel = page.locator(PANEL);
    await expect(panel.locator('.anchor-edit-set')).toBeEnabled();
    await panel.locator('.anchor-edit-set').click();
    await expect(panel.locator('.anchor-edit-set')).toHaveText('Setting...');

    // A route edit takes the strip while the PUT is still out.
    await startRouteFromAddMenu(page);
    await expect(page.locator('.anchor-edit-bar')).toHaveCount(0);
    await page.locator('.route-edit-bar button', { hasText: 'Cancel' }).click();
    send([POSITION]);

    // The replacement panel can't send a second radius while the first
    // is in flight.
    await expect(panel.locator('.anchor-edit-set')).toBeDisabled();
    expect(puts).toBe(1);

    release();
    send([{ path: 'navigation.anchor.maxRadius', value: 20 }]);
    await expect(panel).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'set elsewhere' })).toHaveCount(0);
    expect(puts).toBe(1);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

// About 130 m north of the boat, clear of the own-boat marker.
const PIN_FAR = { path: 'navigation.anchor.position', value: { latitude: 43.2012, longitude: -7.6 } };
// Under the own-boat marker: the boat lies about 11 m south of its
// anchor, so Leaflet stacks the boat (lower on screen) over the pin.
const PIN_ON_BOAT = PIN;

/** Tap Move and drag the anchor's handle 60 px to the right. */
async function dragAnchor(page) {
    await page.locator(PANEL + ' .anchor-edit-move').click();
    const handle = page.locator('.anchor-move-handle');
    await expect(handle).toBeVisible();
    const b = await handle.boundingBox();
    const x = b.x + b.width / 2, y = b.y + b.height / 2;
    // The handle, not a marker drawn over it, takes the press.
    expect(await page.evaluate(([px, py]) =>
        !!document.elementFromPoint(px, py)?.closest('.anchor-move-handle'), [x, y])).toBe(true);
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 30, y, { steps: 5 });
    await page.mouse.move(x + 60, y, { steps: 5 });
    await page.mouse.up();
}

test('armed elsewhere during the move PUT: no radius is sent, the panel says so', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    // The boat sits on the pin: the handle must still be grabbable.
    const send = await controllableStream(page, [POSITION, PIN_ON_BOAT]);
    let release;
    const held = new Promise(r => { release = r; });
    let radiusPuts = 0;
    await page.route(/navigation\/anchor\/(position|maxRadius)/, async route => {
        if (route.request().method() !== 'PUT') return route.continue();
        if (/maxRadius/.test(route.request().url())) { radiusPuts++; return route.fulfill({ status: 200, body: '{}' }); }
        await held;
        await route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
    });

    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator(PANEL)).toBeVisible();
    await dragAnchor(page);
    await page.locator(PANEL + ' .anchor-edit-set').click();

    // Another plotter arms while our move PUT is out.
    send([{ path: 'navigation.anchor.maxRadius', value: 40 }]);
    release();
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'Anchor moved; alarm radius was set elsewhere' })).toBeVisible();
    expect(radiusPuts).toBe(0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('radius PUT fails after a move: the toast says the radius is NOT set', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN_FAR]);
    let radiusPuts = 0;
    let movedTo = null;
    await page.route(/navigation\/anchor\/(position|maxRadius)/, async route => {
        if (route.request().method() !== 'PUT') return route.continue();
        if (/maxRadius/.test(route.request().url())) {
            radiusPuts++;
            // The first radius fails, the retry goes through.
            if (radiusPuts === 1)
                return route.fulfill({ status: 500, contentType: 'application/json', body: '{"message":"boom"}' });
            return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
        }
        movedTo = JSON.parse(route.request().postData()).value;
        return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
    });

    await page.goto('map');
    await waitForMapReady(page);
    await dragAnchor(page);
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator('.toast-message', { hasText: 'Anchor moved, but the alarm radius is NOT set' })).toBeVisible();
    // The panel stays for a retry.
    await expect(page.locator(PANEL)).toBeVisible();

    // The server echoes our move; the retry must not read it as a move
    // made elsewhere.
    expect(movedTo).not.toBeNull();
    send([{ path: 'navigation.anchor.position', value: movedTo }]);
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator(PANEL)).toHaveCount(0);
    expect(radiusPuts).toBe(2);
    await expect(page.locator('.toast-message', { hasText: 'moved elsewhere' })).toHaveCount(0);
    await assertBlazorErrorNotVisible();
});
