// GPU context loss on Engine A's chart (WebGL2, ?mapEngine=gl), the gate's
// "context loss" and "MOB" behaviours (plan 3.6.5): with the dev Signal K
// stack's fake data, a MOB waypoint and an anchor watch,
//   - a lost context shows the relative-plot fallback over the chart, the
//     MOB in its legend, and leaves the alarm banner on top, taking a press;
//   - loseContext() then restoreContext() ten times over, and a burst of
//     three where each loss follows as soon as the fallback has gone, bring
//     the chart, the own vessel, the AIS targets, the AtoNs, the anchor watch's
//     pin and the MOB pin with its label back within 2 s of the restore,
//     the watch stays armed on the page, and nothing reaches the console or
//     the error UI;
//   - the active route is back too (a scene of its own, without a server).
// The canvas has no per-feature DOM, so the spec reads the pixels
// (glPixels.js) where the server and the spec put things.
//
// The built-in OSM chart is served one flat colour (the chart check is that
// colour filling the canvas), OpenSeaMap is refused. The waypoints are this
// spec's own (one active MOB) and the server's course is kept off the page;
// the stream is the server's without its waypoints and course, with the MOB
// alarm and an anchor watch round the scene centre added to it every
// second.
//
//   MAP_ENGINE=gl BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test context-loss-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { CORS_HEADERS, collectErrors, waitForMapReady } from './helpers.js';
import {
    CANVAS_ONLY, STREAM, centreOn, drawnAround, drawnCamera, freshTargets, loseAndRestoreContext, relayStream, serverAtons, serverVessels, solidPng,
    startAt, withoutRadar, withoutServerCourse,
} from './glPixels.js';
import { expectActiveRoute, mockRoute, openChart } from './routeScene.js';

const SK_URL = process.env.SK_URL ?? 'http://localhost:3000';
const ZOOM = 14;
const EDGE = 16;
const BOX = 10;
const CYCLES = 10;
// The gate: every layer back within 2 s of a restore.
const BACK_WITHIN_MS = 2_000;
const CHART_RGB = [0xc8, 0xd7, 0xe6];
const MOB_ID = 'f4b-mob';
// Clear of the fake scene's marks, targets and circle (docker/fake-data
// scene.js: offsets from its centre).
const MOB_OFFSET = { latitude: -0.012, longitude: 0.024 };
// An AIS target of the spec's own, held still in view and clear of the rest:
// the scene's own targets drift off this view for as long as the stack
// runs.
const AIS_ID = 'urn:mrn:imo:mmsi:211999990';
const AIS_OFFSET = { latitude: 0.012, longitude: -0.024 };

const apart = (a, b) => Math.hypot(a.latitude - b.latitude, a.longitude - b.longitude);

test.describe('context loss on Engine A', () => {
    test('the fallback stands in, and ten losses bring every layer back within 2 s', async ({ page, request, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet has no GPU context');
        chromiumOnly(browserName, 'WebKit draws in software here, too slow for the 2 s');
        // The atons tier is subscribed at a 60 s period, and a look at every
        // layer takes over 10 s on a loaded machine. Past the limit the page
        // loses its routes, so the chart tiles, and that reads as a layer
        // that did not come back.
        test.setTimeout(600_000);
        const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
        await page.setViewportSize({ width: 1280, height: 800 });

        const marks = await serverAtons(request, SK_URL);
        expect(marks.length).toBeGreaterThanOrEqual(4);
        // The scene's targets are looked at too, those still in view: on a
        // stack that has run for long none is, and the spec's own stands in.
        expect(freshTargets((await serverVessels(request, SK_URL)).targets).length).toBeGreaterThanOrEqual(5);
        const centre = {
            latitude: marks.reduce((s, m) => s + m.latitude, 0) / marks.length,
            longitude: marks.reduce((s, m) => s + m.longitude, 0) / marks.length,
        };
        const mob = { latitude: centre.latitude + MOB_OFFSET.latitude, longitude: centre.longitude + MOB_OFFSET.longitude };
        const ais = { latitude: centre.latitude + AIS_OFFSET.latitude, longitude: centre.longitude + AIS_OFFSET.longitude };
        const raisedAt = new Date(Date.now() - 90_000).toISOString();

        const tile = solidPng(CHART_RGB);
        await page.route(/tile\.openstreetmap\.org\//, (route) =>
            route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: tile }));
        // No radar returns among the features read (glPixels.withoutRadar).
        await withoutRadar(page);
        await page.route(/tiles\.openseamap\.org\//, (route) => route.abort());
        await withoutServerCourse(page);
        const waypoints = {
            [MOB_ID]: {
                name: 'MOB',
                timestamp: raisedAt,
                feature: {
                    type: 'Feature',
                    geometry: { type: 'Point', coordinates: [mob.longitude, mob.latitude] },
                    properties: { isMob: true, isActive: true, mobAlarmId: MOB_ID },
                },
            },
        };
        await page.route(/\/signalk\/v2\/api\/resources\/waypoints(\?.*)?$/, (route) => {
            if (route.request().method() !== 'GET') return route.fallback();
            return route.fulfill({ status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: JSON.stringify(waypoints) });
        });
        // North up on the scene, not following: a following camera would
        // ride the boat's circle and take the spec's target out of view.
        await startAt(page, centre, ZOOM);
        // The server's stream, plus the MOB alarm, an anchor watch round
        // the scene centre and the spec's AIS target every second.
        const extra = () => JSON.stringify({
            context: 'vessels.self',
            updates: [{ $source: 'f4b', timestamp: new Date().toISOString(), values: [
                { path: `notifications.mob.${MOB_ID}`,
                    value: { state: 'emergency', method: ['visual', 'sound'], message: 'Man overboard' } },
                { path: 'navigation.anchor.position', value: centre },
                { path: 'navigation.anchor.maxRadius', value: 2500 },
            ] }],
        });
        const target = () => JSON.stringify({
            context: `vessels.${AIS_ID}`,
            updates: [{ $source: 'f4b', timestamp: new Date().toISOString(), values: [
                { path: '', value: { name: 'F4B STILL', mmsi: '211999990' } },
                { path: 'navigation.position', value: ais },
                { path: 'navigation.speedOverGround', value: 0 },
                { path: 'navigation.courseOverGroundTrue', value: 0 },
            ] }],
        });
        const timers = [];
        await page.routeWebSocket(STREAM, (ws) => {
            relayStream(ws);
            timers.push(setInterval(() => {
                try {
                    ws.send(extra());
                    ws.send(target());
                } catch { /* closed */ }
            }, 1_000));
        });

        try {
            await page.goto('map');
            await waitForMapReady(page);
            const canvas = page.locator('#mapDiv canvas.ona-gl-canvas');
            await expect(canvas).toBeVisible({ timeout: 30_000 });
            await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding', { timeout: 30_000 });
            await expect(page.locator('.alarm-banner').first()).toBeVisible({ timeout: 30_000 });
            const fallback = page.locator('[data-ona-relative-plot]');
            await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden');

            await centreOn(page, centre, ZOOM);
            const mobRgb = await page.evaluate(() => {
                const probe = document.createElement('div');
                probe.style.color = 'var(--map-mob)';
                document.body.append(probe);
                const rgb = getComputedStyle(probe).color.match(/\d+/g).slice(0, 3).map(Number);
                probe.remove();
                return rgb;
            });
            const mobHex = `#${mobRgb.map((v) => v.toString(16).padStart(2, '0')).join('')}`;

            // One context loss with the page's chrome showing: the fallback
            // covers the chart, names the MOB, and the alarm banner stays on
            // top and takes a press (the hold that dismisses a danger alarm
            // starts; it is let go long before it would dismiss).
            expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
            await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'shown', { timeout: 500 });
            await expect(page.locator('.map-container')).toHaveClass(/chart-engine-lost/);
            await expect(fallback.locator('.relative-plot-mob').first()).toContainText('MOB', { timeout: 5_000 });
            const hold = page.locator('.alarm-body-hold').first();
            await expect(hold).toBeVisible();
            const box = await hold.boundingBox();
            const onTop = await hold.evaluate((el) => {
                const r = el.getBoundingClientRect();
                return el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
            });
            expect(onTop).toBe(true);
            await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
            await page.mouse.down();
            await expect(hold).toHaveClass(/alarm-holding/, { timeout: 1_000 });
            await page.mouse.up();
            await expect(hold).not.toHaveClass(/alarm-holding/);
            expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
            await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden', { timeout: 5_000 });
            await expect(page.locator('.map-container')).not.toHaveClass(/chart-engine-lost/);

            // Only the canvas from here: the chrome over it is not the chart.
            await page.addStyleTag({ content: CANVAS_ONLY });

            // One look at the canvas: its screenshot and the camera it drew.
            const capture = async () => ({ shot: await canvas.screenshot({ scale: 'css' }), cam: await drawnCamera(page) });

            // Which layers `look` lacks, by name, for the vessels where
            // `scene` saw them (a fix moves the boat well under a pixel in
            // the 2 s a check covers).
            const missing = async (scene, { shot, cam }) => {
                // The spec's own target first: it is always in view.
                const own = scene.self;
                const others = [ais, ...freshTargets(scene.targets)];
                const degPerPx = 360 / (256 * 2 ** cam.zoom);
                // The MOB's label round its pin, wherever the placer put it.
                const around = [[48, 0], [-48, 0], [0, 26], [0, -26], [48, 26], [-48, 26], [48, -26], [-48, -26]];
                const label = around.map(([dx, dy]) => ({
                    latitude: mob.latitude - dy * degPerPx * Math.cos(mob.latitude * Math.PI / 180),
                    longitude: mob.longitude + dx * degPerPx,
                }));
                const points = [own, { ...mob, color: mobHex, tolerance: 40 }, centre, ...label, ...others, ...marks];
                const seen = await drawnAround(page, canvas, { latitude: cam.latitude, longitude: cam.longitude },
                    points, cam.zoom, BOX, EDGE, shot);
                const out = [];
                // The chart: the flat tile fills most of the canvas
                // (drawnAround put the reader on the page).
                const fill = await page.evaluate(async ([b64, rgb]) => {
                    const { d } = await window.__onaSpecPixels.decode(b64);
                    let n = 0, total = 0;
                    for (let i = 0; i < d.length; i += 64, total++) {
                        if (Math.abs(d[i] - rgb[0]) <= 6 && Math.abs(d[i + 1] - rgb[1]) <= 6 && Math.abs(d[i + 2] - rgb[2]) <= 6) n++;
                    }
                    return n / total;
                }, [shot.toString('base64'), CHART_RGB]);
                if (fill < 0.5) out.push(`chart (${fill.toFixed(2)} of the canvas)`);
                const [ownSeen, mobSeen, anchorSeen, ...rest] = seen;
                if (!anchorSeen.inside || anchorSeen.drawn < 30) out.push('anchor pin');
                if (!ownSeen.inside || ownSeen.drawn < 30) out.push('own vessel');
                if (!mobSeen.inside || mobSeen.colored < 8) out.push('MOB pin');
                const labelSeen = rest.splice(0, label.length);
                if (labelSeen.reduce((sum, p) => sum + p.drawn, 0) < 40) out.push('MOB label');
                const aisSeen = rest.splice(0, others.length);
                const markSeen = rest;
                // A target or mark is told apart where nothing else is near
                // it; every one of those in view must be drawn.
                const busy = [own, mob, centre, ...label];
                const lone = (p, list, i) => busy.concat(list.filter((_, j) => j !== i)).every((b) => apart(b, p) > 0.004);
                const all = [...others, ...marks];
                const aisLone = aisSeen.filter((p, i) => p.inside && lone(others[i], all, i));
                if (aisLone.length === 0) out.push('AIS (none in view clear of the rest)');
                else if (aisLone.some((p) => p.drawn < 30)) out.push(`AIS targets (${aisLone.filter((p) => p.drawn < 30).length} of ${aisLone.length})`);
                const marksLone = markSeen.filter((p, i) => p.inside && lone(marks[i], all, others.length + i));
                if (marksLone.length < 3) out.push('AtoNs (fewer than 3 in view clear of the rest)');
                else if (marksLone.some((p) => p.drawn < 30)) out.push(`AtoNs (${marksLone.filter((p) => p.drawn < 30).length} of ${marksLone.length})`);
                return out;
            };

            // Every layer back within 2 s of `restoredAt`: the screenshots
            // are taken back to back from the restore, each stamped with
            // when it was taken, and read afterwards, so the time a check
            // takes on a software rasteriser is not counted. Then, for the
            // message, a look until everything is there.
            const backWithin2s = async (scene, restoredAt, what) => {
                const looks = [];
                while (Date.now() - restoredAt <= BACK_WITHIN_MS) {
                    const takenAt = Date.now();
                    looks.push({ takenAt, ...await capture() });
                }
                let last = ['not known: no look at the canvas was taken in time'];
                for (const look of looks) {
                    if (look.takenAt - restoredAt > BACK_WITHIN_MS) break;
                    last = await missing(scene, look);
                    if (last.length === 0) return;
                }
                await expect.poll(async () => missing(scene, await capture()), {
                    timeout: 10_000, message: `${what}: every layer back (within 2 s it lacked ${JSON.stringify(last)})`,
                }).toEqual([]);
                throw new Error(`${what}: every layer came back, but not within 2 s (it lacked ${JSON.stringify(last)})`);
            };

            // Everything is there before the first loss (the AtoNs arrive
            // within their 60 s tier).
            await expect.poll(async () => missing(await serverVessels(request, SK_URL), await capture()),
                { timeout: 120_000, message: 'every layer drawn before the losses' }).toEqual([]);

            for (let cycle = 1; cycle <= CYCLES; cycle++) {
                const scene = await serverVessels(request, SK_URL);
                expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
                await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'shown', { timeout: 500 });
                const restoredAt = Date.now();
                expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
                await backWithin2s(scene, restoredAt, `restore ${cycle}`);
                await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden');
            }

            // A burst: each loss comes as soon as the fallback of the one
            // before has gone, with no wait for the layers. The last restore
            // brings every one of them back within 2 s all the same.
            const scene = await serverVessels(request, SK_URL);
            let restoredAt = 0;
            for (let i = 0; i < 3; i++) {
                expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
                await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'shown', { timeout: 500 });
                restoredAt = Date.now();
                expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
                // The last restore's 2 s are for the looks at the canvas.
                if (i < 2) await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden', { timeout: BACK_WITHIN_MS });
            }
            await backWithin2s(scene, restoredAt, 'the burst');
            await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden');
            await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');

            await assertBlazorErrorNotVisible();
            expect(errors).toEqual([]);
        } finally {
            for (const t of timers) clearInterval(t);
        }
    });

    test('the active route is back after a loss', async ({ page, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet has no GPU context');
        chromiumOnly(browserName, SHORT_GL_RUN);
        const { assertBlazorErrorNotVisible } = collectErrors(page);
        await mockRoute(page);
        await openChart(page);
        await expectActiveRoute(page);

        await loseAndRestoreContext(page);
        await expectActiveRoute(page);
        await assertBlazorErrorNotVisible();
    });
});
