// The radar on the chart, against the Docker fake radar (docker/fake-radar,
// FAKE_RADAR=1). The spoke socket is C#'s ClientWebSocket, which is the
// browser's WebSocket underneath, so the spec sits between it and the server
// (page.routeWebSocket) and ends the link the ways a server or a network
// does:
//   - a 1008 close ("Client cannot keep up with data rate") after spokes
//     keeps the picture and reopens at once (half a second);
//   - a 1011 close, and a link lost without a close frame, clear the
//     picture (NO DATA) and reopen 3 s later;
//   - a 401 on the upgrade (a bad token; the real server refuses it) shows
//     NO DATA and retries 3 s later, never an error-toast loop.
// The waits to the millisecond: RadarLayerTests.
// It also reads the real shader's picture: the synthetic scene's target
// is red where the chart says it is (and not at its mirror image), north-up
// and head-up, stays there while the boat moves on, and comes back after a
// context loss and restore.
// And the Layers panel's radar row, when a change is refused: the range and
// the overlay tick show what the radar and the chart have.
//
//   RADAR=1 BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     SK_USER=admin SK_PASSWORD=admin npx playwright test radar.spec.js --project chromium
// Needs the dev stack with FAKE_RADAR=1 (scripts/dev-sk.sh) and the app
// talking to it. Without RADAR=1 it skips.

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { serverGet, SK_URL, drawnCamera, fulfillJson, expectTouchTargets } from './helpers.js';
import { openLayersAt } from './editScene.js';
import {
    STREAM, destination, drawnAround, freshTargets, relayStream, serverVessels, withoutWaypointValues,
} from './chartPixels.js';
import {
    CHIP, FEED, LOOK_TIMEOUT, OVERLAY_OPACITY, SCENE, SPOKES, STRONG_ECHO,
    canvasShot, openChart, prepareChart, radarPixels, recordChip, relaySpokes, revolution,
} from './radarScene.js';
import { CIRCLE_PERIOD_SEC } from '../docker/fake-data/scene.js';
import { SPOKES_PER_REVOLUTION, TARGETS } from '../docker/fake-radar/syntheticScene.mjs';
import { DISMISSED_HINTS } from './storage-state.js';

// How far a vessel has to stay from a spot looked at (degrees of latitude):
// 150 m, over 20 px at the zoom the spec opens at.
const CLEAR_DEG = 150 / 111_320;

test.skip(process.env.RADAR !== '1', 'needs the fake radar (FAKE_RADAR=1) and RADAR=1');

/** The radar's legend colours (#rrggbb, each once), from its capabilities. */
async function legendColours(page) {
    const list = await (await serverGet(page.request, `${SK_URL}/signalk/v2/api/vessels/self/radars`)).json();
    const [id] = Object.keys(list.radars);
    const caps = await (await serverGet(page.request, `${SK_URL}/signalk/v2/api/vessels/self/radars/${id}/capabilities`)).json();
    return [...new Set(caps.legend.pixels.map((p) => p.color).filter((c) => !c.endsWith('00')).map((c) => c.slice(0, 7)))];
}

/**
 * Whether the radar's strong-echo red (at the overlay's opacity over the
 * empty chart) is on the canvas within `box` px of where each point
 * projects, with the camera of the drawn frame, its bearing included (the
 * true bearing up the screen: a point due east sits up at 90).
 * Returns per point the matching pixel count.
 */
async function redAround(page, points, box = 6) {
    const png = await canvasShot(page);
    const camera = await drawnCamera(page);
    return page.evaluate(async ([b64, cam, list, half, red, alpha]) => {
        const { decode, background, over, world } = window.__onaSpecPixels;
        const { d, width, height } = await decode(b64);
        const back = background(d);
        const want = over(red, back, alpha);
        const [cx, cy] = world(cam.latitude, cam.longitude);
        const scale = 256 * 2 ** cam.zoom;
        const b = cam.bearing * Math.PI / 180;
        return list.map(({ latitude, longitude }) => {
            const [x, y] = world(latitude, longitude);
            const dx = (x - cx) * scale, dy = (y - cy) * scale;
            const px = Math.round(width / 2 + dx * Math.cos(b) + dy * Math.sin(b));
            const py = Math.round(height / 2 - dx * Math.sin(b) + dy * Math.cos(b));
            let n = 0;
            for (let yy = Math.max(0, py - half); yy <= Math.min(height - 1, py + half); yy++) {
                for (let xx = Math.max(0, px - half); xx <= Math.min(width - 1, px + half); xx++) {
                    const i = (yy * width + xx) * 4;
                    if (Math.abs(d[i] - want[0]) <= 16 && Math.abs(d[i + 1] - want[1]) <= 16 && Math.abs(d[i + 2] - want[2]) <= 16) n++;
                }
            }
            return n;
        });
    }, [png, camera, points, box, STRONG_ECHO, OVERLAY_OPACITY]);
}

/** The position `east` and `north` metres from the scene centre. */
function sceneAt(east, north) {
    return {
        latitude: SCENE.latitude + north / 111_320,
        longitude: SCENE.longitude + east / (111_320 * Math.cos(SCENE.latitude * Math.PI / 180)),
    };
}

/** The own boat `seconds` from now: it circles the scene centre anticlockwise, unless FAKE_TRACK_LOOPS has stopped it. */
function boatIn(self, seconds) {
    const turn = self.sog === 0 ? 0 : 2 * Math.PI * seconds / CIRCLE_PERIOD_SEC;
    const north = self.latitude - SCENE.latitude, east = self.longitude - SCENE.longitude;
    return {
        latitude: SCENE.latitude + north * Math.cos(turn) + east * Math.sin(turn),
        longitude: SCENE.longitude + east * Math.cos(turn) - north * Math.sin(turn),
    };
}

/**
 * The synthetic target to look at, and its mirror image across the scene's
 * meridian, where nothing is: of the scene's targets, the one with both
 * spots farthest from every vessel over the next 90 s, longer than a test's
 * looks normally take. The own boat's circle passes over them, and a marker
 * there hides the echo.
 */
async function clearTarget(page) {
    const { self, targets } = await serverVessels(page.request);
    const vessels = [0, 10, 20, 30, 40, 50, 60, 70, 80, 90].flatMap((s) => [
        ...(self ? [boatIn(self, s)] : []),
        ...freshTargets(targets).map((v) => destination(v, v.cog, v.sog * s)),
    ]);
    const clear = (spots) => Math.min(...spots.flatMap((s) => vessels.map((v) =>
        Math.hypot(v.latitude - s.latitude, (v.longitude - s.longitude) * Math.cos(s.latitude * Math.PI / 180)))));
    const pairs = TARGETS.map(({ east, north }) => ({ target: sceneAt(east, north), mirror: sceneAt(-east, north) }));
    const [best] = pairs.map((p) => ({ ...p, clear: clear([p.target, p.mirror]) })).sort((a, b) => b.clear - a.clear);
    expect(best.clear, 'degrees from the clearer target to a vessel').toBeGreaterThan(CLEAR_DEG);
    return best;
}

const metresApart = (a, b) => Math.hypot(a.latitude - b.latitude,
    (a.longitude - b.longitude) * Math.cos(a.latitude * Math.PI / 180)) * 111_320;

/** A stream frame with the own boat's position moved by `ahead` (degrees). */
function boatAhead(frame, selfId, ahead) {
    if (frame === null || !String(frame).includes('navigation.position')) return frame;
    const delta = JSON.parse(String(frame));
    if (delta.context !== 'vessels.self' && delta.context !== `vessels.${selfId}`) return frame;
    for (const { value } of delta.updates.flatMap((u) => u.values ?? []).filter((v) => v.path === 'navigation.position')) {
        value.latitude += ahead.latitude;
        value.longitude += ahead.longitude;
    }
    return JSON.stringify(delta);
}

/** The spoke angle off the bow, in spokes, that points away from `spot`. */
async function angleAwayFrom(page, spot) {
    const { self } = await serverVessels(page.request);
    const north = spot.latitude - self.latitude;
    const east = (spot.longitude - self.longitude) * Math.cos(spot.latitude * Math.PI / 180);
    const turns = (Math.atan2(east, north) - self.cog) / (2 * Math.PI) + 0.5;
    return Math.floor((turns - Math.floor(turns)) * SPOKES_PER_REVOLUTION);
}

test.describe('radar on the chart', () => {
    test.beforeEach(async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        test.setTimeout(300_000);
        await prepareChart(page);
    });

    test('a 1011 and a lost link clear the picture and reopen; a 1008 keeps it and reopens at once', async ({ page }) => {
        await page.clock.install();
        const relay = await relaySpokes(page);
        const { sockets } = relay;
        await openChart(page);
        const chipTexts = await recordChip(page);
        // What the chip has shown since `step` started.
        let step = 0;
        const shown = async () => (await chipTexts()).slice(step);
        expect(sockets.length).toBe(1);
        await revolution(relay);
        const colours = await legendColours(page);
        const live = await radarPixels(page, colours);
        expect(live).toBeGreaterThan(500);

        // After each close the page gets blank spokes: the stream neither
        // repaints the picture nor falls silent and lets it go stale, so the
        // close alone decides whether it shows, however late the look (while
        // the page handles frames; one that stalls for 5 s goes stale).

        // 1011: NO DATA, the picture gone (the chart's own figures stay),
        // the next socket 3 s later.
        relay.feed = FEED.blank;
        step = (await chipTexts()).length;
        await sockets[0].route.close({ code: 1011, reason: 'server error' });
        await expect.poll(shown, { timeout: LOOK_TIMEOUT }).toContainEqual(expect.stringMatching(/NO DATA/));
        await page.clock.fastForward(3_000);
        await expect.poll(() => sockets.length, { timeout: LOOK_TIMEOUT }).toBe(2);
        await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
        const cleared = await radarPixels(page, colours);
        expect(cleared).toBeLessThan(live * 0.05);
        const picture = live - cleared;
        relay.feed = FEED.server;
        await expect.poll(() => radarPixels(page, colours), { timeout: LOOK_TIMEOUT }).toBeGreaterThan(cleared + picture * 0.7);

        // 1008 from a socket that delivered spokes: the picture and the chip
        // stay, and a new socket opens after 500 ms, not 3 s.
        relay.feed = FEED.blank;
        await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i);
        step = (await chipTexts()).length;
        const t1008 = Date.now();
        await sockets[1].route.close({ code: 1008, reason: 'Client cannot keep up with data rate' });
        await expect.poll(() => sockets.length, { timeout: LOOK_TIMEOUT }).toBe(3);
        expect(sockets[2].openedAt - t1008).toBeLessThan(2_000);
        // The reopened stream has painted.
        await expect.poll(() => sockets[2].frames, { timeout: LOOK_TIMEOUT }).toBeGreaterThan(5);
        expect(await radarPixels(page, colours)).toBeGreaterThan(cleared + picture / 2);
        expect(await shown(), 'the chip stays at TRANSMIT').toEqual([]);

        // A lost link (the server side ends with no code the page could
        // read as 1008): closed, the picture gone, 3 s again (the spokes
        // that flowed restarted the backoff ladder).
        step = (await chipTexts()).length;
        await sockets[2].server.close();
        await expect.poll(shown, { timeout: LOOK_TIMEOUT }).toContainEqual(expect.stringMatching(/NO DATA/));
        await page.clock.fastForward(3_000);
        await expect.poll(() => sockets.length, { timeout: LOOK_TIMEOUT }).toBe(4);
        await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
        expect(await radarPixels(page, colours)).toBeLessThan(cleared + picture * 0.2);
    });

    test('the echoes sit on their charted spots and come back after a context loss', async ({ page }) => {
        await openChart(page);
        const { target, mirror } = await clearTarget(page);
        // A full revolution paints the target.
        await expect.poll(async () => (await redAround(page, [target]))[0], { timeout: LOOK_TIMEOUT }).toBeGreaterThan(5);
        expect((await redAround(page, [mirror]))[0]).toBe(0);

        // A lost context draws nothing; the restore brings the picture back
        // (its upload from C#, before new spokes: RadarLayerTests).
        expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
        await expect.poll(async () => (await redAround(page, [target]))[0], { timeout: LOOK_TIMEOUT }).toBe(0);
        expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
        await expect.poll(async () => (await redAround(page, [target]))[0], { timeout: LOOK_TIMEOUT }).toBeGreaterThan(5);
        expect((await redAround(page, [mirror]))[0]).toBe(0);
    });

    test('head-up turns the picture with the chart: the target stays on its spot', async ({ page }) => {
        await page.addInitScript(() => localStorage.setItem('ona.mapOrientation.v1', 'head'));
        await openChart(page);
        // Turned: the bearing up the screen is the boat's heading.
        await expect.poll(async () => (await drawnCamera(page)).bearing, { timeout: LOOK_TIMEOUT }).not.toBe(0);
        const { target, mirror } = await clearTarget(page);
        await expect.poll(async () => (await redAround(page, [target]))[0], { timeout: LOOK_TIMEOUT }).toBeGreaterThan(5);
        expect((await redAround(page, [mirror]))[0]).toBe(0);
    });

    test('an echo stays over the ground while the boat moves on, with no new spoke to paint it again', async ({ page }) => {
        const relay = await relaySpokes(page);
        const { self: { id: selfId } } = await serverVessels(page.request);
        // How far the page's boat is ahead of the server's.
        const ahead = { latitude: 0, longitude: 0 };
        await page.routeWebSocket(STREAM, (ws) => relayStream(ws, (frame) => boatAhead(withoutWaypointValues(frame), selfId, ahead)));
        await openChart(page);
        const { target } = await clearTarget(page);
        await revolution(relay);
        // The blank spokes wipe or shift what they pass: away from the target.
        relay.blankAngle = await angleAwayFrom(page, target);
        relay.feed = FEED.blank;
        const [before] = await redAround(page, [target]);
        expect(before).toBeGreaterThan(5);

        // Over 20 px at this zoom: a picture carried along would have taken
        // the echo off its spot. The boat goes where the chart is emptiest,
        // so its marker tells when it is there.
        const canvas = page.locator('[data-ona-map] canvas').first();
        const drawnAt = async (offsets) => {
            const { self } = await serverVessels(page.request);
            const places = offsets.map(({ latitude, longitude }) =>
                ({ latitude: self.latitude + latitude, longitude: self.longitude + longitude }));
            return (await drawnAround(page, canvas, null, places, null, 6, 0)).map((p) => p.drawn);
        };
        const { self } = await serverVessels(page.request);
        const steps = [0, 45, 90, 135, 180, 225, 270, 315]
            .map((bearing) => destination(self, bearing * Math.PI / 180, 200))
            .filter((p) => metresApart(p, target) > 150)
            .map((p) => ({ latitude: p.latitude - self.latitude, longitude: p.longitude - self.longitude }));
        const drawn = await drawnAt(steps);
        const emptiest = drawn.indexOf(Math.min(...drawn));
        Object.assign(ahead, steps[emptiest]);
        await expect.poll(async () => (await drawnAt([ahead]))[0], { message: 'the boat at its new place', timeout: LOOK_TIMEOUT })
            .toBeGreaterThan(drawn[emptiest] + 20);
        expect((await redAround(page, [target]))[0]).toBeGreaterThan(before / 2);
    });

    test('a refused range goes back to the radar\'s range', async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 403/);
        let refused = 0;
        await page.route(/\/radars\/[^/]+\/controls\/range$/, (route) => {
            if (route.request().method() !== 'PUT') return route.fallback();
            refused++;
            return fulfillJson(route, 403, { message: 'refused by the spec' });
        });
        await page.goto('map');
        await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: 30_000 });
        const select = (await openLayersAt(page, 'Radars', 'Ona fake radar')).locator('select');
        const range = await select.inputValue();
        const options = await select.locator('option').evaluateAll((list) => list.map((o) => o.value));

        await select.selectOption(options.find((v) => v !== range));

        await expect.poll(() => refused).toBe(1);
        await expect(select).toHaveValue(range);
    });

    test('a tick the chart cannot follow does not stay ticked', async ({ page }) => {
        // Without capabilities no overlay opens.
        await page.route(/\/radars\/[^/]+\/capabilities$/, (route) => fulfillJson(route, 404, {}));
        await page.goto('map');
        await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: 30_000 });
        const tick = (await openLayersAt(page, 'Radars', 'Ona fake radar')).locator('input');
        await expect(tick).not.toBeChecked();

        await tick.click();

        await expect(page.locator('.toast-item.toast-error').first()).toBeVisible();
        await expect(tick).not.toBeChecked();
    });

    test.describe('on a touch screen', () => {
        test.use({ hasTouch: true });

        test('the Layers panel\'s radar controls take a finger', async ({ page }) => {
            await page.goto('map');
            await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: 30_000 });
            await openLayersAt(page, 'Radars', 'Ona fake radar');

            await expectTouchTargets(page, '.radar-power-btn, .radar-range-select');
            const charts = page.locator('.chart-panel .section-toggle', { hasText: 'Charts' });
            if (await charts.getAttribute('aria-expanded') !== 'true') await charts.click();
            await expectTouchTargets(page, '.chart-filter-reset');
        });
    });

    test.describe('without a session token', () => {
        test.use({
            storageState: {
                cookies: [],
                origins: [{
                    origin: new URL(process.env.BASE_URL ?? 'http://localhost:5282/').origin,
                    localStorage: DISMISSED_HINTS,
                }],
            },
        });

        test('a 401 on the upgrade shows NO DATA and retries in 3 s, with no error toast', async ({ page, pageErrors }) => {
            pageErrors.allow(/\/spokes\?token=bogus/);
            // The radar list names a same-origin spoke URL with a token the
            // server refuses (HTTP 401 on the upgrade); with no session token
            // the app adds none.
            const list = await (await serverGet(page.request, `${SK_URL}/signalk/v2/api/vessels/self/radars`)).json();
            const [id] = Object.keys(list.radars);
            const ws = new URL(`${SK_URL}/signalk/v2/api/vessels/self/radars/${id}/spokes?token=bogus`);
            ws.protocol = ws.protocol === 'https:' ? 'wss:' : 'ws:';
            list.radars[id].spokeDataUrl = ws.href;
            await page.route(/\/signalk\/v2\/api\/vessels\/self\/radars$/, (route) => route.fulfill({ json: list }));
            const opened = [];
            page.on('websocket', (socket) => { if (SPOKES.test(socket.url())) opened.push(Date.now()); });

            await page.goto('map');
            await expect(page.locator('[data-ona-map]')).toBeVisible({ timeout: 30_000 });
            await expect(page.locator(CHIP)).toHaveText(/NO DATA/, { timeout: 30_000 });
            await expect.poll(() => opened.length, { timeout: LOOK_TIMEOUT }).toBeGreaterThanOrEqual(2);
            expect(opened[1] - opened[0]).toBeGreaterThanOrEqual(2_700);
            expect(opened[1] - opened[0]).toBeLessThan(5_000);
            await expect(page.locator('.toast-item.toast-error')).toHaveCount(0);
        });
    });
});
