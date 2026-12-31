// Electronic charts (S-57) as vector tiles from the server:
//   - ticked in Layers, one is drawn over the base map in the shades of its
//     depths, and the list says what it does not show;
//   - where two of its charts lie in one tile, the shallower one is seen;
//   - its buoys, beacons, lights and hazards are drawn over it, upright, also at
//     night, and a hazard only a coarser tile has stays;
//   - a tap or a finger on one tells what the chart says of it, also inside a
//     region, and another closes it;
//   - its soundings and the depths over its hazards are figures in the helm's
//     unit, which the credit names;
//   - a chart of images over it does not change it, and it lets nothing through;
//   - a hole is filled from the coarser tile, lined, and "Chart enlarged" said;
//   - a tile the server fails on is said to be missing until it comes;
//   - below its first zoom it says "Zoom in";
//   - at night the shades keep their order, and a red buoy is told from a green one;
//   - a tile of NOAA's, of Norfolk, is drawn.
// The tiles come from this spec (vectorTile.js, and one of the C# tests'
// fixtures). No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test s57-charts.spec.js

import { readFile } from 'node:fs/promises';
import { test, expect, chromiumOnly, popup, POPUP, SHORT_RUN } from './fixtures.js';
import { CORS_HEADERS, centreOn, fulfillJson, openChartWith, screenPointOf, waitForMapReady } from './helpers.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { colorsAt, near, solidPng, startAt } from './chartPixels.js';
import { tileOf } from './gridChart.js';
import { chartTile, marksTile } from './vectorTile.js';

const OSM = [200, 60, 60];
// S57Style.LightPalette.
const LIGHT = {
    deep: [0xF4, 0xFA, 0xFD], medium: [0xCD, 0xE5, 0xF5], shallow: [0xA3, 0xCF, 0xEF], veryShallow: [0x72, 0xB2, 0xE4],
    drying: [0x94, 0xBF, 0x96], land: [0xEB, 0xD7, 0x9C],
};
// S57MarkLooks, light: the colours of the marks. A dangerous hazard has a fill
// of its own, darker than the shallowest water.
const MARK = { red: [0xD6, 0x2F, 0x2F], green: [0x12, 0x91, 0x4A], hazard: [0x3F, 0x8A, 0xCB] };
// The same at night, dimmed.
const NIGHT_MARK = { red: [0xC8, 0x3A, 0x32], green: [0x2E, 0x9A, 0x58] };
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
const BANDS = STRIPES.map((what, i) => ({ depth: DEPTHS[what], west: i / 6, east: (i + 1) / 6 }));
const SHADES = chartTile(BANDS);
const places = STRIPES.map((_, i) => pointIn(ZOOM, tile.x, tile.y, (i + 0.5) / 6));
const byDay = STRIPES.map(what => LIGHT[what]);

// As @signalk/charts-plugin lists one.
const CHART = {
    identifier: 'enc', name: 'NOAA ENC', type: 'S-57', format: 'pbf', minzoom: FIRST_ZOOM, maxzoom: 16, scale: 250000,
    tilemapUrl: '/signalk/chart-tiles/enc/{z}/{x}/{y}', chartLayers: ['DEPARE', 'LNDARE', 'SOUNDG'],
};

const redCan = at => ({ layer: 'BOYLAT', at, tags: { BOYSHP: 2, COLOUR: '3' } });
const greenCone = at => ({ layer: 'BOYLAT', at, tags: { BOYSHP: 1, COLOUR: '4' } });
const redTower = at => ({ layer: 'BCNLAT', at, tags: { BCNSHP: 3, COLOUR: '3' } });
const redLight = at => ({ layer: 'LIGHTS', at, tags: { COLOUR: '3' } });
const wreck = (at, depth) => ({ layer: 'WRECKS', at, tags: depth === undefined ? { WATLEV: 3 } : { WATLEV: 3, VALSOU: depth } });
const sounding = (at, depth) => ({ layer: 'SOUNDG', at, tags: { DEPTH: depth } });
const DEEP = [{ depth: 20 }];

/** A point some CSS px from one of the middle tile, at its own zoom. */
const beside = ([x, y], dx, dy) => pointIn(ZOOM, tile.x, tile.y, x + dx / 256, y + dy / 256);

/** A server's unit preference with depths in feet. */
const IN_FEET = { name: 'Feet', categories: { depth: { baseUnit: 'm', targetUnit: 'foot', symbol: 'foot' } } };

const map = page => page.locator('[data-ona-map]');
const notice = page => page.locator('.chart-notice-chip');

async function expectColors(page, colors, at = places, tolerance = 2, message = `the colours ${JSON.stringify(colors)}`) {
    await expect.poll(async () => {
        const seen = await colorsAt(page, map(page), at);
        return seen.every((c, i) => near(c, colors[i], tolerance)) ? 'as expected' : JSON.stringify(seen);
    }, { timeout: 30_000, message }).toBe('as expected');
}

/** Opens the page on the middle of the tile. `answer(z, x, y)` is a tile's file, or the status it fails with. */
async function open(page, answer, { on = ['osm', 'enc'], zoom = ZOOM, charts = {}, regions = {} } = {}) {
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
    await openChartWith(page, { enc: CHART, ...charts }, regions);
    await centreOn(page, middle, zoom);
}

test.describe('An S-57 chart', () => {
    test('is switched on in Layers, says what it does not show and has a shade for each depth', async ({ page }) => {
        await open(page, () => SHADES, { on: ['osm'] });
        await expectColors(page, places.map(() => OSM));

        const row = await openLayersAt(page, 'Charts', 'NOAA ENC');
        await expect(row.locator('.chart-format-badge')).toHaveText('S-57');
        await expect(row).toContainText('Sectors of lights, landmarks and restricted areas are not drawn');
        await row.locator('input').check();
        await expect(page.locator('.chart-depth-legend li')).toContainText(['dries', 'from 0.0 m, or depth unknown', 'from 1.8 m']);
        await toggleLayers(page);
        await centreOn(page, middle, ZOOM);
        await expectColors(page, byDay);
        await expect(notice(page)).toHaveCount(0);

        await page.locator('.chart-quick-chip', { hasText: 'NOAA ENC' }).click();
        await expectColors(page, places.map(() => OSM));
    });

    const lit = [{ ...redCan([0.5, 0.5]), tags: { BOYSHP: 2, COLOUR: '3', OBJNAM: 'R2' } },
        { layer: 'LIGHTS', at: [0.5, 0.5], tags: { COLOUR: '3', LITCHR: 2, SIGPER: 4 } }];
    // Over the middle tile.
    const region = {
        name: 'Harbour', isHazard: false,
        feature: {
            type: 'Feature', properties: {},
            geometry: {
                type: 'Polygon',
                coordinates: [[[0, 0], [1, 0], [1, 1], [0, 1], [0, 0]].map(([x, y]) => {
                    const at = pointIn(ZOOM, tile.x, tile.y, x, y);
                    return [at.longitude, at.latitude];
                })],
            },
        },
    };

    test('tells of a lit buoy inside a region on a tap, and closes on a second', async ({ page }) => {
        const marks = marksTile(DEEP, lit);
        await open(page, (z, x, y) => z === ZOOM && x === tile.x && y === tile.y ? marks : chartTile(DEEP), { regions: { harbour: region } });
        // Through the region's fill, which lies over the marks.
        await expectColors(page, [MARK.red], [beside([0.5, 0.5], 0, -7)], 60);
        // On the position itself: the popup's tip ends just above it.
        const at = await screenPointOf(page, beside([0.5, 0.5], 0, 1));
        const water = await screenPointOf(page, beside([0.5, 0.5], 90, 60));
        const box = page.locator(popup(POPUP.chartMark));

        // A tap on a mark closes an open menu.
        await page.mouse.click(water.x, water.y, { button: 'right' });
        await expect(page.locator('.map-context-menu')).toBeVisible();
        await page.mouse.click(at.x, at.y);
        await expect(page.locator('.map-context-menu')).toHaveCount(0);
        await expect(box.locator('.aton-popup strong')).toHaveText('R2');
        await expect(box.locator('.popup-table')).toContainText('Flashing red, 4 s');
        await page.mouse.click(at.x, at.y);
        await expect(box).toHaveCount(0);

        // Open water of the region is the region's still.
        await page.mouse.click(water.x, water.y);
        await expect(page.locator(popup(POPUP.region))).toBeVisible();
    });

    test.describe('beyond what WebKit looks at', () => {
        test.beforeEach(({ browserName }) => chromiumOnly(browserName, SHORT_RUN));

        test('shows the shallower of two charts in a tile, though the deeper comes after it', async ({ page }) => {
            await open(page, () => chartTile([{ depth: 0, east: 0.5 }, { depth: 20 }]));
            await expectColors(page, [LIGHT.veryShallow, LIGHT.deep], [0.25, 0.75].map(dx => pointIn(ZOOM, tile.x, tile.y, dx)));
        });

        test('shows its marks where it has them and writes its depths in the helm\'s unit', async ({ page }) => {
            const red = [0.5, 0.5], green = [0.3, 0.5], beacon = [0.7, 0.5], hull = [0.5, 0.25];
            const low = [0.3, 0.75], sunk = [0.7, 0.75];
            const marks = marksTile(DEEP, [redCan(red), greenCone(green), redTower(beacon), redLight(beacon), wreck(hull),
                sounding(low, 3.4), wreck(sunk, 2.1)]);
            let preference = {};
            await page.route(/\/signalk\/v1\/applicationData\/user\/unitpreferences\//, route => fulfillJson(route, 200, {}));
            await page.route(/\/signalk\/v1\/unitpreferences\/active$/, route => fulfillJson(route, 200, preference));
            await open(page, (z, x, y) => z === ZOOM && x === tile.x && y === tile.y ? marks : chartTile(DEEP));
            const credit = page.locator('[data-ona-attribution]');
            await expect(credit, 'the credit in meters')
                .toContainText('S-57 depths in meters, at chart datum; not an official chart');

            // The pixels of a figure's box on a position, and how many are ink on a ground.
            const box = at => Array.from({ length: 19 * 11 }, (_, i) => beside(at, i % 19 - 9, Math.floor(i / 19) - 5));
            const pixels = async at => colorsAt(page, map(page), box(at));
            const inkOn = (seen, ground) => seen.filter(c => !near(c, ground, 40)).length;
            await expect.poll(async () => [inkOn(await pixels(low), LIGHT.deep) > 15, inkOn(await pixels(sunk), MARK.hazard) > 15],
                { timeout: 30_000, message: 'a figure on the water and one on the ring' }).toEqual([true, true]);
            // The ring of the dangerous wreck, above its figure.
            await expectColors(page, [MARK.hazard], [beside(sunk, 0, -6)], 6, 'the ring of the wreck with a depth');
            const inMeters = JSON.stringify([await pixels(low), await pixels(sunk)]);

            // Above each position, the flare to the lower right of its beacon, and
            // the wreck between the ribs of its hull.
            const inside = [beside(red, 0, -7), beside(green, 0, -7), beside(beacon, 0, -7), beside(beacon, 12, 4), beside(hull, 4.5, -2.5)];
            const colors = [MARK.red, MARK.green, MARK.red, MARK.red, MARK.hazard];
            await expectColors(page, colors, inside, 6, 'the buoys, the beacon, its light and the wreck');
            await centreOn(page, beside(red, 30, 20), ZOOM);
            await expectColors(page, colors, inside, 6, 'the marks after a pan');

            // Turned, a mark stands upright over its position still.
            await centreOn(page, pointIn(ZOOM, tile.x, tile.y, ...red), ZOOM);
            await page.evaluate(([at, zoom]) => {
                window.__onaMap.setCamera(at.latitude, at.longitude, zoom, 90);
                window.__onaMap.endCamera();
            }, [pointIn(ZOOM, tile.x, tile.y, ...red), ZOOM]);
            await expectColors(page, [MARK.red, LIGHT.deep], [beside(red, 0, -7), beside(red, 0, 0 - 40)], 6, 'the buoy upright on a turned chart');

            // Not held back instead: the app gives a request up after some seconds.
            preference = IN_FEET;
            await page.reload();
            await waitForMapReady(page);
            await centreOn(page, middle, ZOOM);
            await expect(credit, 'the credit in feet').toContainText('S-57 depths in feet');
            await expect.poll(async () => {
                const [water, ring] = [await pixels(low), await pixels(sunk)];
                return [inkOn(water, LIGHT.deep) > 15, inkOn(ring, MARK.hazard) > 15, JSON.stringify([water, ring]) !== inMeters];
            }, { timeout: 30_000, message: 'other figures' }).toEqual([true, true, true]);

            await openLayersAt(page, 'Charts', 'NOAA ENC');
            await expect(page.locator('.chart-depth-legend'), 'the legend in feet').toContainText('from 5.9 ft');
        });

        test.describe('with a finger', () => {
            test.use({ hasTouch: true });

            test('opens the popup of a mark beside it', async ({ page }) => {
                const marks = marksTile(DEEP, [wreck([0.5, 0.5], 2.1)]);
                await open(page, (z, x, y) => z === ZOOM && x === tile.x && y === tile.y ? marks : chartTile(DEEP));
                await expectColors(page, [MARK.hazard], [beside([0.5, 0.5], 0, -6)], 6);
                const at = await screenPointOf(page, beside([0.5, 0.5], 20, 8));

                await page.touchscreen.tap(at.x, at.y);

                await expect(page.locator(popup(POPUP.chartMark)).locator('.popup-table')).toContainText('2.1 m');
            });
        });

        test('keeps a hazard only the coarser chart has when zoomed in, and leaves out its buoys', async ({ page }) => {
            // The finer tiles have depths in their western halves, where both are.
            const coarse = marksTile(DEEP, [wreck([0.1, 0.25]), redCan([0.18, 0.25])]);
            await open(page, z => z > ZOOM ? chartTile([{ depth: 20, east: 0.5 }]) : coarse, { zoom: ZOOM + 1 });
            await centreOn(page, pointIn(ZOOM, tile.x, tile.y, 0.14, 0.25), ZOOM + 1);
            // At this zoom a share of the tile is twice as many pixels.
            const at = (x, dx, dy) => pointIn(ZOOM, tile.x, tile.y, x + dx / 512, 0.25 + dy / 512);
            await expectColors(page, [MARK.hazard, LIGHT.deep], [at(0.1, 4.5, -2.5), at(0.18, 0, -7)], 6);
        });

        test('goes from the dark deep to the bright land at night, a red buoy still told from a green one', async ({ page }) => {
            const red = [0.4, 0.25], green = [0.6, 0.25];
            await open(page, () => marksTile(BANDS, [redCan(red), greenCone(green)]));
            const inside = [beside(red, 0, -7), beside(green, 0, -7)];
            await expectColors(page, byDay, places, 2, 'the shades by day');
            await expectColors(page, [MARK.red, MARK.green], inside, 6, 'the buoys by day');
            await page.locator('.topbar-night-btn').click();
            await expectColors(page, [NIGHT_MARK.red, NIGHT_MARK.green], inside, 6, 'the buoys at night');
            await expect.poll(async () => {
                const bright = (await colorsAt(page, map(page), places)).map(([r, g, b]) => r + g + b);
                const isRight = Math.max(...bright) < 250 && bright.every((b, i) => i === 0 || b >= bright[i - 1] + 4);
                return isRight ? 'as expected' : JSON.stringify(bright);
            }, { timeout: 30_000, message: 'each step brighter than the one before, and all dim' }).toBe('as expected');
        });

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
});
