// Chart tiles on Engine A's chart (WebGL2, ?mapEngine=gl), against the bench's
// grid chart (scripts/make-test-chart.mjs), served by this spec as the charts
// plugin serves it. With ona-grid the only chart on and the camera on a tile
// corner at a whole zoom:
//   - every canvas pixel of the four tiles around it is the tile's own
//     pixel (the grid, the z/x/y label, the border and the diagonal in
//     place, not flipped, stretched or shifted);
//   - with night mode on (the topbar's button), every pixel is the tile
//     as the Leaflet chart shows it: the night wash multiplied in, then the
//     CSS night filter, drawn by the browser's own functions;
//   - with a boosted chart filter and night mode saved, every pixel is the
//     tile through the filter, then the wash and the night filter.
// No SignalK server. Tiles from the real plugin: bench-chart-tiles.spec.js.
//
//   MAP_ENGINE=gl BASE_URL=http://localhost:5282/ npx playwright test charts-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, CORS_HEADERS } from './helpers.js';
import { CANVAS_ONLY, STREAM, installPixelReader, serveResources, setCamera } from './glPixels.js';
import { boundsAround, encodePng, metadataFor, renderTile, TEST_CHARTS, TILE_SIZE, tileOf } from '../scripts/make-test-chart.mjs';

const GRID = TEST_CHARTS[0];
const CENTRE = { lat: 43.2, lon: -7.6 };
const Z = 14;
const NIGHT = 'brightness(0.35) sepia(1) hue-rotate(-30deg) saturate(3)';
// What app.css multiplies into the tiles at night, below that filter.
const NIGHT_WASH = '#b05a40';
// The browser rounds to 8 bits between filter functions; the GL chain
// does not (ColorChainTests: within 3.5 / 255 of Chromium's).
const FILTER_TOLERANCE = 4;

/** The latitude and longitude of tile (x, y)'s north-west corner at z. */
function cornerOf(x, y, z) {
    const n = 2 ** z;
    const lon = (x / n) * 360 - 180;
    const lat = (Math.atan(Math.sinh(Math.PI * (1 - (2 * y) / n))) * 180) / Math.PI;
    return { lat, lon };
}

/** A point `dx`, `dy` CSS px from (lat, lon) at zoom z, north-up. */
function offsetBy({ lat, lon }, dx, dy, z) {
    const s = Math.sin((lat * Math.PI) / 180);
    const wx = (lon + 180) / 360 + dx / (256 * 2 ** z);
    const wy = 0.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI) + dy / (256 * 2 ** z);
    return { lat: (Math.atan(Math.sinh(Math.PI * (1 - 2 * wy))) * 180) / Math.PI, lon: wx * 360 - 180 };
}

/** The PNG of the grid chart's tile (x, y) at z. */
const tilePng = (z, x, y) => encodePng(TILE_SIZE, TILE_SIZE, renderTile(GRID, z, x, y));

/**
 * Opens the chart with ona-grid alone, the camera on the corner of the
 * tile under the chart's centre, and only the canvas visible. Returns
 * what `differences` needs.
 */
async function openOnCorner(page, saved = {}) {
    const { x, y } = tileOf(CENTRE.lat, CENTRE.lon, Z);
    const tiles = {};
    for (const [dx, dy] of [[-1, -1], [0, -1], [-1, 0], [0, 0]]) {
        tiles[`${dx},${dy}`] = tilePng(Z, x + dx, y + dy).toString('base64');
    }

    // ona-grid alone (the built-ins seeded and switched off), plus what
    // the test saves.
    await page.addInitScript(([chartId, more]) => {
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        localStorage.setItem('ona.enabledChartIds.v1', chartId);
        localStorage.setItem('ona.quickBarChartIds.v1', chartId);
        for (const [k, v] of Object.entries(more)) localStorage.setItem(k, v);
    }, [GRID.id, saved]);
    // No server: nothing (AIS targets, the own boat and its follow, another
    // run's MOB) draws over the chart or moves the camera.
    await page.route(/\/signalk\//, (route) => route.abort());
    await page.routeWebSocket(STREAM, (ws) => { ws.onMessage(() => {}); });
    await serveResources(page, {
        waypoints: {}, routes: {}, notes: {}, regions: {},
        charts: {
            [GRID.id]: {
                identifier: GRID.id, ...metadataFor(GRID, boundsAround(CENTRE.lat, CENTRE.lon)),
                tilemapUrl: `/signalk/chart-tiles/${GRID.id}/{z}/{x}/{y}`,
            },
        },
    });
    await page.route(new RegExp(`/signalk/chart-tiles/${GRID.id}/\\d+/\\d+/\\d+$`), (route) => {
        const [tz, tx, ty] = route.request().url().split('/').slice(-3).map(Number);
        return route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: tilePng(tz, tx, ty) });
    });
    await page.goto('map');
    const canvas = page.locator('#mapDiv canvas.ona-gl-canvas');
    await expect(canvas).toBeVisible({ timeout: 30_000 });
    // Only the canvas shows: the chrome over it is not the chart.
    await page.addStyleTag({ content: CANVAS_ONLY });
    const box = await canvas.boundingBox();
    // The camera centre is the canvas centre: on an odd size that is a
    // half pixel, so the corner goes half a pixel off it, onto a pixel edge.
    const cx = Math.floor(box.width / 2);
    const cy = Math.floor(box.height / 2);
    const center = offsetBy(cornerOf(x, y, Z), box.width / 2 - cx, box.height / 2 - cy, Z);
    const place = () => setCamera(page, { latitude: center.lat, longitude: center.lon }, Z);
    return { canvas, tiles, cx, cy, place };
}

/**
 * How the canvas's 512 px square around the corner (inside the canvas)
 * differs from the tiles drawn by the browser through the CSS `filter`
 * (none: '') and, with `night`, the wash and the night filter: the largest
 * 8-bit step, and the pixels more than `tolerance` steps off.
 */
async function differences(page, { canvas, tiles, cx, cy }, { filter = '', night = false }, tolerance) {
    const shot = (await canvas.screenshot()).toString('base64');
    await installPixelReader(page);
    return page.evaluate(async ([png, tiles, cx, cy, filter, night, tolerance]) => {
        const { decode } = window.__onaSpecPixels;
        const s = await decode(png);
        const context = (width, height) => Object.assign(document.createElement('canvas'), { width, height }).getContext('2d');
        // The tile's RGBA bytes through the wash and the night filter.
        const atNight = ({ d, width, height }) => {
            const washed = context(width, height);
            washed.putImageData(new ImageData(d, width, height), 0, 0);
            washed.globalCompositeOperation = 'multiply';
            washed.fillStyle = night.wash;
            washed.fillRect(0, 0, width, height);
            const out = context(width, height);
            out.filter = night.filter;
            out.drawImage(washed.canvas, 0, 0);
            return out.getImageData(0, 0, width, height);
        };
        let worst = 0, off = 0, compared = 0;
        for (const [key, b64] of Object.entries(tiles)) {
            const [dx, dy] = key.split(',').map(Number);
            const day = await decode(b64, filter || 'none');
            const t = night ? atNight(day).data : day.d;
            for (let ty = 0; ty < 256; ty++) {
                const sy = cy + dy * 256 + ty;
                if (sy < 0 || sy >= s.height) continue;
                for (let tx = 0; tx < 256; tx++) {
                    const sx = cx + dx * 256 + tx;
                    if (sx < 0 || sx >= s.width) continue;
                    const i = (sy * s.width + sx) * 4, j = (ty * 256 + tx) * 4;
                    const e = Math.max(Math.abs(s.d[i] - t[j]), Math.abs(s.d[i + 1] - t[j + 1]), Math.abs(s.d[i + 2] - t[j + 2]));
                    if (e > tolerance) off++;
                    if (e > worst) worst = e;
                    compared++;
                }
            }
        }
        return { worst, off, compared };
    }, [shot, tiles, cx, cy, filter, night && { wash: NIGHT_WASH, filter: NIGHT }, tolerance]);
}

/** Polls until every pixel matches the tiles in `look` ({ filter, night }, as `differences`). */
async function expectTiles(page, view, look, tolerance, message) {
    let result;
    await expect.poll(async () => {
        // Before the chart list arrives the page may still move the view;
        // the camera is put again each look.
        await view.place();
        result = await differences(page, view, look, tolerance);
        return result.off;
    }, { timeout: 30_000, message }).toBe(0);
    expect(result.compared).toBeGreaterThan(100_000);
    expect(result.worst).toBeLessThanOrEqual(tolerance);
}

test.describe('charts on Engine A', () => {
    // A worker would ask for the tiles itself, past page.route.
    test.use({ serviceWorkers: 'block' });

    test('grid chart tiles land on their exact pixels; night mode is the Leaflet chart\'s wash and filter', async ({ page, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet places <img> tiles (bench-chart-tiles.spec.js)');
        chromiumOnly(browserName, SHORT_GL_RUN);
        const errors = collectErrors(page);
        const view = await openOnCorner(page);

        await expectTiles(page, view, {}, 1, 'the grid tiles drawn pixel for pixel');

        // The topbar's Night button (hidden above, so clicked from the page).
        await page.locator('.topbar-night-btn').evaluate((button) => button.click());
        await expectTiles(page, view, { night: true }, FILTER_TOLERANCE, 'night mode draws the wash, then the CSS night filter');

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });

    test('a boosted chart filter at night is the filter, then the wash and the night filter', async ({ page, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet sets CSS filters (the reference itself)');
        chromiumOnly(browserName, SHORT_GL_RUN);
        const errors = collectErrors(page);
        const view = await openOnCorner(page, {
            'ona.chartContrastPercent.v1': '150',
            'ona.chartSaturationPercent.v1': '150',
            'ona.chartBrightnessPercent.v1': '120',
            'ona.nightMode.v1': 'true',
        });

        await expectTiles(page, view, { filter: 'contrast(1.50) saturate(1.50) brightness(1.20)', night: true }, FILTER_TOLERANCE,
            'the chart filter, then the wash and the night filter, as CSS draws them');

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
