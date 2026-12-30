// A finger held on the chart opens its menu; one held on an alarm does not.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test long-press.spec.js

import { test, expect, chromiumOnly } from './fixtures.js';
import { blockBaseTiles, controllableStream, onCanvas, stubEmptyServer, waitForMapReady } from './helpers.js';

const STACK = '.alarm-banner-stack';

test.use({ viewport: { width: 1024, height: 768 }, hasTouch: true, serviceWorkers: 'block' });

/** A place on the alarm that is up, once it no longer moves. Below its edge is only the chart. */
async function placeOnAlarm(page) {
    const banner = page.locator('.alarm-banner');
    await expect(banner).toContainText('High water', { timeout: 30_000 });
    await banner.click({ trial: true });
    const box = await banner.boundingBox();
    return { x: box.x + 30, y: box.y + box.height / 2 };
}

test('a long press opens the chart menu, but not under an alarm that came up below the finger', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'only its devtools hold a finger down');
    await blockBaseTiles(page);
    await stubEmptyServer(page);
    await controllableStream(page, [{
        path: 'notifications.electrical.bilge',
        value: { state: 'alarm', method: ['visual'], message: 'High water in the bilge' },
    }]);
    await page.addInitScript(() => {
        window.__buzzes = [];
        Object.defineProperty(navigator, 'vibrate', { value: ms => window.__buzzes.push(ms) });
    });
    await page.goto('map');
    await waitForMapReady(page);
    const at = await placeOnAlarm(page);
    const cdp = await page.context().newCDPSession(page);
    const touch = (type, touchPoints) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints });
    const menu = page.locator('.map-context-menu');

    // The alarm comes up right after the finger went down: the press stays the chart's.
    await page.evaluate((stack) => {
        const hidden = document.createElement('style');
        hidden.textContent = `${stack} { display: none !important; }`;
        document.head.append(hidden);
        document.addEventListener('pointerdown', () => {
            hidden.remove();
            const elementFromPoint = document.elementFromPoint.bind(document);
            document.elementFromPoint = (x, y) => {
                const found = elementFromPoint(x, y);
                window.__foundUnderFinger = found?.closest(stack) ? 'the alarm' : 'the chart';
                return found;
            };
        }, { once: true, capture: true });
    }, STACK);
    expect(await onCanvas(page, at.x, at.y)).toBe(true);
    await touch('touchStart', [at]);
    await page.waitForFunction(() => window.__foundUnderFinger !== undefined);
    expect(await page.evaluate(() => window.__foundUnderFinger)).toBe('the alarm');
    await touch('touchEnd', []);
    await expect(menu).toHaveCount(0);
    expect(await page.evaluate(() => window.__buzzes)).toEqual([]);

    const clear = { x: 512, y: 500 };
    expect(await onCanvas(page, clear.x, clear.y)).toBe(true);
    await touch('touchStart', [clear]);
    await expect(menu).toBeVisible();
    await touch('touchEnd', []);
    await expect(menu).toBeVisible();
    expect(await page.evaluate(() => window.__buzzes)).toEqual([30]);
});
