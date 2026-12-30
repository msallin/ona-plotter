// A helm touchscreen with a keyboard and mouse: the browser's primary pointer
// is the mouse, and the touchscreen is only one of `any-pointer`.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test mouse-touchscreen.spec.js

import { test, expect, chromiumOnly } from './fixtures.js';
import { blockBaseTiles, controllableStream, expectTouchTargets, stubEmptyServer, waitForMapReady } from './helpers.js';

// Blink's pointer types: coarse 2, fine 4; `available` is their union.
const MOUSE_AND_TOUCH = '--blink-settings=primaryPointerType=4,availablePointerTypes=6,primaryHoverType=2,availableHoverTypes=2';

test.use({
    viewport: { width: 1920, height: 1080 },
    // WebKit doesn't start with an argument it doesn't know.
    launchOptions: ({ browserName }, use) => use(browserName === 'chromium' ? { args: [MOUSE_AND_TOUCH] } : {}),
    serviceWorkers: 'block',
});

test('an alarm and the map controls are touch-sized beside a mouse', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'only Blink takes the pointer types as a launch option');
    await blockBaseTiles(page);
    await stubEmptyServer(page);
    await controllableStream(page, [{
        path: 'notifications.electrical.bilge',
        value: { state: 'alarm', method: ['visual', 'sound'], message: 'High water in the bilge' },
    }]);
    await page.goto('map');
    await waitForMapReady(page);
    await expect(page.locator('.alarm-banner')).toContainText('High water', { timeout: 30_000 });
    expect(await page.evaluate(() => [matchMedia('(pointer: fine)').matches, matchMedia('(any-pointer: coarse)').matches]),
        'a fine primary and a coarse second pointer').toEqual([true, true]);

    await expectTouchTargets(page, '.alarm-banner button');
    await expectTouchTargets(page, '.map-controls .ctrl-btn');
    await expectTouchTargets(page, '.top-row button');
});
