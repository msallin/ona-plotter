// A JS module that fails to load (offline boot with a module the service
// worker never cached, a dropped request on flaky wifi).
//
// The layout and the chart import a few optional modules whose failure
// the C# side catches and logs as a handled error: visibility.js
// (re-probe login on tab return, pause chart work while hidden),
// alarmBannerLayout.js (phone toast offset) and, on the History page,
// historyMapLayer.js. A handled failure must leave Blazor's error UI
// hidden and the rest of the wiring running (the deadman and wake-lock
// modules load after visibility.js, and the chart stays usable), and
// still reach the SignalK server log through errorRelayBoot.js. An
// unhandled failure (the deadman module, which the layout deliberately
// does not catch) still shows the error UI.
//
// Service workers are blocked so the abort reaches the page instead of
// being answered from a cache.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test module-import-failure.spec.js

import { test, expect } from '@playwright/test';
import { waitForMapReady } from './helpers.js';

test.use({ serviceWorkers: 'block' });

/** Fails every request for `/js/<name>` with a network error. */
async function abortModule(page, name) {
    await page.route(new RegExp(`/js/${name.replaceAll('.', '\\.')}(\\?.*)?$`), route => route.abort());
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

test('a handled module import failure leaves the error UI hidden', async ({ page }) => {
    await abortModule(page, 'visibility.js');
    await abortModule(page, 'alarmBannerLayout.js');
    const deadman = moduleLoaded(page, 'deadman.js');
    const wakeLock = moduleLoaded(page, 'platform/wakeLock.js');
    // The layout imports alarmBannerLayout.js last, after the deadman
    // and wake-lock wiring; its catch logging is the end of the chain.
    const bannerHookFailed = logged(page, 'alarm banner height hook failed');
    const visibilityHookFailed = logged(page, 'visibility hook failed');
    const visibilityEdgesFailed = logged(page, 'visibility-edges hook failed');

    await page.goto('map');
    await Promise.all([deadman, wakeLock, bannerHookFailed, visibilityHookFailed, visibilityEdgesFailed]);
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
// the first, so each case aborts a single module.
for (const { path, module, message } of [
    { path: 'map', module: 'alarmBannerLayout.js', message: 'alarm banner height hook failed' },
    { path: 'history', module: 'historyMapLayer.js', message: '[history] init' },
]) {
    test(`a handled failure reaches the server log without the error UI (${module})`, async ({ page }) => {
        const relayed = await acceptRelay(page);
        await abortModule(page, module);
        const failed = logged(page, message);

        await page.goto(path);
        const entry = await failed;
        expect(entry.type(), 'logged at error level').toBe('error');
        await expect.poll(() => relayed.some(m => m.includes(message)),
            { message: `relayed: ${JSON.stringify(relayed)}` }).toBe(true);
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    });
}

test('an unhandled module import failure still shows the error UI', async ({ page }) => {
    await abortModule(page, 'deadman.js');
    await page.goto('map');
    await expect(page.locator('#blazor-error-ui')).toBeVisible({ timeout: 30_000 });
});
