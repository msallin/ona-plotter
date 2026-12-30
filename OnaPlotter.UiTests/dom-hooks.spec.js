// The DOM hook contract (README "DOM hooks"): what the chart marks, so the
// other specs need no class of it. The stream is stubbed: the own boat and one
// AIS target.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test dom-hooks.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import { drawnCamera, screenPointOf, stopFollowing, tapUntilOpen, waitForMapReady } from './helpers.js';
import { STREAM } from './serverModes.js';

/** Centre of the page's own map element, in client px. */
async function mapCentre(page, selector) {
    const box = await page.locator(selector).boundingBox();
    return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

/** Opens `route` and waits until its map is marked. */
async function openMap(page, route) {
    await page.goto(route);
    await waitForMapReady(page);
    await expect(page.locator('[data-ona-map]')).toHaveCount(1, { timeout: 30_000 });
}

const BOAT = { latitude: 43.2, longitude: -7.6 };
const TARGET = { latitude: 43.206, longitude: -7.592, name: 'SALTY BREEZE' };

/** Streams the own boat and one AIS target, both at rest, every second. */
async function streamScene(page) {
    const at = ({ latitude, longitude }) => [
        { path: 'navigation.position', value: { latitude, longitude } },
        { path: 'navigation.speedOverGround', value: 0 },
        { path: 'navigation.courseOverGroundTrue', value: 0 },
    ];
    await page.routeWebSocket(STREAM, (ws) => {
        const send = (context, values) => ws.send(JSON.stringify({
            context, updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
        }));
        const timer = setInterval(() => {
            send('vessels.self', at(BOAT));
            send('vessels.urn:mrn:imo:mmsi:211999990', [{ path: '', value: { name: TARGET.name, mmsi: '211999990' } }, ...at(TARGET)]);
        }, 1_000);
        ws.onClose(() => clearInterval(timer));
    });
}

test.describe('DOM hooks on the chart page', () => {
    test.beforeEach(async ({ page }) => {
        await streamScene(page);
        await openMap(page, 'map');
    });

    test('the page marks its map ready', async ({ page }) => {
        // waitForMapReady (openMap) waited for "1"; the value must stay.
        await expect(page.locator('#mapDiv[data-map-ready="1"]')).toHaveCount(1);
    });

    test('the topbar zoom buttons carry the zoom hooks and zoom the chart', async ({ page }) => {
        // The chart page's zoom buttons are the topbar's, outside the map.
        const zoomIn = page.locator('.top-row [data-ona-zoom-in]');
        await expect(zoomIn).toHaveCount(1);
        await expect(page.locator('.top-row [data-ona-zoom-out]')).toHaveCount(1);

        const { zoom: zoomBefore } = await drawnCamera(page);
        await zoomIn.click();
        await expect.poll(async () => (await drawnCamera(page)).zoom).toBeGreaterThan(zoomBefore);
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
            const c = await drawnCamera(page);
            return Math.abs(c.latitude - lat) < 1e-6 && Math.abs(c.longitude - lon) < 1e-6 && c.zoom === zoom;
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
        expect((await drawnCamera(page)).zoom).toBe(zoom);
    });

    test('the chart marks its container and the attribution', async ({ page }) => {
        await expect(page.locator('[data-ona-map]')).toHaveCount(1);
        // Not inside the container: the chart page keeps its controls in
        // the unrotated viewport around it, so they stay upright.
        const attribution = page.locator('[data-ona-attribution]');
        await expect(attribution).toHaveCount(1);
        // The built-in base map's credit, which ODbL requires on screen.
        await expect(attribution).toContainText('OpenStreetMap');
    });

    // A feature has no element of its own: a tap where the chart draws it
    // (screenPointOf) opens its popup (popups.spec.js covers more).
    test('a tap on the own boat opens the own-boat popup', async ({ page }) => {
        await tapUntilOpen(page, POPUP.ownBoat, () => BOAT);
        await expect(page.locator(popup(POPUP.ownBoat))).toContainText('Own boat');
    });

    test('a tap on an AIS target opens its popup', async ({ page }) => {
        await stopFollowing(page);
        await tapUntilOpen(page, POPUP.ais, () => TARGET);
        await expect(page.locator(`${popup(POPUP.ais)} .ais-popup-title`)).toHaveText(TARGET.name);
    });
});

test.describe('DOM hooks on the History page', () => {
    test('the page marks its map ready', async ({ page }) => {
        await openMap(page, 'history');
        await expect(page.locator('#historyMapDiv[data-map-ready="1"]')).toHaveCount(1);
    });

    test('the map marks its container, and its zoom-in button zooms it', async ({ page }) => {
        await openMap(page, 'history');
        const zoomIn = page.locator('[data-ona-map] [data-ona-zoom-in]');
        await expect(zoomIn).toHaveCount(1);
        await expect(page.locator('[data-ona-map] [data-ona-zoom-out]')).toHaveCount(1);

        const { zoom: zoomBefore } = await drawnCamera(page);
        await zoomIn.click();
        await expect.poll(async () => (await drawnCamera(page)).zoom).toBeGreaterThan(zoomBefore);
    });
});
