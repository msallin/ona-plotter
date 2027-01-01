// A chart that follows a boat under way: the boat sits so that more chart lies
// ahead, clear of the HUD at every size, and after a pan the chart comes back
// to it by itself when the helm asked for that. The rules are in
// LookAheadTests, FollowResumeTests and ViewFollowTests.
//
// No SignalK server: the stream is mocked, and the boat stands still while its
// speed and course say it moves.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test follow.spec.js

import { test, expect } from './fixtures.js';
import { atEachViewport, controllableStream, onCanvas, resizeTo, screenPointOf, waitForMapReady } from './helpers.js';
import { mouseDrag } from './editScene.js';

const BOAT = { latitude: 48.0, longitude: 7.85 };
const NORTH_EAST = Math.PI / 4;
const RESUME_S = 10;

/** Opens a chart that follows the boat, at 6 kn to the north-east; `extra`
 * readings go with every frame, as they are then. Answers
 * `freshReadings()`, which sends every reading and waits until the page has
 * taken them in: until the HUD shows the depth that came with them. */
async function followBoat(page, { orientation = 'north', resume = 0, clock = false, extra = [] } = {}) {
    if (clock) await page.clock.install();
    const depth = { path: 'environment.depth.belowTransducer', value: 12 };
    const motion = [
        { path: 'navigation.position', value: BOAT },
        { path: 'navigation.speedOverGround', value: 3 },
        { path: 'navigation.courseOverGroundTrue', value: NORTH_EAST },
        { path: 'navigation.headingTrue', value: NORTH_EAST },
        depth,
        { path: 'environment.wind.angleApparent', value: 0.6 },
        { path: 'environment.wind.speedApparent', value: 7 },
        ...extra,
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
    return async () => {
        // As wide as the one before, so that no card changes its size.
        depth.value = depth.value === 12 ? 12.1 : 12;
        send(motion);
        await expect(page.locator('.hud-stack-bl .hud-value').first()).toContainText(depth.value.toFixed(1));
    };
}

/** The boat's place on the page, and the chart's box. */
async function boatOnChart(page) {
    const chart = await page.locator('#mapDiv').boundingBox();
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

/** How much open chart, in px, the boat has straight above and below it: to
 * the first card or the chart's edge. */
async function openChart(page) {
    const { x, y } = await boatOnChart(page);
    return page.evaluate(([bx, by]) => {
        const open = step => {
            let at = by;
            while (document.elementFromPoint(bx, at + step)?.matches?.('[data-ona-map] canvas')) at += step;
            return Math.abs(at - by);
        };
        return { above: open(-2), below: open(2) };
    }, [x, y]);
}

/** Lets `seconds` pass for the page in steps in which its readings stay live
 * (`freshReadings` of followBoat): one missing for longer raises an alarm, whose
 * banner moves the boat. */
async function pass(page, freshReadings, seconds) {
    for (let left = seconds; left > 0; left -= 2) {
        await page.clock.fastForward(Math.min(left, 2) * 1000);
        await freshReadings();
    }
}

/** Lets time pass until the HUD has been still for longer than the 10 s after
 * which the boat takes up the room a card gave back (FollowAnchor.HudSettles),
 * and has slid there. The cards get their size as the first readings, the fonts
 * and the list of charts come in, on a slow machine one after the other. The
 * page's 10 s start a few steps late, as the cards are measured in real time. */
async function hudSettled(page, freshReadings) {
    const boxes = () => page.evaluate(async () => {
        const { measureOverlays } = await import('./js/hudLayout.js');
        return measureOverlays('mapDiv').map(Math.round).join();
    });
    let last = await boxes();
    for (let still = 0; still < 20; still += 2) {
        await pass(page, freshReadings, 2);
        const now = await boxes();
        if (now !== last) still = -2;
        last = now;
    }
}

/** Whether the boat, icon and all, lies on open chart. */
async function inSight(page) {
    const { x, y } = await boatOnChart(page);
    for (const [ex, ey] of [[0, 0], [-16, 0], [16, 0], [0, -16], [0, 16]])
        if (!await onCanvas(page, x + ex, y + ey)) return false;
    return true;
}

const button = (page, name) => page.locator('.map-controls .ctrl-btn', { hasText: name }).first();

const SCREENS = [
    { name: 'phone', width: 393, height: 852 },
    { name: 'phone on its side', width: 852, height: 393 },
    { name: 'tablet', width: 1194, height: 834 },
    { name: 'helm screen', width: 1920, height: 1200 },
];

test('the boat has more chart ahead and no card over it at every size', async ({ page }) => {
    await followBoat(page, { orientation: 'course' });
    const looksAhead = async () => {
        if (!await inSight(page)) return false;
        const { above, below } = await openChart(page);
        return above > below + 20;
    };
    await atEachViewport(page, SCREENS, async ({ width, height }) => {
        await expect.poll(looksAhead, { timeout: 15_000 }).toBe(true);

        // Turned, the chart has another free part.
        await resizeTo(page, { width: height, height: width });
        await expect.poll(looksAhead).toBe(true);
    });
});

test('waypoint up, the next waypoint is straight above the boat until the course ends', async ({ page }) => {
    // Due west, while the boat heads north-east: neither course nor heading up
    // would put it above.
    const waypoint = { latitude: BOAT.latitude, longitude: BOAT.longitude - 0.02 };
    const next = { path: 'navigation.course.nextPoint.position', value: waypoint };
    await followBoat(page, { orientation: 'waypoint', extra: [next] });
    // The waypoint's place from the boat's, in px.
    const fromBoat = async () => {
        const boat = await screenPointOf(page, BOAT);
        const mark = await screenPointOf(page, waypoint);
        return { x: mark.x - boat.x, y: mark.y - boat.y };
    };
    await expect.poll(async () => {
        const { x, y } = await fromBoat();
        return Math.abs(x) < 3 && y < -50;
    }).toBe(true);
    const chip = page.getByRole('status').filter({ hasText: 'North up' });
    await expect(chip).toBeHidden();

    Object.assign(next, { path: 'navigation.course.nextPoint', value: null });
    await expect(chip).toContainText('no waypoint');
    await expect.poll(async () => {
        const { x, y } = await fromBoat();
        return x < -50 && Math.abs(y) < 3;
    }).toBe(true);
});

test('north up, the boat sits against its course', async ({ page }) => {
    await followBoat(page);
    expect((await boatAtRest(page)).dy).toBeGreaterThan(40);
    expect(await inSight(page)).toBe(true);
});

test('after a pan the chart comes back to the boat, later when the helm goes on', async ({ page }) => {
    const freshReadings = await followBoat(page, { resume: RESUME_S, clock: true });
    await hudSettled(page, freshReadings);
    const before = await boatAtRest(page);

    await mouseDrag(page, BOAT, { latitude: BOAT.latitude + 0.004, longitude: BOAT.longitude + 0.01 });
    await expect(button(page, 'Free')).toHaveClass(/ctrl-btn-waiting/);

    // An open menu holds it, and the wait starts anew after that.
    await page.mouse.click(before.x, before.y, { button: 'right' });
    await expect(page.locator('.map-context-menu')).toBeVisible();
    await pass(page, freshReadings, 2 * RESUME_S);
    await page.keyboard.press('Escape');
    await expect(page.locator('.map-context-menu')).toBeHidden();
    await pass(page, freshReadings, RESUME_S - 6);
    await expect(button(page, 'Free')).toHaveClass(/ctrl-btn-waiting/);

    await pass(page, freshReadings, RESUME_S);
    await expect(button(page, 'Follow')).not.toHaveClass(/ctrl-btn-waiting/);
    const after = await boatAtRest(page);
    expect(Math.hypot(after.x - before.x, after.y - before.y)).toBeLessThan(2);
});

test('the boat comes out from under the Layers panel and goes back after it', async ({ page }) => {
    // Low enough that the panel reaches over the boat's place in any font.
    await page.setViewportSize({ width: 375, height: 667 });
    const freshReadings = await followBoat(page, { orientation: 'course', clock: true });
    await hudSettled(page, freshReadings);
    const y = async () => (await boatOnChart(page)).y;
    // The page measures the cards in real time and slides the boat in its own:
    // each look lets some of that pass.
    const yInTime = async () => {
        await pass(page, freshReadings, 2);
        return y();
    };
    const soon = { intervals: [100] };
    const before = await y();

    await button(page, 'Layers').click();
    const panel = page.locator('.chart-panel');
    await expect(panel).toBeVisible();
    const top = (await panel.boundingBox()).y;
    expect(before).toBeGreaterThan(top);
    // The place in the free part above the panel keeps 48 px from its edge.
    await expect.poll(yInTime, soon).toBeLessThan(top - 46);

    await page.keyboard.press('Escape');
    await expect(panel).toBeHidden();
    await expect.poll(async () => Math.abs(await yInTime() - before), soon).toBeLessThan(2);
});

test('unless the helm asked for it, a panned chart stays', async ({ page }) => {
    await followBoat(page, { clock: true });
    await boatAtRest(page);
    await mouseDrag(page, BOAT, { latitude: BOAT.latitude + 0.004, longitude: BOAT.longitude + 0.01 });
    await expect(button(page, 'Free')).not.toHaveClass(/ctrl-btn-waiting/);
    await page.clock.fastForward(180_000);
    await expect(button(page, 'Free')).toBeVisible();
});

test('a drawer that a wider window takes away no longer holds the chart', async ({ page }) => {
    await page.setViewportSize({ width: 590, height: 900 });
    const freshReadings = await followBoat(page, { resume: RESUME_S, clock: true });
    await boatAtRest(page);
    await mouseDrag(page, BOAT, { latitude: BOAT.latitude + 0.004, longitude: BOAT.longitude + 0.01 });
    await expect(button(page, 'Free')).toHaveClass(/ctrl-btn-waiting/);
    await page.getByRole('button', { name: 'Open menu' }).click();
    await expect(page.getByRole('button', { name: 'Close menu' })).toBeVisible();

    await page.setViewportSize({ width: 1194, height: 834 });
    await expect(page.locator('.nav-drawer-backdrop')).toHaveCount(0);

    await pass(page, freshReadings, RESUME_S + 2);
    await expect(button(page, 'Follow')).toBeVisible();
});
