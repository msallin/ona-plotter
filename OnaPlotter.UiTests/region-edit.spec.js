// Drawing and editing hazard regions on either engine when something goes
// wrong: a save the server refuses, another client changing the region
// meanwhile, a lost answer, a region that could not be read. The own boat is
// in the area, so what the helm must get from a stored region is there to see:
// the region on the chart, and its alarm. The server is stubbed. It never
// sends the delta of a write and lists no regions after the first time, so
// what the page shows of a saved region it has from the save alone.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test region-edit.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import { centreOn, controllableStream, fulfillJson, waitForMapReady } from './helpers.js';
import { startAt } from './glPixels.js';
import {
    answerDialog, clickAt, darkChart, dialog, editBar, editPoints, mouseDrag, openLayersAt, toast, toggleLayers,
} from './editScene.js';

const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const BOAT = at(48.0, 7.85);

/** A closed GeoJSON ring from [lon, lat] corners. */
const ring = (...corners) => [...corners, corners[0]];
// West of the boat, clear of it; a corner dragged to EAST_CORNER takes it in.
const REEF = ring([7.840, 48.003], [7.840, 47.997], [7.846, 47.997], [7.846, 48.003]);
const [, , REEF_CORNER] = REEF.map(([longitude, latitude]) => at(latitude, longitude));
const EAST_CORNER = at(47.9965, 7.858);
const IN_REEF = at(48.0, 7.843);
// Far from the boat, and out of sight.
const FAR = ring([7.95, 48.0], [7.96, 48.0], [7.96, 48.01]);
// Corners of a new region round the boat.
const DRAWN = [at(48.0035, 7.8440), at(47.9965, 7.8440), at(47.9965, 7.8560), at(48.0035, 7.8560)];
const IN_DRAWN = at(48.0, 7.8465);
/** The only ids a signalk-server takes for a region. */
const UUID_V4 = /^[\da-f]{8}-[\da-f]{4}-4[\da-f]{3}-[89ab][\da-f]{3}-[\da-f]{12}$/;

const region = (name, ...rings) => ({
    name, description: 'Rocks', isHazard: true,
    feature: {
        type: 'Feature', properties: {},
        geometry: rings.length === 1
            ? { type: 'Polygon', coordinates: rings }
            : { type: 'MultiPolygon', coordinates: rings.map(r => [r]) },
    },
});
const NOT_WHOLE = region('Half read', REEF, [[7.95, null], [7.96, 48.0], [7.96, 48.01], [7.95, 48.0]]);
const NO_OUTLINE = region('Unreadable', [[7.95, null], [7.96, 48.0], [7.96, 48.01], [7.95, 48.0]]);

test.describe('Region editing', () => {
    /** Every write as { method, id, body }, in order. */
    let writes;
    /** Whether the server refuses writes. */
    let refuse;
    /** Awaited once a write is stored, before its answer; no answer if false. */
    let answering;
    /** The regions on the server, by id. */
    let stored;
    /** Sends values of the stream (helpers.js, controllableStream). */
    let send;

    test.beforeEach(async ({ page }) => {
        writes = [];
        refuse = false;
        answering = async () => true;
        stored = { g1: region('Reef', REEF, FAR), g2: NOT_WHOLE, g3: NO_OUTLINE };
        let listed = false;
        await darkChart(page);
        await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => fulfillJson(route, 200, {}));
        // The app raises a hazard alarm on the server too.
        await page.route(/\/signalk\/v2\/api\/notifications(\/.*)?$/, route =>
            fulfillJson(route, 200, route.request().method() === 'POST' ? { id: 'n1' } : {}));
        await page.route(/\/signalk\/v2\/api\/resources\/regions(\/[\w-]+)?$/, async route => {
            const method = route.request().method();
            if (method === 'OPTIONS') return fulfillJson(route, 200, {});
            const [, id] = /regions(?:\/([\w-]+))?$/.exec(route.request().url());
            if (method === 'GET') {
                if (id) return stored[id] ? fulfillJson(route, 200, stored[id]) : fulfillJson(route, 404, {});
                if (listed) return fulfillJson(route, 503, {});
                listed = true;
                return fulfillJson(route, 200, stored);
            }
            const body = route.request().postDataJSON();
            writes.push({ method, id, body });
            if (refuse) return fulfillJson(route, 500, { message: 'disk full' });
            stored[id] = body;
            return await answering() ? fulfillJson(route, 200, id) : route.abort();
        });
        send = await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
    });

    const saveButton = page => editBar(page).locator('button.active');
    const cancel = page => editBar(page).locator('button', { hasText: 'Cancel' }).click();
    const alarm = (page, name) => page.locator('.alarm-banner', { hasText: name });

    /** Presses `action` of the region `name` in the Layers panel. */
    async function inLayers(page, name, action) {
        const row = await openLayersAt(page, 'Regions', name);
        await row.locator('button', { hasText: action }).click();
    }

    /** Has another client store `value` as the reef, and waits until the page has it. */
    async function storedElsewhere(page, value) {
        stored.g1 = value;
        send([{ path: 'resources.regions.g1', value }]);
        await openLayersAt(page, 'Regions', value.name);
        await toggleLayers(page);
    }

    /** Opens the reef and drags a corner of it over the boat. */
    async function dragReefOverBoat(page) {
        await inLayers(page, 'Reef', 'Edit');
        await expect(editBar(page)).toBeVisible();
        await centreOn(page, BOAT, ZOOM);
        await expect(editPoints(page)).toHaveCount(4);
        const before = await editPoints(page).nth(2).textContent();
        await mouseDrag(page, REEF_CORNER, EAST_CORNER);
        await expect(editPoints(page).nth(2)).not.toHaveText(before);
    }

    /** Opens the Add Region dialog at the boat, in `mode`. */
    async function addRegion(page, mode) {
        await clickAt(page, IN_DRAWN, { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: 'Add Region' }).click();
        await page.locator('.region-mode-toggle button', { hasText: mode }).click();
    }

    /** Waits until a tap at `position` opens the region `name`. */
    async function expectOnChart(page, name, position) {
        await clickAt(page, position);
        await expect(page.locator(popup(POPUP.region))).toContainText(name);
    }

    test('a refused save keeps the drawing, and the next one puts it on the chart and into the alarm', async ({ page }) => {
        await dragReefOverBoat(page);
        refuse = true;
        await saveButton(page).click();
        await expect(toast(page, 'failed')).toBeVisible();
        await expect(editPoints(page)).toHaveCount(4);
        await expect(alarm(page, 'Reef')).toHaveCount(0);

        refuse = false;
        await saveButton(page).click();

        await expect(editBar(page)).toHaveCount(0);
        await expect(alarm(page, 'Reef')).toBeVisible();
        const [first, second] = writes.map(w => w.body.feature.geometry.coordinates);
        expect(writes).toHaveLength(2);
        expect(second).toEqual(first);
        expect(second[1]).toEqual([FAR]);
        await expectOnChart(page, 'Reef', IN_REEF);
    });

    test('a save replaces the polygon that was opened after another client put one before it', async ({ page }) => {
        await dragReefOverBoat(page);
        await storedElsewhere(page, { ...region('Reef, surveyed', FAR, REEF), description: 'Awash' });

        await saveButton(page).click();

        await expect(editBar(page)).toHaveCount(0);
        const [{ body }] = writes;
        const [[far], [edited]] = body.feature.geometry.coordinates;
        expect(far).toEqual(FAR);
        expect([edited[0], edited[1], edited[3]]).toEqual([REEF[0], REEF[1], REEF[3]]);
        expect(edited[2]).not.toEqual(REEF[2]);
        expect({ name: body.name, description: body.description }).toEqual({ name: 'Reef, surveyed', description: 'Awash' });
    });

    test('a save of a polygon another client removed is refused, and a new region then is a new one', async ({ page }) => {
        await dragReefOverBoat(page);
        await storedElsewhere(page, region('Reef, gone', FAR));

        await saveButton(page).click();
        await expect(toast(page, 'changed or removed on another plotter')).toBeVisible();
        await expect(editBar(page)).toBeVisible();
        expect(writes).toEqual([]);

        await cancel(page);
        await answerDialog(page, 'Discard');
        await expect(editBar(page)).toHaveCount(0);
        await addRegion(page, 'Polygon');
        await page.locator('.note-dialog button', { hasText: 'Start drawing' }).click();
        await expect(editBar(page)).toBeVisible();
        for (const [i, corner] of DRAWN.entries()) {
            await clickAt(page, corner);
            await expect(editPoints(page)).toHaveCount(i + 1);
        }
        await editBar(page).locator('input[type="checkbox"]').check();
        await editBar(page).locator('input[type="text"]').fill('Wreck');
        await saveButton(page).click();

        await expect(alarm(page, 'Wreck')).toBeVisible();
        expect(writes.map(w => w.method)).toEqual(['PUT']);
        expect(writes[0].id).toMatch(UUID_V4);
        await expectOnChart(page, 'Wreck', IN_DRAWN);
    });

    test('a new circle whose answer is lost keeps the dialog, and the next save writes over it', async ({ page }) => {
        await addRegion(page, 'Circle');
        const noteDialog = page.locator('.note-dialog');
        await noteDialog.locator('input[type="text"]').fill('Rock');
        await noteDialog.locator('input[type="checkbox"]').check();
        await noteDialog.locator('button', { hasText: '500 m' }).click();
        answering = async () => false;
        await noteDialog.locator('button', { hasText: 'Save' }).click();
        await expect(toast(page, 'may have been saved')).toBeVisible();
        await expect(noteDialog.locator('input[type="text"]')).toHaveValue('Rock');

        answering = async () => true;
        await noteDialog.locator('button', { hasText: 'Save' }).click();

        await expect(noteDialog).toHaveCount(0);
        await expect(alarm(page, 'Rock')).toBeVisible();
        await expectOnChart(page, 'Rock', IN_DRAWN);
        const [first, second] = writes.map(w => [w.id, w.body.centerLat, w.body.centerLon]);
        expect(second).toEqual(first);
        expect(first[0]).toMatch(UUID_V4);
        expect(Math.abs(first[1] - IN_DRAWN.latitude)).toBeLessThan(1.5e-4);
    });

    test('an edit whose answer is lost stays open, and the next save finds what that one stored', async ({ page }) => {
        await dragReefOverBoat(page);
        answering = async () => false;
        await saveButton(page).click();
        await expect(toast(page, 'may have been saved')).toBeVisible();
        await expect(editBar(page)).toBeVisible();

        answering = async () => true;
        await saveButton(page).click();

        await expect(editBar(page)).toHaveCount(0);
        await expect(alarm(page, 'Reef')).toBeVisible();
        const [first, second] = writes.map(w => w.body);
        expect(writes).toHaveLength(2);
        expect(second).toEqual(first);
    });

    test('the answer to the save of a circle does not close the dialog of the next one', async ({ page }) => {
        const answer = Promise.withResolvers();
        answering = () => answer.promise;
        const noteDialog = page.locator('.note-dialog');
        await addRegion(page, 'Circle');
        await noteDialog.locator('input[type="text"]').fill('Rock');
        await noteDialog.locator('input[type="checkbox"]').check();
        await noteDialog.locator('button', { hasText: '500 m' }).click();
        await noteDialog.locator('button', { hasText: 'Save' }).click();
        await expect.poll(() => writes.length).toBe(1);
        await noteDialog.locator('button', { hasText: 'Cancel' }).click();
        await expect(noteDialog).toHaveCount(0);
        await addRegion(page, 'Circle');
        await noteDialog.locator('input[type="text"]').fill('Wreck');
        answer.resolve(true);

        await expect(alarm(page, 'Rock')).toBeVisible();
        await expect(noteDialog.locator('input[type="text"]')).toHaveValue('Wreck');
        await noteDialog.locator('button', { hasText: 'Save' }).click();
        await expect(noteDialog).toHaveCount(0);
        expect(writes.map(w => w.body.name)).toEqual(['Rock', 'Wreck']);
        expect(writes[1].id).not.toBe(writes[0].id);
    });

    test('what the helm changes while a save is under way is kept for the next one', async ({ page }) => {
        const answer = Promise.withResolvers();
        answering = () => answer.promise;
        await dragReefOverBoat(page);
        await saveButton(page).click();
        await expect.poll(() => writes.length).toBe(1);
        await editBar(page).locator('input[type="text"]').fill('Reef, big');
        answer.resolve(true);

        await expect(toast(page, 'is not saved yet')).toBeVisible();
        await expect(alarm(page, 'Reef')).toBeVisible();
        await saveButton(page).click();

        await expect(editBar(page)).toHaveCount(0);
        expect(writes.map(w => w.body.name)).toEqual(['Reef', 'Reef, big']);
        expect(writes[1].body.feature.geometry).toEqual(writes[0].body.feature.geometry);
    });

    test('Cancel and Esc ask before a changed region is lost, and not while it is being saved', async ({ page }) => {
        await dragReefOverBoat(page);
        await page.keyboard.press('Escape');
        await expect(dialog(page)).toContainText('Discard region in progress');
        await answerDialog(page, 'Keep editing');
        const answer = Promise.withResolvers();
        answering = () => answer.promise;
        await saveButton(page).click();
        await expect.poll(() => writes.length).toBe(1);

        await cancel(page);
        await expect(toast(page, 'still being saved')).toBeVisible();
        await expect(editBar(page)).toBeVisible();
        answer.resolve(true);
        await expect(editBar(page)).toHaveCount(0);
        await expect(alarm(page, 'Reef')).toBeVisible();

        await inLayers(page, 'Reef', 'Edit');
        await editBar(page).locator('input[type="text"]').fill('Other');
        await cancel(page);
        await answerDialog(page, 'Discard');
        await expect(editBar(page)).toHaveCount(0);
        expect(writes).toHaveLength(1);
    });

    test('a save that ends after the helm left the chart is on it when the helm is back', async ({ page }) => {
        const answer = Promise.withResolvers();
        answering = () => answer.promise;
        await dragReefOverBoat(page);
        await saveButton(page).click();
        await expect.poll(() => writes.length).toBe(1);
        await page.locator('a[href="resources"]').first().click();
        await expect(dialog(page)).toContainText('still being saved');
        await answerDialog(page, 'Confirm');
        await expect(page).toHaveURL(/resources$/);
        answer.resolve(true);
        await expect(toast(page, 'Updated region')).toBeVisible();

        await page.locator('a[href="map"]').first().click();
        await waitForMapReady(page);
        await expect(alarm(page, 'Reef')).toBeVisible();
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    });

    test('a save of a region that is gone says so, and the next one stores the drawing as a new region', async ({ page }) => {
        await dragReefOverBoat(page);
        delete stored.g1;
        await saveButton(page).click();
        await expect(toast(page, 'not on the server any more')).toBeVisible();
        expect(writes).toEqual([]);

        await saveButton(page).click();

        await expect(editBar(page)).toHaveCount(0);
        await expect(alarm(page, 'Reef')).toBeVisible();
        expect(writes[0].id).toMatch(UUID_V4);
        expect(writes[0].body.description).toBe('Rocks');
    });

    test('a region that was not read whole is refused before the drawing', async ({ page }) => {
        await inLayers(page, 'Half read', 'Edit');
        await expect(toast(page, 'could not be read')).toBeVisible();
        await expect(editBar(page)).toHaveCount(0);

        await inLayers(page, 'Unreadable', 'Focus');
        await expect(toast(page, 'has no outline')).toBeVisible();
    });
});
