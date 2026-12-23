// Editing a saved route and a saved region on either engine, opened from the
// Layers panel and driven the way the helm does: taps, drags, the vertex
// list and the edit bar. What a save sends is what the spec checks: the
// edited points and, untouched, everything else the resource holds. No
// SignalK server: the resources, their PUTs and the stream are stubbed.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-edit.spec.js

import { test, expect, chromiumOnly, feature, EXPECTED_ENGINE, FEATURE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { centreOn, controllableStream, emulateVisibility, fulfillJson, waitForMapReady } from './helpers.js';
import { loseAndRestoreContext, startAt } from './glPixels.js';
import {
    answerDialog, between, clickAt, darkChart, editBar, editPoints, mouseDrag, openLayersAt, pixelsAt, toast, toggleLayers,
    touchDrag, turnTo,
} from './editScene.js';

const GL = EXPECTED_ENGINE === ENGINE.gl;
const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const MIDDLE = at(48.0, 7.85);
const DATE_LINE = at(0, 179.9999);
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
const REGION_OVER_DATE_LINE = {
    name: 'Date line', description: '', isHazard: false,
    feature: {
        type: 'Feature', properties: {},
        geometry: { type: 'Polygon', coordinates: [[[179.993, 0.004], [179.993, -0.004], [-179.993, -0.004], [-179.993, 0.004], [179.993, 0.004]]] },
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
const LEG_COLOR = '#06b6d4';
const LEG_TOLERANCE = 60;
const LEG_PIXELS = 5;
const LEG_HALF = 6;

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

test.describe('Editing on the chart', () => {
    /** Body of every PUT of a route or region the server had, in order. */
    let puts;
    /** Body of every PUT of a new route, in order; the first `refusals` fail. */
    let creates;
    let refusals;
    /** Whether the server fails to answer for r1 alone. */
    let isRouteDown;
    /** Sends values of the stream (helpers.js, controllableStream). */
    let send;
    /** What the server holds. */
    let stored;

    test.beforeEach(async ({ page }) => {
        puts = [];
        creates = [];
        refusals = 0;
        isRouteDown = false;
        stored = { routes: { r1: ROUTE }, regions: { g1: REGION, g2: REGION_OVER_DATE_LINE } };
        await darkChart(page);
        await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => fulfillJson(route, 200, {}));
        await page.route(/\/signalk\/v2\/api\/resources\/(routes|regions)(\/[\w-]+)?$/, route => {
            const [, kind, id] = /resources\/(routes|regions)(?:\/([\w-]+))?$/.exec(route.request().url());
            if (route.request().method() === 'PUT') {
                const body = route.request().postDataJSON();
                const isNew = !/^[rg]\d$/.test(id);
                (isNew ? creates : puts).push(body);
                if (isNew && creates.length <= refusals) return fulfillJson(route, 500, {});
                stored[kind][id] = body;
            }
            if (isRouteDown && id === 'r1') return fulfillJson(route, 500, {});
            const found = id ? stored[kind][id] : stored[kind];
            return fulfillJson(route, found ? 200 : 404, found ?? {});
        });
        send = await controllableStream(page, []);
        await startAt(page, MIDDLE, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
    });

    /** Opens `name` in the editor from the Layers panel, the chart on `middle`. */
    async function edit(page, section, name, middle = MIDDLE) {
        const row = await openLayersAt(page, section, name);
        await row.locator(`button[title="Edit ${section === 'Routes' ? 'route' : 'region'}"]`).click();
        await expect(editBar(page)).toBeVisible();
        await centreOn(page, middle, ZOOM);
    }
    const editRoute = page => edit(page, 'Routes', ROUTE.name);
    const editRegion = page => edit(page, 'Regions', REGION.name);

    /** Whether two positions are within the pixel a pointer can be off (and
     * the panel's rounding). */
    const near = (a, b) => Math.abs(a.latitude - b.latitude) < 1.5e-4 && Math.abs(a.longitude - b.longitude) < 2e-4;

    /** Waits until the editor holds `points`, in the panel's list and, on
     * Engine A, as handles on the canvas. */
    async function expectEditing(page, points) {
        const texts = editPoints(page);
        await expect.poll(async () => {
            const shown = (await texts.allTextContents()).map(t => {
                const [, lat, ns, lon, ew] = /([\d.]+)°\s*([NS])\D*?([\d.]+)°\s*([EW])/.exec(t);
                return at(ns === 'N' ? +lat : -lat, ew === 'E' ? +lon : -lon);
            });
            return shown.length === points.length && shown.every((s, i) => near(s, points[i]));
        }, { message: `the list to show ${JSON.stringify(points)}` }).toBe(true);
        if (!GL) return;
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

    for (const [section, resource, points, middle] of [
        ['Routes', ROUTE, ROUTE_AT, MIDDLE],
        ['Regions', REGION, REGION_AT, MIDDLE],
        ['Regions', REGION_OVER_DATE_LINE, REGION_OVER_DATE_LINE.feature.geometry.coordinates[0].slice(0, 4).map(position), DATE_LINE],
    ]) {
        test(`"${resource.name}" saved unchanged is not written, and with a new name keeps its geometry`, async ({ page }) => {
            await edit(page, section, resource.name, middle);
            await expectEditing(page, points);
            await editBar(page).locator('button[title^="Save r"]').click();
            await expect(editBar(page)).toHaveCount(0);
            expect(puts).toEqual([]);

            await edit(page, section, resource.name, middle);
            await expectEditing(page, points);
            await editBar(page).locator('input.route-name-input').fill('Renamed');

            const { feature, ...rest } = resource;
            expect(await save(page)).toMatchObject({ ...rest, name: 'Renamed', feature: { geometry: feature.geometry } });
        });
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

    test('a region with a moved vertex keeps its hole, its other polygon and its hazard flag', async ({ page }) => {
        await editRegion(page);
        const [first, second, third] = REGION_AT;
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

    test('a region over the date line takes a drag across it', async ({ page }) => {
        test.skip(!GL, 'Leaflet draws its two sides a world apart');
        await edit(page, 'Regions', REGION_OVER_DATE_LINE.name, DATE_LINE);
        const points = REGION_OVER_DATE_LINE.feature.geometry.coordinates[0].slice(0, 4).map(position);
        await expectEditing(page, points);
        const moved = at(0.006, -179.998);

        await mouseDrag(page, points[0], moved);

        await expectEditing(page, [moved, ...points.slice(1)]);
        const [ring] = (await save(page)).feature.geometry.coordinates;
        expect(near(position(ring[0]), moved)).toBe(true);
        expect(ring[4]).toEqual(ring[0]);
        expect(ring.slice(1, 4)).toEqual(REGION_OVER_DATE_LINE.feature.geometry.coordinates[0].slice(1, 4));
    });

    test('Undo takes a region\'s last vertex back, its row removes one', async ({ page }) => {
        await editRegion(page);
        const [first, second, third] = REGION_AT;
        await clickAt(page, FREE);
        await expectEditing(page, [first, second, third, FREE]);

        await editBar(page).locator('button[title="Remove last vertex"]').click();
        await expectEditing(page, REGION_AT);

        await page.locator('button[title="Remove vertex 2"]').click();
        await expectEditing(page, [first, third]);
        expect(puts).toEqual([]);
    });

    /** Leaves a draft: a copy of the route that the server refused. */
    async function leaveDraft(page) {
        refusals = 1;
        await editRoute(page);
        await expectEditing(page, ROUTE_AT);
        await editBar(page).locator('button[title^="Save as a new route"]').click();
        await expect(toast(page, 'Failed to save route')).toBeVisible();
        await expect(editBar(page)).toBeVisible();
    }

    /** Starts the app anew over the open edit and takes its draft up again. */
    async function restoreDraft(page) {
        // The browser asks before it lets go of an unsaved edit.
        page.once('dialog', d => d.accept());
        await page.reload();
        await answerDialog(page, 'Restore');
        await expect(editBar(page)).toBeVisible();
    }
    const pressSave = page => editBar(page).locator('button[title^="Save r"]').click();

    /** Expects every copy sent to have what the route has besides its identity. */
    function expectWholeCopies(count) {
        const { id: _id, ...original } = ROUTE.feature;
        expect(creates).toHaveLength(count);
        for (const copy of creates) {
            expect(copy).toMatchObject({ plannedBy: ROUTE.plannedBy, description: ROUTE.description, feature: original });
            expect(copy.feature).not.toHaveProperty('id');
        }
        expect(puts).toEqual([]);
    }

    test('a copy keeps what the editor does not show, also when it is saved from the draft of a failed one', async ({ page }) => {
        await leaveDraft(page);
        await restoreDraft(page);
        await pressSave(page);
        await expect(editBar(page)).toHaveCount(0);

        expectWholeCopies(2);
    });

    test('a copy of a route deleted during the edit keeps what the editor does not show', async ({ page }) => {
        await editRoute(page);
        await expectEditing(page, ROUTE_AT);
        const other = { ...structuredClone(ROUTE), name: 'Just arrived' };
        stored.routes = { r2: other };
        send([{ path: 'resources.routes.r1', value: null }, { path: 'resources.routes.r2', value: other }]);
        await openLayersAt(page, 'Routes', 'Just arrived');
        await expect(page.locator('.chart-panel .chart-item', { hasText: ROUTE.name })).toHaveCount(0);
        await toggleLayers(page);

        await editBar(page).locator('button[title^="Save as a new route"]').click();
        await expect(editBar(page)).toHaveCount(0);

        expectWholeCopies(1);
    });

    test('a restored copy is not saved while its original gets no answer', async ({ page }) => {
        await leaveDraft(page);
        isRouteDown = true;
        // The list has it not either: the original is asked for alone.
        stored.routes = {};
        await restoreDraft(page);

        await pressSave(page);
        await expect(toast(page, 'the original route could not be read')).toBeVisible();
        await expect(editBar(page)).toBeVisible();
        expect(creates).toHaveLength(1);

        isRouteDown = false;
        stored.routes = { r1: ROUTE };
        await pressSave(page);
        await expect(editBar(page)).toHaveCount(0);
        expectWholeCopies(2);
    });

    for (const [what, routes] of [
        ['is gone', {}],
        ['has data Ona cannot use', { r1: { name: ROUTE.name } }],
    ]) {
        test(`a restored copy of a route that ${what} is saved, and says what is missing`, async ({ page }) => {
            await leaveDraft(page);
            stored.routes = routes;
            await restoreDraft(page);

            await pressSave(page);

            await expect(toast(page, 'its altitudes and other data are not in the saved one')).toBeVisible();
            await expect(editBar(page)).toHaveCount(0);
            expect(creates).toHaveLength(2);
        });
    }

    test('Cancel puts nothing on the server and the next edit starts from what it holds', async ({ page }) => {
        await editRoute(page);
        await mouseDrag(page, ROUTE_AT[1], FREE);
        await expectEditing(page, [ROUTE_AT[0], FREE, ROUTE_AT[2]]);

        await editBar(page).locator('button', { hasText: 'Cancel' }).click();
        await answerDialog(page, 'Discard');
        await expect(editBar(page)).toHaveCount(0);

        await editRoute(page);
        await expectEditing(page, ROUTE_AT);
        expect(puts).toEqual([]);
    });

    test('another client\'s change to the route leaves the points being edited alone, and neither goes over the other', async ({ page }) => {
        await editRoute(page);
        const [first, , third] = ROUTE_AT;
        const moved = at(48.0045, 7.846);
        await mouseDrag(page, ROUTE_AT[1], moved);
        await expectEditing(page, [first, moved, third]);

        const theirs = structuredClone(ROUTE);
        theirs.plannedBy = 'the other helm';
        theirs.feature.geometry.coordinates = [[7.846, 47.995], [7.855, 47.996], [7.86, 48.004]];
        const other = { ...structuredClone(ROUTE), name: 'Just arrived' };
        stored.routes = { r1: theirs, r2: other };
        send([{ path: 'resources.routes.r1', value: theirs }, { path: 'resources.routes.r2', value: other }]);
        // The list has the frame's second route, so the first is in as well.
        await openLayersAt(page, 'Routes', 'Just arrived');
        await toggleLayers(page);

        await expectEditing(page, [first, moved, third]);
        await editBar(page).locator('button[title^="Save r"]').click();
        await expect(toast(page, 'Save copy keeps yours')).toBeVisible();
        expect(puts).toEqual([]);
        await expectEditing(page, [first, moved, third]);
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
        const expectLastLeg = from => (GL
            ? expect.poll(async () => (await pixelsAt(page, [between(from ?? second, third)], LEG_COLOR, LEG_HALF, LEG_TOLERANCE))[0] >= LEG_PIXELS,
                { message: 'the active route\'s last leg' }).toBe(from !== null)
            : expect.poll(async () => await page.locator(feature(FEATURE.activeRouteLeg)).count() > 0,
                { message: 'the active route\'s legs' }).toBe(from !== null));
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
        if (GL) await loseAndRestoreContext(page);

        await expectEditing(page, [first, moved, third]);
        await expectLastLeg(null);
        await save(page);
        await expectLastLeg(moved);
    });

    test('on a turned chart taps and drags land where the pointer is', async ({ page }) => {
        test.skip(!GL, 'Leaflet\'s chart does not turn');
        await editRoute(page);
        await turnTo(page, MIDDLE, ZOOM, 130);
        const [first, second, third] = ROUTE_AT;
        const moved = at(48.0035, 7.846);

        await mouseDrag(page, second, moved);
        await clickAt(page, FREE);
        await turnTo(page, MIDDLE, ZOOM, 0);
        await expectEditing(page, [first, moved, third, FREE]);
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
