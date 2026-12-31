// A chart opened with neither a saved view nor a position shows the world,
// and goes to the boat at its first fix, unless the helm moved it before.
// Which view the chart opens with, follow off and the other orientations are
// in OpeningViewTests, MapPageStartTests and ViewLayerTests.
//
// No SignalK server: the stream is mocked, and the test says when the
// first position comes.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test first-fix.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { controllableStream, waitForMapReady, drawnCamera } from './helpers.js';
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
async function openWithoutPosition(page, { orientation = 'north' } = {}) {
    const motion = [
        { path: 'navigation.speedOverGround', value: 3 },
        { path: 'navigation.courseOverGroundTrue', value: COURSE },
        { path: 'navigation.headingTrue', value: COURSE },
    ];
    const send = await controllableStream(page, motion);
    await page.addInitScript(up => {
        localStorage.setItem('ona.followBoat.v1', 'true');
        localStorage.setItem('ona.mapOrientation.v1', up);
    }, orientation);
    await page.goto('map');
    await waitForMapReady(page);
    const timer = setInterval(() => send(motion), 1000);
    page.once('close', () => clearInterval(timer));
    return position => send([{ path: 'navigation.position', value: position }]);
}

test('the first fix shows the boat, on a course-up chart that follows it', async ({ page }) => {
    const fixAt = await openWithoutPosition(page, { orientation: 'course' });
    expect(await zoom(page)).toBe(3);

    await fixAt(BOAT);

    await expect.poll(() => zoom(page), { timeout: 15_000 }).toBe(BOAT_ZOOM);
    await expect.poll(async () => (await drawnCamera(page)).bearing, { timeout: 15_000 }).toBeCloseTo(90, 0);
    // The boat is below the middle: more chart lies ahead, to the east.
    await expect.poll(async () => (await drawnCamera(page)).longitude - BOAT.longitude).toBeGreaterThan(0.005);
    const { latitude, longitude } = await drawnCamera(page);
    expect(Math.abs(latitude - BOAT.latitude)).toBeLessThan(0.005);
    expect(Math.abs(longitude - BOAT.longitude)).toBeLessThan(0.03);
    // The view the next start opens with; the world was never saved.
    await expect.poll(() => savedView(page)).toMatch(/^4[78](\.\d+)?\|7\.8\d*\|14$/);
});

test('the first fix leaves a chart the helm has moved', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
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
