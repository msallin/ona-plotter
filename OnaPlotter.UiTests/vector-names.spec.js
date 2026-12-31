// The names on the vector base map, read from its tiles:
//   - a town's on land and a bay's on water, at their places, and a marina's
//     only close up;
//   - none where a chart of images lies over the map, until it is off again;
//   - there also once the names of vessels and marks are switched off;
//   - none under the own boat;
//   - in the colours of the night;
//   - back after a lost and restored GPU context, without a request.
// The tiles come from this spec (vectorTile.js), never from the internet. No
// SignalK server.
//
//   BASE_URL=http://localhost:5282/ npx playwright test vector-names.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { CORS_HEADERS, centreOn, controllableStream, openChartWith } from './helpers.js';
import { drawnAround, loseAndRestoreContext, solidPng, startAt, withoutChrome } from './chartPixels.js';
import { openLayersAt, toggleLayers } from './editScene.js';
import { tileOf } from './gridChart.js';
import { vectorTile } from './vectorTile.js';

const ZOOM = 14;
const TILE_ZOOM = ZOOM - 1;
// The tiles of the view and of the rings round it, at the projects' 1280 x 720.
const VIEW_TILES = 81;
// LabelLooks' ink on the light theme.
const INK = '#2b2b2b', WATER_INK = '#24516e';

const world = ({ latitude, longitude }) => {
    const s = Math.sin(latitude * Math.PI / 180);
    return [(longitude + 180) / 360, 0.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI)];
};
const fromWorld = ([x, y]) => ({ latitude: Math.atan(Math.sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI, longitude: x * 360 - 180 });

const tile = tileOf(43.2, -7.6, TILE_ZOOM);
/** A point in the tile in the middle, in shares of its side: water in the west, land in the east. */
const at = (dx, dy) => fromWorld([(tile.x + dx) / 2 ** TILE_ZOOM, (tile.y + dy) / 2 ** TILE_ZOOM]);
const MIDDLE = at(0.5, 0.5);
const TOWN = { layer: 'place', kind: 'town', name: 'Testhafen', at: at(0.65, 0.4) };
const BAY = { layer: 'water_name', kind: 'bay', name: 'Test Bay', at: at(0.05, 0.4), to: at(0.45, 0.4) };
const MARINA = { layer: 'poi', kind: 'marina', name: 'Marina Test', at: at(0.65, 0.6) };
/** Where each is drawn. */
const PLACES = {
    town: { ...TOWN.at, color: INK },
    bay: { ...at(0.25, 0.4), color: WATER_INK },
    // Its name has the anchor before it, which leaves thinner letters around the middle.
    marina: { ...MARINA.at, color: INK, tolerance: 60 },
};

// Another vessel, on land clear of the names.
const VESSEL = at(0.85, 0.85);

function streamVessel(page) {
    return page.routeWebSocket(/\/signalk\/v1\/stream/, (ws) => {
        const timer = setInterval(() => ws.send(JSON.stringify({
            context: 'vessels.urn:mrn:imo:mmsi:211999990',
            updates: [{
                $source: 'mock', timestamp: new Date().toISOString(),
                values: [{ path: '', value: { name: 'Testschiff', mmsi: '211999990' } }, { path: 'navigation.position', value: VESSEL }],
            }],
        })), 500);
        ws.onClose(() => clearInterval(timer));
    });
}

/** How much is written beside the vessel: the pixels of its name's ink. */
const vesselInk = page => withoutChrome(page, async () => {
    const [{ colored }] = await drawnAround(page, page.locator('[data-ona-map] canvas'), null,
        [{ ...VESSEL, color: INK, dx: 46, half: 20 }], null, 20, 0);
    return colored;
});

/** Which of the names are drawn, by their ink. */
const seen = page => withoutChrome(page, async () => {
    const found = await drawnAround(page, page.locator('[data-ona-map] canvas'), null, Object.values(PLACES), null, 14, 0);
    return Object.keys(PLACES).filter((_, i) => found[i].colored >= 12);
});

const expectNames = (page, names, message = 'the names drawn') =>
    expect.poll(() => seen(page), { timeout: 30_000, message }).toEqual(names);

async function openNamedMap(page, { charts = {}, boat = null } = {}) {
    const served = { tiles: 0 };
    await page.route(/tiles\.openfreemap\.org\//, (route) => {
        const [, z, x, y] = /\/(\d+)\/(\d+)\/(\d+)\.pbf$/.exec(route.request().url()) ?? [];
        if (!z) {
            return route.fulfill({
                json: { tiles: ['https://tiles.openfreemap.org/planet/test_build/{z}/{x}/{y}.pbf'] }, headers: CORS_HEADERS,
            });
        }
        served.tiles++;
        const inTile = p => world(p).map((v, axis) => v * 2 ** z - [x, y][axis]);
        // What touches the tile, as the server has it.
        const names = [TOWN, BAY, MARINA].map(n => ({ ...n, at: inTile(n.at), ...(n.to && { to: inTile(n.to) }) }))
            .filter(n => [n.at, n.to ?? n.at].some(p => p.every(v => v > -0.02 && v < 1.02)) && (n.layer !== 'poi' || z === '14'));
        return route.fulfill({
            status: 200, contentType: 'application/vnd.mapbox-vector-tile', headers: CORS_HEADERS, body: vectorTile(names),
        });
    });
    await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, route => route.abort());
    await page.addInitScript((ids) => {
        localStorage.setItem('ona.theme.v1', 'light');
        // Saved with every choice of the map (SettingKeys.VectorBaseSwitch).
        localStorage.setItem('ona.vectorBasePrototype.v1', 'true');
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) localStorage.setItem(`ona.${key}.v1`, ids);
    }, ['osm-vector', ...Object.keys(charts)].join('\n'));
    await startAt(page, MIDDLE, ZOOM);
    if (boat) await controllableStream(page, [{ path: 'navigation.position', value: boat }]);
    await openChartWith(page, charts);
    await centreOn(page, MIDDLE, ZOOM);
    return served;
}

test.describe('The names of the vector base map', () => {
    test('are at their places, from their zoom on, with the vessels\' names off too', async ({ page }) => {
        await streamVessel(page);
        await openNamedMap(page);
        await expectNames(page, ['town', 'bay']);
        await expect.poll(() => vesselInk(page), { timeout: 10_000, message: 'the vessel\'s name' }).toBeGreaterThan(10);
        await (await openLayersAt(page, 'Misc', 'AIS labels')).locator('input').setChecked(false);
        await toggleLayers(page);
        await expect.poll(() => vesselInk(page), { timeout: 10_000, message: 'the vessel\'s name gone' }).toBe(0);
        await expectNames(page, ['town', 'bay'], 'the map\'s names stay');
        await centreOn(page, MIDDLE, 15);
        await expectNames(page, ['town', 'bay', 'marina']);
        // The bay is shorter than its name, and the marina where the town is.
        await centreOn(page, MIDDLE, 11);
        await expect.poll(async () => (await seen(page)).filter(name => name !== 'marina'), { timeout: 30_000 }).toEqual(['town']);
        await centreOn(page, MIDDLE, 8);
        await expectNames(page, []);
    });

    test.describe('beyond what WebKit looks at', () => {
        test.beforeEach(({ browserName }) => chromiumOnly(browserName, SHORT_RUN));

        test('leave a chart of images to its own names', async ({ page }) => {
            const east = [at(0.51, 0.99), at(0.99, 0.01)];
            await page.route(/\/signalk\/chart-tiles\//, route =>
                route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: solidPng([250, 250, 250]) }));
            await openNamedMap(page, {
                charts: {
                    harbour: {
                        identifier: 'harbour', name: 'Harbour', type: 'tilelayer', format: 'png', minzoom: 1, maxzoom: 18,
                        bounds: [east[0].longitude, east[0].latitude, east[1].longitude, east[1].latitude],
                        tilemapUrl: '/signalk/chart-tiles/harbour/{z}/{x}/{y}',
                    },
                },
            });
            // Drawn from tiles of its own zoom: those the land is on alone.
            await expectNames(page, ['bay']);
            await page.locator('.chart-quick-chip', { hasText: 'Harbour' }).click();
            await expectNames(page, ['town', 'bay']);
        });

        test('make room for the own boat', async ({ page }) => {
            await openNamedMap(page, { boat: TOWN.at });
            await expectNames(page, ['bay']);
        });

        test('take the colours of the night', async ({ page }) => {
            await openNamedMap(page);
            await expectNames(page, ['town', 'bay']);
            await page.locator('.topbar-night-btn').click();
            await expect.poll(() => withoutChrome(page, async () => {
                // --map-name-ink over the dark land.
                const places = [PLACES.town, PLACES.bay].map(p => ({ ...p, color: '#d07060', tolerance: 60 }));
                const found = await drawnAround(page, page.locator('[data-ona-map] canvas'), null, places, null, 14, 0);
                return found.map(f => f.colored >= 12);
            }), { timeout: 10_000, message: 'red names on the dark map' }).toEqual([true, true]);
        });

        test('come back after a lost GPU context without a request', async ({ page }) => {
            const served = await openNamedMap(page);
            await expectNames(page, ['town', 'bay']);
            await expect.poll(() => served.tiles, { timeout: 30_000, message: 'the tiles beside the view too' }).toBe(VIEW_TILES);
            await loseAndRestoreContext(page);
            await expectNames(page, ['town', 'bay']);
            expect(served.tiles, 'no tile asked for again').toBe(VIEW_TILES);
        });
    });
});
