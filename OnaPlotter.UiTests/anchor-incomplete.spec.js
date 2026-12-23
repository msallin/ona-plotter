// Anchor dropped without an alarm radius ("not armed"): the helm who
// forgot step 2 must not see a working anchor watch. A stubbed stream
// gives the boat a position and an anchor pin with no maxRadius, the
// state a reload during the gap between Drop and Set radius lands in.
// The later tests cover moving and adjusting an armed anchor. No
// SignalK server needed; CI runs it on Chromium and WebKit.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test anchor-incomplete.spec.js

import { test, expect, feature, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE, FEATURE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, controllableStream as streamOf, stubSelfDelta, waitForMapReady } from './helpers.js';
import { pageAt } from './glPixels.js';

const POSITION = { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } };
const PIN = { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } };
const PANEL = '.anchor-edit-bar[role=dialog]';

const HALF_ARMED = [
    { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } },
    { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } },
    { path: 'navigation.anchor.maxRadius', value: null },
];

const OK = { status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' };

/** A stream under the test's control, on a server that takes the raise each
 * drop starts with. */
async function controllableStream(page, values) {
    await page.route(/navigation\/anchor\/position/, route =>
        route.request().method() === 'PUT' ? route.fulfill(OK) : route.fallback());
    return streamOf(page, values);
}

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

    // The pin is labelled on the chart. Leaflet draws the label as its
    // own tooltip element (anchorLayer.js); an engine that paints it on
    // a canvas has no element to read.
    if (EXPECTED_ENGINE === ENGINE.leaflet)
        await expect(page.locator('.anchor-incomplete-tip')).toHaveText('Radius not set');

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

test('an idle Drop panel closes when another plotter dropped and armed', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);
    let drops = 0;
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => { drops++; return route.fulfill({ status: 200, body: '{}' }); });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await expect(page.locator(PANEL)).toContainText('Drop anchor');

    send([PIN, { path: 'navigation.anchor.maxRadius', value: 40 }]);
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'dropped elsewhere - panel closed' })).toBeVisible();
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    expect(drops).toBe(0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('a drop without an answer is not sent again, and leads to Set radius once the anchor shows up', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);
    let drops = 0;
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => { drops++; return route.abort('connectionreset'); });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect(page.locator('.toast-message', { hasText: 'No answer to the anchor drop' })).toBeVisible();
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.ctrl-btn', { hasText: 'Dropping...' })).toBeVisible();

    send([PIN, { path: 'navigation.anchor.maxRadius', value: null }]);
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    expect(drops).toBe(1);
    await assertBlazorErrorNotVisible();
});

test('an unanswered drop says that the course is still active', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await controllableStream(page, [POSITION]);
    let clears = 0;
    await page.route(/\/navigation\/course$/, route => {
        if (route.request().method() === 'DELETE') clears++;
        return route.fulfill({
            status: 200, contentType: 'application/json',
            body: JSON.stringify({ nextPoint: { type: 'Location', position: { latitude: 43.25, longitude: -7.6 } } }),
        });
    });
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => route.abort('connectionreset'));

    const course = page.waitForResponse(/\/navigation\/course$/);
    await page.goto('map');
    await course;
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect(page.locator('.toast-message', { hasText: 'The course is still active' })).toBeVisible();
    expect(clears).toBe(0);
    await assertBlazorErrorNotVisible();
});

test('an anchor seen before its drop fails without an answer is down', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);
    let release;
    const held = new Promise(r => { release = r; });
    await page.route(/plugins\/anchoralarm\/dropAnchor/, async route => {
        await held;
        return route.abort('connectionreset');
    });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    const sent = page.waitForRequest(/plugins\/anchoralarm\/dropAnchor/);
    const failed = page.waitForEvent('requestfailed', r => r.url().includes('dropAnchor'));
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await sent;
    send([PIN, { path: 'navigation.anchor.maxRadius', value: null }]);
    await expect(page.locator('.ctrl-btn.ctrl-btn-warn')).toContainText('Not armed');
    await expect(page.locator(PANEL)).not.toContainText('Set alarm radius');
    release();
    await failed;
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    await expect(page.locator('.toast-message', { hasText: 'No answer to the anchor drop' })).toHaveCount(0);
    await assertBlazorErrorNotVisible();
});

test('an anchor armed elsewhere while a drop gets no answer is not taken for it', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);
    let clears = 0;
    await page.route(/\/navigation\/course$/, route => {
        if (route.request().method() === 'DELETE') clears++;
        return route.fulfill({
            status: 200, contentType: 'application/json',
            body: JSON.stringify({ nextPoint: { type: 'Location', position: { latitude: 43.25, longitude: -7.6 } } }),
        });
    });
    let release;
    const held = new Promise(r => { release = r; });
    await page.route(/plugins\/anchoralarm\/dropAnchor/, async route => {
        await held;
        return route.abort('connectionreset');
    });

    const course = page.waitForResponse(/\/navigation\/course$/);
    await page.goto('map');
    await course;
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    const sent = page.waitForRequest(/plugins\/anchoralarm\/dropAnchor/);
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await sent;
    send([PIN, { path: 'navigation.anchor.maxRadius', value: 40 }]);
    await expect(page.locator('.ctrl-btn', { hasText: 'Anchored' })).toBeVisible();
    release();
    await expect(page.locator('.toast-message', { hasText: 'dropped elsewhere' }))
        .toContainText('The course is still active');
    expect(clears).toBe(0);
    await expect(page.locator('.toast-message', { hasText: 'Anchor dropped' })).toHaveCount(0);
    await expect(page.locator(PANEL)).toHaveCount(0);
    await assertBlazorErrorNotVisible();
});

test('data before the dropped position leaves the Set-radius panel open, and the radius can be set at once', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    // A source's first reading is not live yet, so the depth starts here.
    const depthOf = value => ({ path: 'environment.depth.belowTransducer', value });
    const send = await controllableStream(page, [POSITION, depthOf(10.1)]);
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
    send([PIN, { path: 'navigation.anchor.maxRadius', value: null }]);
    send([{ path: 'navigation.anchor.maxRadius', value: radius }]);
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'panel closed' })).toHaveCount(0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('a radius left from an earlier anchor is cleared before the drop', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, { path: 'navigation.anchor.maxRadius', value: 40 }]);
    const calls = [];
    await page.route(/navigation\/anchor\/position/, route => {
        calls.push(route.request().postDataJSON());
        return route.fulfill(OK);
    });
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => { calls.push('drop'); return route.fulfill(OK); });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    expect(calls).toEqual([{ value: null }, 'drop']);

    send([PIN]);
    await expect(page.locator('.anchor-panel.anchor-incomplete')).toContainText('NOT active');
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    await assertBlazorErrorNotVisible();
});

test('a radius that was set without an answer is not taken for one set elsewhere', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, HALF_ARMED);
    let radius = null;
    await page.route(/navigation\/anchor\/maxRadius/, route => {
        radius = route.request().postDataJSON().value;
        return route.abort('connectionreset');
    });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator('.toast-message', { hasText: 'Set radius failed' })).toBeVisible();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');

    send([{ path: 'navigation.anchor.maxRadius', value: radius }]);
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(page.locator('.toast-message', { hasText: 'set elsewhere' })).toHaveCount(0);
    await assertBlazorErrorNotVisible();
});

test('a dropped anchor is waited for over a lost link, and told of when it never comes', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await controllableStream(page, [POSITION]);
    // Replaces that stream's link by one this test can cut.
    let link = null;
    let links = 0;
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        link = ws;
        links++;
        ws.onMessage(() => { /* ignore subscribe messages */ });
        const timer = setInterval(() => {
            try {
                ws.send(JSON.stringify({
                    context: 'vessels.self',
                    updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: [POSITION] }],
                }));
            } catch { /* socket closed */ }
        }, 500);
        ws.onClose(() => clearInterval(timer));
    });
    let drops = 0;
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => {
        drops++;
        return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
    });
    const toast = text => page.locator('.toast-message', { hasText: text });

    await page.goto('map');
    await waitForMapReady(page);
    const button = page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first();
    await button.click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');

    const before = links;
    await link.close();
    await expect.poll(() => links, { timeout: 30_000 }).toBeGreaterThan(before);
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');

    // The button asks for no second drop, and its panel can be closed.
    await page.locator('.ctrl-btn', { hasText: 'Dropping...' }).click();
    await expect(toast('waiting for its position')).toBeVisible();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    await expect(page.locator(PANEL + ' button', { hasText: 'Close' })).toBeVisible();

    await expect(toast('NO anchor watch')).toBeVisible({ timeout: 20_000 });
    await expect(page.locator(PANEL)).toHaveCount(0);
    await expect(toast('raised by another plotter')).toHaveCount(0);
    await expect(button).toBeVisible();
    expect(drops).toBe(1);
    await assertBlazorErrorNotVisible();
});

test('the radius does not wait for the course to be cleared', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await controllableStream(page, [POSITION]);
    let release;
    const held = new Promise(r => { release = r; });
    let clears = 0;
    await page.route(/\/navigation\/course$/, async route => {
        if (route.request().method() === 'DELETE') {
            clears++;
            await held;
            return route.fulfill(OK);
        }
        return route.fulfill({
            status: 200, contentType: 'application/json',
            body: JSON.stringify({ nextPoint: { type: 'Location', position: { latitude: 43.25, longitude: -7.6 } } }),
        });
    });
    await page.route(/plugins\/anchoralarm\/dropAnchor/, route => route.fulfill(OK));
    let radius = null;
    await page.route(/navigation\/anchor\/maxRadius/, route => {
        if (route.request().method() !== 'PUT') return route.continue();
        radius = JSON.parse(route.request().postData()).value;
        return route.fulfill(OK);
    });

    const course = page.waitForResponse(/\/navigation\/course$/);
    await page.goto('map');
    await course;
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect.poll(() => clears).toBe(1);

    await page.locator(PANEL + ' .anchor-edit-chips button[role=radio]:not(.anchor-edit-auto)').first().click();
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect.poll(() => radius).toBeGreaterThan(0);
    release();
    await assertBlazorErrorNotVisible();
});

test('a drop still out when the helm leaves the chart is not sent again on return', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION]);
    let release;
    const held = new Promise(r => { release = r; });
    let drops = 0;
    await page.route(/plugins\/anchoralarm\/dropAnchor/, async route => {
        drops++;
        await held;
        await route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
    });

    await page.goto('map');
    await waitForMapReady(page);
    await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
    await page.locator(PANEL + ' .anchor-edit-drop').click();
    await expect.poll(() => drops).toBe(1);

    // Inside the app: a page load would end the drop with it.
    await page.evaluate(() => window.Blazor.navigateTo('resources'));
    await expect(page.locator('.map-container')).toHaveCount(0);
    await page.evaluate(() => window.Blazor.navigateTo('map'));
    await waitForMapReady(page);

    const dropping = page.locator('.ctrl-btn', { hasText: 'Dropping...' });
    await dropping.click();
    await expect(page.locator('.toast-message', { hasText: 'already in progress' })).toBeVisible();
    await expect(page.locator(PANEL)).toHaveCount(0);

    release();
    await expect(page.locator('.toast-message', { hasText: 'Anchor dropped - back down' })).toBeVisible();
    await dropping.click();
    await expect(page.locator(PANEL)).toContainText('Set alarm radius');
    send([PIN, { path: 'navigation.anchor.maxRadius', value: null }]);
    await expect(page.locator('.ctrl-btn.ctrl-btn-warn')).toContainText('Not armed');
    expect(drops).toBe(1);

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
    // The open panel covers the card: the change is said in a toast.
    await expect(page.locator('.toast-message', { hasText: 'Alarm radius changed elsewhere to 50 m' })).toBeVisible();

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

/** Tap Move and drag the anchor's handle (on `pin`) 60 px to the right. */
async function dragAnchor(page, pin) {
    await page.locator(PANEL + ' .anchor-edit-move').click();
    let x, y;
    if (EXPECTED_ENGINE === ENGINE.gl) {
        // The handle is drawn on the pin, above every marker: a press
        // there takes it, whatever lies under it.
        ({ x, y } = await pageAt(page, page.locator('#mapDiv canvas.ona-gl-canvas'), pin.value));
    } else {
        const handle = page.locator('.anchor-move-handle');
        await expect(handle).toBeVisible();
        const b = await handle.boundingBox();
        x = b.x + b.width / 2;
        y = b.y + b.height / 2;
        // The handle, not a marker drawn over it, takes the press.
        expect(await page.evaluate(([px, py]) =>
            !!document.elementFromPoint(px, py)?.closest('.anchor-move-handle'), [x, y])).toBe(true);
    }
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
    await dragAnchor(page, PIN_ON_BOAT);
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
    await dragAnchor(page, PIN_FAR);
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

const ARMED_40 = { path: 'navigation.anchor.maxRadius', value: 40 };
const OK_PUT = { status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' };

/** Answers every anchor PUT with success and records it as
 * `{ path, value }`; the stream never echoes it, as a server that
 * keeps its old value would. */
async function recordAnchorPuts(page) {
    const puts = [];
    await page.route(/navigation\/anchor\/(position|maxRadius)/, route => {
        if (route.request().method() !== 'PUT') return route.continue();
        const path = /maxRadius/.test(route.request().url()) ? 'maxRadius' : 'position';
        puts.push({ path, value: JSON.parse(route.request().postData()).value });
        return route.fulfill(OK_PUT);
    });
    return puts;
}

/** Makes the app take this browser for a fast client, so the chart
 * draws SVG paths a test can measure. A runner with 4 cores or fewer
 * reads as Pi-class and the chart draws on one canvas instead. */
async function forceSvgChart(page) {
    await page.addInitScript(() =>
        Object.defineProperty(Navigator.prototype, 'hardwareConcurrency', { get: () => 8 }));
}

/** On-screen diameter (px) of the anchor's watch ring, 0 without one.
 * Needs forceSvgChart. */
const ringDiameter = page => page.evaluate(ring =>
    document.querySelector(ring)?.getBBox().width ?? 0, feature(FEATURE.anchorRing));

/** Open the Set-radius panel of an armed anchor from its HUD card. */
async function adjustAnchor(page) {
    await page.locator('.anchor-panel.anchor-panel-tappable').click();
    await expect(page.locator(PANEL)).toBeVisible();
}

/** The distance to the anchor on its HUD card. */
const distanceCell = page => page.locator('.anchor-info-row > div', { has: page.locator('.hud-label', { hasText: /^Dist/ }) })
    .locator('.hud-value');

test('a server move while Move is open is what Set keeps: no PUT of the old spot', async ({ page }) => {
    // Another plotter moves the anchor while this one has Move open and
    // has dragged the pin. The pin and handle jump to the server's new
    // position; Set must not put the dragged (now stale) spot back.
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN_FAR, ARMED_40]);
    const puts = await recordAnchorPuts(page);

    await page.goto('map');
    await waitForMapReady(page);
    await adjustAnchor(page);
    await dragAnchor(page, PIN_FAR);

    const handle = page.locator('.anchor-move-handle');
    const dragged = EXPECTED_ENGINE === ENGINE.leaflet ? await handle.boundingBox() : null;
    await expect(distanceCell(page)).toHaveCount(0);
    const radius = { path: 'navigation.anchor.currentRadius', value: 37 };
    send([{ path: 'navigation.anchor.position', value: { latitude: 43.2015, longitude: -7.6003 } }, radius]);
    // The card shows what came with the move, once a second reading confirms
    // the source's first.
    await expect(async () => {
        send([radius]);
        await expect(distanceCell(page)).toContainText('37', { timeout: 500 });
    }).toPass({ timeout: 10_000 });
    // The handle jumps to the server's new position. (The GL chart has no
    // element for it.)
    if (dragged) {
        await expect.poll(async () => {
            const b = await handle.boundingBox();
            return Math.hypot(b.x - dragged.x, b.y - dragged.y);
        }).toBeGreaterThan(10);
    }

    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator(PANEL)).toHaveCount(0);
    expect(puts.filter(p => p.path === 'position')).toEqual([]);
    expect(puts.filter(p => p.path === 'maxRadius')).toHaveLength(1);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('an adjusted radius without an answer is not taken for one changed elsewhere', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN_FAR, ARMED_40]);
    let radius = null;
    await page.route(/navigation\/anchor\/maxRadius/, route => {
        radius = route.request().postDataJSON().value;
        return route.abort('connectionreset');
    });
    const elsewhere = page.locator('.toast-message', { hasText: 'changed elsewhere' });

    await page.goto('map');
    await waitForMapReady(page);
    await adjustAnchor(page);
    await page.locator(PANEL + ' .anchor-edit-chips button[role=radio]:not(.anchor-edit-auto)').last().click();
    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator('.toast-message', { hasText: 'Set radius failed' })).toBeVisible();
    expect(radius).not.toBe(40);

    // The panel is opened anew before the server's word comes.
    await page.locator(PANEL + ' button', { hasText: 'Close' }).click();
    await adjustAnchor(page);
    const radiusCell = page.locator('.anchor-info-row > div', { has: page.locator('.hud-label', { hasText: /^Radius$/ }) });
    send([{ path: 'navigation.anchor.maxRadius', value: radius }]);
    await expect(radiusCell.locator('.hud-value')).toContainText(String(radius));
    await expect(elsewhere).toHaveCount(0);

    // Only that one was ours.
    send([{ path: 'navigation.anchor.maxRadius', value: radius + 10 }]);
    await expect(elsewhere).toBeVisible();
    await assertBlazorErrorNotVisible();
});

test('Adjust during a move drops the handle and the drag: Set sends no position', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await controllableStream(page, [POSITION, PIN_FAR, ARMED_40]);
    const puts = await recordAnchorPuts(page);

    await page.goto('map');
    await waitForMapReady(page);
    await adjustAnchor(page);
    await dragAnchor(page, PIN_FAR);

    // The HUD card's Adjust reopens the panel mid-move. The open panel
    // covers the card, but it stays a focusable button.
    await page.locator('.anchor-panel.anchor-panel-tappable').focus();
    await page.keyboard.press('Enter');
    await expect(page.locator(PANEL)).toBeVisible();
    await expect(page.locator('.anchor-move-handle')).toHaveCount(0);
    await expect(page.locator(PANEL + ' .anchor-edit-move')).toHaveAttribute('aria-pressed', 'false');

    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator(PANEL)).toHaveCount(0);
    expect(puts.filter(p => p.path === 'position')).toEqual([]);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('a Set the server answers with its old radius leaves the server radius drawn', async ({ page }) => {
    // Helm previews 75 m and taps Set; the PUT succeeds but the server
    // keeps 40 m. The ring must show the 40 m the server watches, not
    // the 75 m preview.
    test.skip(EXPECTED_ENGINE !== ENGINE.leaflet, 'reads the SVG ring; anchor-gl.spec.js looks at the GL one');
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await forceSvgChart(page);
    await controllableStream(page, [POSITION, PIN_FAR, ARMED_40]);
    const puts = await recordAnchorPuts(page);

    await page.goto('map');
    await waitForMapReady(page);
    await expect.poll(() => ringDiameter(page)).toBeGreaterThan(0);
    const server = await ringDiameter(page);

    await adjustAnchor(page);
    await page.locator(PANEL + ' .anchor-edit-chips button', { hasText: /^75/ }).click();
    await expect.poll(() => ringDiameter(page)).toBeGreaterThan(server * 1.5);

    await page.locator(PANEL + ' .anchor-edit-set').click();
    await expect(page.locator(PANEL)).toHaveCount(0);
    expect(puts).toEqual([{ path: 'maxRadius', value: 75 }]);
    await expect.poll(() => ringDiameter(page)).toBeCloseTo(server, 0);

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});

test('an Adjust panel closes when the radius is cleared elsewhere, the first-arm panel follows', async ({ page }) => {
    // A re-drop or a cleared radius elsewhere: the Adjust panel's Set
    // would arm the new pin with a pick the chart no longer shows.
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    const send = await controllableStream(page, [POSITION, PIN_FAR, ARMED_40]);

    await page.goto('map');
    await waitForMapReady(page);
    await adjustAnchor(page);

    send([{ path: 'navigation.anchor.maxRadius', value: null }]);
    await expect(page.locator('.toast-message', { hasText: 'Alarm radius was cleared elsewhere - panel closed' })).toBeVisible();
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'incomplete');
    // The not-armed reminder reopens the panel for step 2.
    await expect(page.locator(PANEL + ' .anchor-edit-set')).toBeVisible();
    await expect(page.locator(PANEL + ' button', { hasText: 'Close' })).toBeVisible();

    await assertBlazorErrorNotVisible();
    if (errors.length) throw new Error('Console errors:\n' + errors.join('\n'));
});
