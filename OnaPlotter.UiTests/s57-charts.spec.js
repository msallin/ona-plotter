// Electronic charts (S-57) as vector tiles from the server:
//   - ticked in Layers, one is drawn over the base map in the shades of its
//     depths, and the list says what it does not show;
//   - where two of its charts lie in one tile, the shallower one is seen;
//   - a chart of images over it does not change it, and it lets nothing through;
//   - a hole is filled from the coarser tile, lined, and "Chart enlarged" said;
//   - a tile the server fails on is said to be missing until it comes;
//   - below its first zoom it says "Zoom in";
//   - the order of the shades is the same at night;
//   - a tile of NOAA's, of Norfolk, is drawn.
// The tiles come from this spec (vectorTile.js, and one of the C# tests'
// fixtures). No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test s57-charts.spec.js

import { readFile } from 'node:fs/promises';
import { test, expect } from './fixtures.js';
import { CORS_HEADERS, centreOn, openChartWithoutServer } from './helpers.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { colorsAt, near, solidPng, startAt } from './chartPixels.js';
import { tileOf } from './gridChart.js';
import { chartTile } from './vectorTile.js';

const OSM = [200, 60, 60];
// S57Style.LightPalette.
const LIGHT = {
    deep: [0xF4, 0xFA, 0xFD], medium: [0xCD, 0xE5, 0xF5], shallow: [0xA3, 0xCF, 0xEF], veryShallow: [0x72, 0xB2, 0xE4],
    drying: [0x94, 0xBF, 0x96], land: [0xEB, 0xD7, 0x9C],
};
const FIRST_ZOOM = 9;
const ZOOM = 13;
const CENTRE = { latitude: 36.9, longitude: -76.3 };

/** A point in the tile (x, y) of zoom z, in shares of its side. */
function pointIn(z, x, y, dx, dy = 0.5) {
    const n = 2 ** z;
    return {
        latitude: Math.atan(Math.sinh(Math.PI * (1 - 2 * (y + dy) / n))) * 180 / Math.PI,
        longitude: (x + dx) / n * 360 - 180,
    };
}

const tile = tileOf(CENTRE.latitude, CENTRE.longitude, ZOOM);
const middle = pointIn(ZOOM, tile.x, tile.y, 0.5);
// From the west: a stripe of each, between the enlarged chart's lines.
const STRIPES = ['deep', 'medium', 'shallow', 'veryShallow', 'drying', 'land'];
const DEPTHS = { deep: 20, medium: 5, shallow: 1.8, veryShallow: 0, drying: -1, land: undefined };
const SHADES = chartTile(STRIPES.map((what, i) => ({ depth: DEPTHS[what], west: i / 6, east: (i + 1) / 6 })));
const places = STRIPES.map((_, i) => pointIn(ZOOM, tile.x, tile.y, (i + 0.5) / 6));
const byDay = STRIPES.map(what => LIGHT[what]);

// As @signalk/charts-plugin lists one.
const CHART = {
    identifier: 'enc', name: 'NOAA ENC', type: 'S-57', format: 'pbf', minzoom: FIRST_ZOOM, maxzoom: 16, scale: 250000,
    tilemapUrl: '/signalk/chart-tiles/enc/{z}/{x}/{y}', chartLayers: ['DEPARE', 'LNDARE', 'SOUNDG'],
};

const map = page => page.locator('[data-ona-map]');
const notice = page => page.locator('.chart-notice-chip');

async function expectColors(page, colors, at = places, tolerance = 2) {
    await expect.poll(async () => {
        const seen = await colorsAt(page, map(page), at);
        return seen.every((c, i) => near(c, colors[i], tolerance)) ? 'as expected' : JSON.stringify(seen);
    }, { timeout: 30_000, message: `the colours ${JSON.stringify(colors)}` }).toBe('as expected');
}

/** Opens the page on the middle of the tile. `answer(z, x, y)` is a tile's file, or the status it fails with. */
async function open(page, answer, { on = ['osm', 'enc'], zoom = ZOOM, charts = {} } = {}) {
    await page.route(/\/signalk\/chart-tiles\/enc\//, (route) => {
        const [z, x, y] = new URL(route.request().url()).pathname.split('/').slice(-3).map(Number);
        const file = answer(z, x, y);
        return typeof file === 'number' ? route.fulfill({ status: file, headers: CORS_HEADERS, body: '' })
            : route.fulfill({ status: 200, contentType: 'application/x-protobuf', headers: CORS_HEADERS, body: file });
    });
    await page.route(/tile\.openstreetmap\.org\//, route =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng(OSM) }));
    await page.route(/tiles\.openseamap\.org\//, route => route.abort());
    await page.addInitScript((ids) => {
        localStorage.setItem('ona.theme.v1', 'light');
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) localStorage.setItem(`ona.${key}.v1`, ids);
    }, on.join('\n'));
    await startAt(page, middle, zoom);
    await openChartWithoutServer(page, { enc: CHART, ...charts });
    await centreOn(page, middle, zoom);
}

test.describe('An S-57 chart', () => {
    // A worker would ask for the tiles itself, past page.route.
    test.use({ serviceWorkers: 'block' });

    test('is switched on in Layers, says what it does not show and has a shade for each depth', async ({ page }) => {
        await open(page, () => SHADES, { on: ['osm'] });
        await expectColors(page, places.map(() => OSM));

        const row = await openLayersAt(page, 'Charts', 'NOAA ENC');
        await expect(row.locator('.chart-format-badge')).toHaveText('S-57');
        await expect(row).toContainText('buoys, lights, wrecks, rocks, obstructions and soundings are not shown');
        await row.locator('input').check();
        await toggleLayers(page);
        await centreOn(page, middle, ZOOM);
        await expectColors(page, byDay);
        await expect(notice(page)).toHaveCount(0);

        await page.locator('.chart-quick-chip', { hasText: 'NOAA ENC' }).click();
        await expectColors(page, places.map(() => OSM));
    });

    for (const [order, charts] of [['last', [{ depth: 20 }, { depth: 0, east: 0.5 }]], ['first', [{ depth: 0, east: 0.5 }, { depth: 20 }]]]) {
        test(`shows the shallower of two charts in a tile when it comes ${order}`, async ({ page }) => {
            await open(page, () => chartTile(charts));
            await expectColors(page, [LIGHT.veryShallow, LIGHT.deep], [0.25, 0.75].map(dx => pointIn(ZOOM, tile.x, tile.y, dx)));
        });
    }

    test('stays opaque on top of a chart of images', async ({ page }) => {
        await page.route(/\/signalk\/chart-tiles\/harbour\//, route =>
            route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng([90, 40, 120]) }));
        await open(page, () => SHADES, {
            on: ['osm', 'harbour', 'enc'],
            charts: { harbour: { identifier: 'harbour', name: 'Harbour', type: 'tilelayer', format: 'png', minzoom: 1, maxzoom: 18, tilemapUrl: '/signalk/chart-tiles/harbour/{z}/{x}/{y}' } },
        });
        await expectColors(page, byDay);
    });

    test('fills a hole from the coarser tile, with lines and a notice', async ({ page }) => {
        // The tile in the middle is not there; the one above it is all drying.
        await open(page, (z, x, y) => z === ZOOM && x === tile.x && y === tile.y ? 404 : z < ZOOM ? chartTile([{ depth: -1 }]) : SHADES);
        await expectColors(page, [LIGHT.drying], [pointIn(ZOOM, tile.x, tile.y, 0.5)]);
        await expect(notice(page)).toContainText('Chart enlarged ×2');
        await expectColors(page, byDay, STRIPES.map((_, i) => pointIn(ZOOM, tile.x + 1, tile.y, (i + 0.5) / 6)));

        // Eight upright lines across it; its first and last pixels may be its neighbours'.
        const across = Array.from({ length: 252 }, (_, i) => pointIn(ZOOM, tile.x, tile.y, (i + 2.5) / 256, 0.6));
        const isLine = (await colorsAt(page, map(page), across)).map(c => !near(c, LIGHT.drying, 12));
        expect(isLine.filter((line, i) => line && !isLine[i - 1]).length).toBe(8);

        // Beside it the chart is as it was made.
        await centreOn(page, pointIn(ZOOM, tile.x + 40, tile.y, 0.5), ZOOM);
        await expect(notice(page)).toHaveCount(0);
    });

    test('says that parts are missing until the server sends them', async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 500 .*\/chart-tiles\//);
        let isBroken = true;
        await open(page, (z, x, y) => isBroken && z === ZOOM && x === tile.x && y === tile.y ? 500 : SHADES);
        await expect(notice(page)).toContainText('Parts missing');
        isBroken = false;
        await expect(notice(page)).toHaveCount(0, { timeout: 40_000 });
        await expectColors(page, byDay);
    });

    test('says to zoom in where it is not drawn yet', async ({ page }) => {
        await open(page, () => SHADES, { zoom: FIRST_ZOOM - 1 });
        await expect(notice(page)).toContainText('Zoom in');
        await expectColors(page, [OSM], [middle]);
        await centreOn(page, middle, FIRST_ZOOM);
        await expect(notice(page)).toHaveCount(0);
    });

    test('goes from the dark deep to the bright land at night', async ({ page }) => {
        await open(page, () => SHADES);
        await expectColors(page, byDay);
        await page.locator('.topbar-night-btn').click();
        await expect.poll(async () => {
            const bright = (await colorsAt(page, map(page), places)).map(([r, g, b]) => r + g + b);
            return Math.max(...bright) < 250 && bright.every((b, i) => i === 0 || b >= bright[i - 1] + 4);
        }, { timeout: 10_000, message: 'each step brighter than the one before, and all dim' }).toBe(true);
    });

    test('draws a tile of NOAA\'s', async ({ page }) => {
        const file = await readFile(new URL('../OnaPlotter.Tests/fixtures/mvt/14-4719-6385.pbf', import.meta.url));
        await open(page, (z, x, y) => z === 14 && x === 4719 && y === 6385 ? file : chartTile([{ depth: 20 }]));
        await centreOn(page, pointIn(14, 4719, 6385, 0.5), 14);
        // Norfolk and the Elizabeth River.
        const across = [];
        for (let y = 1; y < 24; y++) for (let x = 1; x < 24; x++) across.push(pointIn(14, 4719, 6385, x / 24, y / 24));
        await expect.poll(async () => {
            const seen = await colorsAt(page, map(page), across);
            const count = color => seen.filter(c => near(c, color, 2)).length;
            return [count(LIGHT.veryShallow) > 120, count(LIGHT.land) > 220, count(LIGHT.deep) === 0];
        }, { timeout: 30_000 }).toEqual([true, true, true]);
    });
});
