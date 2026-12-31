// The Map page back from the background (docs/engine/contract.md 9.2): a
// tablet sleeps, and while it does its link to the server dies without a
// close and its chart requests fail. Once the page shows again
//   - a new link to the server is open;
//   - an AIS target that moved meanwhile is drawn where it is now;
//   - the chart whose tiles failed, or were still being asked for, is drawn.
// A link that lives is kept through a resume; one that is still connecting is
// closed once it is given up. A route that another device activated during the
// sleep is drawn after a resume that replaced the link, and again after a lost
// GPU context. How soon each of this happens is for the unit tests on a fake
// clock (StreamWatchdogTests, SignalkClientResumeTests, AisPushTimerTests).
//
// The page's visibility is emulated (document.hidden and the event): its
// timers and frames run on while "asleep", unlike on a frozen iPad, whose
// order of events at the wake only a device shows.
//
// No SignalK server: a test that needs a stream answers it itself. The
// built-in OSM chart is served one flat colour, so what is drawn over it can
// be told apart; OpenSeaMap is served empty.
//
//   BASE_URL=http://localhost:5282/ \
//     npx playwright test background-resume.spec.js

import net from 'node:net';
import { test, expect } from './fixtures.js';
import { emulateVisibility, fulfillJson, waitForMapReady, centreOn } from './helpers.js';
import { installPixelReader, loseAndRestoreContext, MAP_ONLY, pageAt, solidPng, startAt } from './chartPixels.js';
import { FETCH_TIMEOUT_MS } from '../OnaPlotter/wwwroot/js/gl/glTiles.js';
import { expectActiveRoute, expectNoActiveRoute, mockRoute, openChart } from './routeScene.js';

// Shorter than what is left of the usual 60 s of silence that end a link.
const BACK = { timeout: 30_000, intervals: [100] };
// Shorter than what the chart leaves, without a resume, before it asks again
// for tiles whose server is away: the next probe is 30 s or more after the
// last.
const CHART_BACK = { timeout: 20_000, intervals: [100] };
// OriginLinks: the first wait before a chart whose server is away is asked
// for again; it doubles with each failure.
const PROBE_MS = 30_000;
// Between two levels, as after a pinch, and with the chart's deepest tiles
// (19).
const ZOOM = 18.5;
const CHART_RGB = [0xc8, 0xd7, 0xe6];
// All chart, but for a seam a pixel wide between scaled tiles.
const BARE = 0.95;
const VIEW = { latitude: 43.3, longitude: -7.6 };
const AWAY = { latitude: 43.3, longitude: -7.1 };
const AWAY_TOO = { latitude: 43.3, longitude: -7.3 };
// Clear of the edges of the chart's tiles, where WebKit draws a wider seam.
const BEFORE = { latitude: 43.3001, longitude: -7.6009 };
const AFTER = { latitude: 43.3001, longitude: -7.5989 };
// Out of view.
const BOAT = { latitude: 43.2, longitude: -7.6 };
const SELF = 'vessels.urn:mrn:signalk:uuid:0b8d7a2e-3f64-4d51-9a3e-7a1f2c9d5e10';
// StreamWatchdog.ResumeLimit, and a margin.
const PAST_RESUME_LIMIT_MS = 3_000;

/** The part of the chart's `half` px surroundings of `point` that shows the
 *  bare flat chart, 0 to 1 (north up assumed). */
async function bareChart(page, point, half) {
    const { x, y } = await pageAt(page, page.locator('#mapDiv'), point);
    const clip = { x: x - half, y: y - half, width: 2 * half, height: 2 * half };
    const png = (await page.screenshot({ clip, scale: 'css' })).toString('base64');
    await installPixelReader(page);
    return page.evaluate(async ([b64, rgb]) => {
        const { d } = await window.__onaSpecPixels.decode(b64);
        let bare = 0;
        for (let i = 0; i < d.length; i += 4) {
            if (rgb.every((v, k) => Math.abs(d[i + k] - v) <= 6)) bare++;
        }
        return bare / (d.length / 4);
    }, [png, CHART_RGB]);
}

/** Opens the chart on VIEW, bare of controls, with the built-in chart one flat
 *  colour. Returns that chart's server: `state` 'up', 'down' (refuses) or
 *  'hangs' (never answers), `hanging` the requests it left unanswered (the
 *  first at `hungAt`), and `refused` those it refused. */
async function openFlatChart(page) {
    await page.setViewportSize({ width: 1280, height: 800 });
    await startAt(page, VIEW, ZOOM);
    await emulateVisibility(page);
    const server = { state: 'up', hanging: 0, hungAt: 0, refused: 0 };
    const png = (rgba) => ({ status: 200, contentType: 'image/png', body: solidPng(rgba),
        headers: { 'access-control-allow-origin': '*', 'cache-control': 'no-store' } });
    const [tile, clear] = [png(CHART_RGB), png([0, 0, 0, 0])];
    await page.route(/tile\.openstreetmap\.org\//, (route) => {
        if (server.state === 'down') {
            server.refused++;
            return route.abort();
        }
        if (server.state === 'hangs') {
            if (server.hanging++ === 0) server.hungAt = performance.now();
            return undefined;
        }
        return route.fulfill(tile);
    });
    await page.route(/tiles\.openseamap\.org\//, (route) => route.fulfill(clear));

    await page.goto('map');
    await waitForMapReady(page);
    await centreOn(page, VIEW, ZOOM);
    await page.addStyleTag({ content: MAP_ONLY });
    await expect.poll(() => bareChart(page, AFTER, 12), { ...BACK, message: 'the chart drawn before the sleep' })
        .toBeGreaterThan(BARE);
    return server;
}

const hide = (page) => page.evaluate(() => window.__setHidden(true));
const show = (page) => page.evaluate(() => window.__setHidden(false));

test('after a resume the link and the AIS targets are live again, and a live link is kept', async ({ page }) => {
    test.setTimeout(120_000);
    // A link of before the sleep (the boot may open two, the second with
    // the login's token) carries nothing afterwards, nor is it answered. Its
    // network is silent, not gone, so unless the app closes it, it would
    // deliver again later.
    let link = 0;
    let deadUpTo = 0;
    let target = BEFORE;
    let answered = 0;
    const open = new Set();
    const timers = [];
    const delta = (context, values) => JSON.stringify(
        { context, updates: [{ $source: 'a13', timestamp: new Date().toISOString(), values }] });
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, (ws) => {
        const mine = ++link;
        const send = (frame) => {
            if (mine <= deadUpTo) return;
            try {
                ws.send(frame);
            } catch { /* closed */ }
        };
        open.add(mine);
        ws.onClose(() => open.delete(mine));
        ws.onMessage((message) => {
            const { requestId, query } = JSON.parse(String(message));
            if (!query || mine <= deadUpTo) return;
            answered++;
            send(JSON.stringify({ requestId, statusCode: 404 }));
        });
        send(JSON.stringify({ name: 'signalk-server', version: '2.0.0', self: SELF, timestamp: new Date().toISOString() }));
        timers.push(setInterval(() => {
            send(delta(SELF, [{ path: 'navigation.position', value: BOAT }]));
            send(delta('vessels.urn:mrn:imo:mmsi:211998877', [
                { path: 'navigation.position', value: target },
                { path: 'navigation.speedOverGround', value: 0 },
                { path: 'navigation.courseOverGroundTrue', value: 0 },
            ]));
        }, 500));
    });
    const expectTargetAt = (point, message) =>
        expect.poll(() => bareChart(page, point, 12), { ...BACK, message }).toBeLessThan(0.9);

    try {
        await page.clock.install();
        await openFlatChart(page);
        await expectTargetAt(BEFORE, 'the target drawn before the sleep');
        expect(await bareChart(page, AFTER, 12)).toBeGreaterThan(BARE);

        await hide(page);
        deadUpTo = link;
        target = AFTER;
        await show(page);
        await expect.poll(() => link, { ...BACK, message: 'a new link' }).toBe(deadUpTo + 1);
        await expectTargetAt(AFTER, 'the target where it is now');
        expect(link, 'one new link').toBe(deadUpTo + 1);
        await expect.poll(() => [...open], 'the dead link closed').toEqual([deadUpTo + 1]);

        // The new link lives: it answers for itself after the next resume,
        // and so stays past the time an answer has.
        const before = answered;
        await hide(page);
        await show(page);
        await expect.poll(() => answered, { ...BACK, message: 'the query answered' }).toBeGreaterThan(before);
        // Drawn from what follows the answer: the app has the answer.
        target = BEFORE;
        await expectTargetAt(BEFORE, 'the target after the answer');
        await page.clock.fastForward(PAST_RESUME_LIMIT_MS);
        target = AFTER;
        await expectTargetAt(AFTER, 'the target after the limit');
        expect(link, 'the live link kept').toBe(deadUpTo + 1);
    } finally {
        for (const t of timers) clearInterval(t);
    }
});

test('a link whose server never answers the connect is closed when it is given up', async ({ page, pageErrors }) => {
    // Playwright's own WebSocket routes always open, so the page's links go
    // to a server that takes the connection and says nothing.
    let links = 0;
    const open = new Set();
    const server = net.createServer((socket) => {
        links++;
        open.add(socket);
        socket.on('data', () => { /* the handshake, unanswered */ });
        socket.on('error', () => { /* closed by the page */ });
        socket.on('close', () => open.delete(socket));
    });
    await new Promise((listening) => { server.listen(0, listening); });
    const { port } = server.address();
    // The browser logs the links this test breaks at its end.
    pageErrors.allow(new RegExp(`'ws://localhost:${port}/' failed`));
    try {
        await emulateVisibility(page);
        await page.addInitScript((port) => {
            window.WebSocket = class extends WebSocket {
                constructor(url, protocols) {
                    super(String(url).includes('/signalk/v1/stream') ? `ws://localhost:${port}/` : url, protocols);
                }
            };
        }, port);
        // A link that no route matches and that is closed at once, Playwright
        // opens all the same.
        await page.routeWebSocket(`ws://localhost:${port}/`, (ws) => { ws.connectToServer(); });
        await page.goto('map');
        await waitForMapReady(page);
        await expect.poll(() => links, { ...BACK, message: 'a link that connects' }).toBeGreaterThan(0);

        // A resume leaves it 2 s to open, not the usual 30.
        const before = links;
        await hide(page);
        await show(page);
        await expect.poll(() => links, { ...BACK, message: 'the next link' }).toBeGreaterThan(before);
        await expect.poll(() => open.size, { message: 'only the next link open' }).toBe(1);
    } finally {
        for (const socket of open) socket.destroy();
        server.close();
    }
});

test('after a resume the chart whose tiles failed or hung is drawn', async ({ page }) => {
    test.setTimeout(180_000);
    await page.clock.install();
    const server = await openFlatChart(page);
    /** Waits until the view's requests have all come. */
    const settled = async (count) => {
        let before = 0;
        await expect.poll(() => {
            const same = server[count] > 0 && server[count] === before;
            before = server[count];
            return same;
        }, { intervals: [500], message: 'the whole view asked for' }).toBe(true);
    };

    // A view not loaded yet, asked for while its server is away. After a
    // retry just refused, only the resume brings the chart in time
    // (CHART_BACK).
    server.state = 'down';
    await centreOn(page, AWAY, ZOOM);
    await settled('refused');
    const asked = server.refused;
    await expect(async () => {
        await page.clock.fastForward(PROBE_MS);
        await expect.poll(() => server.refused, { timeout: 2_000, intervals: [50], message: 'a retry' })
            .toBeGreaterThan(asked);
    }).toPass({ timeout: 40_000 });
    expect(await bareChart(page, AWAY, 40)).toBeLessThan(0.01);

    await hide(page);
    server.state = 'up';
    await show(page);
    await expect.poll(() => bareChart(page, AWAY, 40),
        { ...CHART_BACK, message: 'the chart back' }).toBeGreaterThan(BARE);

    // Asked for the first time as the network goes: nothing has failed
    // yet when the page shows.
    server.state = 'hangs';
    server.hanging = 0;
    await centreOn(page, AWAY_TOO, ZOOM);
    await settled('hanging');
    expect(await bareChart(page, AWAY_TOO, 40)).toBeLessThan(0.01);
    await hide(page);
    server.state = 'up';
    await show(page);
    // The chart drops a request itself FETCH_TIMEOUT_MS after it: only the resume
    // brings the chart before.
    const timeout = FETCH_TIMEOUT_MS - 2_000 - (performance.now() - server.hungAt);
    expect(timeout, 'time left to see the resume').toBeGreaterThan(0);
    await expect.poll(() => bareChart(page, AWAY_TOO, 40),
        { timeout, intervals: [100], message: 'the chart that hung' }).toBeGreaterThan(BARE);
});

test('a route activated during the sleep is drawn after a resume that replaced the link, and after a lost context', async ({ page }) => {
    await emulateVisibility(page);
    await mockRoute(page);
    let active = false;
    await page.route(/\/navigation\/course$/, (route) => (active
        ? route.fallback()
        : fulfillJson(route, 200, {})));
    const course = page.waitForResponse(/\/navigation\/course$/);
    await openChart(page);
    await course;
    await expectNoActiveRoute(page);

    await page.evaluate(() => window.__setHidden(true));
    active = true;
    // The stream answers no query, as a dead link; the next one reads the
    // course again.
    await page.evaluate(() => window.__setHidden(false));
    await expectActiveRoute(page);

    await loseAndRestoreContext(page);
    await expectActiveRoute(page);
});
