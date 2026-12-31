// Editing a saved route and a saved region, opened from the
// Layers panel and driven the way the helm does: taps, drags, the vertex
// list and the edit bar. What a save sends is what the spec checks: the
// edited points and, untouched, everything else the resource holds. The tools
// (date line, turned chart) and the page round them (copies, drafts, other
// clients) are tested in C# (EditLayerTests, MapPageEditTests). No SignalK
// server: the resources, their PUTs and the stream are stubbed.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-edit.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { centreOn, controllableStream, emulateVisibility, fulfillJson, screenPointOf, waitForMapReady } from './helpers.js';
import { loseAndRestoreContext, startAt } from './chartPixels.js';
import {
    between, clickAt, darkChart, editBar, editPoints, mouseDrag, openLayersAt, pixelsAt, touchDrag,
} from './editScene.js';

const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const MIDDLE = at(48.0, 7.85);
// The points lie within 150 px of the middle: clear of the HUD in the corners.
const FREE = at(47.9955, 7.8605);

// More digits than the panel shows, an altitude, and fields only another
// client knows: none of it is the editor's to drop.
const ROUTE = {
    name: 'Harbour run', description: 'Mind the ferry', plannedBy: 'other-client',
    feature: {
        type: 'Feature', id: '',
        geometry: { type: 'LineString', coordinates: [[7.8412345678, 47.9971234567, 3.5], [7.8501234567, 48.0031234567, 0], [7.8581234567, 48.0001234567, 2]] },
        properties: { draft: 1.8, coordinatesMeta: [{ name: 'Mole' }, { name: 'Fairway', depth: 7 }, { href: '/resources/waypoints/w1' }] },
    },
};
const HOLE = [[7.848, 48.0], [7.85, 48.0], [7.85, 48.001], [7.848, 48.0]];
const REGION = {
    name: 'Shoals', description: 'Two banks', isHazard: true, survey: 'BSH 2024',
    feature: {
        type: 'Feature', id: '',
        geometry: {
            type: 'MultiPolygon',
            coordinates: [
                [[[7.8412345678, 47.9971234567], [7.8571234567, 47.9971234567], [7.8501234567, 48.0041234567], [7.8412345678, 47.9971234567]], HOLE],
                [[[7.9, 48.0], [7.91, 48.0], [7.9, 48.01], [7.9, 48.0]]],
            ],
        },
        properties: { depth: 1.2 },
    },
};
const position = ([longitude, latitude]) => at(latitude, longitude);
const ROUTE_AT = ROUTE.feature.geometry.coordinates.map(position);
const REGION_AT = REGION.feature.geometry.coordinates[0][0].slice(0, 3).map(position);

/** The edit line's and its handles' colour. */
const EDIT_COLOR = '#a78bfa';
// A 24 px disc in it, less its number and rim.
const HANDLE_PIXELS = 100;
const HANDLE_HALF = 9;
/** --map-bearing, the active route's legs ahead, drawn at 0.8. */
const LEG_COLOR = '#22d3ee';
const LEG_TOLERANCE = 60;
const LEG_PIXELS = 5;
const LEG_HALF = 6;

test.describe('Editing on the chart', () => {
    /** Body of every PUT of a route or region, in order. */
    let puts;
    /** What the server holds. */
    let stored;

    test.beforeEach(async ({ page }) => {
        puts = [];
        stored = { routes: { r1: ROUTE }, regions: { g1: REGION } };
        await darkChart(page);
        await page.route(/\/signalk\/v2\/api\/resources\/(routes|regions)(\/[\w-]+)?$/, route => {
            const [, kind, id] = /resources\/(routes|regions)(?:\/([\w-]+))?$/.exec(route.request().url());
            if (route.request().method() === 'PUT') {
                const body = route.request().postDataJSON();
                puts.push(body);
                stored[kind][id] = body;
            }
            const found = id ? stored[kind][id] : stored[kind];
            return fulfillJson(route, found ? 200 : 404, found ?? {});
        });
        await controllableStream(page, []);
        await startAt(page, MIDDLE, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
    });

    /** Opens `name` in the editor from the Layers panel. */
    async function edit(page, section, name) {
        const row = await openLayersAt(page, section, name);
        await row.locator(`button[title="Edit ${section === 'Routes' ? 'route' : 'region'}"]`).click();
        await expect(editBar(page)).toBeVisible();
        await centreOn(page, MIDDLE, ZOOM);
    }
    const editRoute = page => edit(page, 'Routes', ROUTE.name);
    const editRegion = page => edit(page, 'Regions', REGION.name);

    /** Whether two positions are within the pixel a pointer can be off (and
     * the panel's rounding). */
    const near = (a, b) => Math.abs(a.latitude - b.latitude) < 1.5e-4 && Math.abs(a.longitude - b.longitude) < 2e-4;

    /** Waits until the editor holds `points`, in the panel's list and as
     * handles on the canvas. */
    async function expectEditing(page, points) {
        const texts = editPoints(page);
        await expect.poll(async () => {
            const shown = (await texts.allTextContents()).map(t => {
                // 48°00.180'N 007°50.760'E
                const [lat, lon] = [...t.matchAll(/(\d+)°([\d.]+)'([NSEW])/g)]
                    .map(([, degrees, minutes, side]) => ('NE'.includes(side) ? 1 : -1) * (+degrees + minutes / 60));
                return at(lat, lon);
            });
            return shown.length === points.length && shown.every((s, i) => near(s, points[i]));
        }, { message: `the list to show ${JSON.stringify(points)}` }).toBe(true);
        await expect.poll(async () => Math.min(...await pixelsAt(page, points, EDIT_COLOR, HANDLE_HALF)),
            { message: 'the handles on the canvas' }).toBeGreaterThanOrEqual(HANDLE_PIXELS);
    }

    /** Saves, and returns the resource it put on the server. */
    async function save(page) {
        await editBar(page).locator('button[title^="Save r"]').click();
        await expect(editBar(page)).toHaveCount(0);
        expect(puts).toHaveLength(1);
        return puts[0];
    }

    test('a route takes a new end, a point in a leg and a moved one, and keeps the rest', async ({ page }) => {
        await editRoute(page);
        const [first, second, third] = ROUTE_AT;
        await expectEditing(page, ROUTE_AT);

        await clickAt(page, FREE);
        await expectEditing(page, [first, second, third, FREE]);
        const middle = between(first, second);
        await clickAt(page, middle);
        await expectEditing(page, [first, middle, second, third, FREE]);
        const moved = at(48.0045, 7.846);
        await mouseDrag(page, second, moved);
        await expectEditing(page, [first, middle, moved, third, FREE]);

        const { feature, description, plannedBy } = await save(page);
        const sent = feature.geometry.coordinates;
        expect(sent.map(position).map((p, i) => near(p, [first, middle, moved, third, FREE][i]))).toEqual([true, true, true, true, true]);
        // The points nobody touched keep every digit, altitude and name.
        const [start, , end] = ROUTE.feature.geometry.coordinates;
        expect([sent[0], sent[3]]).toEqual([start, end]);
        expect(feature.properties).toMatchObject({ draft: 1.8 });
        const meta = feature.properties.coordinatesMeta;
        expect(meta).toHaveLength(5);
        expect([meta[0], meta[3]]).toMatchObject([{ name: 'Mole' }, { href: '/resources/waypoints/w1' }]);
        expect({ description, plannedBy }).toEqual({ description: ROUTE.description, plannedBy: ROUTE.plannedBy });
    });

    test.describe('on Chromium', () => {
        test.skip(({ browserName }) => browserName !== 'chromium', `Chromium only: ${SHORT_RUN}`);

        test('the button and Ctrl+Z take the changes of a route back, a drag as one', async ({ page }) => {
            await editRoute(page);
            const [first, second, third] = ROUTE_AT;
            const moved = at(48.0045, 7.846);
            await mouseDrag(page, second, moved);
            await clickAt(page, FREE);
            await expectEditing(page, [first, moved, third, FREE]);

            await editBar(page).getByRole('button', { name: 'Undo the last change' }).click();
            await expectEditing(page, [first, moved, third]);
            await page.keyboard.press('Control+z');
            await expectEditing(page, ROUTE_AT);
            await expect(editBar(page).getByRole('button', { name: 'Undo the last change' })).toBeDisabled();
        });

        test('Escape answers the discard question and keeps the edit, wherever the focus is', async ({ page }) => {
            await editRoute(page);
            await page.locator('.route-edit-bar button[title="Reverse waypoint order"]').click();
            const question = page.locator('.confirm-dialog');

            for (const focusTheQuestion of [false, true]) {
                await page.keyboard.press('Escape');
                await expect(question).toContainText('Discard route');
                if (focusTheQuestion) await question.locator('.confirm-btn-cancel').focus();
                await page.keyboard.press('Escape');

                await expect(question).toHaveCount(0);
                await expect(editBar(page)).toBeVisible();
            }
        });

        test('a region with a moved vertex, after an undo, keeps its hole, its other polygon and its hazard flag', async ({ page }) => {
            await editRegion(page);
            const [first, second, third] = REGION_AT;
            await clickAt(page, FREE);
            await expectEditing(page, [first, second, third, FREE]);
            await editBar(page).locator('button[title="Remove last vertex"]').click();
            await expectEditing(page, REGION_AT);
            const moved = at(48.0045, 7.846);
            await mouseDrag(page, third, moved);
            await expectEditing(page, [first, second, moved]);

            const body = await save(page);

            expect(body).toMatchObject({ isHazard: true, survey: REGION.survey, description: REGION.description });
            const { type, coordinates: [[outer, ...holes], ...others] } = body.feature.geometry;
            expect(type).toBe('MultiPolygon');
            expect(near(position(outer[2]), moved)).toBe(true);
            const stored = REGION.feature.geometry.coordinates;
            expect([outer[0], outer[1], outer[3]]).toEqual([stored[0][0][0], stored[0][0][1], stored[0][0][3]]);
            expect({ holes, others }).toEqual({ holes: [HOLE], others: [stored[1]] });
        });
    });

    test('an edit of the active route is still open after a sleep and a lost context', async ({ page }) => {
        const [first, second, third] = ROUTE_AT;
        let next = 0;
        await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => fulfillJson(route, 200, {
            activeRoute: { href: '/resources/routes/r1', name: ROUTE.name, pointIndex: next, pointTotal: 3 },
            nextPoint: { type: 'RoutePoint', position: ROUTE_AT[next] },
        }));
        await emulateVisibility(page);
        await page.reload();
        await waitForMapReady(page);
        await centreOn(page, MIDDLE, ZOOM);
        /** Waits until the active route's last leg shows from `from`, or none of it does (null). */
        const expectLastLeg = from => expect.poll(
            async () => (await pixelsAt(page, [between(from ?? second, third)], LEG_COLOR, LEG_HALF, LEG_TOLERANCE))[0] >= LEG_PIXELS,
            { message: 'the active route\'s last leg' }).toBe(from !== null);
        await expectLastLeg(second);
        await editRoute(page);
        const moved = at(48.0045, 7.846);
        await mouseDrag(page, second, moved);
        await expectLastLeg(null);

        // The next link reads a course that went on to the next leg.
        await page.evaluate(() => window.__setHidden(true));
        next = 1;
        const course = page.waitForResponse(/\/navigation\/course$/);
        await page.evaluate(() => window.__setHidden(false));
        await course;
        await loseAndRestoreContext(page);

        await expectEditing(page, [first, moved, third]);
        await expectLastLeg(null);
        await save(page);
        await expectLastLeg(moved);
    });

    test.describe('a long route on a phone', () => {
        test.use({ viewport: { width: 390, height: 844 } });
        test.skip(({ browserName }) => browserName !== 'chromium', `Chromium only: ${SHORT_RUN}`);

        // 200 points along a line north of the middle.
        const COORDS = Array.from({ length: 200 }, (_, i) => [7.84 + i * 0.0001, 48.003]);
        const LONG = {
            name: 'Long passage',
            feature: { type: 'Feature', id: '', geometry: { type: 'LineString', coordinates: COORDS }, properties: {} },
        };

        test('draws the rows in view, removes one far down and shows an added one', async ({ page }) => {
            stored.routes = { r1: LONG };
            await page.reload();
            await waitForMapReady(page);
            await edit(page, 'Routes', LONG.name);
            const header = page.locator('.route-edit-list-header');
            await header.click();
            const rows = page.locator('.route-edit-wp-row');
            const count = page.locator('.route-edit-list-count');
            await expect(count).toHaveText('200');
            await expect.poll(() => rows.count()).toBeGreaterThan(0);
            expect(await rows.count()).toBeLessThan(60);

            const items = page.locator('.route-edit-list-items');
            await items.evaluate(el => { el.scrollTop = 149 * 44; });
            const row = rows.filter({ has: page.getByRole('button', { name: 'Remove waypoint 150', exact: true }) });
            const after = await rows.filter({ has: page.getByRole('button', { name: 'Remove waypoint 151', exact: true }) })
                .locator('.route-edit-wp-coord').textContent();
            await row.getByRole('button').click();
            await expect(count).toHaveText('199');
            await expect(row.locator('.route-edit-wp-coord')).toHaveText(after);

            // Added at once, while the list still draws its first rows.
            const { x, y } = await screenPointOf(page, FREE);
            await items.evaluate(el => { el.scrollTop = 0; });
            await page.mouse.click(x, y);
            await expect(count).toHaveText('200');
            await expect(page.getByRole('button', { name: 'Remove waypoint 200', exact: true })).toBeInViewport({ ratio: 1 });
        });
    });

    test.describe('by touch', () => {
        test.use({ hasTouch: true });

        test('a finger moves a vertex', async ({ page, browserName }) => {
            chromiumOnly(browserName, 'the drag goes through the DevTools protocol');
            await editRegion(page);
            const moved = at(48.0045, 7.846);

            await touchDrag(page, REGION_AT[2], moved);

            await expectEditing(page, [REGION_AT[0], REGION_AT[1], moved]);
        });
    });
});
