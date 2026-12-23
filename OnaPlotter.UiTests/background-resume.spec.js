// The Map page back from the background, the gate's "backgrounding"
// behaviour (plan 3.6.5, docs/engine/contract.md 9.2), on either engine: a
// tablet sleeps, and while it does its link to the server dies without a
// close and its chart requests fail. Once the page shows again
//   - a new link to the server is open;
//   - an AIS target that moved meanwhile is drawn where it is now;
//   - the chart whose tiles failed, or were still being asked for, is drawn.
// A link that lives is kept through a resume, one that is still connecting is
// closed when it is given up, and a route another device
// activated during the sleep is drawn after one that replaced the link. How
// soon each of this happens is for the unit tests on a fake clock
// (StreamWatchdogTests, SignalkClientResumeTests, AisPushTimerTests).
//
// The page's visibility is emulated (document.hidden and the event): its
// timers and frames run on while "asleep", unlike on a frozen iPad, whose
// order of events at the wake only a device shows. The
// stream is the server's, plus one target of this spec's own, clear of the
// scene. The built-in OSM chart is served one flat colour, so what is drawn
// over it can be told apart on both engines; OpenSeaMap is served empty.
//
//   BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test background-resume.spec.js
//   (and with MAP_ENGINE=gl)

import net from 'node:net';
import { test, expect, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, emulateVisibility, fulfillJson, waitForMapReady } from './helpers.js';
import { centreOn, installPixelReader, MAP_ONLY, pageAt, solidPng, startAt } from './glPixels.js';
import { FETCH_TIMEOUT_MS } from '../OnaPlotter/wwwroot/js/gl/glTiles.js';
import { expectActiveRoute, expectNoActiveRoute, mockRoute, openChart } from './routeScene.js';

// Shorter than what is left of the usual 60 s of silence that end a link.
const BACK = { timeout: 30_000, intervals: [100] };
// Shorter than what either engine leaves, without a resume, before it asks
// again for a chart whose server is away (GL's next probe is 30 s or more
// after the last) or whose requests hang (Leaflet's are dropped 75 s after a
// show).
const CHART_BACK = { timeout: 20_000, intervals: [100] };
// Longer than the requests of one view are apart on a busy machine, so a
// request this long after the last is a retry. GL's first ones come sooner and
// don't count; its probes, up to 60 s apart, do.
const RETRY_GAP_MS = 4_000;
// Between two levels, as after a pinch, and with the chart's deepest tiles
// (19): failing, they lower Leaflet's cap, which has to come back.
const ZOOM = 18.5;
const CHART_RGB = [0xc8, 0xd7, 0xe6];
// All chart, but for a seam a pixel wide between scaled tiles on Leaflet.
const BARE = 0.95;
// North of the fake scene (docker/fake-data scene.js), so only this spec's
// target is in view.
const VIEW = { latitude: 43.3, longitude: -7.6 };
const AWAY = { latitude: 43.3, longitude: -7.1 };
const AWAY_TOO = { latitude: 43.3, longitude: -7.3 };
// Clear of the edges of the chart's tiles, where WebKit draws a wider seam.
const BEFORE = { latitude: 43.3001, longitude: -7.6009 };
const AFTER = { latitude: 43.3001, longitude: -7.5989 };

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
 *  first at `hungAt`), and `retried` whether it refused a retry, not just a
 *  view's first requests. */
async function openFlatChart(page) {
    await page.setViewportSize({ width: 1280, height: 800 });
    await startAt(page, VIEW, ZOOM);
    await emulateVisibility(page);
    const server = { state: 'up', hanging: 0, hungAt: 0, retried: false };
    let refusedAt = Infinity;
    const png = (rgba) => ({ status: 200, contentType: 'image/png', body: solidPng(rgba),
        headers: { 'access-control-allow-origin': '*', 'cache-control': 'no-store' } });
    const [tile, clear] = [png(CHART_RGB), png([0, 0, 0, 0])];
    await page.route(/tile\.openstreetmap\.org\//, (route) => {
        if (server.state === 'down') {
            const now = performance.now();
            server.retried ||= now - refusedAt > RETRY_GAP_MS;
            refusedAt = now;
            return route.abort();
        }
        if (server.state === 'hangs') {
            if (server.hanging++ === 0) server.hungAt = performance.now();
            return undefined;
        }
        return route.fulfill(tile);
    });
    // Refused, Leaflet would draw broken-image frames over the chart.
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

async function expectNoErrors({ errors, assertBlazorErrorNotVisible }, browserName) {
    await assertBlazorErrorNotVisible();
    // WebKit logs the links the app itself closes while they connect.
    expect(errors.filter((e) => browserName !== 'webkit'
        || !e.includes('WebSocket is closed before the connection is established'))).toEqual([]);
}

test('after a resume the link and the AIS targets are live again, and a live link is kept', async ({ page, browserName }) => {
    test.setTimeout(120_000);
    const checks = collectErrors(page);
    // A link of before the sleep (the boot may open two, the second with
    // the login's token) carries nothing afterwards. Its network is silent,
    // not gone, so unless the app closes it, it would deliver again later.
    let link = 0;
    let deadUpTo = 0;
    const open = new Set();
    const timers = [];
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, (ws) => {
        const mine = ++link;
        const live = () => mine > deadUpTo;
        const server = ws.connectToServer();
        open.add(mine);
        ws.onClose(() => { open.delete(mine); server.close(); });
        ws.onMessage((m) => { if (live()) server.send(m); });
        server.onMessage((m) => { if (live()) ws.send(m); });
        const target = deadUpTo === 0 ? BEFORE : AFTER;
        timers.push(setInterval(() => {
            if (!live()) return;
            try {
                ws.send(JSON.stringify({
                    context: 'vessels.urn:mrn:imo:mmsi:211998877',
                    updates: [{ $source: 'a13', timestamp: new Date().toISOString(), values: [
                        { path: 'navigation.position', value: target },
                        { path: 'navigation.speedOverGround', value: 0 },
                        { path: 'navigation.courseOverGroundTrue', value: 0 },
                    ] }],
                }));
            } catch { /* closed */ }
        }, 500));
    });

    try {
        await openFlatChart(page);
        await expect.poll(() => bareChart(page, BEFORE, 12), { ...BACK, message: 'the target drawn before the sleep' })
            .toBeLessThan(0.9);
        expect(await bareChart(page, AFTER, 12)).toBeGreaterThan(BARE);

        await hide(page);
        deadUpTo = link;
        await show(page);
        await expect.poll(() => link, { ...BACK, message: 'a new link' }).toBe(deadUpTo + 1);
        await expect.poll(() => bareChart(page, AFTER, 12),
            { ...BACK, message: 'the target where it is now' }).toBeLessThan(0.9);
        expect(link, 'one new link').toBe(deadUpTo + 1);
        await expect.poll(() => [...open], 'the dead link closed').toEqual([deadUpTo + 1]);

        // The new link lives: the server answers for it after the next
        // resume, so it stays past the 2 s an answer has.
        await hide(page);
        await show(page);
        await page.waitForTimeout(4_000);
        expect(link, 'the live link kept').toBe(deadUpTo + 1);
        await expectNoErrors(checks, browserName);
    } finally {
        for (const t of timers) clearInterval(t);
    }
});

test('a link whose server never answers the connect is closed when it is given up', async ({ page }) => {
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
    try {
        await emulateVisibility(page);
        await page.addInitScript((port) => {
            window.WebSocket = class extends WebSocket {
                constructor(url, protocols) {
                    super(String(url).includes('/signalk/v1/stream') ? `ws://localhost:${port}/` : url, protocols);
                }
            };
        }, server.address().port);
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

test('after a resume the chart whose tiles failed or hung is drawn', async ({ page, browserName }) => {
    test.setTimeout(180_000);
    const checks = collectErrors(page);
    const server = await openFlatChart(page);

    // A view not loaded yet, asked for while its server is away. After a
    // retry just refused, only the resume brings GL's chart in time
    // (CHART_BACK).
    server.state = 'down';
    await centreOn(page, AWAY, ZOOM);
    await expect.poll(() => server.retried, { timeout: 95_000, intervals: [50], message: 'a retry' }).toBe(true);
    expect(await bareChart(page, AWAY, 40)).toBeLessThan(0.01);

    await hide(page);
    if (EXPECTED_ENGINE !== ENGINE.gl) {
        // Leaflet's next retry may come sooner. The network is not back at
        // the first show, so what that asks for hangs, and in time only
        // another show drops it (CHART_BACK).
        server.state = 'hangs';
        await show(page);
        await expect.poll(() => server.hanging, { message: 'asked again on the show' }).toBeGreaterThan(0);
        await hide(page);
    }
    server.state = 'up';
    await show(page);
    await expect.poll(() => bareChart(page, AWAY, 40),
        { ...CHART_BACK, message: 'the chart back' }).toBeGreaterThan(BARE);

    // Asked for the first time as the network goes: nothing has failed
    // yet when the page shows.
    server.state = 'hangs';
    server.hanging = 0;
    await centreOn(page, AWAY_TOO, ZOOM);
    let before = 0;
    await expect.poll(() => {
        const settled = server.hanging > 0 && server.hanging === before;
        before = server.hanging;
        return settled;
    }, { intervals: [500], message: 'the whole view asked for' }).toBe(true);
    expect(await bareChart(page, AWAY_TOO, 40)).toBeLessThan(0.01);
    await hide(page);
    server.state = 'up';
    await show(page);
    // GL drops a request itself FETCH_TIMEOUT_MS after it: only the resume
    // brings the chart before.
    const timeout = FETCH_TIMEOUT_MS - 2_000 - (performance.now() - server.hungAt);
    expect(timeout, 'time left to see the resume').toBeGreaterThan(0);
    await expect.poll(() => bareChart(page, AWAY_TOO, 40),
        { timeout, intervals: [100], message: 'the chart that hung' }).toBeGreaterThan(BARE);
    await expectNoErrors(checks, browserName);
});

test('a route activated during the sleep is drawn after a resume that replaced the link', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);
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
    // The scene's stream answers no query, as a dead link; the next one
    // reads the course again.
    await page.evaluate(() => window.__setHidden(false));
    await expectActiveRoute(page);
    await assertBlazorErrorNotVisible();
});
