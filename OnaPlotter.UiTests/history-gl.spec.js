// Engine A (WebGL2) on the History page, chosen per boot with
// ?mapEngine=gl: the map mounts its canvas, draws the trip from a stubbed
// History API over fixture tiles, answers the engine-neutral test handle,
// survives a forced context loss and restore with the same picture, and
// never shows #blazor-error-ui. Headless Chromium gives WebGL2 through
// SwiftShader; the page says ?glSoftware=1 (the CI flag) so a browser that
// flags its rasteriser as a major performance caveat still gives one.
// Night mode on History is checked on the engine of the leg, Leaflet too.
//
//   BASE_URL=http://localhost:5282 npx playwright test history-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE, MAP_ENGINE } from './fixtures.js';
import { CORS_HEADERS, collectErrors } from './helpers.js';
import { STREAM, installPixelReader, solidPng } from './glPixels.js';

const GL = 'history?mapEngine=gl&glSoftware=1';
const TILE_RGB = [200, 204, 208];
// The tile in night mode: the GL engine's night chain, and within the
// tolerance also Leaflet's night layer (138, 72, 52).
const NIGHT_RGB = [141, 74, 50];

// A 3-hour passage with a dwell off Kiel, as signalk-parquet returns it.
function history() {
    const t0 = Date.parse('2026-12-19T08:00:00Z');
    const data = [];
    let lat = 54.36, lon = 10.16;
    for (let i = 0; i < 300; i++) {
        const dwell = i >= 120 && i < 180;
        if (!dwell) { lat += 0.0006 * Math.cos(i / 40); lon += 0.0011 * Math.sin(i / 55 + 0.6); }
        data.push([new Date(t0 + i * 30_000).toISOString(), [lon, lat], dwell ? 0.05 : 3.2, 8 + 6 * Math.sin(i / 17)]);
    }
    return {
        context: 'vessels.self',
        range: { from: new Date(t0).toISOString(), to: new Date(t0 + 300 * 30_000).toISOString() },
        values: [
            { path: 'navigation.position', method: 'first' },
            { path: 'navigation.speedOverGround', method: 'average' },
            { path: 'environment.depth.belowTransducer', method: 'average' },
        ],
        data,
    };
}

async function readCamera(page) {
    return page.evaluate(() => {
        const out = new Float64Array(4);
        window.__onaMap.cameraInto(out);
        return Array.from(out);
    });
}

// Counts the map's pixels (inside a margin that keeps the zoom buttons
// and attribution out) that show `tile` and those that show
// something drawn over it (the track, the markers).
async function census(page, canvas, tile = TILE_RGB) {
    const png = (await canvas.screenshot()).toString('base64');
    await installPixelReader(page);
    return page.evaluate(async ([b64, tile]) => {
        const { d, width, height } = await window.__onaSpecPixels.decode(b64);
        const m = 60;
        let tiles = 0, drawn = 0;
        for (let y = m; y < height - m; y++) {
            for (let x = m; x < width - m; x++) {
                const i = (y * width + x) * 4;
                const off = Math.max(Math.abs(d[i] - tile[0]), Math.abs(d[i + 1] - tile[1]), Math.abs(d[i + 2] - tile[2]));
                if (off <= 6) tiles++;
                else if (off >= 40) drawn++;
            }
        }
        return { tiles, drawn, total: (width - 2 * m) * (height - 2 * m) };
    }, [png, tile]);
}

/** The trip, the tiles and a silent stream, from no server. */
async function stubTrip(page) {
    const tile = solidPng(TILE_RGB);
    const seamark = solidPng([0, 0, 0, 0]);
    await page.routeWebSocket(STREAM, (ws) => { ws.onMessage(() => {}); });
    await page.route(/\/signalk\/v2\/api\/history\/values.*/, (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(history()) }));
    await page.route(/tile\.openstreetmap\.org\//, (route) =>
        route.fulfill({ status: 200, contentType: 'image/png', body: tile, headers: CORS_HEADERS }));
    await page.route(/tiles\.openseamap\.org\//, (route) =>
        route.fulfill({ status: 200, contentType: 'image/png', body: seamark, headers: CORS_HEADERS }));
}

test.describe('History on Engine A', () => {
    test.beforeEach(({ page }) => stubTrip(page));

    test('draws the trip on WebGL, answers the test handle and recovers a lost context', async ({ page, browserName }) => {
        chromiumOnly(browserName, 'a lost canvas goes blank only without the preserved buffer of fixtures.js');
        const errors = collectErrors(page);
        await page.goto(GL);

        const canvas = page.locator('#historyMapDiv canvas.ona-gl-canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        // The renderer's own element inside the page's is the map
        // container of the DOM hooks.
        await expect(page.locator('#historyMapDiv > [data-ona-map="gl"]')).toHaveCount(1);
        await expect(page.locator('#historyMapDiv')).not.toHaveAttribute('data-ona-map');
        await expect(page.locator('#historyMapDiv [data-ona-attribution]')).toContainText('OpenStreetMap');
        await expect(page.locator('#historyMapDiv [data-ona-zoom-in]')).toHaveCount(1);

        // The trip loads and the map frames it: the camera lands near Kiel
        // on a whole zoom level (Leaflet's fit step on this map).
        await expect.poll(async () => (await readCamera(page))[0], { timeout: 20_000 }).toBeGreaterThan(54.3);
        const [lat, lon, zoom, bearing] = await readCamera(page);
        expect(lat).toBeLessThan(54.6);
        expect(lon).toBeGreaterThan(10.1);
        expect(zoom).toBe(Math.floor(zoom));
        expect(bearing).toBe(0);

        // The tiles and the track are on screen: most of the view shows the
        // fixture tile, a few thousand pixels the track over it.
        await expect.poll(async () => (await census(page, canvas)).tiles, { timeout: 15_000 })
            .toBeGreaterThan(0);
        const before = await census(page, canvas);
        expect(before.tiles / before.total).toBeGreaterThan(0.5);
        expect(before.drawn).toBeGreaterThan(500);

        // A wheel notch zooms in about the pointer, one whole level.
        const box = await canvas.boundingBox();
        await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
        await page.mouse.wheel(0, -100);
        await expect.poll(async () => (await readCamera(page))[2], { timeout: 5_000 }).toBe(zoom + 1);
        await page.mouse.wheel(0, 100);
        await expect.poll(async () => (await readCamera(page))[2], { timeout: 5_000 }).toBe(zoom);
        await expect.poll(async () => (await census(page, canvas)).drawn, { timeout: 10_000 }).toBeGreaterThan(500);
        const settled = await census(page, canvas);

        // A forced context loss and restore: each completes on the
        // browser's event; the picture comes back the same, tiles and
        // track, and input moves it again.
        expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
        // A lost context draws nothing: the tiles go (the canvas shows the
        // page behind it).
        await expect.poll(async () => (await census(page, canvas)).tiles, { timeout: 5_000 }).toBeLessThan(settled.tiles / 10);
        expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
        await expect.poll(async () => (await census(page, canvas)).tiles, { timeout: 15_000 })
            .toBeGreaterThan(settled.tiles * 0.95);
        const after = await census(page, canvas);
        expect(Math.abs(after.drawn - settled.drawn)).toBeLessThan(settled.drawn * 0.05);
        expect((await readCamera(page))[2]).toBe(zoom);
        await page.mouse.wheel(0, 100);
        await expect.poll(async () => (await readCamera(page))[2], { timeout: 5_000 }).toBe(zoom - 1);

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });

    test('without ?mapEngine=gl the History page stays on Leaflet', async ({ page }) => {
        test.skip(MAP_ENGINE !== '', 'the leg picks the engine for every page');
        await page.goto('history');
        await expect(page.locator('#historyMapDiv[data-ona-map="leaflet"]')).toBeVisible({ timeout: 30_000 });
        await expect(page.locator('#historyMapDiv canvas.ona-gl-canvas')).toHaveCount(0);
    });
});

test('night mode dims the History tiles, from the start and when toggled', async ({ page }) => {
    await stubTrip(page);
    const errors = collectErrors(page);
    await page.addInitScript(() => localStorage.setItem('ona.nightMode.v1', 'true'));
    await page.goto('history');
    const map = page.locator(`[data-ona-map="${EXPECTED_ENGINE}"]`);
    const share = async (rgb) => {
        const seen = await census(page, map, rgb);
        return seen.tiles / seen.total;
    };

    await expect.poll(() => share(NIGHT_RGB), { timeout: 30_000 }).toBeGreaterThan(0.5);
    await page.locator('.topbar-night-btn').click();
    await expect.poll(() => share(TILE_RGB), { timeout: 10_000 }).toBeGreaterThan(0.5);
    await page.locator('.topbar-night-btn').click();
    await expect.poll(() => share(NIGHT_RGB), { timeout: 10_000 }).toBeGreaterThan(0.5);

    await errors.assertBlazorErrorNotVisible();
    expect(errors.errors).toEqual([]);
});
