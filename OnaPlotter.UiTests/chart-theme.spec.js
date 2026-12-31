// The chart's own theme, chosen in Layers:
//   - a chart theme apart from the app's: dark on a light page, high contrast
//     on a dark one, with an overlay's ink in the chart's colours;
//   - night mode goes before it, and the choice returns afterwards;
//   - it is kept over a reload;
//   - a chart of images keeps its own colours;
//   - the History page draws in it.
// The tiles come from this spec (vectorTile.js). No SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test chart-theme.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { CORS_HEADERS, centreOn, drawnCamera, openChartWith, waitForMapReady } from './helpers.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { colorsAt, near, solidPng, startAt } from './chartPixels.js';
import { tileOf } from './gridChart.js';
import { chartTile } from './vectorTile.js';

// S57Style's palettes, from deep water to land.
const PALETTES = {
    light: [[0xF4, 0xFA, 0xFD], [0xCD, 0xE5, 0xF5], [0xA3, 0xCF, 0xEF], [0x72, 0xB2, 0xE4], [0x94, 0xBF, 0x96], [0xEB, 0xD7, 0x9C]],
    dark: [[0x0A, 0x0F, 0x13], [0x10, 0x32, 0x4F], [0x18, 0x50, 0x80], [0x2B, 0x78, 0xB8], [0x4C, 0x7F, 0x56], [0x6E, 0x61, 0x39]],
    'high-contrast': [[0xFF, 0xFF, 0xFF], [0xB6, 0xDC, 0xFA], [0x7A, 0xBA, 0xF3], [0x42, 0x9A, 0xE8], [0x54, 0xA3, 0x51], [0xFF, 0xD2, 0x4A]],
};
// --ann-region on the high-contrast chart, drawn at RegionLayer.EdgeOpacity
// over the deep water.
const REGION_EDGE = [0x3F, 0x35, 0x00].map(v => Math.round(v * 0.92 + 255 * 0.08));
const RASTER = [120, 90, 160];
const BASE = [200, 60, 60];
// The images over the base map, at ChartStack.TopOpacity.
const RASTER_OVER_BASE = RASTER.map((v, i) => Math.round(v * 0.45 + BASE[i] * 0.55));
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
const DEPTHS = [20, 5, 1.8, 0, -1, undefined];
const SHADES = chartTile(DEPTHS.map((depth, i) => ({ depth, west: i / 6, east: (i + 1) / 6 })));
const places = DEPTHS.map((_, i) => pointIn(ZOOM, tile.x, tile.y, (i + 0.5) / 6));

const CHART = {
    identifier: 'enc', name: 'NOAA ENC', type: 'S-57', format: 'pbf', minzoom: 9, maxzoom: 16, scale: 250000,
    tilemapUrl: '/signalk/chart-tiles/enc/{z}/{x}/{y}', chartLayers: ['DEPARE', 'LNDARE'],
};
const HARBOUR = { identifier: 'harbour', name: 'Quay', type: 'tilelayer', format: 'png', minzoom: 1, maxzoom: 18, tilemapUrl: '/signalk/chart-tiles/harbour/{z}/{x}/{y}' };

// An edge down the middle of the deep water.
const region = {
    name: 'Harbour', isHazard: false,
    feature: {
        type: 'Feature', properties: {},
        geometry: {
            type: 'Polygon',
            coordinates: [[[1 / 12, 0.1], [1 / 12, 0.9], [-0.5, 0.9], [-0.5, 0.1], [1 / 12, 0.1]].map(([x, y]) => {
                const at = pointIn(ZOOM, tile.x, tile.y, x, y);
                return [at.longitude, at.latitude];
            })],
        },
    },
};

const map = page => page.locator('[data-ona-map]');
const canvas = page => page.locator('[data-ona-map] canvas');
const themes = page => page.getByRole('radiogroup', { name: 'Chart theme' });
const radio = (page, name) => themes(page).getByRole('radio', { name, exact: true });
// The radio is not drawn; a helm taps its label.
const chip = (page, name) => themes(page).getByText(name, { exact: true });
const night = page => page.locator('.topbar-night-btn');

async function expectColors(page, colors, at = places, tolerance = 2, message = `the colours ${JSON.stringify(colors)}`) {
    await expect.poll(async () => {
        const seen = await colorsAt(page, map(page), at);
        return seen.every((c, i) => near(c, colors[i], tolerance)) ? 'as expected' : JSON.stringify(seen);
    }, { timeout: 30_000, message }).toBe('as expected');
}

/** Opens the chart page on the middle of the tile, in the app's theme `app`
 * and, when given, the chart theme `chart`. The settings are only set where
 * none is stored, so a reload keeps what the helm chose. */
async function open(page, { app = 'light', chart, on = ['osm', 'enc'], charts = {}, regions = {} } = {}) {
    await page.route(/\/signalk\/chart-tiles\/enc\//, route =>
        route.fulfill({ status: 200, contentType: 'application/x-protobuf', headers: CORS_HEADERS, body: SHADES }));
    await page.route(/\/signalk\/chart-tiles\/harbour\//, route =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng(RASTER) }));
    await page.route(/tile\.openstreetmap\.org\//, route =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng(BASE) }));
    await page.route(/tiles\.openseamap\.org\//, route => route.abort());
    await page.addInitScript(([ids, theme, chartTheme]) => {
        if (localStorage.getItem('ona.theme.v1') !== null) return;
        localStorage.setItem('ona.theme.v1', theme);
        if (chartTheme) localStorage.setItem('ona.chartTheme.v1', chartTheme);
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) localStorage.setItem(`ona.${key}.v1`, ids);
    }, [on.join('\n'), app, chart]);
    await startAt(page, middle, ZOOM);
    await openChartWith(page, { enc: CHART, ...charts }, regions);
    await centreOn(page, middle, ZOOM);
}

async function choose(page, name) {
    await openLayersAt(page, 'Charts', 'NOAA ENC');
    await chip(page, name).click();
    await expect(radio(page, name)).toBeChecked();
    await toggleLayers(page);
}

test.describe('The chart theme', () => {
    test('gives way to night mode, is chosen with the arrow keys and is kept over a reload', async ({ page }) => {
        await open(page, { chart: 'high-contrast' });
        await expectColors(page, PALETTES['high-contrast']);

        await night(page).click();
        await expect(canvas(page), 'night goes first').toHaveAttribute('data-chart-theme', 'night');
        await expect.poll(async () => Math.max(...(await colorsAt(page, map(page), places)).map(([r, g, b]) => r + g + b)),
            { timeout: 30_000, message: 'all dim' }).toBeLessThan(250);
        await openLayersAt(page, 'Charts', 'NOAA ENC');
        await expect(page.locator('.chart-theme-night'), 'the choice is said to return').toContainText('Your choice returns');
        await expect(radio(page, 'High contrast'), 'the choice stays ticked at night').toBeChecked();
        await toggleLayers(page);

        await night(page).click();
        await expectColors(page, PALETTES['high-contrast'], places, 2, 'the choice after the night');

        await choose(page, 'Dark');
        await openLayersAt(page, 'Charts', 'NOAA ENC');
        await expect(page.locator('html')).toHaveAttribute('data-ona-key-shortcuts', 'on');
        const before = await drawnCamera(page);
        await radio(page, 'Dark').focus();
        await page.keyboard.press('ArrowRight');
        await expect(radio(page, 'Light'), 'the next choice by the arrow key').toBeChecked();
        await expect(radio(page, 'Light'), 'the focus with it').toBeFocused();
        await expect(canvas(page), 'the chart follows').toHaveAttribute('data-chart-theme', 'light');
        expect(await drawnCamera(page), 'the chart stays where it is').toEqual(before);
        const box = await chip(page, 'Light').boundingBox();
        expect(Math.min(box.width, box.height), 'the size of a choice').toBeGreaterThanOrEqual(44);
        await page.keyboard.press('ArrowLeft');
        await expect(canvas(page), 'and back').toHaveAttribute('data-chart-theme', 'dark');

        await page.reload();
        await waitForMapReady(page);
        await centreOn(page, middle, ZOOM);
        await expect(canvas(page), 'kept over a reload').toHaveAttribute('data-chart-theme', 'dark');
        await expectColors(page, PALETTES.dark, places, 2, 'the colours kept over a reload');
    });

    test('is what the History page draws in', async ({ page }) => {
        await page.route(/tile\.openstreetmap\.org\//, route => route.abort());
        await page.route(/tiles\.openseamap\.org\//, route => route.abort());
        await page.addInitScript(() => {
            localStorage.setItem('ona.theme.v1', 'dark');
            localStorage.setItem('ona.chartTheme.v1', 'high-contrast');
        });
        await page.goto('history');
        const history = page.locator('#historyMapDiv canvas');
        await expect(history).toHaveAttribute('data-chart-theme', 'high-contrast', { timeout: 30_000 });
    });

    test.describe('beyond what WebKit looks at', () => {
        test.beforeEach(({ browserName }) => chromiumOnly(browserName, SHORT_RUN));

        test('is dark on a light page, the legend with it', async ({ page }) => {
            await open(page);
            await expectColors(page, PALETTES.light);
            await choose(page, 'Dark');
            await expectColors(page, PALETTES.dark);
            await expect(page.locator('html')).toHaveClass(/theme-effective-light/);
            await expect(canvas(page)).toHaveAttribute('data-chart-theme', 'dark');
            await openLayersAt(page, 'Charts', 'NOAA ENC');
            // Its swatches run from what dries to the unsurveyed; the fifth is the deep water.
            await expect(page.locator('.chart-depth-legend .depth-swatch').nth(4)).toHaveCSS('background-color', 'rgb(10, 15, 19)');
        });

        test('is high contrast on a dark page, with the region drawn in its ink', async ({ page }) => {
            await open(page, { app: 'dark', chart: 'high-contrast', regions: { harbour: region } });
            await expectColors(page, PALETTES['high-contrast'].slice(1), places.slice(1));
            await expect(page.locator('html')).not.toHaveClass(/theme-effective-light/);

            // The edge is a few px wide, so one of a row across it is in its ink.
            const across = Array.from({ length: 11 }, (_, i) => pointIn(ZOOM, tile.x, tile.y, 1 / 12 + (i - 5) / 256));
            await expect.poll(async () => (await colorsAt(page, map(page), across)).some(c => near(c, REGION_EDGE, 24)),
                { timeout: 30_000, message: 'the region edge' }).toBe(true);
        });

        test('leaves a chart of images as it is', async ({ page }) => {
            const at = [middle];
            await open(page, { on: ['osm', 'harbour'], charts: { harbour: HARBOUR } });
            // Waited for, or the bare base map would pass before the images came.
            await expectColors(page, [RASTER_OVER_BASE], at);
            for (const name of ['Dark', 'High contrast']) {
                await openLayersAt(page, 'Charts', 'Quay');
                await chip(page, name).click();
                await toggleLayers(page);
                await expect(canvas(page)).toHaveAttribute('data-chart-theme', name === 'Dark' ? 'dark' : 'high-contrast');
                await expectColors(page, [RASTER_OVER_BASE], at);
            }
        });
    });
});
