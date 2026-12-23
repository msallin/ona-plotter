// The DOM hook contract (README "DOM hooks") on a live map: what every
// chart engine marks, so the other specs never name an engine's own
// classes. Needs the dev SignalK stack (scripts/dev-sk.sh): an own
// position and the fake AIS targets.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test dom-hooks.spec.js

import {
    test, expect, leafletOnly, feature, popup, FEATURE, POPUP, EXPECTED_ENGINE,
} from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, waitForMapReady, centreOn, screenPointOf, SK_URL, tapUntilOpen } from './helpers.js';
import { freshTargets, serverAtons, serverVessels } from './glPixels.js';

/** Page point at the centre of the first element `selector` matches that
 * a tap there reaches (not covered by a HUD card or another feature), or
 * null; with `near` ({ x, y }), only of the element nearest to it. A point,
 * not a locator: AIS markers glide between fixes, so Playwright's "element
 * is stable" wait on a click may never pass. */
async function firstTappablePoint(page, selector, near) {
    return page.evaluate(([sel, to]) => {
        let found = [...document.querySelectorAll(sel)];
        if (to !== null) {
            const away = el => {
                const r = el.getBoundingClientRect();
                return Math.hypot(r.x + r.width / 2 - to.x, r.y + r.height / 2 - to.y);
            };
            found = found.sort((a, b) => away(a) - away(b)).slice(0, 1);
        }
        for (const el of found) {
            const r = el.getBoundingClientRect();
            if (r.width === 0 || r.height === 0) continue;
            const x = r.x + r.width / 2;
            const y = r.y + r.height / 2;
            const hit = document.elementFromPoint(x, y);
            if (hit && el.contains(hit)) return { x, y };
        }
        return null;
    }, [selector, near]);
}

/** Taps the first uncovered element `selector` matches, or the one nearest
 * to `near`. */
async function tapFirst(page, selector, what, near = null) {
    let spot = null;
    await expect.poll(async () => (spot = await firstTappablePoint(page, selector, near)) !== null,
        { message: `${what} uncovered`, timeout: 20_000 }).toBe(true);
    await page.mouse.click(spot.x, spot.y);
}

/** The map's camera through the engine-neutral handle (mapTestHandle.js). */
function camera(page) {
    return page.evaluate(() => {
        const out = new Float64Array(4);
        window.__onaMap.cameraInto(out);
        return Array.from(out);
    });
}

/** Centre of the page's own map element, in client px. */
async function mapCentre(page, selector) {
    const box = await page.locator(selector).boundingBox();
    return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

/** Opens `route` and waits until its map is marked; the error checks of
 * the page come back for the test to assert. */
async function openMap(page, route) {
    const checks = collectErrors(page);
    await page.goto(route);
    await waitForMapReady(page);
    try {
        await expect(page.locator('[data-ona-map]')).toHaveCount(1, { timeout: 30_000 });
    } catch (e) {
        // A map that never came up: name the exception behind it.
        await checks.assertBlazorErrorNotVisible();
        throw e;
    }
    return checks;
}

/** Takes the chart off the boat, so the next fix does not pull it back. */
async function stopFollowing(page) {
    await page.locator('.map-controls .ctrl-btn', { hasText: 'Follow' }).first().click();
    await expect(page.locator('.map-controls .ctrl-btn', { hasText: 'Free' }).first()).toBeVisible();
}

// Close enough to tell the scene's vessels apart.
const TARGET_ZOOM = 13;

/** Of the AIS targets the chart shows, the one farthest from every other
 * mark: nothing is drawn over it, and in the middle of the view no alarm
 * banner or HUD card covers it either. */
async function clearestTarget(request) {
    const { self, targets } = await serverVessels(request, SK_URL);
    const shown = freshTargets(targets);
    expect(shown.length, 'AIS targets in the scene').toBeGreaterThan(0);
    const marks = [self, ...shown, ...await serverAtons(request, SK_URL)].filter(m => m !== null);
    const room = t => Math.min(...marks.filter(m => m !== t).map(m => Math.hypot(
        m.latitude - t.latitude, (m.longitude - t.longitude) * Math.cos(t.latitude * Math.PI / 180))));
    return [...shown].sort((a, b) => room(b) - room(a))[0];
}

async function expectNoErrors(checks) {
    await checks.assertBlazorErrorNotVisible();
    expect(checks.errors, 'console and page errors').toEqual([]);
}

test.describe('DOM hooks on the chart page', () => {
    let checks;

    test.beforeEach(async ({ page }) => {
        checks = await openMap(page, 'map');
    });

    test.afterEach(async () => {
        await expectNoErrors(checks);
    });

    test('the page marks its map ready and names the engine that booted', async ({ page }) => {
        // waitForMapReady (openMap) waited for "1"; the value must stay.
        await expect(page.locator(`#mapDiv[data-map-ready="1"][data-map-engine="${EXPECTED_ENGINE}"]`))
            .toHaveCount(1);
    });

    test('the topbar zoom buttons carry the zoom hooks and zoom the chart', async ({ page }) => {
        // The chart page's zoom buttons are the topbar's, outside the map.
        const zoomIn = page.locator('.top-row [data-ona-zoom-in]');
        await expect(zoomIn).toHaveCount(1);
        await expect(page.locator('.top-row [data-ona-zoom-out]')).toHaveCount(1);

        const [, , zoomBefore] = await camera(page);
        await zoomIn.click();
        await expect.poll(async () => (await camera(page))[2]).toBeGreaterThan(zoomBefore);
    });

    test('screenPointOf puts the camera centre at the middle of the map', async ({ page }) => {
        // One evaluate: the boat-following chart moves between two.
        const p = await page.evaluate(() => {
            const cam = new Float64Array(4);
            window.__onaMap.cameraInto(cam);
            return window.__onaMap.screenPointOf(cam[0], cam[1]);
        });
        const c = await mapCentre(page, '#mapDiv');
        expect(Math.abs(p.x - c.x), `x ${p.x} vs ${c.x}`).toBeLessThan(1);
        expect(Math.abs(p.y - c.y), `y ${p.y} vs ${c.y}`).toBeLessThan(1);
    });

    test('the handle moves the camera: setView, then panBy in screen axes', async ({ page }) => {
        await stopFollowing(page);

        const [lat, lon, zoom] = [43.21, -7.61, 13];
        await page.evaluate(([la, lo, z]) => window.__onaMap.setView(la, lo, z), [lat, lon, zoom]);
        await expect.poll(async () => {
            const [cLat, cLon, cZoom] = await camera(page);
            return Math.abs(cLat - lat) < 1e-6 && Math.abs(cLon - lon) < 1e-6 && cZoom === zoom;
        }, { message: 'camera at the view set' }).toBe(true);
        const c = await mapCentre(page, '#mapDiv');
        const p = await screenPointOf(page, { latitude: lat, longitude: lon });
        expect(Math.abs(p.x - c.x) < 1 && Math.abs(p.y - c.y) < 1, `${JSON.stringify(p)} at ${JSON.stringify(c)}`)
            .toBe(true);

        // The view moves 120 px right and 80 px down: the old centre is
        // drawn that far up and left of the middle.
        await page.evaluate(() => window.__onaMap.panBy(120, 80));
        await expect.poll(async () => {
            const q = await screenPointOf(page, { latitude: lat, longitude: lon });
            return Math.abs(q.x - (c.x - 120)) < 1 && Math.abs(q.y - (c.y - 80)) < 1;
        }, { message: 'old centre drawn up and left after panBy' }).toBe(true);
        expect((await camera(page))[2]).toBe(zoom);
    });

    test('the engine under test marks its container and the attribution', async ({ page }) => {
        // The value names the engine that booted, so a leg whose engine
        // fell back to Leaflet fails here instead of passing as Leaflet.
        await expect(page.locator(`[data-ona-map="${EXPECTED_ENGINE}"]`)).toHaveCount(1);
        // Not inside the container: the chart page keeps its controls in
        // the unrotated viewport around it, so they stay upright.
        const attribution = page.locator('[data-ona-attribution]');
        await expect(attribution).toHaveCount(1);
        // The built-in base map's credit, which ODbL requires on screen.
        await expect(attribution).toContainText('OpenStreetMap');
    });

    // Skipped as a block, before the hooks run: a canvas engine has no
    // element to tap until the handle answers feature queries.
    test.describe('features drawn as their own elements', () => {
        leafletOnly('finds the own boat and the AIS targets by their own elements');

        test('a tap on the own boat opens the own-boat popup', async ({ page }) => {
            await expect(page.locator(feature(FEATURE.ownBoat))).toHaveCount(1);
            await tapFirst(page, feature(FEATURE.ownBoat), 'the own boat');
            await expect(page.locator(popup(POPUP.ownBoat))).toBeVisible();
        });

        test('a tap on an AIS target opens its popup', async ({ page, request }) => {
            await stopFollowing(page);
            const target = await clearestTarget(request);
            await centreOn(page, target, TARGET_ZOOM);
            await tapFirst(page, feature(FEATURE.aisTarget), 'the AIS target', await mapCentre(page, '#mapDiv'));
            await expect(page.locator(popup(POPUP.ais))).toBeVisible();
            await expect(page.locator(`${popup(POPUP.ais)} .ais-popup-title`)).toHaveText(target.name);
        });
    });

    // A canvas engine draws its features without an element each: a tap
    // where the engine draws one (screenPointOf) opens its popup, which
    // carries the same data-ona-popup kind (popups-gl.spec.js covers more).
    test.describe('features drawn on a canvas', () => {
        test.skip(EXPECTED_ENGINE === ENGINE.leaflet, 'Leaflet draws its features as their own elements (above)');

        test('a tap on the own boat opens the own-boat popup', async ({ page, request }) => {
            await tapUntilOpen(page, POPUP.ownBoat, async () => (await serverVessels(request, SK_URL)).self);
            await expect(page.locator(popup(POPUP.ownBoat))).toContainText('Own boat');
        });

        test('a tap on an AIS target opens its popup', async ({ page, request }) => {
            await stopFollowing(page);
            const { id, name } = await clearestTarget(request);
            await tapUntilOpen(page, POPUP.ais,
                async () => (await serverVessels(request, SK_URL)).targets.find(t => t.id === id), { zoom: TARGET_ZOOM });
            await expect(page.locator(`${popup(POPUP.ais)} .ais-popup-title`)).toHaveText(name);
        });
    });
});

test.describe('DOM hooks on the History page', () => {
    test('the page marks its map ready and names the engine that booted', async ({ page }) => {
        const checks = await openMap(page, 'history');
        await expect(page.locator(`#historyMapDiv[data-map-ready="1"][data-map-engine="${EXPECTED_ENGINE}"]`))
            .toHaveCount(1);
        await expectNoErrors(checks);
    });

    test('the map marks its container, and its zoom-in button zooms it', async ({ page }) => {
        const checks = await openMap(page, 'history');
        const zoomIn = page.locator('[data-ona-map] [data-ona-zoom-in]');
        await expect(zoomIn).toHaveCount(1);
        await expect(page.locator('[data-ona-map] [data-ona-zoom-out]')).toHaveCount(1);

        const [, , zoomBefore] = await camera(page);
        await zoomIn.click();
        await expect.poll(async () => (await camera(page))[2]).toBeGreaterThan(zoomBefore);
        await expectNoErrors(checks);
    });
});
