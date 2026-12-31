// The vector base map ("OpenStreetMap vector" in Layers): OpenStreetMap as
// vector tiles, which the engine decodes and draws as triangles and lines.
//   - Switched on in Layers it is drawn, with its credits, in the raster
//     OpenStreetMap's place, which comes back with it off;
//   - switched on for the first time without internet it says that it waits,
//     and is drawn without another tap once the internet is there;
//   - in the manner of a chart: a dark shore, and no woods;
//   - a tile as OpenFreeMap has it, of a harbour, is drawn too;
//   - a chart of images lies over it;
//   - night mode dims it;
//   - a lost and restored GPU context brings it back without a request, online
//     and offline;
//   - nothing is asked of OpenFreeMap unless it was drawn before an update or
//     is switched on.
// The tiles come from this spec (vectorTile.js, and one of the C# tests'
// fixtures), never from the internet. No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test vector-base.spec.js

import { readFile } from 'node:fs/promises';
import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { CORS_HEADERS, centreOn, openChartWith, waitForMapReady } from './helpers.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { MAP_ONLY, colorsAt, loseAndRestoreContext, mix, near, solidPng, startAt } from './chartPixels.js';
import { tileOf } from './gridChart.js';
import { PLACES, vectorTile } from './vectorTile.js';

const OSM = [200, 60, 60];
// OsmBaseStyle.LightPalette.
const LIGHT = { water: [0xC1, 0xD4, 0xDE], land: [0xF5, 0xEA, 0xCB], builtUp: [0xE8, 0xDA, 0xB0] };
/** What it shows at the places: a wood is land like any other. */
const BY_DAY = [LIGHT.water, LIGHT.land, LIGHT.land];
const TEMPLATE = 'https://tiles.openfreemap.org/planet/test_build/{z}/{x}/{y}.pbf';
const CENTRE = { latitude: 43.2, longitude: -7.6 };
// A tile of this zoom is 512 CSS px wide at the camera's.
const ZOOM = 14;
const TILE_ZOOM = ZOOM - 1;
// The tiles of the view and of the rings round it, at the projects' 1280 x 720.
const VIEW_TILES = 81;

/** A point in the tile (x, y) of zoom z, in shares of its side. */
function pointIn(z, x, y, dx, dy = 0.5) {
    const n = 2 ** z;
    return {
        latitude: Math.atan(Math.sinh(Math.PI * (1 - 2 * (y + dy) / n))) * 180 / Math.PI,
        longitude: (x + dx) / n * 360 - 180,
    };
}

const tile = tileOf(CENTRE.latitude, CENTRE.longitude, TILE_ZOOM);
/** Water, land and wood in the tile in the middle. */
const places = Object.keys(PLACES).map(what => pointIn(TILE_ZOOM, tile.x, tile.y, PLACES[what]));
const middle = pointIn(TILE_ZOOM, tile.x, tile.y, 0.5);

const map = page => page.locator('[data-ona-map]');

/** Waits until the chart shows these colours at the water, the land and the wood. */
async function expectColors(page, colors, tolerance = 2, message = `the colours ${JSON.stringify(colors)}`) {
    await expect.poll(async () => {
        const seen = await colorsAt(page, map(page), places);
        return seen.every((c, i) => near(c, colors[i], tolerance)) ? 'as expected' : JSON.stringify(seen);
    }, { timeout: 30_000, message }).toBe('as expected');
}

/** Serves OpenFreeMap and the raster base map; `served` has what was asked of OpenFreeMap. */
async function serveMaps(page) {
    const served = { tiles: [], requests: 0, offline: false };
    const file = vectorTile();
    await page.route(/tiles\.openfreemap\.org\//, (route) => {
        const url = route.request().url();
        served.requests++;
        if (served.offline) return route.abort('internetdisconnected');
        if (!url.endsWith('.pbf')) return route.fulfill({ json: { tiles: [TEMPLATE] }, headers: CORS_HEADERS });
        served.tiles.push(url);
        return route.fulfill({ status: 200, contentType: 'application/vnd.mapbox-vector-tile', headers: CORS_HEADERS, body: file });
    });
    await page.route(/tile\.openstreetmap\.org\//, route =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng(OSM) }));
    await page.route(/tiles\.openseamap\.org\//, route => route.abort());
    return served;
}

/** Saves the charts chosen, as a visit before would have. `oldSwitch` is that
 * of the Settings up to v0.15, on wherever the vector map was drawn; null for never
 * touched. Runs in the page. */
function saveChoice([oldSwitch, ids]) {
    localStorage.setItem('ona.theme.v1', 'light');
    if (oldSwitch === null) localStorage.removeItem('ona.vectorBasePrototype.v1');
    else localStorage.setItem('ona.vectorBasePrototype.v1', oldSwitch);
    localStorage.setItem('ona.chartsSeeded.v1', 'true');
    for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) localStorage.setItem(`ona.${key}.v1`, ids);
}

/** `saveChoice` before the page loads, at every load of it. */
const choose = (page, charts, oldSwitch = 'true') => page.addInitScript(saveChoice, [oldSwitch, charts.join('\n')]);

async function openVectorMap(page, charts = {}) {
    const served = await serveMaps(page);
    await choose(page, ['osm-vector', ...Object.keys(charts)]);
    await startAt(page, middle, ZOOM);
    await openChartWith(page, charts);
    await centreOn(page, middle, ZOOM);
    return served;
}

test.describe('The vector base map', () => {
    test('is switched on in Layers and takes the raster map\'s place', async ({ page }) => {
        const served = await serveMaps(page);
        await startAt(page, middle, ZOOM);
        await openChartWith(page);
        await centreOn(page, middle, ZOOM);
        await expectColors(page, [OSM, OSM, OSM]);
        expect(served.requests).toBe(0);

        const row = await openLayersAt(page, 'Charts', 'OpenStreetMap vector');
        await expect(row).toContainText('Not a nautical chart');
        await row.locator('input').check();
        await toggleLayers(page);
        await centreOn(page, middle, ZOOM);
        const credits = page.locator('[data-ona-attribution]');
        for (const credit of ['OpenFreeMap', 'OpenMapTiles', 'Data from OpenStreetMap']) await expect(credits).toContainText(credit);
        await expect.poll(async () => {
            const [water, land, wood] = await colorsAt(page, map(page), places);
            return [water, land, wood].every(c => !near(c, OSM, 40)) && !near(water, land, 8) && near(land, wood, 2);
        }, { timeout: 30_000, message: 'water and land drawn' }).toBe(true);
        expect(served.tiles.every(url => url.includes(`/${TILE_ZOOM}/`))).toBe(true);

        await page.locator('.chart-quick-chip', { hasText: 'OpenStreetMap vector' }).click();
        await expectColors(page, [OSM, OSM, OSM]);
        await expect(credits).not.toContainText('OpenFreeMap');
    });

    test.describe('beyond what WebKit looks at', () => {
        test.beforeEach(({ browserName }) => chromiumOnly(browserName, SHORT_RUN));

        test('draws a shore darker than what it divides', async ({ page }) => {
            await openVectorMap(page);
            await expectColors(page, BY_DAY);
            const brightness = ([r, g, b]) => r + g + b;
            const [shore] = await colorsAt(page, map(page), [pointIn(TILE_ZOOM, tile.x, tile.y, 0.5)]);
            expect(brightness(shore)).toBeLessThan(brightness(LIGHT.water) - 100);
        });

        test('draws a tile of OpenFreeMap\'s', async ({ page }) => {
            const served = await openVectorMap(page);
            await expectColors(page, BY_DAY);
            const file = await readFile(new URL('../OnaPlotter.Tests/fixtures/mvt/14-8588-5270.pbf', import.meta.url));
            await page.route(/\/14\/8588\/5270\.pbf$/, route =>
                route.fulfill({ status: 200, contentType: 'application/vnd.mapbox-vector-tile', headers: CORS_HEADERS, body: file }));
            const asked = served.tiles.length;
            await centreOn(page, pointIn(14, 8588, 5270, 0.5), 15);
            await expect.poll(() => served.tiles.length).toBeGreaterThan(asked);
            // Cuxhaven's docks and the Elbe.
            const across = [];
            for (let y = 1; y < 24; y++) for (let x = 1; x < 24; x++) across.push(pointIn(14, 8588, 5270, x / 24, y / 24));
            await expect.poll(async () => {
                const seen = await colorsAt(page, map(page), across);
                const count = color => seen.filter(c => near(c, color, 2)).length;
                return [count(LIGHT.water) > 300, count(LIGHT.land) > 40, count(LIGHT.builtUp) > 30];
            }, { timeout: 30_000 }).toEqual([true, true, true]);
        });

        test('lies under a chart of images', async ({ page }) => {
            const CHART = [90, 40, 120];
            const west = pointIn(TILE_ZOOM, tile.x, tile.y, 0, 1), east = pointIn(TILE_ZOOM, tile.x, tile.y, 0.5, 0);
            await page.route(/\/signalk\/chart-tiles\//, route =>
                route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng(CHART) }));
            await openVectorMap(page, {
                harbour: {
                    identifier: 'harbour', name: 'Harbour', type: 'tilelayer', format: 'png', minzoom: 1, maxzoom: 18,
                    bounds: [west.longitude + 1e-7, west.latitude + 1e-7, east.longitude - 1e-7, east.latitude - 1e-7],
                    tilemapUrl: '/signalk/chart-tiles/harbour/{z}/{x}/{y}',
                },
            });
            // The upper of two base charts is drawn at 0.45, and only in its bounds.
            await expectColors(page, [mix(LIGHT.water, '#5a2878', 0.45), LIGHT.land, LIGHT.land], 3);
        });

        test('is dimmed at night', async ({ page }) => {
            await openVectorMap(page);
            await expectColors(page, BY_DAY);
            await page.locator('.topbar-night-btn').click();
            const brightness = c => Math.max(...c);
            await expect.poll(async () => {
                const seen = await colorsAt(page, map(page), places);
                return Math.max(...seen.map(brightness)) < 130 && !near(seen[0], seen[1], 5);
            }, { timeout: 10_000, message: 'a dark map with its shores' }).toBe(true);
        });
    });

    for (const offline of [false, true]) {
        test(`comes back after a lost GPU context without a request, ${offline ? 'offline' : 'online'}`, async ({ page, context, pageErrors, browserName }) => {
            if (!offline) chromiumOnly(browserName, SHORT_RUN);
            if (offline) pageErrors.allow(/internetdisconnected|ERR_INTERNET_DISCONNECTED|Failed to fetch|NetworkError|Load failed/i);
            const served = await openVectorMap(page);
            await expectColors(page, BY_DAY);
            await expect.poll(() => served.tiles.length, { timeout: 30_000, message: 'the tiles beside the view too' })
                .toBe(VIEW_TILES);
            // Every request: offline one gets no tile.
            const asked = served.requests;
            served.offline = offline;
            if (offline) await context.setOffline(true);

            await loseAndRestoreContext(page);
            await page.addStyleTag({ content: MAP_ONLY });
            await expectColors(page, BY_DAY);
            expect(served.requests, 'nothing asked for again').toBe(asked);
        });
    }

    test.describe('before it is drawn, beyond what WebKit looks at', () => {
        test.beforeEach(({ browserName }) => chromiumOnly(browserName, SHORT_RUN));

        test('waits for the internet the first time, over the raster map', async ({ page, pageErrors }) => {
            pageErrors.allow(/internetdisconnected|ERR_INTERNET_DISCONNECTED|Failed to fetch|NetworkError|Load failed/i);
            const served = await serveMaps(page);
            served.offline = true;
            await choose(page, ['osm'], null);
            await startAt(page, middle, ZOOM);
            await openChartWith(page);
            await centreOn(page, middle, ZOOM);

            const row = await openLayersAt(page, 'Charts', 'OpenStreetMap vector');
            await expect(row).not.toContainText('looking up');
            await row.locator('input').check();
            await expect(row).toContainText('looking up its tiles; it appears once the internet answers');
            await toggleLayers(page);
            await expectColors(page, [OSM, OSM, OSM]);
            expect(served.tiles).toEqual([]);

            served.offline = false;
            await page.evaluate(() => window.dispatchEvent(new Event('online')));
            await expectColors(page, BY_DAY);
        });

        test('asks for nothing when not drawn before, whatever the old switch says', async ({ page }) => {
            const served = await serveMaps(page);
            await startAt(page, middle, ZOOM);
            await openChartWith(page);
            // What builds up to v0.15 saved without drawing the map; it drew it with both.
            for (const [oldSwitch, chosen] of [['false', true], [null, true], ['true', false]]) {
                const state = `the old switch ${oldSwitch}, ${chosen ? 'chosen' : 'not chosen'}`;
                await page.evaluate(saveChoice, [oldSwitch, (chosen ? ['osm-vector', 'osm'] : ['osm']).join('\n')]);
                await page.reload();
                await waitForMapReady(page);
                await centreOn(page, middle, ZOOM);
                await expectColors(page, [OSM, OSM, OSM], 2, `drawn with ${state}`);
                await expect(page.locator('.chart-quick-chip', { hasText: 'vector' }), state).toHaveCount(0);

                const raster = page.locator('.chart-quick-chip', { hasText: 'OpenStreetMap' });
                await raster.click();
                await expect(raster, state).toHaveAttribute('aria-pressed', 'false');
                await raster.click();
                await expect(raster, state).toHaveAttribute('aria-pressed', 'true');
                await page.evaluate(() => window.dispatchEvent(new Event('online')));
                await expectColors(page, [OSM, OSM, OSM], 2, `ticked again with ${state}`);
                expect(served.requests, state).toBe(0);
            }
        });
    });
});
