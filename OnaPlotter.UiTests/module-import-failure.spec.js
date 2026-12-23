// A JS module that fails to load (offline boot with a module the service
// worker never cached, a dropped request on flaky wifi).
//
// The C# side catches every such failure, by what the feature is worth:
//  - optional wiring (alarmBannerLayout.js, the phone toast offset, and
//    visibility.js, the login re-probe on tab return): a console warning,
//    the feature stays off;
//  - a module a page depends on (the Map page's visibility.js, which pauses
//    chart work while hidden, and its hudLayout.js, which measures the HUD;
//    historyMapLayer.js on Leaflet's History map; tabHolds.js, by which a tab
//    learns what is open in another): an error, which errorRelayBoot.js sends
//    to the SignalK server log;
//  - the GL engine's module: the same, and the page draws on Leaflet;
//  - a safety module (deadman.js): the same, and a pinned card with Retry.
// Each must leave Blazor's error UI hidden and the rest of the wiring
// running.
//
// Service workers are blocked so the abort reaches the page instead of
// being answered from a cache.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test module-import-failure.spec.js

import { test, expect, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { answerDialog, dialog, editPoints } from './editScene.js';
import { waitForMapReady } from './helpers.js';

test.use({ serviceWorkers: 'block' });

/** Fails every request for `/js/<name>` with a network error, until the
 * function it returns is called. */
async function abortModule(page, name) {
    const url = new RegExp(`/js/${name.replaceAll('.', '\\.')}(\\?.*)?$`);
    await page.route(url, route => route.abort());
    return () => page.unroute(url);
}

/** Resolves once a request for `/js/<path>` has loaded. */
function moduleLoaded(page, path) {
    return page.waitForResponse(resp => new URL(resp.url()).pathname.endsWith(`/js/${path}`) && resp.ok());
}

/** Resolves once the app has logged a message containing `text`. */
function logged(page, text) {
    return page.waitForEvent('console', msg => msg.text().includes(text));
}

/**
 * Answers errorRelayBoot.js's POSTs to `<base>/log` as the SignalK
 * plugin does (the bare dev host refuses them, after which the relay
 * switches itself off) and returns the messages relayed so far.
 */
async function acceptRelay(page) {
    const messages = [];
    await page.route(url => url.pathname.endsWith('/log'), route => {
        if (route.request().method() !== 'POST') return route.fallback();
        try { messages.push(JSON.parse(route.request().postData() ?? '{}').message ?? ''); }
        catch { messages.push(route.request().postData() ?? ''); }
        return route.fulfill({ status: 200, body: '' });
    });
    return messages;
}

/** Runs `open` and expects `message` logged as an error and relayed. */
async function expectRelayed(page, relayed, message, open) {
    const failed = logged(page, message);
    await open();
    expect((await failed).type(), 'logged at error level').toBe('error');
    await expect.poll(() => relayed.some(m => m.includes(message)),
        { message: `relayed: ${JSON.stringify(relayed)}` }).toBe(true);
}

test('a handled module import failure leaves the error UI hidden', async ({ page }) => {
    await abortModule(page, 'visibility.js');
    await abortModule(page, 'alarmBannerLayout.js');
    const deadman = moduleLoaded(page, 'deadman.js');
    const wakeLock = moduleLoaded(page, 'platform/wakeLock.js');
    // The layout imports alarmBannerLayout.js last, after the deadman
    // and wake-lock wiring; its catch logging is the end of the chain.
    const bannerWiringFailed = logged(page, 'Alarm banner layout unavailable');
    const loginProbeFailed = logged(page, 'Tab-visibility login re-probe unavailable');
    const visibilityEdgesFailed = logged(page, 'visibility-edges hook failed');

    await page.goto('map');
    await Promise.all([deadman, wakeLock, visibilityEdgesFailed]);
    // Benign wiring stays out of the server log: a warning, not an error.
    expect((await bannerWiringFailed).type()).toBe('warning');
    expect((await loginProbeFailed).type()).toBe('warning');
    await waitForMapReady(page);

    await expect(page.locator('#blazor-error-ui')).toBeHidden();

    // The chart still takes input: the Layers panel opens and closes.
    const layers = page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' });
    await layers.click();
    await expect(page.locator('.chart-panel')).toBeVisible();
    await layers.click();
    await expect(page.locator('.chart-panel')).toHaveCount(0);
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

// One failure per page: the relay drops a second error within 200 ms of
// the first, so each case aborts a single module. The GL History map is
// drawn by C# and imports no layer module.
for (const { path, module, message } of [
    { path: 'map', module: 'visibility.js', message: 'visibility-edges hook failed' },
    ...(EXPECTED_ENGINE === ENGINE.leaflet ? [
        { path: 'history', module: 'historyMapLayer.js', message: '[history] init' },
    ] : []),
]) {
    test(`a handled failure reaches the server log without the error UI (${module})`, async ({ page }) => {
        const relayed = await acceptRelay(page);
        await abortModule(page, module);
        await expectRelayed(page, relayed, message, () => page.goto(path));
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    });
}

for (const { path, map, message } of [
    { path: 'map', map: '#mapDiv', message: 'failed to start; using Leaflet' },
    { path: 'history', map: '#historyMapDiv', message: 'failed to start on History; using Leaflet' },
]) {
    test(`without the GL engine's module the ${path} page says so and draws on Leaflet`, async ({ page }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: no other engine imports it');
        const relayed = await acceptRelay(page);
        await abortModule(page, 'gl/glInterop.js');
        // Together: the toast goes by itself after 6 s.
        await Promise.all([
            expect(page.locator('.toast-error', { hasText: 'failed to start: using Leaflet' })).toBeVisible({ timeout: 30_000 }),
            expectRelayed(page, relayed, message, () => page.goto(path)),
        ]);
        await waitForMapReady(page);
        await expect(page.locator(map)).toHaveAttribute('data-map-engine', ENGINE.leaflet);
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    });
}

test('a GL page module that failed to load is asked for again by the next chart', async ({ page }) => {
    test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: no other engine imports it');
    const serveModule = await abortModule(page, 'gl/glRangeScale.js');
    const chip = page.locator('.map-viewport .ona-range-scale');
    await Promise.all([logged(page, 'the range-scale chip failed to start'), page.goto('map')]);
    await waitForMapReady(page);
    await expect(chip).toHaveCount(0);

    // To another page and back within the app: a page load would forget the
    // failed import anyway.
    await serveModule();
    await page.evaluate(() => { window.__samePage = true; window.Blazor.navigateTo('stats'); });
    await expect(page.locator('#mapDiv')).toHaveCount(0);
    await page.evaluate(() => window.Blazor.navigateTo('map?mapEngine=gl'));
    await waitForMapReady(page);
    await expect(chip).toHaveCount(1);
    expect(await page.evaluate(() => window.__samePage), 'no page load in between').toBe(true);
});

test('without hudLayout.js the chart comes up and the HUD keeps its unmeasured layout', async ({ page }) => {
    const relayed = await acceptRelay(page);
    await abortModule(page, 'hudLayout.js');
    await expectRelayed(page, relayed, 'the HUD layout failed', () => page.goto('map'));
    await waitForMapReady(page);
    await expect(page.locator('.hud-stack-tl .hud-card').first()).toBeVisible();

    // The module publishes what it measures as inline properties of the map
    // container. Without them the Layers panel opens still whole on the map.
    await page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();
    const panel = page.locator('.chart-panel');
    await expect(panel).toBeVisible();
    const map = page.locator('.map-container');
    expect(await map.evaluate(el => [...el.style].filter(p => /-stack-[hw]$|-bar-h$|-strip-h$|^--layers-btn/.test(p))),
        'nothing measured').toEqual([]);
    await expect.poll(async () => {
        const [p, m] = [await panel.boundingBox(), await map.boundingBox()];
        return Math.max(m.x - p.x, m.y - p.y, p.x + p.width - m.x - m.width, p.y + p.height - m.y - m.height);
    }, { message: 'px the panel leaves the map by' }).toBeLessThanOrEqual(1);
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

test('without tabHolds.js a kept route draft is still offered, and opens', async ({ page }) => {
    const relayed = await acceptRelay(page);
    await abortModule(page, 'tabHolds.js');
    await page.addInitScript(draft => localStorage.setItem('ona.route.drafts.v2', JSON.stringify([draft])), {
        id: 'edit-1', name: 'Night run', coords: [[47.997, 7.841], [48.0, 7.858]], savedAt: new Date().toISOString(),
    });
    await expectRelayed(page, relayed, 'the other tabs could not be asked or told', () => page.goto('map'));
    await expect(dialog(page)).toContainText("Restore unsaved route 'Night run'");
    await answerDialog(page, 'Restore');
    await expect(editPoints(page)).toHaveCount(2);
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

test('without deadman.js a pinned card offers Retry, which loads it once it can be fetched', async ({ page }) => {
    const relayed = await acceptRelay(page);
    const serveModule = await abortModule(page, 'deadman.js');
    // Once wired, the module listens for taps on the document. The chart and
    // the page's other wiring do too, so count by the script that asks.
    await page.addInitScript(() => {
        window.__deadmanListeners = 0;
        const add = document.addEventListener;
        document.addEventListener = function (type, ...rest) {
            if (type === 'pointerdown' && new Error().stack.includes('/js/deadman.js')) window.__deadmanListeners++;
            return add.call(this, type, ...rest);
        };
    });
    const deadmanListeners = () => page.evaluate(() => window.__deadmanListeners);
    await expectRelayed(page, relayed, 'Deadman tracking unavailable', () => page.goto('map'));
    const card = page.locator('.toast-error', { hasText: 'Deadman tracking unavailable' });
    const retry = card.getByRole('button', { name: 'Retry' });
    await expect(retry).toBeVisible();
    await expect(page.locator('#blazor-error-ui')).toBeHidden();

    // Still unreachable: the tap closes the card, and the failure pins a
    // new one.
    const failedAgain = logged(page, 'Deadman tracking unavailable');
    await retry.click();
    await failedAgain;
    await expect(card).toHaveCount(1);

    // The browser keeps a failed import failed for its URL, so only a
    // retry that asks for another URL gets here.
    await serveModule();
    expect(await deadmanListeners(), 'not listening yet').toBe(0);
    await retry.click();
    await expect.poll(deadmanListeners, { message: 'the deadman listens for taps' }).toBe(1);
    await expect(card).toHaveCount(0);
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});
