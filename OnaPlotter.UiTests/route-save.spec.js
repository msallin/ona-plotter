// The draft of a route the server refused or never answered: it outlives the
// page, a reload and another edit, belongs to one tab at a time and is stored
// once. The rest of saving is tested on the page in C# (MapPageEditTests). No
// SignalK server: the resources, the course and their writes are stubbed.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-save.spec.js

import { test, expect } from './fixtures.js';
import { controllableStream, fulfillJson, waitForMapReady } from './helpers.js';
import { startAt } from './chartPixels.js';
import { watchPageErrors } from './pageErrors.js';
import { answerDialog, darkChart, dialog, editBar, openLayersAt, toast } from './editScene.js';

const route = (name, ...coordinates) =>
    ({ name, feature: { type: 'Feature', geometry: { type: 'LineString', coordinates }, properties: {} } });
const HARBOUR = route('Harbour run', [7.841, 47.997], [7.858, 48.0]);
const NORTH = route('North leg', [7.845, 48.001], [7.85, 48.004]);
/** Stands for the id the app chose for a new route. */
const NEW_ID = 'new';

test.describe('Saving a route', () => {
    /** Every write of a route as { method, id, name }, in order. */
    let writes;
    /** The ids the app chose for new routes. */
    let newIds;
    /** The active routes that were set, by href. */
    let courses;
    /** The routes on the server, by id. */
    let stored;
    /** Whether the server refuses writes. */
    let refuse;
    /** Whether a write is answered once it is stored. */
    let answers;
    /** What a write waits for before it is answered. */
    let held;

    /** Stubs the server for `page`, which shares it with every other tab. */
    async function stub(page) {
        await darkChart(page);
        await page.route(/\/navigation\/course\/activeRoute$/, r => {
            if (r.request().method() === 'PUT') courses.push(r.request().postDataJSON().href);
            return fulfillJson(r, 200, {});
        });
        await page.route(/\/signalk\/v2\/api\/resources\/routes(\/[\w-]+)?$/, async r => {
            const method = r.request().method();
            const [, at] = /routes(?:\/([\w-]+))?$/.exec(r.request().url());
            const id = !at || /^r\d$/.test(at) ? at : NEW_ID;
            if (method === 'GET') {
                const found = id ? stored[id] : stored;
                return found ? fulfillJson(r, 200, found) : fulfillJson(r, 404, {});
            }
            if (method === 'OPTIONS') return fulfillJson(r, 200, {});
            const body = r.request().postDataJSON();
            writes.push({ method, id, name: body.name });
            if (id === NEW_ID) newIds.add(at);
            await held;
            if (refuse) return fulfillJson(r, 500, { message: 'disk full' });
            stored[id] = body;
            return answers ? fulfillJson(r, 200, { state: 'COMPLETED', statusCode: 200, id }) : r.abort();
        });
        return controllableStream(page, []);
    }

    test.beforeEach(async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 500 .*\/resources\/routes\//);
        writes = [];
        newIds = new Set();
        courses = [];
        refuse = false;
        answers = true;
        held = undefined;
        stored = { r1: HARBOUR, r2: NORTH };
        await stub(page);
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
    const startEdit = async (page, name) =>
        (await openLayersAt(page, 'Routes', name)).getByRole('button', { name: 'Edit', exact: true }).click();

    /** Opens `name` in the editor and gives it the name `renamed`. */
    async function rename(page, name, renamed) {
        await startEdit(page, name);
        await expect(nameInput(page)).toHaveValue(name);
        await nameInput(page).fill(renamed);
    }

    /** Leaves the chart for the resources page, over the `question` about the open edit. */
    async function leaveChart(page, question) {
        await page.locator('a[href="resources"]').first().click();
        await expect(dialog(page)).toContainText(question);
        await answerDialog(page, 'Leave');
        await expect(page).toHaveURL(/resources$/);
    }

    const written = count => expect.poll(() => writes.length).toBe(count);

    const draftsKept = page => page.evaluate(() =>
        Object.keys(localStorage).filter(k => k.includes('route.draft')).length);

    // A tap meant to stop waiting can come when the save has just ended.
    // On a touch screen the buttons are padded for a finger.
    test.describe('on a touch screen', () => {
        test.use({ hasTouch: true });

        for (const [width, height] of [[360, 740], [740, 360]]) {
            test(`at ${width}x${height} Cancel comes back where "Stop waiting" stood`, async ({ page }) => {
                await page.setViewportSize({ width, height });
                await rename(page, 'Harbour run', 'Night run');
                let release;
                held = new Promise(resolve => { release = resolve; });
                refuse = true;
                await press(page, 'Save');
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

    test('a route that was not stored is offered again, also after another one was edited', async ({ page }) => {
        await rename(page, 'Harbour run', 'Night run');
        refuse = true;
        await press(page, 'Save');
        await expect(toast(page, 'Failed to save route')).toBeVisible();
        await leaveChart(page, 'offered again with the chart');
        refuse = false;

        await page.locator('a[href="map"]').first().click();
        await expect(dialog(page)).toContainText('Restore unsaved route \'Night run\'');
        await answerDialog(page, 'Cancel');
        await rename(page, 'North leg', 'South leg');
        await press(page, 'Save');
        await expect(editBar(page)).toHaveCount(0);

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

    test('a new route whose answer is lost is there once, also when it is saved again after a reload', async ({ page }) => {
        // Its own route is gone, so the drawing is saved as a new one.
        await rename(page, 'Harbour run', 'Night run');
        delete stored.r1;
        await press(page, 'Save');
        await expect(toast(page, 'not on the server any more')).toBeVisible();
        answers = false;
        await press(page, 'Save');
        await expect(toast(page, 'The same save again writes over it')).toBeVisible();
        await written(1);

        page.on('dialog', d => d.accept());
        await page.reload();
        await started(page);
        await answerDialog(page, 'Restore');
        await expect(nameInput(page)).toHaveValue('Night run');
        answers = true;
        await press(page, 'Save & navigate');

        await expect(toast(page, 'Navigating route')).toBeVisible();
        expect(writes.map(w => w.id)).toEqual([NEW_ID, NEW_ID]);
        expect(newIds.size).toBe(1);
        expect(courses).toEqual([`/resources/routes/${[...newIds][0]}`]);
    });

    test('a tab does not offer the draft of an edit that is open in another one', async ({ page, context }) => {
        // Two tabs, which start the app three times: 50 s on a busy machine.
        test.setTimeout(120_000);
        await rename(page, 'Harbour run', 'Night run');
        refuse = true;
        await press(page, 'Save');
        await expect(toast(page, 'Failed to save route')).toBeVisible();

        const second = await context.newPage();
        const secondErrors = watchPageErrors(second);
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
        await secondErrors.expectNone('in the second tab');
    });

    test('the browser asks before it reloads the page over a changed route, not over an unchanged one', async ({ page }) => {
        const asked = [];
        page.on('dialog', async d => {
            asked.push(d.type());
            await d.accept();
        });
        await startEdit(page, 'Harbour run');
        await expect(nameInput(page)).toHaveValue('Harbour run');
        await page.reload();
        await waitForMapReady(page);
        expect(asked).toEqual([]);

        await rename(page, 'Harbour run', 'Night run');
        await page.reload();
        expect(asked).toEqual(['beforeunload']);
    });
});
