// A chart opened with neither a saved view nor a position shows the world,
// and goes to the boat at its first fix, unless the helm moved it before.
//
// No SignalK server: the stream is mocked, and the test says when the
// first position comes.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test first-fix.spec.js

import { test, expect } from './fixtures.js';
import { controllableStream, waitForMapReady } from './helpers.js';
import { drawnCamera } from './glPixels.js';
import { mouseDrag } from './editScene.js';

const BOAT = { latitude: 48.0, longitude: 7.85 };
const BOAT_ZOOM = 14;
/** East, in radians. */
const COURSE = Math.PI / 2;
const VIEW_KEY = 'ona.mapView.v1';

const savedView = page => page.evaluate(key => localStorage.getItem(key), VIEW_KEY);
const zoom = async page => (await drawnCamera(page)).zoom;

/** Opens the chart without a position; returns what sends one. Course and
 *  heading are repeated: a single reading after a connect may be the server's
 *  last word of a dead sensor, and does not turn the chart. */
async function openWithoutPosition(page, { follow = true, saved = null, orientation = 'north' } = {}) {
    const motion = [
        { path: 'navigation.speedOverGround', value: 3 },
        { path: 'navigation.courseOverGroundTrue', value: COURSE },
        { path: 'navigation.headingTrue', value: COURSE },
    ];
    const send = await controllableStream(page, motion);
    await page.addInitScript(([key, view, followBoat, up]) => {
        localStorage.setItem('ona.followBoat.v1', String(followBoat));
        localStorage.setItem('ona.mapOrientation.v1', up);
        if (view && !localStorage.getItem(key)) localStorage.setItem(key, view);
    }, [VIEW_KEY, saved, follow, orientation]);
    await page.goto('map');
    await waitForMapReady(page);
    const timer = setInterval(() => send(motion), 1000);
    page.once('close', () => clearInterval(timer));
    return position => send([{ path: 'navigation.position', value: position }]);
}

async function expectAtBoat(page) {
    await expect.poll(() => zoom(page), { timeout: 15_000 }).toBe(BOAT_ZOOM);
    const { latitude, longitude } = await drawnCamera(page);
    // Follow keeps the boat a little above the middle.
    expect(Math.abs(latitude - BOAT.latitude)).toBeLessThan(0.02);
    expect(Math.abs(longitude - BOAT.longitude)).toBeLessThan(0.001);
}

for (const follow of [true, false]) {
    test(`the first fix shows the boat, follow ${follow ? 'on' : 'off'}`, async ({ page }) => {
        const fixAt = await openWithoutPosition(page, { follow });
        expect(await zoom(page)).toBe(3);

        await fixAt(BOAT);

        await expectAtBoat(page);
        // The view the next start opens with; the world was never saved.
        await expect.poll(() => savedView(page)).toMatch(/^4[78](\.\d+)?\|7\.8\d*\|14$/);
    });
}

for (const orientation of ['course', 'head']) {
    test(`the first fix shows the boat on a ${orientation}-up chart`, async ({ page }) => {
        const fixAt = await openWithoutPosition(page, { orientation });
        await fixAt(BOAT);

        await expect.poll(() => zoom(page), { timeout: 15_000 }).toBe(BOAT_ZOOM);
        await expect.poll(async () => (await drawnCamera(page)).bearing, { timeout: 15_000 }).toBeCloseTo(90, 0);
        // The anchor is ahead of the boat, which now is to the east.
        const { latitude, longitude } = await drawnCamera(page);
        expect(Math.abs(latitude - BOAT.latitude)).toBeLessThan(0.005);
        expect(Math.abs(longitude - BOAT.longitude)).toBeLessThan(0.03);
    });
}

test('a world view saved by an earlier version does not keep the chart there', async ({ page }) => {
    const fixAt = await openWithoutPosition(page, { saved: '0|0|3' });
    await fixAt(BOAT);
    await expectAtBoat(page);
});

test('a saved view far from the boat gives way to where follow takes the chart', async ({ page }) => {
    const fixAt = await openWithoutPosition(page, { saved: '43|5|13' });
    await fixAt(BOAT);
    // What the page is told of the view: its lists and markers go by it.
    await expect.poll(() => savedView(page), { timeout: 15_000 }).toMatch(/^4[78](\.\d+)?\|7\.8\d*\|13$/);
});

test('the first fix leaves a chart the helm has moved', async ({ page }) => {
    const fixAt = await openWithoutPosition(page);
    // Nothing is saved until the helm moves the chart.
    expect(await savedView(page)).toBeNull();
    await mouseDrag(page, { latitude: 0, longitude: 0 }, { latitude: 10, longitude: 40 });
    await expect.poll(() => savedView(page)).toMatch(/\|3$/);
    const moved = await drawnCamera(page);

    await fixAt(BOAT);
    const position = page.locator('.hud-position').first();
    await expect(position).toContainText('48');
    // The chart has had the first fix once the HUD shows the next.
    const shown = await position.textContent();
    await fixAt({ ...BOAT, latitude: BOAT.latitude + 0.001 });
    await expect(position).not.toHaveText(shown);

    expect(await drawnCamera(page)).toEqual(moved);
});
