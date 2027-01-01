// Drawing a hazard region and dragging one, up to what the helm must get from
// it: the region on the chart, and its alarm, with the own boat in the area.
// What else can go wrong with a save is tested on the page in C#
// (MapPageEditTests). The server is stubbed. It never sends the delta of a
// write and lists no regions after the first time, so what the page shows of a
// saved region it has from the save alone.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test region-edit.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import { centreOn, controllableStream, fulfillJson, tapUntilOpen, waitForMapReady } from './helpers.js';
import { startAt } from './chartPixels.js';
import {
    answerDialog, clickAt, darkChart, dialog, editBar, editPoints, mouseDrag, openLayersAt, toast,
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

test.describe('Region editing', () => {
    /** Every write as { method, id, body }, in order. */
    let writes;
    /** Whether the server refuses writes. */
    let refuse;
    /** The regions on the server, by id. */
    let stored;

    test.beforeEach(async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 50[03] .*\/resources\/regions/);
        writes = [];
        refuse = false;
        stored = { g1: region('Reef', REEF, FAR) };
        let listed = false;
        await darkChart(page);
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
            return fulfillJson(route, 200, id);
        });
        await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
    });

    const saveButton = page => editBar(page).locator('button.active');
    const alarm = (page, name) => page.locator('.alarm-banner', { hasText: name });

    /** Opens the reef and drags a corner of it over the boat. */
    async function dragReefOverBoat(page) {
        const row = await openLayersAt(page, 'Regions', 'Reef');
        await row.locator('button', { hasText: 'Edit' }).click();
        await expect(editBar(page)).toBeVisible();
        await centreOn(page, BOAT, ZOOM);
        await expect(editPoints(page)).toHaveCount(4);
        const before = await editPoints(page).nth(2).textContent();
        await mouseDrag(page, REEF_CORNER, EAST_CORNER);
        await expect(editPoints(page).nth(2)).not.toHaveText(before);
    }

    /** Waits until a tap at `position` opens the region `name`. The chart
     *  draws a saved region a little after the edit has ended, and a tap before
     *  that finds nothing. Not for during an edit: each tap adds a corner. */
    async function expectOnChart(page, name, position) {
        await tapUntilOpen(page, POPUP.region, () => position);
        await expect(page.locator(popup(POPUP.region))).toContainText(name);
    }

    // A tap meant to stop waiting can come when the save has just ended.
    // On a touch screen the buttons are padded for a finger.
    test.describe('on a touch screen', () => {
        test.use({ hasTouch: true });

        for (const [width, height] of [[360, 740], [740, 360]]) {
            test(`at ${width}x${height} Cancel comes back where "Stop waiting" stood`, async ({ page }) => {
                await dragReefOverBoat(page);
                await page.setViewportSize({ width, height });
                let release;
                const held = new Promise(resolve => { release = resolve; });
                await page.route(/\/resources\/regions\/g1$/, async route => {
                    if (route.request().method() !== 'PUT') return route.fallback();
                    await held;
                    return route.fulfill({ status: 500, contentType: 'application/json', body: '{"message":"disk full"}' });
                });
                await saveButton(page).click();
                const stop = editBar(page).getByRole('button', { name: 'Stop waiting' });
                await expect(stop).toBeEnabled({ timeout: 10_000 });
                const box = await stop.boundingBox();

                release();
                const cancel = editBar(page).getByRole('button', { name: 'Cancel', exact: true });
                await expect(cancel).toBeVisible();

                expect(await cancel.boundingBox()).toEqual(box);
            });
        }
    });

    test('a refused save keeps the drawing, and the next one puts it on the chart and into the alarm', async ({ page }) => {
        await dragReefOverBoat(page);
        await page.keyboard.press('Escape');
        await expect(dialog(page)).toContainText('Discard region in progress');
        await answerDialog(page, 'Keep editing');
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

    test('a polygon drawn on the chart is a new region, on the chart and in the alarm', async ({ page }) => {
        // Positions as degrees, minutes and seconds, the longest way to write one.
        const speedCard = page.locator('.hud-stack-tl .hud-card');
        await speedCard.click({ position: { x: 8, y: 8 } });
        await page.getByTitle('Show positions as DMS').click();
        await speedCard.click({ position: { x: 8, y: 8 } });
        await clickAt(page, IN_DRAWN, { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: 'Add Region' }).click();
        await page.locator('.region-mode-toggle button', { hasText: 'Polygon' }).click();
        await page.locator('.note-dialog button', { hasText: 'Start drawing' }).click();
        await expect(editBar(page)).toBeVisible();
        for (const [i, corner] of DRAWN.entries()) {
            await clickAt(page, corner);
            await expect(editPoints(page)).toHaveCount(i + 1);
            await expect(editPoints(page).nth(i)).toContainText('"N');
            expect(await editPoints(page).nth(i).evaluate(e => e.scrollWidth - e.clientWidth)).toBeLessThanOrEqual(0);
        }
        await editBar(page).locator('input[type="checkbox"]').check();
        await editBar(page).locator('input[type="text"]').fill('Wreck');
        await saveButton(page).click();

        await expect(alarm(page, 'Wreck')).toBeVisible();
        expect(writes.map(w => w.method)).toEqual(['PUT']);
        expect(writes[0].id).toMatch(UUID_V4);
        await expect(editBar(page)).toHaveCount(0);
        await expectOnChart(page, 'Wreck', IN_DRAWN);
    });
});
