// The History page's map: it mounts its canvas, draws the trip from a stubbed
// History API over fixture tiles of the vector base map, with a raster map in
// its place until the vector address is known, answers the test handle,
// survives a forced context loss and restore with the same picture, and never
// shows #blazor-error-ui. Night mode on History is checked too.
//
//   BASE_URL=http://localhost:5282 npx playwright test history.spec.js --project chromium

import { test, expect, chromiumOnly } from './fixtures.js';
import { CORS_HEADERS, controllableStream, drawnCamera } from './helpers.js';
import { STREAM, installPixelReader, solidPng } from './chartPixels.js';
import { waterTile } from './vectorTile.js';

// The water of the vector map's light look.
const TILE_RGB = [193, 212, 222];
const TEMPLATE = 'https://tiles.openfreemap.org/planet/test_build/{z}/{x}/{y}.pbf';
// The same water in night mode.
const NIGHT_RGB = [16, 8, 6];
// The raster map that stands in.
const RASTER_RGB = [60, 200, 90];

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

/** The trip, the tiles and a silent stream, from no server. The vector map's
 *  address is answered once `address` settles. */
async function stubTrip(page, address) {
    const tile = waterTile();
    const raster = solidPng([...RASTER_RGB, 255]);
    const seamark = solidPng([0, 0, 0, 0]);
    await page.routeWebSocket(STREAM, (ws) => { ws.onMessage(() => {}); });
    // The base map has the colours of the theme.
    await page.addInitScript(() => localStorage.setItem('ona.theme.v1', 'light'));
    await page.route(/\/signalk\/v2\/api\/history\/values.*/, (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(history()) }));
    await page.route(/tiles\.openfreemap\.org\//, async (route) => {
        if (route.request().url().endsWith('.pbf')) {
            return route.fulfill({ status: 200, contentType: 'application/vnd.mapbox-vector-tile', body: tile, headers: CORS_HEADERS });
        }
        await address;
        return route.fulfill({ json: { tiles: [TEMPLATE] }, headers: CORS_HEADERS });
    });
    await page.route(/tile\.openstreetmap\.org\//, (route) =>
        route.fulfill({ status: 200, contentType: 'image/png', body: raster, headers: CORS_HEADERS }));
    await page.route(/tiles\.openseamap\.org\//, (route) =>
        route.fulfill({ status: 200, contentType: 'image/png', body: seamark, headers: CORS_HEADERS }));
}

test.describe('The History map', () => {
    test('draws a raster map until the vector address is known', async ({ page }) => {
        let answer;
        await stubTrip(page, new Promise((resolve) => { answer = resolve; }));
        await page.goto('history');
        const canvas = page.locator('[data-ona-map] canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        const share = async (rgb) => {
            const seen = await census(page, canvas, rgb);
            return seen.tiles / seen.total;
        };

        await expect.poll(() => share(RASTER_RGB), { timeout: 15_000 }).toBeGreaterThan(0.5);
        answer();
        await expect.poll(() => share(TILE_RGB), { timeout: 15_000 }).toBeGreaterThan(0.5);
        await expect.poll(() => share(RASTER_RGB), { timeout: 5_000 }).toBe(0);
    });

    test('draws the trip on WebGL, answers the test handle and recovers a lost context', async ({ page, browserName }) => {
        await stubTrip(page);
        chromiumOnly(browserName, 'a lost canvas goes blank only without the preserved buffer of fixtures.js');
        await page.goto('history');

        const canvas = page.locator('[data-ona-map] canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        // The renderer's own element inside the page's is the map
        // container of the DOM hooks.
        await expect(page.locator('#historyMapDiv > [data-ona-map]')).toHaveCount(1);
        await expect(page.locator('#historyMapDiv')).not.toHaveAttribute('data-ona-map');
        await expect(page.locator('#historyMapDiv [data-ona-attribution]')).toContainText('OpenStreetMap');
        await expect(page.locator('#historyMapDiv [data-ona-zoom-in]')).toHaveCount(1);

        // The trip loads and the map frames it: the camera lands near Kiel
        // on a whole zoom level.
        await expect.poll(async () => (await drawnCamera(page)).latitude, { timeout: 20_000 }).toBeGreaterThan(54.3);
        const { latitude, longitude, zoom, bearing } = await drawnCamera(page);
        expect(latitude).toBeLessThan(54.6);
        expect(longitude).toBeGreaterThan(10.1);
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
        await expect.poll(async () => (await drawnCamera(page)).zoom, { timeout: 5_000 }).toBe(zoom + 1);
        await page.mouse.wheel(0, 100);
        await expect.poll(async () => (await drawnCamera(page)).zoom, { timeout: 5_000 }).toBe(zoom);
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
        expect((await drawnCamera(page)).zoom).toBe(zoom);
        await page.mouse.wheel(0, 100);
        await expect.poll(async () => (await drawnCamera(page)).zoom, { timeout: 5_000 }).toBe(zoom - 1);
    });
});

test('night mode dims the History tiles, from the start and when toggled', async ({ page }) => {
    await stubTrip(page);
    await page.addInitScript(() => localStorage.setItem('ona.nightMode.v1', 'true'));
    await page.goto('history');
    const map = page.locator('[data-ona-map]');
    const share = async (rgb) => {
        const seen = await census(page, map, rgb);
        return seen.tiles / seen.total;
    };

    await expect.poll(() => share(NIGHT_RGB), { timeout: 30_000 }).toBeGreaterThan(0.5);
    await page.locator('.topbar-night-btn').click();
    await expect.poll(() => share(TILE_RGB), { timeout: 10_000 }).toBeGreaterThan(0.5);
    await page.locator('.topbar-night-btn').click();
    await expect.poll(() => share(NIGHT_RGB), { timeout: 10_000 }).toBeGreaterThan(0.5);
});

test('a trip opens over the table, and an alarm shows over both', async ({ page }) => {
    await stubTrip(page);
    const send = await controllableStream(page, []);
    await page.goto('history');
    await page.getByRole('button', { name: 'Table', exact: true }).click();
    const row = page.locator('.history-trip-row').first();
    const at = await row.boundingBox();
    await row.click();
    const detail = page.getByRole('dialog', { name: 'Trip detail' });
    await expect(detail).toBeVisible();
    // What a tap lands on where the row was, and in the middle of the banner.
    const hit = (box, selector) => page.evaluate(([x, y, s]) => !!document.elementFromPoint(x, y)?.closest(s),
        [box.x + box.width / 2, box.y + box.height / 2, selector]);
    expect(await hit(at, '.history-trip-detail')).toBe(true);

    send([{ path: 'notifications.environment.depth.belowTransducer',
        value: { state: 'alarm', method: ['visual'], message: 'Shallow water' } }]);
    const banner = page.locator('.alarm-banner').first();
    await expect(banner).toBeVisible();
    expect(await hit(await banner.boundingBox(), '.alarm-banner')).toBe(true);

    await detail.getByRole('button', { name: 'Close' }).click();
    await expect(detail).toHaveCount(0);
});

test('a time that is typed anew keeps the parts that were left alone', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'the parts of the field and their keys are the browser\'s own');
    await stubTrip(page);
    await page.goto('history');
    await page.getByLabel('Window mode').selectOption('custom');
    const start = page.getByLabel('Start of window');
    await start.fill('2025-03-04T05:06');

    await start.focus();
    await page.keyboard.press('Backspace');
    await expect(page.locator('.history-window-problem')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Load', exact: true })).toBeDisabled();
    await page.keyboard.type('07');

    await expect(start).toHaveValue('2025-07-04T05:06');
    await expect(page.locator('.history-window-problem')).toHaveCount(0);
});
