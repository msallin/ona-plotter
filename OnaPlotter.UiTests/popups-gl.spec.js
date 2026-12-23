// Popups on Engine A's chart (WebGL2, ?mapEngine=gl): the canvas has no
// element per feature, so the spec finds a feature by where the engine draws
// it (window.__onaMap.screenPointOf, README "DOM hooks") and taps there.
// With the dev Signal K stack's fake-data scene, a tap on an AIS target and
// on an AtoN opens that feature's popup ([data-ona-popup]) with the Leaflet
// popup's content, placed over the feature; the popup follows the camera;
// a tap on open chart, a second tap on the mark and Escape (in the popup or
// on the page) close it; nothing shows #blazor-error-ui.
//
//   MAP_ENGINE=gl BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test popups-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE, popup, POPUP, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import {
    collectErrors, waitForMapReady, scene, screenPointOf, onCanvas, tapUntilOpen,
} from './helpers.js';

const ZOOM = 15;
// PopupPlacement.TipPx plus the marker gap: the tip's point over the anchor.
const TIP_PX = 14;

/** The popup's box (without its tip) in client px. */
const boxOf = (page, kind) => page.locator(popup(kind)).evaluate((el) => {
    const r = el.getBoundingClientRect();
    const side = (el.getAttribute('data-ona-side') ?? '').split(' ');
    return { x: r.x, y: r.y, w: r.width, h: r.height, below: side.includes('below') };
});

test.describe('Popups on Engine A', () => {
    test.beforeEach(async ({ browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet popups are dom-hooks.spec.js\'s');
        chromiumOnly(browserName, SHORT_GL_RUN);
    });

    test('a tap on an AIS target opens its popup over it, the popup follows the camera, a tap on open chart closes it',
        async ({ page, request }) => {
            test.setTimeout(180_000);
            const errors = collectErrors(page);
            await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, (route) => route.abort());
            await page.goto('map');
            await waitForMapReady(page);
            // Free, so the boat's next fix does not pull the view back.
            await page.locator('.map-controls .ctrl-btn', { hasText: 'Follow' }).first().click();
            await expect(page.locator('.map-controls .ctrl-btn', { hasText: 'Free' }).first()).toBeVisible();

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
            await expect(ais.locator('.ais-popup-table')).toContainText('SOG');
            // Over its target: centred on it (unless the edge holds it), the
            // tip's point on it, once placed at the size it settled to (the
            // flag image comes in after the first render), the chart panned
            // for it where the HUD left no room (Leaflet's autoPan).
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

            await errors.assertBlazorErrorNotVisible();
            expect(errors.errors).toEqual([]);
        });

    test('a tap on an AtoN opens its popup with its name; a second tap and Escape close it', async ({ page, request }) => {
        test.setTimeout(240_000);
        const errors = collectErrors(page);
        await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, (route) => route.abort());
        await page.goto('map');
        await waitForMapReady(page);
        await page.locator('.map-controls .ctrl-btn', { hasText: 'Follow' }).first().click();
        await expect(page.locator('.map-controls .ctrl-btn', { hasText: 'Free' }).first()).toBeVisible();

        // The atons tier is subscribed at a 60 s period: wait for the first.
        let aton = null;
        await expect.poll(async () => (aton = (await scene(request)).atons[0] ?? null) !== null,
            { timeout: 90_000, message: 'an AtoN on the server' }).toBe(true);

        const open = () => tapUntilOpen(page, POPUP.aton, () => aton, { zoom: ZOOM, timeout: 90_000 });
        await open();
        const box = page.locator(popup(POPUP.aton));
        expect(aton.name, 'the AtoN has a name on the server').toBeTruthy();
        await expect(box.locator('.aton-popup strong')).toHaveText(aton.name);
        await expect(box.locator('.ona-popup-close-button')).toHaveAttribute('aria-label', 'Close popup');

        // The mark again: its popup closes, as a Leaflet marker's does.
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

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
