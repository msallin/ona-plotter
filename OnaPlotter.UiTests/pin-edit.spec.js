// Waypoints and notes from their dialog on the chart, on either engine, and a
// trip saved as a route on the History page, when something goes wrong: a lost
// answer, the context menu opened elsewhere meanwhile, a note that is gone, a
// waypoint that becomes a MOB one. The
// server is stubbed and never sends the delta of a write.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test pin-edit.spec.js

import { test, expect } from './fixtures.js';
import { CORS_HEADERS, centreOn, controllableStream, waitForMapReady } from './helpers.js';
import { startAt } from './glPixels.js';
import { clickAt, darkChart } from './editScene.js';

const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const BOAT = at(48.0, 7.85);
const HERE = at(48.003, 7.846);
/** Beside the dialog, which covers the middle of the chart. */
const ELSEWHERE = at(47.998, 7.876);
/** The only ids a signalk-server takes for a new resource. */
const UUID_V4 = /^[\da-f]{8}-[\da-f]{4}-4[\da-f]{3}-[89ab][\da-f]{3}-[\da-f]{12}$/;
const NOTE = {
    title: 'Dock', description: 'Shallow', position: at(48.004, 7.852), mimeType: 'text/plain',
};

const BUOY = {
    name: 'Buoy', feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [7.852, 48.004] } },
};
const MOB = { ...BUOY, feature: { ...BUOY.feature, properties: { isMob: true } } };

/** An hour under way, as the History API returns it. */
function history() {
    const t0 = Date.parse('2026-12-19T08:00:00Z');
    const time = i => new Date(t0 + i * 30_000).toISOString();
    return {
        context: 'vessels.self',
        range: { from: time(0), to: time(120) },
        values: [
            { path: 'navigation.position', method: 'first' },
            { path: 'navigation.speedOverGround', method: 'average' },
        ],
        data: Array.from({ length: 120 }, (_, i) => [time(i), [10.16 + i * 0.001, 54.36], 3.2]),
    };
}

test.describe('Waypoints, notes and trips', () => {
    /** Every write as { type, method, id, body }, in order. */
    let writes;
    /** Whether a write is answered once it is stored. */
    let answers;
    /** The resources on the server, by type and id. */
    let stored;
    /** Sends values of the stream (helpers.js, controllableStream). */
    let send;

    test.beforeEach(async ({ page }) => {
        writes = [];
        answers = true;
        stored = { routes: {}, waypoints: { w1: BUOY }, regions: {}, notes: { n1: NOTE } };
        await darkChart(page);
        const json = (body, status = 200) =>
            ({ status, contentType: 'application/json', headers: CORS_HEADERS, body: JSON.stringify(body) });
        await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => route.fulfill(json({})));
        await page.route(/\/signalk\/v2\/api\/history\/values.*/, route => route.fulfill(json(history())));
        await page.route(/\/signalk\/v2\/api\/resources\/(routes|waypoints|regions|notes)(\/[\w-]+)?$/, async route => {
            const method = route.request().method();
            if (method === 'OPTIONS') return route.fulfill(json({}));
            const [, type, id] = /(\w+)(?:\/([\w-]+))?$/.exec(route.request().url().split('/resources/')[1]);
            const all = stored[type];
            if (method === 'GET') {
                if (!id) return route.fulfill(json(all));
                return route.fulfill(all[id] ? json(all[id]) : json({}, 404));
            }
            const body = route.request().postDataJSON();
            writes.push({ type, method, id, body });
            all[id] = body;
            return answers ? route.fulfill(json(id)) : route.abort();
        });
        send = await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
    });

    const toast = (page, text) => page.locator('.toast-item', { hasText: text });
    const dialog = page => page.locator('.note-dialog');
    const save = page => dialog(page).getByRole('button', { name: 'Save', exact: true }).click();

    async function openChart(page) {
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
    }

    /** Opens the Layers panel at the row of `name` in `section`. */
    async function rowInLayers(page, section, name) {
        const header = page.locator('.chart-panel .section-toggle', { hasText: section });
        if (!await header.isVisible()) await page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();
        await header.waitFor();
        const row = page.locator('.chart-panel .chart-item', { hasText: name });
        if (await row.count() === 0) await header.click();
        await expect(row).toBeVisible();
        return row;
    }

    for (const { item, label, type, position } of [
        { item: 'Create Waypoint', label: 'Waypoint name', type: 'waypoints', position: b => b.feature.geometry.coordinates },
        { item: 'Add Note', label: 'Note title', type: 'notes', position: b => [b.position.longitude, b.position.latitude] },
    ]) {
        test(`${item}: a lost answer keeps the dialog and its place, and the next save writes over it`, async ({ page }) => {
            await openChart(page);
            await clickAt(page, HERE, { button: 'right' });
            await page.locator('.ctx-menu-item', { hasText: item }).click();
            await dialog(page).getByLabel(label).fill('Wreck');
            answers = false;
            await save(page);
            await expect(toast(page, 'may have been saved')).toBeVisible();
            await expect(dialog(page).getByLabel(label)).toHaveValue('Wreck');

            await clickAt(page, ELSEWHERE, { button: 'right' });
            await expect(page.locator('.map-context-menu')).toBeVisible();
            answers = true;
            await save(page);

            await expect(dialog(page)).toHaveCount(0);
            expect(writes.map(w => [w.type, w.method])).toEqual([[type, 'PUT'], [type, 'PUT']]);
            expect(writes[0].id).toMatch(UUID_V4);
            expect(writes[1].id).toBe(writes[0].id);
            for (const { body } of writes) {
                const [longitude, latitude] = position(body);
                expect(Math.abs(latitude - HERE.latitude)).toBeLessThan(1.5e-4);
                expect(Math.abs(longitude - HERE.longitude)).toBeLessThan(1.5e-4);
            }
            await rowInLayers(page, type === 'notes' ? 'Notes' : 'Waypoints', 'Wreck');
        });
    }

    test('an edit writes only what was changed; of a note that is gone the next save makes a new one', async ({ page }) => {
        await openChart(page);
        const row = await rowInLayers(page, 'Notes', 'Dock');
        stored.notes.n1 = { ...NOTE, title: 'Quay' };
        await row.locator('button', { hasText: 'Edit' }).click();
        await dialog(page).getByLabel('Note description').fill('Deep');
        await save(page);
        await expect(dialog(page)).toHaveCount(0);
        expect(writes).toEqual([{ type: 'notes', method: 'PUT', id: 'n1', body: { ...NOTE, title: 'Quay', description: 'Deep' } }]);

        await (await rowInLayers(page, 'Notes', 'Quay')).locator('button', { hasText: 'Edit' }).click();
        delete stored.notes.n1;
        await dialog(page).getByLabel('Note title').fill('Pier');
        await save(page);
        await expect(toast(page, 'not on the server any more')).toBeVisible();
        expect(writes).toHaveLength(1);
        await save(page);

        await expect(dialog(page)).toHaveCount(0);
        expect(writes[1].id).toMatch(UUID_V4);
        expect(writes[1].body).toMatchObject({ title: 'Pier', description: 'Deep', position: NOTE.position });
    });

    test('a waypoint that becomes a MOB one is neither edited nor deleted, in the middle of either', async ({ page }) => {
        await openChart(page);
        await (await rowInLayers(page, 'Waypoints', 'Buoy')).locator('button', { hasText: 'Edit' }).click();
        await dialog(page).getByLabel('Waypoint name').fill('Mark');
        stored.waypoints.w1 = MOB;
        await save(page);
        await expect(toast(page, 'it is a MOB waypoint')).toBeVisible();
        await dialog(page).getByRole('button', { name: 'Cancel', exact: true }).click();

        stored.waypoints.w1 = BUOY;
        send([{ path: 'resources.waypoints.w1', value: BUOY }]);
        await (await rowInLayers(page, 'Waypoints', 'Buoy')).locator('button', { hasText: 'Delete' }).click();
        await expect(page.locator('.confirm-dialog')).toBeVisible();
        stored.waypoints.w1 = MOB;
        send([{ path: 'resources.waypoints.w1', value: MOB }]);
        await expect(page.locator('.chart-panel .chart-item', { hasText: 'Buoy' }).locator('button', { hasText: 'Delete' })).toHaveCount(0);
        await page.locator('.confirm-dialog').getByRole('button', { name: 'Confirm', exact: true }).click();
        await expect(toast(page, "MOB waypoint 'Buoy' cannot be deleted")).toBeVisible();
        expect(writes).toEqual([]);
    });

    test('a trip whose save got no answer is one route after the next try', async ({ page }) => {
        await page.goto('history');
        await page.getByRole('button', { name: 'Table' }).click();
        const saveTrip = async name => {
            await page.locator('.trip-action-btn', { hasText: 'Save' }).first().click();
            await page.locator('.confirm-dialog input').fill(name);
            await page.locator('.confirm-dialog').getByRole('button', { name: 'Save', exact: true }).click();
        };
        answers = false;
        await saveTrip('Out');
        await expect(toast(page, 'Saving again writes over it')).toBeVisible();
        answers = true;
        await saveTrip('Out and back');
        await expect(toast(page, "Saved as route 'Out and back'")).toBeVisible();

        expect(Object.keys(stored.routes)).toEqual([writes[0].id]);
        expect(writes[0].id).toMatch(UUID_V4);
        expect(stored.routes[writes[0].id].name).toBe('Out and back');
    });
});
