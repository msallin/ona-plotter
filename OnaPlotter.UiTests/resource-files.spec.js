// Resources go out as a file and come in from one: the browser's file picker
// and its download, which no C# test has. GpxWriterTests and
// GpxContractTests prove what a file holds. The server is stubbed.
//
//   BASE_URL=http://localhost:5282/ npx playwright test resource-files.spec.js

import { readFile } from 'node:fs/promises';
import { test, expect } from './fixtures.js';
import { fulfillJson } from './helpers.js';

const GPX = `<?xml version="1.0" encoding="UTF-8"?>
<gpx version="1.1" creator="spec" xmlns="http://www.topografix.com/GPX/1/1">
  <wpt lat="47.5" lon="-3.1"><name>Fuel berth</name></wpt>
  <rte><name>Home run</name><rtept lat="47.5" lon="-3.1"/><rtept lat="47.6" lon="-3.2"/></rte>
</gpx>`;
// As the server holds them: [longitude, latitude].
const WAYPOINT = [-3.1, 47.5];
const ROUTE = [[-3.1, 47.5], [-3.2, 47.6]];

const gpxFile = (name, text) => ({ name, mimeType: 'application/gpx+xml', buffer: Buffer.from(text) });

/** A server that keeps what is written to it: `stored[type][id]`. */
async function writableResources(page) {
    const stored = { routes: {}, waypoints: {}, notes: {}, regions: {} };
    await page.route(/\/signalk\/v2\/api\/resources\/(routes|waypoints|notes|regions)(\/[\w-]+)?(\?.*)?$/, route => {
        const request = route.request();
        const [, type, id] = /\/resources\/(\w+)(?:\/([\w-]+))?/.exec(new URL(request.url()).pathname);
        const all = stored[type];
        if (request.method() === 'PUT') all[id] = request.postDataJSON();
        const found = id ? all[id] : all;
        return fulfillJson(route, found ? 200 : 404, found ?? {});
    });
    return stored;
}

test('a GPX file is imported, listed, exported and imported again; another file is told', async ({ page }) => {
    const stored = await writableResources(page);
    await page.goto('resources');
    const input = page.locator('input[type="file"]');
    const toast = (text) => page.locator('.toast-item', { hasText: text });
    const tab = (name) => page.getByRole('tab', { name }).click();
    const names = (type) => Object.values(stored[type]).map(r => r.name);
    const places = () => [
        Object.values(stored.waypoints).map(w => w.feature.geometry.coordinates),
        Object.values(stored.routes).map(r => r.feature.geometry.coordinates),
    ];

    /** Picks `file`, which has one route, and takes the route's name. */
    async function importRoute(file, told) {
        await input.setInputFiles(file);
        await page.getByRole('alertdialog').getByRole('button', { name: 'Import', exact: true }).click();
        await expect(toast(told)).toBeVisible();
    }

    /** Exports the row of `name` as GPX, and returns the file. */
    async function exportRow(name) {
        await page.getByRole('row', { name }).getByRole('button', { name: 'Export' }).click();
        const downloaded = page.waitForEvent('download');
        await page.getByRole('alertdialog').getByRole('button', { name: 'GPX', exact: true }).click();
        const download = await downloaded;
        expect(download.suggestedFilename()).toMatch(/\.gpx$/);
        return gpxFile(download.suggestedFilename(), await readFile(await download.path(), 'utf8'));
    }

    await importRoute(gpxFile('passage.gpx', GPX), 'Imported 1 route, 1 waypoint');
    expect([names('waypoints'), names('routes')]).toEqual([['Fuel berth'], ['Home run']]);
    expect(places()).toEqual([[WAYPOINT], [ROUTE]]);
    await expect(page.getByRole('cell', { name: 'Home run' })).toBeVisible();
    const routeFile = await exportRow(/Home run/);
    await tab(/Waypoints/);
    await expect(page.getByRole('cell', { name: 'Fuel berth' })).toBeVisible();
    const waypointFile = await exportRow(/Fuel berth/);

    stored.routes = {};
    stored.waypoints = {};
    await page.getByRole('button', { name: 'Refresh' }).click();
    await expect(page.getByText('No waypoints on the server.')).toBeVisible();
    await importRoute(routeFile, 'Imported 1 route, 0 waypoints');
    await input.setInputFiles(waypointFile);
    await expect(toast('Imported 0 routes, 1 waypoint')).toBeVisible();
    expect([names('waypoints'), names('routes')]).toEqual([['Fuel berth'], ['Home run']]);
    expect(places()).toEqual([[WAYPOINT], [ROUTE]]);
    await expect(page.getByRole('cell', { name: 'Fuel berth' })).toBeVisible();

    await input.setInputFiles(gpxFile('notes.gpx', 'Bring the spare anchor.'));
    await expect(toast('Import failed: Unrecognised import format')).toBeVisible();
});
