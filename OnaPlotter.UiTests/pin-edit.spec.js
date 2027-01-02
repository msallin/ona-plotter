// Waypoints, notes and circles from their dialog on the chart. What can go
// wrong with them is tested on the page in C# (MapPagePinDialogTests). The
// server is stubbed and never sends the delta of a write.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test pin-edit.spec.js

import { test, expect } from './fixtures.js';
import { centreOn, controllableStream, fulfillJson, waitForMapReady } from './helpers.js';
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
            { item: 'Add waypoint', type: 'waypoints', section: 'Waypoints', place: at(48.003, 7.846), position: b => b.feature.geometry.coordinates },
            { item: 'Add note', type: 'notes', section: 'Notes', place: at(48.003, 7.852), position: b => [b.position.longitude, b.position.latitude] },
            { item: 'Add region', type: 'regions', section: 'Regions', place: at(47.997, 7.846), position: b => [b.centerLon, b.centerLat] },
        ]) {
            await clickAt(page, place, { button: 'right' });
            await page.locator('.ctx-menu-item', { hasText: item }).click();
            const dialog = page.locator('.map-dialog');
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

    /** Opens the dialog for a new waypoint where the chart is pressed. */
    async function createWaypoint(page) {
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
        await clickAt(page, at(48.003, 7.846), { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: 'Add waypoint' }).click();
        return page.locator('.map-dialog');
    }

    const save = dialog => dialog.getByRole('button', { name: 'Save', exact: true });

    /** Pastes `text` as the browser does, from a selection on the page. */
    async function paste(page, field, text) {
        await page.evaluate(value => {
            const source = document.body.appendChild(document.createElement('textarea'));
            source.id = 'paste-source';
            source.value = value;
            source.select();
        }, text);
        await page.keyboard.press('ControlOrMeta+c');
        await page.evaluate(() => document.getElementById('paste-source').remove());
        await field.click();
        await page.keyboard.press('ControlOrMeta+v');
    }

    test('a waypoint is stored where its position was pasted or typed', async ({ page }) => {
        const dialog = await createWaypoint(page);
        await paste(page, dialog.getByLabel('Latitude'), '47.6375, -3.5');
        await expect(dialog.getByLabel('Latitude')).toHaveValue('47°38.250\'N');
        await expect(dialog.getByLabel('Longitude')).toHaveValue('003°30.000\'W');
        await expect(save(dialog)).toBeEnabled();

        // The same position again: the text the browser put there goes too.
        await paste(page, dialog.getByLabel('Latitude'), '47.6375, -3.5');
        await expect(dialog.getByLabel('Latitude')).toHaveValue('47°38.250\'N');

        await dialog.getByLabel('Latitude').fill('47°39.75\'N');
        await dialog.getByLabel('Longitude').fill('003°45\'W');
        await expect(dialog.locator('.position-reading')).toContainText('47°39.750\'N 003°45.000\'W');
        await expect(dialog.locator('.position-reading')).toContainText('W of the boat');
        await save(dialog).click();
        await expect(dialog).toHaveCount(0);

        const [longitude, latitude] = Object.values(stored.waypoints)[0].feature.geometry.coordinates;
        expect(latitude).toBeCloseTo(47.6625, 9);
        expect(longitude).toBeCloseTo(-3.75, 9);
    });

    test('what one plotter shares another pastes, also over plain http', async ({ page }) => {
        // As on a server without TLS: no Web Share and no Clipboard API.
        await page.addInitScript(() => {
            for (const name of ['share', 'clipboard']) Object.defineProperty(navigator, name, { value: undefined });
        });
        stored.waypoints.w1 = {
            name: 'MOB 12:58', description: 'Red jacket',
            feature: { type: 'Feature', properties: { isMob: true }, geometry: { type: 'Point', coordinates: [-77.25, 26.5] } },
        };
        await page.route(/\/signalk\/v1\/api\/vessels\/self\/name$/, route => fulfillJson(route, 200, 'Ona'));
        await page.route(/\/vessels\/self\/communication\/callsignVhf$/, route => fulfillJson(route, 200, 'HE1234'));
        const identified = ['name', 'callsignVhf'].map(value => page.waitForResponse(new RegExp(`vessels/self/.*${value}$`)));
        await page.goto('resources');
        await Promise.all(identified);
        await page.getByRole('tab', { name: /Waypoints/ }).click();
        await page.getByRole('button', { name: 'Share' }).click();
        await expect(page.locator('.toast-stack')).toContainText('Copied to clipboard');

        const dialog = await createWaypoint(page);
        await expect(dialog.getByRole('button', { name: 'Paste' })).toHaveCount(0);
        await dialog.getByLabel('Latitude').click();
        await page.keyboard.press('ControlOrMeta+v');
        await expect(dialog.getByLabel('Waypoint name')).toHaveValue('MOB 12:58');
        await expect(dialog.getByLabel('Waypoint description'))
            .toHaveValue(/^Red jacket\nFrom Ona \(call sign HE1234\), shared \d{4}-\d\d-\d\d \d\d:\d\d UTC$/);
        await expect(dialog.getByLabel('Latitude')).toHaveValue('26°30.000\'N');
        await expect(dialog.getByLabel('Longitude')).toHaveValue('077°15.000\'W');
    });

    test('a refused Paste leaves the latitude ready for the browser\'s own', async ({ page }) => {
        const dialog = await createWaypoint(page);
        await page.evaluate(() => {
            navigator.clipboard.readText = () => Promise.reject(new DOMException('', 'NotAllowedError'));
        });
        await dialog.getByRole('button', { name: 'Paste' }).click();
        await expect(page.locator('.toast-stack')).toContainText('Nothing pasted');
        await expect(dialog.getByLabel('Latitude')).toBeFocused();
    });

    test('a Paste refused late does not take the typing away from the name', async ({ page }) => {
        const dialog = await createWaypoint(page);
        await page.evaluate(() => {
            navigator.clipboard.readText = () => new Promise((_, reject) => {
                window.refusePaste = () => reject(new DOMException('', 'NotAllowedError'));
            });
        });
        await dialog.getByRole('button', { name: 'Paste' }).click();
        await expect(dialog.locator('.position-reading')).toContainText('small Paste button');
        const name = dialog.getByLabel('Waypoint name');
        await name.click();
        await page.evaluate(() => window.refusePaste());
        await expect(page.locator('.toast-stack')).toContainText('Nothing pasted');
        await page.keyboard.type('Cove');
        await expect(name).toHaveValue('Cove');
    });

    test('an edit moves a waypoint', async ({ page }) => {
        stored.waypoints.w1 = {
            name: 'Dock',
            feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [7.846, 48.003] } },
        };
        await page.goto('map');
        await waitForMapReady(page);
        await openLayersAt(page, 'Waypoints', 'Dock');
        await page.locator('.chart-panel').getByRole('button', { name: 'Edit', exact: true }).click();
        const dialog = page.locator('.map-dialog');
        await dialog.getByLabel('Longitude').fill('7 51 E');
        await save(dialog).click();
        await expect(dialog).toHaveCount(0);
        expect(stored.waypoints.w1.feature.geometry.coordinates).toEqual([7.85, 48.003]);
    });

    test.describe('by touch', () => {
        test.use({ hasTouch: true, viewport: { width: 390, height: 844 } });

        test('the fields are large enough that iOS does not zoom, and hold a whole position', async ({ page }) => {
            const dialog = await createWaypoint(page);
            await dialog.getByText('DMS', { exact: true }).click();
            await dialog.getByLabel('Longitude').fill('179 59 59.9 W');
            await dialog.getByLabel('Longitude').blur();
            for (const viewport of [{ width: 390, height: 844 }, { width: 844, height: 390 }, { width: 667, height: 375 }]) {
                await page.setViewportSize(viewport);
                await expect(save(dialog)).toBeInViewport({ ratio: 1 });
                for (const field of await dialog.locator('input[type="text"], textarea').all()) {
                    expect(await field.evaluate(e => parseFloat(getComputedStyle(e).fontSize))).toBeGreaterThanOrEqual(16);
                    expect(await field.evaluate(e => e.scrollWidth - e.clientWidth)).toBeLessThanOrEqual(0);
                }
                if (process.env.SHOTS) await page.screenshot({ path: `${process.env.SHOTS}touch-${viewport.width}.png` });
            }
        });

        test('a dialog keeps its margin from the edges of the smallest phone', async ({ page }) => {
            const dialog = await createWaypoint(page);
            await page.setViewportSize({ width: 320, height: 568 });
            // 12px is --hud-edge, on a chart as wide as the screen.
            const box = await dialog.boundingBox();
            expect(box.x).toBeGreaterThanOrEqual(12);
            expect(box.x + box.width).toBeLessThanOrEqual(308);
        });

        test('the buttons of a dialog that scrolls stay at its foot', async ({ page }) => {
            await page.goto('map');
            await waitForMapReady(page);
            await centreOn(page, BOAT, ZOOM);
            await clickAt(page, at(48.003, 7.846), { button: 'right' });
            await page.locator('.ctx-menu-item', { hasText: 'Add region' }).click();
            const dialog = page.locator('.map-dialog');
            for (const viewport of [{ width: 844, height: 390 }, { width: 667, height: 375 }, { width: 320, height: 568 }]) {
                await page.setViewportSize(viewport);
                for (const name of ['Save', 'Cancel']) {
                    await expect(dialog.getByRole('button', { name, exact: true })).toBeInViewport({ ratio: 1 });
                }
                // On the water the chart plotter is on its side: what the region is, and
                // whether it alarms, is not left under the buttons.
                if (viewport.width > viewport.height) {
                    await expect(dialog.getByRole('checkbox', { name: 'Hazard' })).toBeInViewport({ ratio: 1 });
                    await expect(dialog.locator('.region-radius-chips .map-btn.active')).toBeInViewport({ ratio: 1 });
                }
            }
        });
    });
});
