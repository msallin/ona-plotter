// Saving a route on either engine when something comes between: the server
// refuses it or its answer is lost, the helm goes on to something else or
// changes the route meanwhile, another edit starts. What must not happen is
// that the helm's work is lost without a word, that a save lands on another
// route, or that a navigation starts nobody waits for any more. No SignalK
// server: the resources, the course, their writes and the stream are stubbed.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-save.spec.js

import { test, expect, feature, FEATURE } from './fixtures.js';
import { controllableStream, fulfillJson, screenPointOf, waitForMapReady } from './helpers.js';
import { startAt } from './glPixels.js';
import { answerDialog, darkChart, dialog, editBar, editPoints, openLayersAt, toast, toggleLayers } from './editScene.js';
import { ROUTE_POPUP } from './routeScene.js';

const route = (name, ...coordinates) =>
    ({ name, feature: { type: 'Feature', geometry: { type: 'LineString', coordinates }, properties: {} } });
const HARBOUR = route('Harbour run', [7.841, 47.997], [7.858, 48.0]);
const NORTH = route('North leg', [7.845, 48.001], [7.85, 48.004]);
const REEF = {
    name: 'Reef', isHazard: false,
    feature: {
        type: 'Feature', properties: {},
        geometry: { type: 'Polygon', coordinates: [[[7.84, 48.003], [7.84, 47.997], [7.846, 47.997], [7.84, 48.003]]] },
    },
};
/** What the popup of a route says at its end while it is not the active one. */
const SAVED = /nm\s*$/;
/** Taps at `at` until the popup of a route shows with `meta` in it. */
const expectRouteAt = (page, at, meta) => expect(async () => {
    const { x, y } = await screenPointOf(page, at);
    await page.mouse.click(x, y);
    await expect(page.locator(ROUTE_POPUP).locator('.route-popup-meta')).toContainText(meta, { timeout: 1_000 });
}).toPass();
/** Stands for the id the app chose for a new route. */
const NEW_ID = 'new';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

test.describe('Saving a route', () => {
    /** Every write of a route or region as { method, id, name }, in order. */
    let writes;
    /** The ids the app chose for new routes. */
    let newIds;
    /** The active routes that were set, by href. */
    let courses;
    /** The routes and regions on the server, by id. */
    let stored;
    /** Whether the server refuses writes. */
    let refuse;
    /** Awaited once a write is stored, before its answer; no answer if false. */
    let answering;
    /** Sends values of the stream (helpers.js, controllableStream). */
    let send;

    /** Stubs the server for `page`, which shares it with every other tab. */
    async function stub(page) {
        await darkChart(page);
        await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, r => fulfillJson(r, 200, {}));
        await page.route(/\/navigation\/course\/activeRoute$/, r => {
            if (r.request().method() === 'PUT') courses.push(r.request().postDataJSON().href);
            return fulfillJson(r, 200, {});
        });
        await page.route(/\/signalk\/v2\/api\/resources\/(routes|regions)(\/[\w-]+)?$/, async r => {
            const method = r.request().method();
            const [, kind, at] = /resources\/(routes|regions)(?:\/([\w-]+))?$/.exec(r.request().url());
            const id = !at || /^[rg]\d$/.test(at) ? at : NEW_ID;
            if (method === 'GET') {
                const found = id ? stored[kind][id] : stored[kind];
                return found ? fulfillJson(r, 200, found) : fulfillJson(r, 404, {});
            }
            if (method === 'OPTIONS') return fulfillJson(r, 200, {});
            const body = r.request().postDataJSON();
            writes.push({ method, id, name: body.name });
            if (id === NEW_ID) newIds.add(at);
            if (refuse) return fulfillJson(r, 500, { message: 'disk full' });
            stored[kind][id] = body;
            return await answering() ? fulfillJson(r, 200, { state: 'COMPLETED', statusCode: 200, id }) : r.abort();
        });
        return controllableStream(page, []);
    }

    test.beforeEach(async ({ page }) => {
        writes = [];
        newIds = new Set();
        courses = [];
        refuse = false;
        answering = async () => true;
        stored = { routes: { r1: HARBOUR, r2: NORTH }, regions: { g1: REEF } };
        send = await stub(page);
        await startAt(page, { latitude: 48, longitude: 7.85 }, 14);
        await page.goto('map');
        await waitForMapReady(page);
    });

    /** Waits until the app has started. Unlike waitForMapReady it leaves
     * what the app says at once, a question or a toast, on the screen. */
    const started = page => page.locator('#main-content').waitFor({ state: 'attached', timeout: 30_000 });
    const nameInput = page => editBar(page).locator('input[type="text"]');
    const press = (page, label) => editBar(page).getByRole('button', { name: label, exact: true }).click();

    /** Presses Edit of `name` in the Layers panel. */
    const startEdit = async (page, section, name) =>
        (await openLayersAt(page, section, name)).locator('button[title^="Edit r"]').click();

    /** Opens `name` in the editor and gives it the name `renamed`. */
    async function rename(page, section, name, renamed) {
        await startEdit(page, section, name);
        await expect(nameInput(page)).toHaveValue(name);
        await nameInput(page).fill(renamed);
    }

    /** Leaves the chart for the resources page, over the `question` about the open edit. */
    async function leaveChart(page, question) {
        await page.locator('a[href="resources"]').first().click();
        await expect(dialog(page)).toContainText(question);
        await answerDialog(page, 'Confirm');
        await expect(page).toHaveURL(/resources$/);
    }

    /** Holds the answer to the next writes back until the function it returns is called. */
    function holdAnswers() {
        const { promise, resolve } = Promise.withResolvers();
        answering = () => promise;
        return () => resolve(true);
    }
    const written = count => expect.poll(() => writes.length).toBe(count);

    const draftsKept = page => page.evaluate(() =>
        Object.keys(localStorage).filter(k => k.includes('route.draft')).length);

    test('a refused save keeps the edit, and the next one stores it', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        refuse = true;
        await press(page, 'Save');
        await expect(toast(page, 'Failed to save route')).toBeVisible();
        await expect(nameInput(page)).toHaveValue('Night run');

        refuse = false;
        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        const save = { method: 'PUT', id: 'r1', name: 'Night run' };
        expect(writes).toEqual([save, save]);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a route that was not stored is offered again, also after another one was edited', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        refuse = true;
        await press(page, 'Save');
        await expect(toast(page, 'Failed to save route')).toBeVisible();
        await leaveChart(page, 'offered again with the chart');
        refuse = false;

        await page.locator('a[href="map"]').first().click();
        await expect(dialog(page)).toContainText('Restore unsaved route \'Night run\'');
        await answerDialog(page, 'Cancel');
        await rename(page, 'Routes', 'North leg', 'South leg');
        await press(page, 'Save');
        await expect(editBar(page)).toHaveCount(0);

        // Not a reload: the app's own link here named no engine (fixtures.js).
        await page.goto('map');
        await started(page);
        await expect(dialog(page)).toContainText('Restore unsaved route \'Night run\'');
        await answerDialog(page, 'Restore');
        await expect(nameInput(page)).toHaveValue('Night run');
        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        expect(writes.map(w => [w.id, w.name])).toEqual([['r1', 'Night run'], ['r2', 'South leg'], ['r1', 'Night run']]);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a tab does not offer the draft of an edit that is open in another one', async ({ page, context }) => {
        // Two tabs, which start the app three times: 50 s on a busy machine.
        test.setTimeout(120_000);
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        refuse = true;
        await press(page, 'Save');
        await expect(toast(page, 'Failed to save route')).toBeVisible();

        const second = await context.newPage();
        await stub(second);
        await second.goto(page.url());
        await waitForMapReady(second);
        await openLayersAt(second, 'Routes', 'North leg');
        // The chart is ready once the drafts were offered, and answered.
        await expect(second.locator('#mapDiv[data-map-ready="1"]')).toBeAttached();
        await expect(dialog(second)).toHaveCount(0);

        // Left, not saved: from now on it is offered, in both, and the first
        // one that takes it has it.
        await leaveChart(page, 'offered again with the chart');
        await second.reload();
        await started(second);
        await expect(dialog(second)).toContainText('Restore unsaved route \'Night run\'');
        await page.locator('a[href="map"]').first().click();
        await expect(dialog(page)).toContainText('Restore unsaved route \'Night run\'');
        await answerDialog(page, 'Restore');
        await expect(nameInput(page)).toHaveValue('Night run');
        await answerDialog(second, 'Discard');
        await expect(toast(second, 'in another tab meanwhile')).toBeVisible();
        expect(await draftsKept(page)).toBe(1);
    });

    test('a copy whose answer is lost says so, and a save after it writes the route itself', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        answering = async () => false;
        await press(page, 'Save copy');
        await expect(toast(page, 'may have been saved')).toBeVisible();
        await expect(nameInput(page)).toHaveValue('Night run');

        answering = async () => true;
        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        await expect(toast(page, "The copy 'Night run' got no answer")).toBeVisible();
        expect(writes).toEqual([
            { method: 'PUT', id: NEW_ID, name: 'Night run' },
            { method: 'PUT', id: 'r1', name: 'Night run' },
        ]);
    });

    test('a copy whose answer is lost is told of again when the route itself is gone', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        answering = async () => false;
        await press(page, 'Save copy');
        await expect(toast(page, 'may have been saved')).toBeVisible();
        delete stored.routes.r1;

        await press(page, 'Save');

        await expect(toast(page, 'not on the server any more')).toBeVisible();
        await expect(toast(page, "The copy 'Night run' got no answer")).toBeVisible();
        await expect(nameInput(page)).toHaveValue('Night run');
    });

    test('a copy saved again after a lost answer is there once, and Save on the unchanged route does not end the edit before', async ({ page }) => {
        await startEdit(page, 'Routes', 'Harbour run');
        await expect(editPoints(page)).toHaveCount(2);
        answering = async () => false;
        await press(page, 'Save copy');
        await expect(toast(page, 'The same save again writes over it')).toBeVisible();
        answering = async () => true;

        await press(page, 'Save');
        await expect(toast(page, "the copy 'Harbour run (copy)' got no answer")).toBeVisible();
        await press(page, 'Save copy');

        await expect(editBar(page)).toHaveCount(0);
        expect(writes.map(w => w.id)).toEqual([NEW_ID, NEW_ID]);
        expect(newIds.size).toBe(1);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a new route whose answer is lost is there once, also when it is saved again after a reload', async ({ page }) => {
        // Its own route is gone, so the drawing is saved as a new one.
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        delete stored.routes.r1;
        await press(page, 'Save');
        await expect(toast(page, 'not on the server any more')).toBeVisible();
        answering = async () => false;
        await press(page, 'Save');
        await expect(toast(page, 'The same save again writes over it')).toBeVisible();
        await written(1);

        page.on('dialog', d => d.accept());
        await page.reload();
        await started(page);
        await answerDialog(page, 'Restore');
        await expect(nameInput(page)).toHaveValue('Night run');
        answering = async () => true;
        await press(page, 'Save & Go');

        await expect(toast(page, 'Navigating route')).toBeVisible();
        expect(writes.map(w => w.id)).toEqual([NEW_ID, NEW_ID]);
        expect(newIds.size).toBe(1);
        expect(courses).toEqual([`/resources/routes/${[...newIds][0]}`]);
    });

    test('a save does not go over waypoints another client changed, and a copy keeps both', async ({ page }) => {
        await startEdit(page, 'Routes', 'Harbour run');
        await expect(editPoints(page)).toHaveCount(2);
        await press(page, 'Reverse waypoint order');
        const [first, second] = HARBOUR.feature.geometry.coordinates;
        const theirs = route('Harbour run', first, [7.85, 47.999], second);
        stored.routes.r1 = theirs;

        await press(page, 'Save');
        await expect(toast(page, 'Save copy keeps yours')).toBeVisible();
        expect(writes).toEqual([]);
        await press(page, 'Save copy');

        await expect(editBar(page)).toHaveCount(0);
        expect(writes).toEqual([{ method: 'PUT', id: NEW_ID, name: 'Harbour run (copy)' }]);
        expect(stored.routes.r1).toEqual(theirs);
        expect(stored.routes[NEW_ID].feature.geometry.coordinates).toEqual([second, first]);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a new name goes over what another client made of the waypoints, and leaves them', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        const theirs = route('Harbour run', [7.841, 47.997], [7.85, 47.999]);
        stored.routes.r1 = { ...theirs, description: 'Mind the reef' };

        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        expect(stored.routes.r1).toMatchObject({ name: 'Night run', description: 'Mind the reef' });
        expect(stored.routes.r1.feature.geometry.coordinates).toEqual(theirs.feature.geometry.coordinates);
    });

    test('a save of a route that is gone says so, and the next one stores the drawing as a new one', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        delete stored.routes.r1;
        await press(page, 'Save');
        await expect(toast(page, 'not on the server any more')).toBeVisible();
        expect(writes).toEqual([]);

        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        expect(writes).toEqual([{ method: 'PUT', id: NEW_ID, name: 'Night run' }]);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a helm who does not want to wait for a hung server has the chart back, and is not told that nothing was saved', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        holdAnswers();
        await press(page, 'Save');
        await written(1);

        await press(page, 'Stop waiting');

        await expect(toast(page, 'It may have been saved')).toBeVisible();
        await expect(nameInput(page)).toHaveValue('Night run');
        await press(page, 'Cancel');
        await expect(dialog(page)).toContainText('Discard route in progress');
        await answerDialog(page, 'Discard');
        await expect(editBar(page)).toHaveCount(0);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a copy given up while it was read again, and stored after all, is not told of as lost', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        const answerCopy = holdAnswers();
        await press(page, 'Save copy');
        await written(1);
        // Reading again ends after 5 s: begun before the button works, it would be over at the press.
        await expect(editBar(page).getByRole('button', { name: 'Stop waiting' })).toBeEnabled();
        // Something else came for the copy before its answer: the app reads it
        // again, and the helm does not wait for that.
        const [copyId] = newIds;
        const reading = Promise.withResolvers(), read = Promise.withResolvers();
        await page.route(`**/resources/routes/${copyId}`, async r => {
            if (r.request().method() === 'GET') {
                reading.resolve();
                await read.promise;
            }
            return r.fallback();
        });
        send([{ path: `resources.routes.${copyId}`, value: NORTH }]);
        answerCopy();
        await reading.promise;
        await press(page, 'Stop waiting');
        await expect(toast(page, 'It may have been saved')).toBeVisible();

        const answerRoute = holdAnswers();
        await press(page, 'Save');
        await written(2);
        read.resolve();
        await expect(toast(page, 'went through after all')).toBeVisible();
        answerRoute();

        await expect(editBar(page)).toHaveCount(0);
        await expect(toast(page, "Saved route 'Night run'")).toBeVisible();
        await expect(toast(page, 'got no answer and may not have been saved')).toHaveCount(0);
        expect(await draftsKept(page)).toBe(0);
    });

    test('a route that is gone is not given up without a question, unchanged as it is', async ({ page }) => {
        await startEdit(page, 'Routes', 'Harbour run');
        delete stored.routes.r1;
        await press(page, 'Save & Go');
        await expect(toast(page, 'not on the server any more')).toBeVisible();

        await press(page, 'Cancel');

        await expect(dialog(page)).toContainText('Discard route in progress');
        expect([writes, courses]).toEqual([[], []]);
    });

    test('the browser asks before it reloads the page over a changed route, not over an unchanged one', async ({ page }) => {
        const asked = [];
        page.on('dialog', async d => {
            asked.push(d.type());
            await d.accept();
        });
        await startEdit(page, 'Routes', 'Harbour run');
        await expect(nameInput(page)).toHaveValue('Harbour run');
        await page.reload();
        await waitForMapReady(page);
        expect(asked).toEqual([]);

        await rename(page, 'Routes', 'Harbour run', 'Night run');
        await page.reload();
        expect(asked).toEqual(['beforeunload']);
    });

    test('what the helm changes while a route is being saved is kept for the next save', async ({ page }) => {
        await rename(page, 'Routes', 'Harbour run', 'Night run');
        const answer = holdAnswers();
        await press(page, 'Save');
        await written(1);
        await nameInput(page).fill('Night run, slow');
        // Not the time for another edit either.
        await startEdit(page, 'Regions', 'Reef');
        await expect(toast(page, 'still being saved')).toBeVisible();
        await toast(page, 'still being saved').click();
        await expect(toast(page, 'still being saved')).toHaveCount(0);
        await page.locator('body').press('Escape');
        await expect(toast(page, 'still being saved')).toBeVisible();
        answer();

        await expect(toast(page, 'is not saved yet')).toBeVisible();
        await expect(nameInput(page)).toHaveValue('Night run, slow');
        await press(page, 'Save');

        await expect(editBar(page)).toHaveCount(0);
        expect(writes.map(w => w.name)).toEqual(['Night run', 'Night run, slow']);
    });

    test('the chart is left without a question while the edit has nothing to lose', async ({ page }) => {
        await startEdit(page, 'Routes', 'Harbour run');
        await expect(nameInput(page)).toHaveValue('Harbour run');

        await page.locator('a[href="resources"]').first().click();

        await expect(page).toHaveURL(/resources$/);
        await expect(dialog(page)).toHaveCount(0);
    });

    test('a change to the active route is drawn once, as stored, though the server does not answer', async ({ page }) => {
        const row = await openLayersAt(page, 'Routes', 'Harbour run');
        await row.locator('input[type="checkbox"]').click();
        await toggleLayers(page);
        send([
            { path: 'navigation.course.activeRoute', value: { href: '/resources/routes/r1', name: 'Harbour run', pointIndex: 1, pointTotal: 2 } },
            { path: 'navigation.course.nextPoint', value: { position: { latitude: 48, longitude: 7.858 } } },
        ]);
        const popup = page.locator(ROUTE_POPUP);
        await expectRouteAt(page, { latitude: 47.9985, longitude: 7.8495 }, 'active');
        await page.locator('body').press('Escape');
        await expect(popup).toHaveCount(0);

        await page.route(/\/resources\/routes\/r1$/, r => r.abort());
        send([{ path: 'resources.routes.r1', value: route('Harbour run', [7.841, 48.003], [7.858, 48.004]) }]);

        await expectRouteAt(page, { latitude: 48.0035, longitude: 7.8495 }, 'active');
        // Leaflet alone has an element for a saved route's line; on GL the
        // active one covers it.
        await expect(page.locator(feature(FEATURE.routeHit))).toHaveCount(0);
        await page.locator('body').press('Escape');
        await expect(popup).toHaveCount(0);

        // Its saved line is back where the change put it.
        send([
            { path: 'navigation.course.activeRoute', value: null },
            { path: 'navigation.course.nextPoint', value: null },
        ]);
        await expectRouteAt(page, { latitude: 48.0035, longitude: 7.8495 }, SAVED);
    });

    test('a shown route and its open popup follow a change, and go when a point cannot be read', async ({ page }) => {
        const at = { latitude: 47.9985, longitude: 7.8495 };
        const popup = page.locator(ROUTE_POPUP);
        const change = value => send([{ path: 'resources.routes.r1', value }]);
        const row = await openLayersAt(page, 'Routes', 'Harbour run');
        await row.locator('input[type="checkbox"]').click();
        await toggleLayers(page);
        await expectRouteAt(page, at, SAVED);

        change(route('Harbour run', [7.841, 47.997], [7.85, null], [7.858, 48.0]));

        await expect(popup).toHaveCount(0);
        const unread = toast(page, 'its points cannot be read');
        await expect(unread).toBeVisible();
        await unread.click();
        await expect(unread).toHaveCount(0);
        const again = await openLayersAt(page, 'Routes', 'Harbour run');
        const shown = again.locator('input[type="checkbox"]');
        await shown.click();
        await expect(shown).not.toBeChecked();
        await shown.click();
        await expect(unread).toBeVisible();
        await toggleLayers(page);

        change(HARBOUR);
        await expectRouteAt(page, at, SAVED);
        change({ ...HARBOUR, name: 'Harbour run by night' });
        await expect(popup.locator('.route-popup-title')).toHaveText('Harbour run by night');
        await popup.locator('.route-activate-btn').click();
        await expect.poll(() => courses).toEqual(['/resources/routes/r1']);
    });

    test('a route without a point on the chart is told of once when it is gone to, and opens no edit', async ({ page }) => {
        await (await openLayersAt(page, 'Routes', 'Harbour run')).locator('input[type="checkbox"]').click();
        await toggleLayers(page);
        await expectRouteAt(page, { latitude: 47.9985, longitude: 7.8495 }, SAVED);
        stored.routes.r1 = route('Harbour run', [7.841, 120], [7.858, null]);

        await page.goto('map?focus=route:r1');
        await started(page);

        await expect(toast(page, 'its points cannot be read')).toBeVisible();
        // Going to a route closes the Layers panel.
        await expect(page.locator('#mapDiv[data-map-ready="1"]')).toBeAttached({ timeout: 30_000 });
        await startEdit(page, 'Routes', 'Harbour run');
        await expect(toast(page, 'no readable geometry')).toBeVisible();
        await expect(toast(page, 'no mappable geometry')).toHaveCount(0);
        await expect(editBar(page)).toHaveCount(0);
    });

    test('a route with a point past a pole opens in the editor without that point', async ({ page }) => {
        stored.routes.r1 = route('Harbour run', [7.841, 47.997], [7.85, 120], [7.858, 48.0]);
        await page.reload();
        await waitForMapReady(page);

        await startEdit(page, 'Routes', 'Harbour run');

        await expect(toast(page, 'has 1 invalid waypoint(s)')).toBeVisible();
        await expect(editPoints(page)).toHaveCount(2);
    });

    test('Save & Go starts the navigation of the stored route', async ({ page }) => {
        await startEdit(page, 'Routes', 'Harbour run');
        await press(page, 'Save & Go');

        await expect(toast(page, 'Navigating route')).toBeVisible();
        expect(courses).toEqual(['/resources/routes/r1']);
    });

    for (const [what, meanwhile] of [
        ['another course was set', async page => {
            // The list has the frame's route, so the course is in as well.
            const other = route('Just arrived', [7.85, 48.0], [7.86, 48.0]);
            send([
                { path: 'navigation.course.activeRoute.href', value: '/resources/routes/r2' },
                { path: 'resources.routes.r3', value: other },
            ]);
            await openLayersAt(page, 'Routes', other.name);
        }],
        ['the helm left the chart', page => leaveChart(page, 'not on the server yet')],
    ]) {
        test(`Save & Go starts no navigation when ${what} before the route was stored`, async ({ page }) => {
            await rename(page, 'Routes', 'Harbour run', 'Night run');
            const answer = holdAnswers();
            await press(page, 'Save & Go');
            await written(1);
            await meanwhile(page);
            answer();

            await expect(toast(page, 'navigation was not started')).toBeVisible();
            expect(courses).toEqual([]);
            expect(await draftsKept(page)).toBe(0);
        });
    }

    for (const [[section, name], [otherSection, otherName]] of [
        [['Routes', 'Harbour run'], ['Regions', 'Reef']],
        [['Regions', 'Reef'], ['Routes', 'Harbour run']],
    ]) {
        test(`"${otherName}" opens over "${name}" at once, and after asking when that was changed`, async ({ page }) => {
            await startEdit(page, section, name);
            await expect(nameInput(page)).toHaveValue(name);
            await startEdit(page, otherSection, otherName);
            await expect(nameInput(page)).toHaveValue(otherName);

            await rename(page, section, name, 'Changed');
            await startEdit(page, otherSection, otherName);
            await answerDialog(page, 'Keep editing');
            await expect(nameInput(page)).toHaveValue('Changed');

            await startEdit(page, otherSection, otherName);
            await answerDialog(page, 'Discard');
            await expect(nameInput(page)).toHaveValue(otherName);
            expect(writes).toEqual([]);
        });
    }
});
