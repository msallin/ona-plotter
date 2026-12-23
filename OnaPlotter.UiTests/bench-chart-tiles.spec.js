// Bench grid-chart tiles through the service worker's `tiles` route.
//
// @signalk/charts-plugin lists a tile-directory chart with
// tilemapUrl "/signalk/chart-tiles/<id>/{z}/{x}/{y}" (no extension) and
// serves the tiles there; service-worker.js routeFor caches exactly
// that prefix cache-first in the tile cache. This spec pins the pairing
// end to end on a real plugin: the grid charts are listed, a tile is
// served as a PNG, the worker stores it in the tile cache, and (on
// Chromium) the tile still loads with the browser offline.
//
// Needs the staged-bundle shape, where the app and the SignalK server
// share an origin (the worker only intercepts same-origin requests and
// only registers in a Release build), plus the bench charts. Install the
// plugins before adding the testing overlay: npm cannot install next to
// the read-only staged bundle it mounts into node_modules.
//   docker compose -f docker/docker-compose.dev.yml -f docker/docker-compose.bench.yml up -d --build
//   scripts/dev-sk-plugins.sh      # also writes docker/charts if empty
//   docker compose -f docker/docker-compose.dev.yml -f docker/docker-compose.bench.yml \
//                  -f docker/docker-compose.testing.yml up -d
//   BENCH_CHARTS=1 BASE_URL=http://localhost:3000/signalk-onaplotter/ \
//     npx playwright test bench-chart-tiles.spec.js
// Without BENCH_CHARTS=1 the spec skips, so a plain `npx playwright test`
// against a server without the charts plugin stays green.

import { test, expect } from './fixtures.js';
import { tileOf } from '../scripts/make-test-chart.mjs';

const BASE_CHART = 'ona-grid';
const OVERLAY_CHART = 'ona-grid-overlay';
const TILE_PREFIX = '/signalk/chart-tiles/';

/** Opens the app and waits until the service worker controls the page. */
async function openControlled(page) {
    await page.goto('./');
    // The worker claims open clients on activate; until then the page's
    // fetches bypass it.
    await page.evaluate(() => navigator.serviceWorker.ready);
    await expect.poll(() => page.evaluate(() => navigator.serviceWorker.controller !== null)).toBe(true);
}

/** GET the SignalK v1 chart list from the page (through the worker). */
function listCharts(page) {
    return page.evaluate(async () => {
        const res = await fetch('/signalk/v1/api/resources/charts');
        return { status: res.status, body: await res.json() };
    });
}

/** Path of the chart's tile under the centre of its bounds at zoom z. */
function centreTilePath(chart, z) {
    const [west, south, east, north] = chart.bounds;
    const { x, y } = tileOf((south + north) / 2, (west + east) / 2, z);
    return chart.tilemapUrl.replace('{z}', z).replace('{x}', x).replace('{y}', y);
}

/** Name of the cache holding the tile, or null. */
function cacheHolding(page, path) {
    return page.evaluate(async (p) => {
        const url = new URL(p, location.origin).href;
        for (const name of await caches.keys()) {
            if (await (await caches.open(name)).match(url)) return name;
        }
        return null;
    }, path);
}

test.describe('bench grid chart tiles', () => {
    test.skip(process.env.BENCH_CHARTS !== '1', 'needs the bench compose + charts plugin (BENCH_CHARTS=1)');

    test('are listed, served and cached by the service worker tiles route', async ({ page }) => {
        await openControlled(page);

        const charts = await listCharts(page);
        expect(charts.status).toBe(200);
        expect(Object.keys(charts.body)).toEqual(expect.arrayContaining([BASE_CHART, OVERLAY_CHART]));
        const chart = charts.body[BASE_CHART];
        expect(chart.tilemapUrl).toBe(`${TILE_PREFIX}${BASE_CHART}/{z}/{x}/{y}`);
        expect(charts.body[OVERLAY_CHART].type).toBe('overlay');

        const tilePath = centreTilePath(chart, chart.maxzoom);
        const tile = await page.evaluate(async (path) => {
            const res = await fetch(path);
            const bytes = new Uint8Array(await res.arrayBuffer());
            return { status: res.status, type: res.headers.get('content-type'), head: [...bytes.slice(0, 4)] };
        }, tilePath);
        expect(tile.status).toBe(200);
        expect(tile.type).toBe('image/png');
        expect(tile.head).toEqual([0x89, 0x50, 0x4e, 0x47]);

        // The worker puts the tile after handing the response back.
        await expect.poll(() => cacheHolding(page, tilePath)).toMatch(/tiles/);
        test.info().annotations.push({ type: 'tile', description: tilePath });
    });

    // Playwright's WebKit offline emulation fails the page's fetch
    // ("Load failed") even with the tile in the tile cache, so the
    // offline replay is a Chromium check.
    test('a cached tile still loads offline', async ({ page, context, browserName }) => {
        test.skip(browserName !== 'chromium', 'offline emulation does not reach the worker on WebKit');
        await openControlled(page);
        const chart = (await listCharts(page)).body[OVERLAY_CHART];
        const tilePath = centreTilePath(chart, chart.minzoom);
        expect(await page.evaluate(async (path) => (await fetch(path)).status, tilePath)).toBe(200);
        await expect.poll(() => cacheHolding(page, tilePath)).toMatch(/tiles/);

        await context.setOffline(true);
        try {
            expect(await page.evaluate(async (path) => (await fetch(path)).status, tilePath)).toBe(200);
        } finally {
            await context.setOffline(false);
        }
    });
});
