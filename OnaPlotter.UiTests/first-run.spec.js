// The first visit of a helm, on a phone: the welcome card, the tip on the long
// press after it, and neither again on the next visit. The browser starts
// without the hints every other spec has marked as seen, so this one does not
// use waitForMapReady, which dismisses them.
//
//   BASE_URL=http://localhost:5282/ npx playwright test first-run.spec.js

import { test, expect } from './fixtures.js';

test.use({ storageState: { cookies: [], origins: [] }, viewport: { width: 390, height: 844 }, hasTouch: true });

test('the welcome card takes a tap, the touch tip follows it, and neither comes back', async ({ page }) => {
    // The page decides on both before it marks its chart ready.
    const ready = () => page.waitForSelector('#mapDiv[data-map-ready="1"]', { state: 'attached', timeout: 30_000 });
    const card = page.getByRole('dialog', { name: 'Welcome aboard' });
    const tip = page.locator('.touch-coachmark');

    await page.goto('map');
    await ready();
    await expect(card).toBeVisible();
    await expect(tip).toHaveCount(0);

    // A tap fails on a button that something else covers, or that is off
    // the screen.
    await card.getByRole('button', { name: 'Got it' }).tap();
    await expect(card).toHaveCount(0);
    await expect(tip).toBeVisible();
    await tip.tap();
    // Well within the 6 s after which it goes by itself.
    await expect(tip).toHaveCount(0, { timeout: 3_000 });

    await page.reload();
    await ready();
    await expect(card).toHaveCount(0);
    await expect(tip).toHaveCount(0);
});
