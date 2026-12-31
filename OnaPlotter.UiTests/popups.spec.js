// Popups on the chart: the canvas has no element per feature, so the spec
// finds a feature by where the chart draws it (window.__onaMap.screenPointOf,
// README "DOM hooks") and taps there. A tap on an AIS target of the dev Signal
// K stack's fake-data scene opens its popup ([data-ona-popup]) with its name
// and figures, placed over the target; the popup follows the camera; a tap on
// open chart closes it. An AtoN's popup, from a stream of the test's own,
// closes on a second tap on the mark and on Escape (in the popup or on the
// page). Nothing shows #blazor-error-ui.
//
//   BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test popups.spec.js --project chromium

import { test, expect, chromiumOnly, popup, POPUP, SHORT_RUN } from './fixtures.js';
import {
    waitForMapReady, scene, screenPointOf, onCanvas, tapUntilOpen, blockBaseTiles, stopFollowing, centreOn, controllableStream,
    expectTouchTargets, mockWeatherAbsent, serveResources,
} from './helpers.js';
import { startAt } from './chartPixels.js';
import { STREAM } from './serverModes.js';

const ZOOM = 15;
// PopupPlacement.TipPx plus the marker gap: the tip's point over the anchor.
const TIP_PX = 14;

/** The popup's box (without its tip) in client px. */
const boxOf = (page, kind) => page.locator(popup(kind)).evaluate((el) => {
    const r = el.getBoundingClientRect();
    const side = (el.getAttribute('data-ona-side') ?? '').split(' ');
    return { x: r.x, y: r.y, w: r.width, h: r.height, below: side.includes('below') };
});

test.describe('Popups on the chart', () => {
    test.use({ server: 'live' });

    test.beforeEach(async ({ browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
    });

    test('a tap on an AIS target opens its popup over it, the popup follows the camera, a tap on open chart closes it',
        async ({ page, request }) => {
            test.setTimeout(180_000);
            await blockBaseTiles(page);
            await page.goto('map');
            await waitForMapReady(page);
            // Free, so the boat's next fix does not pull the view back.
            await stopFollowing(page);

            const start = await scene(request);
            expect(start.targets.length).toBeGreaterThanOrEqual(1);
            // The target nearest the boat: the one the chart has longest.
            const near = (t) => Math.hypot(t.latitude - start.self.latitude, t.longitude - start.self.longitude);
            const target = [...start.targets].sort((a, b) => near(a) - near(b))[0];

            const nowAt = async () => (await scene(request)).targets.find((t) => t.id === target.id) ?? target;
            await tapUntilOpen(page, POPUP.ais, nowAt, { zoom: ZOOM });

            const ais = page.locator(popup(POPUP.ais));
            // The name comes with the static data, which a target repeats every
            // 60 s: a stack that has just started may not have it yet.
            let name = null;
            await expect.poll(async () => (name = (await nowAt()).name),
                { message: 'the target has a name on the server', timeout: 90_000 }).toBeTruthy();
            await expect(ais.locator('.ais-popup-title')).toHaveText(name);
            await expect(ais.locator('.popup-table')).toContainText('SOG');
            // Over its target: centred on it (unless the edge holds it), the
            // tip's point on it, once placed at the size it settled to (the
            // flag image comes in after the first render), the chart panned
            // for it where the HUD left no room.
            let box = null;
            await expect.poll(async () => {
                const at = await screenPointOf(page, await nowAt());
                box = await boxOf(page, POPUP.ais);
                const tipY = box.below ? box.y - TIP_PX : box.y + box.h + TIP_PX;
                return Math.abs(box.x + box.w / 2 - at.x) < 4 && Math.abs(tipY - at.y) < 6;
            }, { message: 'the popup over its target' }).toBe(true);

            // The camera moves 80 px left and 40 px up (away from the top
            // band the auto-pan may have left it against): the popup moves the
            // other way with its target.
            await page.evaluate(() => window.__onaMap.panBy(-80, -40));
            await expect.poll(async () => {
                const moved = await boxOf(page, POPUP.ais);
                return Math.abs(moved.x - (box.x + 80)) < 6 && Math.abs(moved.y - (box.y + 40)) < 6;
            }, { message: 'the popup followed the pan' }).toBe(true);

            // A tap on open chart: a point the canvas takes, far from every
            // feature the server reports.
            const all = await scene(request);
            const features = [all.self, ...all.targets, ...all.atons];
            const map = await page.locator('#mapDiv').boundingBox();
            const marks = await Promise.all(features.map((f) => screenPointOf(page, f)));
            const popupBox = await boxOf(page, POPUP.ais);
            let empty = null;
            for (let gy = 0.2; gy <= 0.8 && !empty; gy += 0.1) {
                for (let gx = 0.1; gx <= 0.9 && !empty; gx += 0.1) {
                    const p = { x: map.x + map.width * gx, y: map.y + map.height * gy };
                    const clearOfPopup = p.x < popupBox.x - 20 || p.x > popupBox.x + popupBox.w + 20
                        || p.y < popupBox.y - 40 || p.y > popupBox.y + popupBox.h + 40;
                    if (clearOfPopup && marks.every((m) => Math.hypot(m.x - p.x, m.y - p.y) > 90)
                        && await onCanvas(page, p.x, p.y)) empty = p;
                }
            }
            expect(empty, 'an empty chart point').not.toBeNull();
            await page.mouse.click(empty.x, empty.y);
            await expect(page.locator(popup(POPUP.ais))).toHaveCount(0);
        });
});

// An AtoN the test sends itself.
test.describe('AtoN popup', () => {
    const aton = { name: 'NORTH ROCK', latitude: 43.215, longitude: -7.6 };

    test('a tap on an AtoN opens its popup with its name; a second tap and Escape close it', async ({ page }) => {
        test.setTimeout(120_000);
        await blockBaseTiles(page);
        await page.routeWebSocket(STREAM, (ws) => {
            ws.onMessage(() => { /* ignore subscribe messages */ });
            ws.send(JSON.stringify({
                context: 'atons.urn:mrn:imo:mmsi:992111001',
                updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: [
                    { path: '', value: { name: aton.name, mmsi: '992111001' } },
                    { path: 'navigation.position', value: { latitude: aton.latitude, longitude: aton.longitude } },
                    { path: 'atonType', value: { id: 9, name: 'Cardinal Mark N' } },
                ] }],
            }));
        });
        await startAt(page, aton, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);

        const open = () => tapUntilOpen(page, POPUP.aton, () => aton, { zoom: ZOOM });
        await open();
        const box = page.locator(popup(POPUP.aton));
        await expect(box.locator('.aton-popup strong')).toHaveText(aton.name);
        await expect(box.locator('.ona-popup-close-button')).toHaveAttribute('aria-label', 'Close popup');

        // The mark again: its popup closes.
        const mark = await screenPointOf(page, aton);
        await page.mouse.click(mark.x, mark.y);
        await expect(box).toHaveCount(0);

        // Escape with the focus in the popup, then on the page.
        await open();
        await box.locator('.ona-popup-close-button').focus();
        await page.keyboard.press('Escape');
        await expect(box).toHaveCount(0);
        await open();
        await page.keyboard.press('Escape');
        await expect(box).toHaveCount(0);
    });
});

// A note and a MOB of a stubbed server, on a touch screen.
test.describe('Popup controls on a touch screen', () => {
    test.use({ viewport: { width: 1180, height: 820 }, hasTouch: true });

    const boat = { latitude: 43.2, longitude: -7.6 };
    const noteAt = { latitude: 43.1975, longitude: -7.602 };
    const mobAt = { latitude: 43.2015, longitude: -7.597 };
    const mob = {
        name: 'MOB', createdAt: '2026-01-01T12:00:00Z',
        feature: {
            type: 'Feature', properties: { isMob: true, isActive: true },
            geometry: { type: 'Point', coordinates: [mobAt.longitude, mobAt.latitude] },
        },
    };

    test.beforeEach(async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        test.setTimeout(120_000);
        await blockBaseTiles(page);
        await serveResources(page, {
            notes: { rock: { title: 'Rock', description: 'Dries at low water; keep well to the south of it. '.repeat(3), position: noteAt } },
            waypoints: { mob },
        });
        await mockWeatherAbsent(page);
        await controllableStream(page, [{ path: 'navigation.position', value: boat }]);
        await startAt(page, boat, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, boat, ZOOM);
    });

    // A note's pin stands above its position, a MOB's mark is centred on it.
    const marks = [[POPUP.note, { ...noteAt, latitude: noteAt.latitude + 0.0004 }], [POPUP.mob, mobAt]];

    for (const [kind, onMark] of marks) {
        test(`every control of a ${kind} popup takes a finger, the cross beside the content, on a phone too`, async ({ page }) => {
            await tapUntilOpen(page, kind, () => onMark);
            await expectFingerSizedPopup(page, kind);
            await page.setViewportSize({ width: 360, height: 740 });
            expect((await page.locator(popup(kind)).boundingBox()).width, 'wider than a phone').toBeLessThanOrEqual(360);
        });
    }
});

test.describe('AIS popup on a touch screen', () => {
    test.use({ server: 'live', viewport: { width: 1180, height: 820 }, hasTouch: true });

    test('every link takes a finger', async ({ page, request, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        test.setTimeout(180_000);
        await blockBaseTiles(page);
        await page.goto('map');
        await waitForMapReady(page);
        await stopFollowing(page);
        const { targets: [target] } = await scene(request);
        const nowAt = async () => (await scene(request)).targets.find((t) => t.id === target.id) ?? target;
        await tapUntilOpen(page, POPUP.ais, nowAt, { zoom: ZOOM });

        await expectFingerSizedPopup(page, POPUP.ais);
    });
});

/** Every button and link of the open popup is touch sized and its cross,
 * if it has one, stands beside the content. */
async function expectFingerSizedPopup(page, kind) {
    await expectTouchTargets(page, `${popup(kind)} a, ${popup(kind)} button`);
    const gap = await page.locator(popup(kind)).evaluate((el) => {
        const cross = el.querySelector(':scope > .ona-popup-close-button')?.getBoundingClientRect();
        return cross ? cross.left - el.querySelector('.ona-popup-content').getBoundingClientRect().right : 0;
    });
    expect(gap, 'content under the cross').toBeGreaterThanOrEqual(-0.5);
}
