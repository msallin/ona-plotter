// A chart that follows a boat under way: the boat sits so that more chart lies
// ahead, clear of the HUD at every size, and after a pan the chart comes back
// to it by itself when the helm asked for that. The rules are in
// LookAheadTests, FollowResumeTests and ViewLayerTests.
//
// No SignalK server: the stream is mocked, and the boat stands still while its
// speed and course say it moves.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test follow.spec.js

import { test, expect } from './fixtures.js';
import { controllableStream, onCanvas, screenPointOf, waitForMapReady } from './helpers.js';
import { mouseDrag } from './editScene.js';

const BOAT = { latitude: 48.0, longitude: 7.85 };
const NORTH_EAST = Math.PI / 4;
const RESUME_S = 10;

/** Opens a chart that follows the boat, at 6 kn to the north-east. */
async function followBoat(page, { orientation = 'north', resume = 0, clock = false } = {}) {
    if (clock) await page.clock.install();
    const motion = [
        { path: 'navigation.position', value: BOAT },
        { path: 'navigation.speedOverGround', value: 3 },
        { path: 'navigation.courseOverGroundTrue', value: NORTH_EAST },
        { path: 'navigation.headingTrue', value: NORTH_EAST },
        { path: 'environment.depth.belowTransducer', value: 12 },
        { path: 'environment.wind.angleApparent', value: 0.6 },
        { path: 'environment.wind.speedApparent', value: 7 },
    ];
    const send = await controllableStream(page, motion);
    await page.addInitScript(([up, seconds]) => {
        localStorage.setItem('ona.followBoat.v1', 'true');
        localStorage.setItem('ona.mapOrientation.v1', up);
        localStorage.setItem('ona.followResumeSeconds.v1', `${seconds}`);
    }, [orientation, resume]);
    await page.goto('map');
    await waitForMapReady(page);
    const timer = setInterval(() => send(motion), 500);
    page.once('close', () => clearInterval(timer));
}

/** The boat's place on the page, and the chart's box. */
async function boatOnChart(page) {
    const chart = await page.locator('.map-viewport').boundingBox();
    const at = await screenPointOf(page, BOAT);
    return { ...at, chart, dx: at.x - (chart.x + chart.width / 2), dy: at.y - (chart.y + chart.height / 2) };
}

/** boatOnChart, once the chart no longer slides. */
async function boatAtRest(page) {
    let last = null;
    await expect.poll(async () => {
        const now = await boatOnChart(page);
        const rests = last !== null && now.x === last.x && now.y === last.y && now.dx < -100;
        last = now;
        return rests;
    }, { timeout: 15_000, intervals: [500] }).toBe(true);
    return last;
}

/** Whether the boat, icon and all, lies on open chart. */
async function inSight(page) {
    const { x, y } = await boatOnChart(page);
    for (const [ex, ey] of [[0, 0], [-16, 0], [16, 0], [0, -16], [0, 16]])
        if (!await onCanvas(page, x + ex, y + ey)) return false;
    return true;
}

const button = (page, name) => page.locator('.map-controls .ctrl-btn', { hasText: name }).first();

for (const [name, width, height] of [
    ['phone', 393, 852], ['phone on its side', 852, 393], ['tablet', 1194, 834], ['helm screen', 1920, 1200],
]) {
    test(`the boat has more chart ahead and no card over it on a ${name}`, async ({ page }) => {
        await page.setViewportSize({ width, height });
        await followBoat(page, { orientation: 'course' });
        await expect.poll(() => inSight(page), { timeout: 15_000 }).toBe(true);

        // Turned, the chart has another free part.
        await page.setViewportSize({ width: height, height: width });
        await expect.poll(() => inSight(page)).toBe(true);
    });
}

test('north up, the boat sits against its course', async ({ page }) => {
    await followBoat(page);
    expect((await boatAtRest(page)).dy).toBeGreaterThan(40);
    expect(await inSight(page)).toBe(true);
});

test('after a pan the chart comes back to the boat, later when the helm goes on', async ({ page }) => {
    await followBoat(page, { resume: RESUME_S, clock: true });
    const before = await boatAtRest(page);

    await mouseDrag(page, BOAT, { latitude: BOAT.latitude + 0.004, longitude: BOAT.longitude + 0.01 });
    await expect(button(page, 'Free')).toHaveClass(/ctrl-btn-waiting/);

    // An open menu holds it, and the wait starts anew after that.
    await page.mouse.click(before.x, before.y, { button: 'right' });
    await expect(page.locator('.map-context-menu')).toBeVisible();
    await page.clock.fastForward(3 * RESUME_S * 1000);
    await page.keyboard.press('Escape');
    await expect(page.locator('.map-context-menu')).toBeHidden();
    await page.clock.fastForward((RESUME_S - 4) * 1000);
    await expect(button(page, 'Free')).toHaveClass(/ctrl-btn-waiting/);

    await page.clock.fastForward(RESUME_S * 1000);
    await expect(button(page, 'Follow')).not.toHaveClass(/ctrl-btn-waiting/);
    // Not to the pixel: the free part shrank for the alarm the time jump
    // raised, and one that is still free stays (HudBoxes).
    const after = await boatAtRest(page);
    expect(Math.hypot(after.x - before.x, after.y - before.y)).toBeLessThan(40);
});

test('unless the helm asked for it, a panned chart stays', async ({ page }) => {
    await followBoat(page, { clock: true });
    await boatAtRest(page);
    await mouseDrag(page, BOAT, { latitude: BOAT.latitude + 0.004, longitude: BOAT.longitude + 0.01 });
    await expect(button(page, 'Free')).not.toHaveClass(/ctrl-btn-waiting/);
    await page.clock.fastForward(180_000);
    await expect(button(page, 'Free')).toBeVisible();
});
