// The camera of the DOM hook contract (README "DOM hooks"), which other specs
// steer the chart with: the zoom buttons, the test handle's screenPointOf,
// setView and panBy, and a tap where the chart draws the boat. The stream is
// stubbed: the own boat, at rest.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test dom-hooks.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import { controllableStream, drawnCamera, screenPointOf, stopFollowing, tapUntilOpen, waitForMapReady } from './helpers.js';

const BOAT = { latitude: 43.2, longitude: -7.6 };

test('the zoom buttons zoom, and the test handle places and moves the camera and finds the boat to tap', async ({ page }) => {
    await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
    await page.goto('map');
    await waitForMapReady(page);
    const box = await page.locator('#mapDiv').boundingBox();
    const centre = { x: box.x + box.width / 2, y: box.y + box.height / 2 };
    const drawnAt = async (place, x, y) => {
        const p = await screenPointOf(page, place);
        return Math.abs(p.x - x) < 1 && Math.abs(p.y - y) < 1;
    };

    // The chart page's zoom buttons are the topbar's, outside the map.
    await expect(page.locator('.top-row [data-ona-zoom-out]')).toHaveCount(1);
    const { zoom: before } = await drawnCamera(page);
    await page.locator('.top-row [data-ona-zoom-in]').click();
    await expect.poll(async () => (await drawnCamera(page)).zoom).toBeGreaterThan(before);

    // One evaluate: a chart that follows the boat may move between two.
    const middle = await page.evaluate(() => {
        const camera = new Float64Array(4);
        window.__onaMap.cameraInto(camera);
        return window.__onaMap.screenPointOf(camera[0], camera[1]);
    });
    expect(Math.abs(middle.x - centre.x), `x ${middle.x} vs ${centre.x}`).toBeLessThan(1);
    expect(Math.abs(middle.y - centre.y), `y ${middle.y} vs ${centre.y}`).toBeLessThan(1);

    await stopFollowing(page);
    const view = { latitude: 43.21, longitude: -7.61 };
    await page.evaluate(([la, lo]) => window.__onaMap.setView(la, lo, 13), [view.latitude, view.longitude]);
    await expect.poll(async () => {
        const c = await drawnCamera(page);
        return Math.abs(c.latitude - view.latitude) < 1e-6 && Math.abs(c.longitude - view.longitude) < 1e-6 && c.zoom === 13;
    }, { message: 'camera at the view set' }).toBe(true);
    expect(await drawnAt(view, centre.x, centre.y), 'the view set in the middle').toBe(true);

    // The view moves 120 px right and 80 px down: the old centre is drawn that
    // far up and left of the middle.
    await page.evaluate(() => window.__onaMap.panBy(120, 80));
    await expect.poll(() => drawnAt(view, centre.x - 120, centre.y - 80), { message: 'old centre after panBy' }).toBe(true);
    expect((await drawnCamera(page)).zoom).toBe(13);

    // Last: the chart may move to make room for the popup.
    await tapUntilOpen(page, POPUP.ownBoat, () => BOAT);
    await expect(page.locator(popup(POPUP.ownBoat))).toContainText('Own boat');
});
