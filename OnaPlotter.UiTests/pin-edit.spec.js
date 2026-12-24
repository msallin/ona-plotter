// Waypoints, notes and circles from their dialog on the chart. What can go
// wrong with them is tested on the page in C# (MapPagePinDialogTests). The
// server is stubbed and never sends the delta of a write.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test pin-edit.spec.js

import { test, expect } from './fixtures.js';
import { centreOn, controllableStream, fulfillJson, stubEmptyServer, waitForMapReady } from './helpers.js';
import { startAt } from './chartPixels.js';
import { clickAt, darkChart, openLayersAt, toggleLayers } from './editScene.js';

const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const BOAT = at(48.0, 7.85);

test.describe('Waypoints, notes and circles', () => {
    /** The resources on the server, by type and id. */
    let stored;

    test.beforeEach(async ({ page }) => {
        stored = { waypoints: {}, regions: {}, notes: {} };
        await darkChart(page);
        await stubEmptyServer(page);
        await page.route(/\/signalk\/v2\/api\/resources\/(waypoints|regions|notes)(\/[\w-]+)?$/, async route => {
            const method = route.request().method();
            if (method === 'OPTIONS') return fulfillJson(route, 200, {});
            const [, type, id] = /(\w+)(?:\/([\w-]+))?$/.exec(route.request().url().split('/resources/')[1]);
            const all = stored[type];
            if (method === 'GET') {
                if (!id) return fulfillJson(route, 200, all);
                return all[id] ? fulfillJson(route, 200, all[id]) : fulfillJson(route, 404, {});
            }
            all[id] = route.request().postDataJSON();
            return fulfillJson(route, 200, id);
        });
        await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
    });

    test('a waypoint, a note and a circle are stored where the chart was pressed, and are listed', async ({ page }) => {
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
        for (const { item, type, section, place, position } of [
            { item: 'Create Waypoint', type: 'waypoints', section: 'Waypoints', place: at(48.003, 7.846), position: b => b.feature.geometry.coordinates },
            { item: 'Add Note', type: 'notes', section: 'Notes', place: at(48.003, 7.852), position: b => [b.position.longitude, b.position.latitude] },
            { item: 'Add Region', type: 'regions', section: 'Regions', place: at(47.997, 7.846), position: b => [b.centerLon, b.centerLat] },
        ]) {
            await clickAt(page, place, { button: 'right' });
            await page.locator('.ctx-menu-item', { hasText: item }).click();
            const dialog = page.locator('.note-dialog');
            await dialog.locator('input[type="text"]').first().fill('Wreck');
            await dialog.getByRole('button', { name: 'Save', exact: true }).click();
            await expect(dialog).toHaveCount(0);

            const [longitude, latitude] = position(Object.values(stored[type])[0]);
            expect(Math.abs(latitude - place.latitude)).toBeLessThan(1.5e-4);
            expect(Math.abs(longitude - place.longitude)).toBeLessThan(1.5e-4);
            await openLayersAt(page, section, 'Wreck');
            await toggleLayers(page);
        }
    });
});
