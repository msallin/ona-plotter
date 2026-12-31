// A JS module that fails to load (offline boot with a module the service
// worker never cached, a dropped request on flaky wifi).
//
// The C# side catches every such failure, by what the feature is worth:
//  - optional wiring (alarmBannerLayout.js, the phone toast offset): a
//    console warning, the feature stays off;
//  - a module a page depends on (gl/glVisibility.js, which ages the
//    instruments on a return and pauses chart work while hidden; the Map
//    page's hudLayout.js, which measures the HUD;
//    tabHolds.js, by which a tab learns what is open in another): an error,
//    which errorRelayBoot.js sends to the SignalK server log;
//  - the chart's own module (gl/glInterop.js): the same, and the map area
//    says the chart is unavailable, with Reload; the instruments go on;
//  - a safety module (deadman.js): the same, and a pinned card with Retry.
// Each must leave Blazor's error UI hidden and the rest of the wiring
// running.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test module-import-failure.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { answerDialog, dialog, editPoints } from './editScene.js';
import { waitForMapReady } from './helpers.js';

// What the app logs.
const VISIBILITY_FAILED = 'the page visibility listener failed to start';
const ENGINE_FAILED = 'the chart engine failed to load';
const RANGE_SCALE_FAILED = 'the range-scale chip failed to start';
const HUD_LAYOUT_FAILED = 'the HUD layout failed';
const TAB_HOLDS_FAILED = 'the other tabs could not be asked or told';
const DEADMAN_FAILED = 'no deadman tracking';
const BANNER_HEIGHT_FAILED = "the banner's height is not known";

/** Fails every request for `/js/<name>` with a network error, until the
 * function it returns is called. `message` is the error the app logs then;
 * any other fails the test. */
async function abortModule(page, pageErrors, name, message) {
    const path = `/js/${name.replaceAll('.', '\\.')}`;
    const url = new RegExp(`${path}(\\?.*)?$`);
    await page.route(url, route => route.abort());
    pageErrors.allow(new RegExp(`Failed to load resource.*${path}`));
    if (message) pageErrors.allow(new RegExp(message));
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

test('a handled module import failure leaves the error UI hidden', async ({ page, pageErrors }) => {
    await abortModule(page, pageErrors, 'gl/glVisibility.js', VISIBILITY_FAILED);
    await abortModule(page, pageErrors, 'alarmBannerLayout.js');
    const deadman = moduleLoaded(page, 'deadman.js');
    const wakeLock = moduleLoaded(page, 'platform/wakeLock.js');
    const bannerHeightFailed = logged(page, BANNER_HEIGHT_FAILED);
    const visibilityFailed = logged(page, VISIBILITY_FAILED);

    await page.goto('map');
    await Promise.all([deadman, wakeLock, visibilityFailed]);
    // Benign wiring stays out of the server log: a warning, not an error.
    expect((await bannerHeightFailed).type()).toBe('warning');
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

// The relay drops a second error within 200 ms of the first, so each test from
// here on aborts a single module.
test('a handled failure reaches the server log without the error UI', async ({ page, pageErrors, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const relayed = await acceptRelay(page);
    await abortModule(page, pageErrors, 'gl/glVisibility.js', VISIBILITY_FAILED);
    await expectRelayed(page, relayed, VISIBILITY_FAILED, () => page.goto('map'));
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

test("without the chart's own module the Map and History pages say so and go on", async ({ page, pageErrors, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const relayed = await acceptRelay(page);
    await abortModule(page, pageErrors, 'gl/glInterop.js', ENGINE_FAILED);
    let asked = 0;
    page.on('request', request => { if (new URL(request.url()).pathname.endsWith('/js/gl/glInterop.js')) asked++; });
    const notice = page.locator('[data-ona-chart-unavailable]');

    const expectNotice = async (open) => {
        const before = asked;
        relayed.length = 0;
        await expectRelayed(page, relayed, ENGINE_FAILED, open);
        expect(asked, 'the module asked for by this page').toBeGreaterThan(before);
        await expect(notice).toContainText('Chart unavailable');
        await expect(notice).toContainText('The chart could not be loaded.');
        await expect(notice.getByRole('button', { name: 'Reload' })).toBeVisible();
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    };

    await expectNotice(() => page.goto('map'));
    await expect(page.locator('.hud-stack-tl .hud-card').first()).toBeVisible();
    // Within the app: a page load would forget the failed import.
    await expectNotice(() => page.evaluate(() => window.Blazor.navigateTo('history')));
    await expect(page).toHaveURL(/history$/);
});

test("the notice's Reload stays while the server is down, and reloads once it answers", async ({ page, pageErrors }) => {
    await abortModule(page, pageErrors, 'gl/glInterop.js', ENGINE_FAILED);
    await page.goto('map');
    const notice = page.locator('[data-ona-chart-unavailable]');
    const reload = notice.getByRole('button', { name: 'Reload' });
    await expect(reload).toBeVisible();
    await page.evaluate(() => { window.__samePage = true; });

    const base = await page.evaluate(() => document.baseURI);
    const isProbe = (url) => url.href === base;
    await page.route(isProbe, route => route.abort());
    await reload.click();
    await expect(notice).toContainText('The server does not answer, so the page was not reloaded.');
    expect(await page.evaluate(() => window.__samePage), 'the app goes on').toBe(true);
    await expect(page.locator('.hud-stack-tl .hud-card').first()).toBeVisible();

    await page.unroute(isProbe);
    await reload.click();
    await expect.poll(() => page.evaluate(() => window.__samePage).catch(() => true), { message: 'a new page' })
        .toBeUndefined();
    await expect(notice).toBeVisible();
    await expect(page).toHaveURL(/\/map$/);
});

test('a browser without WebGL2 is told apart from a chart that did not load', async ({ page, pageErrors }) => {
    await page.addInitScript(() => {
        const getContext = HTMLCanvasElement.prototype.getContext;
        HTMLCanvasElement.prototype.getContext = function (type, ...rest) {
            return type === 'webgl2' ? null : getContext.call(this, type, ...rest);
        };
    });
    pageErrors.allow(/WebGL2 is not available/);
    await page.goto('map');
    await expect(page.locator('[data-ona-chart-unavailable]')).toContainText('does not offer the WebGL2');
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

test('a chart module that failed to load is asked for again by the next chart', async ({ page, pageErrors, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const serveModule = await abortModule(page, pageErrors, 'gl/glRangeScale.js', RANGE_SCALE_FAILED);
    const chip = page.locator('.map-viewport .ona-range-scale');
    await Promise.all([logged(page, RANGE_SCALE_FAILED), page.goto('map')]);
    await waitForMapReady(page);
    await expect(chip).toHaveCount(0);

    // To another page and back within the app: a page load would forget the
    // failed import anyway.
    await serveModule();
    await page.evaluate(() => { window.__samePage = true; window.Blazor.navigateTo('stats'); });
    await expect(page.locator('#mapDiv')).toHaveCount(0);
    await page.evaluate(() => window.Blazor.navigateTo('map'));
    await waitForMapReady(page);
    await expect(chip).toHaveCount(1);
    expect(await page.evaluate(() => window.__samePage), 'no page load in between').toBe(true);
});

test('without hudLayout.js the chart comes up and the HUD keeps its unmeasured layout', async ({ page, pageErrors, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const relayed = await acceptRelay(page);
    await abortModule(page, pageErrors, 'hudLayout.js', HUD_LAYOUT_FAILED);
    await expectRelayed(page, relayed, HUD_LAYOUT_FAILED, () => page.goto('map'));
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

test('without tabHolds.js a kept route draft is still offered, and opens', async ({ page, pageErrors }) => {
    const relayed = await acceptRelay(page);
    await abortModule(page, pageErrors, 'tabHolds.js', TAB_HOLDS_FAILED);
    await page.addInitScript(draft => localStorage.setItem('ona.route.drafts.v2', JSON.stringify([draft])), {
        id: 'edit-1', name: 'Night run', coords: [[47.997, 7.841], [48.0, 7.858]], savedAt: new Date().toISOString(),
    });
    await expectRelayed(page, relayed, TAB_HOLDS_FAILED, () => page.goto('map'));
    await expect(dialog(page)).toContainText("Restore unsaved route 'Night run'");
    await answerDialog(page, 'Restore');
    await expect(editPoints(page)).toHaveCount(2);
    await expect(page.locator('#blazor-error-ui')).toBeHidden();
});

test('without deadman.js a pinned card offers Retry, which loads it once it can be fetched', async ({ page, pageErrors, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    const relayed = await acceptRelay(page);
    const serveModule = await abortModule(page, pageErrors, 'deadman.js', DEADMAN_FAILED);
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
    await expectRelayed(page, relayed, DEADMAN_FAILED, () => page.goto('map'));
    const card = page.locator('.toast-error', { hasText: 'Deadman tracking unavailable' });
    const retry = card.getByRole('button', { name: 'Retry' });
    await expect(retry).toBeVisible();
    await expect(page.locator('#blazor-error-ui')).toBeHidden();

    // Still unreachable: the tap closes the card, and the failure pins a
    // new one.
    const failedAgain = logged(page, DEADMAN_FAILED);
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
