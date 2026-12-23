// Chart tiles on Engine A's chart (WebGL2, ?mapEngine=gl), against the
// bench grid charts on a real @signalk/charts-plugin. With ona-grid the
// only chart on and the camera on a tile corner at a whole zoom:
//   - every canvas pixel of the four tiles around it is the tile's own
//     pixel, as the charts plugin serves it (the grid, the z/x/y label,
//     the border and the diagonal in place, not flipped, stretched or
//     shifted);
//   - with night mode on (the topbar's button), every pixel is the tile
//     through the Leaflet chart's CSS night filter, as the browser's own
//     filter functions draw it;
//   - with a boosted chart filter and night mode saved, every pixel is the
//     tile through the filter, then the night filter.
//
// Needs the bench charts (docker-compose.bench.yml plus
// scripts/dev-sk-plugins.sh, see bench-chart-tiles.spec.js) and an app
// talking to that server:
//   BENCH_CHARTS=1 MAP_ENGINE=gl BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test charts-gl.spec.js --project chromium
// Without BENCH_CHARTS=1 it skips.

import { test, expect, chromiumOnly, EXPECTED_ENGINE, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors } from './helpers.js';
import { CANVAS_ONLY, STREAM, installPixelReader, setCamera } from './glPixels.js';
import { tileOf } from '../scripts/make-test-chart.mjs';

const SK_URL = process.env.SK_URL ?? 'http://localhost:3000';
const CHART = 'ona-grid';
const Z = 14;
const NIGHT = 'brightness(0.35) sepia(1) hue-rotate(-30deg) saturate(3)';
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

/**
 * Opens the chart with ona-grid alone, the camera on the corner of the
 * tile under the chart's centre, and only the canvas visible. Returns
 * what `matches` needs.
 */
async function openOnCorner(page, request, saved = {}) {
    const charts = await (await request.get(`${SK_URL}/signalk/v1/api/resources/charts`)).json();
    const chart = charts[CHART];
    expect(chart).toBeTruthy();
    const [west, south, east, north] = chart.bounds;
    const { x, y } = tileOf((south + north) / 2, (west + east) / 2, Z);
    const tiles = {};
    for (const [dx, dy] of [[-1, -1], [0, -1], [-1, 0], [0, 0]]) {
        const path = chart.tilemapUrl.replace('{z}', Z).replace('{x}', x + dx).replace('{y}', y + dy);
        const res = await request.get(`${SK_URL}${path}`);
        expect(res.ok()).toBe(true);
        tiles[`${dx},${dy}`] = (await res.body()).toString('base64');
    }

    // ona-grid alone (the built-ins seeded and switched off), plus what
    // the test saves.
    await page.addInitScript(([chartId, more]) => {
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        localStorage.setItem('ona.enabledChartIds.v1', chartId);
        localStorage.setItem('ona.quickBarChartIds.v1', chartId);
        for (const [k, v] of Object.entries(more)) localStorage.setItem(k, v);
    }, [CHART, saved]);
    // No stream: nothing (the bench's AIS targets, the own boat and its
    // follow) draws over the chart or moves the camera; the chart list
    // still comes over REST.
    await page.routeWebSocket(STREAM, (ws) => { ws.onMessage(() => {}); });
    // Nor the server's vessels and resources (another run's MOB, routes,
    // notes): only the chart list is real.
    await page.route(/\/signalk\/v\d+\/api\/(vessels|resources\/(?!charts)[^/?]+)/, (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: '{}' }));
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
 * differs from the tiles drawn through the CSS `filter` (none: '') by the
 * browser: the largest 8-bit step, and the pixels more than `tolerance`
 * steps off.
 */
async function differences(page, { canvas, tiles, cx, cy }, filter, tolerance) {
    const shot = (await canvas.screenshot()).toString('base64');
    await installPixelReader(page);
    return page.evaluate(async ([png, tiles, cx, cy, filter, tolerance]) => {
        const { decode } = window.__onaSpecPixels;
        const s = await decode(png);
        let worst = 0, off = 0, compared = 0;
        for (const [key, b64] of Object.entries(tiles)) {
            const [dx, dy] = key.split(',').map(Number);
            const t = await decode(b64, filter || 'none');
            for (let ty = 0; ty < 256; ty++) {
                const sy = cy + dy * 256 + ty;
                if (sy < 0 || sy >= s.height) continue;
                for (let tx = 0; tx < 256; tx++) {
                    const sx = cx + dx * 256 + tx;
                    if (sx < 0 || sx >= s.width) continue;
                    const i = (sy * s.width + sx) * 4, j = (ty * 256 + tx) * 4;
                    const e = Math.max(Math.abs(s.d[i] - t.d[j]), Math.abs(s.d[i + 1] - t.d[j + 1]), Math.abs(s.d[i + 2] - t.d[j + 2]));
                    if (e > tolerance) off++;
                    if (e > worst) worst = e;
                    compared++;
                }
            }
        }
        return { worst, off, compared };
    }, [shot, tiles, cx, cy, filter, tolerance]);
}

/** Polls until every pixel matches the tiles through `filter`. */
async function expectTiles(page, view, filter, tolerance, message) {
    let result;
    await expect.poll(async () => {
        // Before the chart list arrives the page may still move the view;
        // the camera is put again each look.
        await view.place();
        result = await differences(page, view, filter, tolerance);
        return result.off;
    }, { timeout: 30_000, message }).toBe(0);
    expect(result.compared).toBeGreaterThan(100_000);
    expect(result.worst).toBeLessThanOrEqual(tolerance);
}

test.describe('charts on Engine A', () => {
    test.skip(process.env.BENCH_CHARTS !== '1', 'needs the bench compose + charts plugin (BENCH_CHARTS=1)');

    test('grid chart tiles land on their exact pixels; night mode is the CSS night filter', async ({ page, request, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet places <img> tiles (bench-chart-tiles.spec.js)');
        chromiumOnly(browserName, SHORT_GL_RUN);
        const errors = collectErrors(page);
        const view = await openOnCorner(page, request);

        await expectTiles(page, view, '', 1, 'the grid tiles drawn pixel for pixel');

        // The topbar's Night button (hidden above, so clicked from the page).
        await page.locator('.topbar-night-btn').evaluate((button) => button.click());
        await expectTiles(page, view, NIGHT, FILTER_TOLERANCE, 'night mode draws the CSS night filter');

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });

    test('a boosted chart filter at night is the filter, then the night filter', async ({ page, request, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: Leaflet sets CSS filters (the reference itself)');
        chromiumOnly(browserName, SHORT_GL_RUN);
        const errors = collectErrors(page);
        const view = await openOnCorner(page, request, {
            'ona.chartContrastPercent.v1': '150',
            'ona.chartSaturationPercent.v1': '150',
            'ona.chartBrightnessPercent.v1': '120',
            'ona.nightMode.v1': 'true',
        });

        await expectTiles(page, view, `contrast(1.50) saturate(1.50) brightness(1.20) ${NIGHT}`, FILTER_TOLERANCE,
            'the chart filter, then night, as the CSS filters draw them');

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
