// Notes, regions and the new region's circle preview on the chart, with the
// stream and the saved resources stubbed. The canvas has no per-feature DOM,
// so the spec reads its pixels (chartPixels.js): a region's fill is the empty
// chart seen through its colour, also over the antimeridian and never in a
// concave region's notch; a hazard has its red edge and glyph; a note its
// pin. A tap and the Layers panel's Focus open their popups, a hover the
// note's tooltip; the Add Region dialog previews its circle until it closes.
// All of them are back after a context loss. Chart tiles are refused, so
// everything else is the empty chart.
//
//   BASE_URL=http://localhost:5282/ npx playwright test notes-regions.spec.js --project chromium

import { test, expect, chromiumOnly, popup, POPUP, SHORT_RUN } from './fixtures.js';
import { controllableStream, screenPointOf, tapUntilOpen, waitForMapReady, blockBaseTiles, centreOn, mockWeatherAbsent } from './helpers.js';
import {
    colorsAt, drawnAround, loseAndRestoreContext, mix, near, pageAt, serveResources, startAt, withoutChrome,
    withoutRadar, withoutServerCourse, withoutVesselList,
} from './chartPixels.js';

const BOAT = { latitude: 43.2, longitude: -7.6 };
const ZOOM = 15;
// The light chart's inks (the browser's colour scheme is light): a region's
// tint and edge, a hazard's fill and edge.
const GOLD = '#d4a850';
const GOLD_EDGE = '#6b5a00';
const RED = '#dc2626';
const RED_EDGE = '#b00020';
const VIOLET = '#5b21b6';

const at = (latitude, longitude) => ({ latitude, longitude });
/** A region resource from [lat, lon] corners (GeoJSON is [lon, lat], closed). */
const region = (name, corners, isHazard) => ({
    name, description: `${name} description`, isHazard,
    feature: {
        type: 'Feature', properties: {},
        geometry: { type: 'Polygon', coordinates: [[...corners, corners[0]].map(([lat, lon]) => [lon, lat])] },
    },
});

// A "U" open to the north, west of the boat, and a hazard square east of it.
const HARBOUR = region('Harbour limits', [
    [43.2030, -7.6075], [43.1990, -7.6075], [43.1990, -7.6030], [43.2030, -7.6030],
    [43.2030, -7.6045], [43.2005, -7.6045], [43.2005, -7.6060], [43.2030, -7.6060],
], false);
const IN_HARBOUR = at(43.1997, -7.6052);
const IN_NOTCH = at(43.2020, -7.60525);
const CABLES = region('Cables', [[43.2030, -7.5970], [43.1990, -7.5970], [43.1990, -7.5920], [43.2030, -7.5920]], true);
const IN_CABLES = at(43.1996, -7.5930);
const CABLES_MIDDLE = at(43.2010, -7.5945);
const LINE = region('Date line', [[0.004, 179.995], [-0.004, 179.995], [-0.004, -179.995], [0.004, -179.995]], false);
const NOTE = { title: 'Rock <b>', description: 'Below LAT', position: at(43.1975, -7.6020) };
// On the pin, which stands on its position.
const NOTE_PIN = at(NOTE.position.latitude + 0.0004, NOTE.position.longitude);

/** The colour of the CSS `variable`, as the theme has it now. */
const token = (page, variable) => page.evaluate((v) =>
    getComputedStyle(document.documentElement).getPropertyValue(v).trim(), variable);

test.describe('Notes and regions on the chart', () => {
    let canvas;

    test.beforeEach(async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        test.setTimeout(120_000);
        await page.setViewportSize({ width: 1280, height: 800 });
        await blockBaseTiles(page);
        await serveResources(page, {
            regions: { harbour: HARBOUR, cables: CABLES, line: LINE }, notes: { rock: NOTE }, waypoints: {}, routes: {}, charts: {},
        });
        await withoutServerCourse(page);
        await withoutVesselList(page);
        await withoutRadar(page);
        // No weather card: it takes room from what a camera fit (Focus, Fit)
        // has, and so moves the view.
        await mockWeatherAbsent(page);
        await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        canvas = page.locator('[data-ona-map] canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        await centreOn(page, BOAT, ZOOM);
    });

    /** Waits until both regions, the hazard's edge and glyph and the note's
     * pin are where the server put them. */
    async function expectRegionsAndNote(page) {
        await expect.poll(() => withoutChrome(page, async () => {
            const [harbour, notch, cables, open] = await colorsAt(page, canvas, [IN_HARBOUR, IN_NOTCH, IN_CABLES, at(43.1960, -7.5990)]);
            return {
                harbour: near(harbour, mix(open, GOLD, 0.18)), notch: near(notch, open), cables: near(cables, mix(open, RED, 0.20)),
            };
        }), { message: 'the fills over the empty chart', timeout: 20_000 }).toEqual({ harbour: true, notch: true, cables: true });

        // Both edges, the glyph's 24 px disc and the pin.
        const least = [21, 21, 150, 80];
        await expect.poll(async () => {
            const drawn = await withoutChrome(page, async () => drawnAround(page, canvas, null, [
                { ...at(43.1990, -7.6052), color: GOLD_EDGE }, { ...at(43.1990, -7.5945), color: RED_EDGE },
                { ...CABLES_MIDDLE, color: RED }, { ...NOTE_PIN, color: await token(page, '--ann-note'), tolerance: 12 },
            ], ZOOM, 10, 16));
            return drawn.map((d, i) => d.colored >= least[i]);
        }, { message: 'the edges, the glyph and the pin' }).toEqual([true, true, true, true]);
    }

    test('regions, their hazard glyph and a note show where the server put them', async ({ page }) => {
        await expectRegionsAndNote(page);

        // Over the antimeridian: filled on both sides of it, and nowhere else.
        await centreOn(page, at(0, 179.9999), ZOOM);
        await expect.poll(() => withoutChrome(page, async () => {
            const [west, east, beyond, open] = await colorsAt(page, canvas,
                [at(0.002, 179.9970), at(0.002, 180.0030), at(0.002, 179.9920), at(-0.0055, 180)]);
            return [near(west, mix(open, GOLD, 0.18)), near(east, mix(open, GOLD, 0.18)), near(beyond, open)];
        }), { message: 'the region over the antimeridian' }).toEqual([true, true, true]);
    });

    test('the regions, the hazard glyph and the note are back after a context loss', async ({ page }) => {
        await expectRegionsAndNote(page);
        await loseAndRestoreContext(page);
        await expectRegionsAndNote(page);
        await tapUntilOpen(page, POPUP.region, () => IN_CABLES);
        await expect(page.locator(popup(POPUP.region)).locator('.resource-popup-title')).toHaveText('Cables');
    });

    test('a tap opens a region\'s and a note\'s popup, a hover the note\'s tooltip', async ({ page }) => {
        await tapUntilOpen(page, POPUP.region, () => IN_CABLES);
        const cables = page.locator(popup(POPUP.region));
        await expect(cables.locator('.resource-popup-title')).toHaveText('Cables');
        await expect(cables.locator('.region-popup-hazard')).toContainText('Hazard area');
        await page.keyboard.press('Escape');
        await expect(cables).toBeHidden();

        const pin = await screenPointOf(page, NOTE_PIN);
        await page.mouse.move(pin.x - 60, pin.y + 60);
        await page.mouse.move(pin.x, pin.y);
        const tooltip = page.locator('.ona-tooltip');
        await expect(tooltip).toHaveText(NOTE.title);
        await page.mouse.move(pin.x - 60, pin.y + 60);
        await expect(tooltip).toBeHidden();

        await tapUntilOpen(page, POPUP.note, () => NOTE_PIN);
        await expect(page.locator(popup(POPUP.note)).locator('.resource-popup-title')).toHaveText(NOTE.title);
        await expect(page.locator(popup(POPUP.note)).locator('.resource-popup-body')).toHaveText('Below LAT');
    });

    test('Focus in the Layers panel shows the note and the region with their popups', async ({ page }) => {
        const layers = page.locator('.map-controls .ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'Layers' }) });
        const focus = async (section, row) => {
            await layers.click();
            await page.locator('.chart-panel .section-toggle', { hasText: section }).click();
            await page.locator('.chart-panel .chart-item', { hasText: row }).locator('.route-action-btn', { hasText: 'Focus' }).click();
        };
        await focus('Regions', 'Harbour limits');
        const harbour = page.locator(`${popup(POPUP.region)}[data-ona-placed]`);
        await expect(harbour.locator('.resource-popup-title')).toHaveText('Harbour limits');
        // The view eases there.
        const box = await canvas.boundingBox();
        await expect.poll(async () =>
            Math.abs((await pageAt(page, canvas, at(43.2010, -7.60525))).x - (box.x + box.width / 2)),
        { message: 'the region in the middle' }).toBeLessThan(20);

        await focus('Notes', 'Rock');
        await expect(page.locator(`${popup(POPUP.note)}[data-ona-placed]`).locator('.resource-popup-title')).toHaveText(NOTE.title);
        await expect(harbour).toBeHidden();
    });

    test('the Add Region dialog previews its circle at the picked radius until it closes', async ({ page }) => {
        const centre = at(43.1965, -7.5990);
        const ring = (metres) => Array.from({ length: 24 }, (_, i) => {
            const b = i * Math.PI / 12;
            return {
                ...at(centre.latitude + metres * Math.cos(b) / 111_320,
                    centre.longitude + metres * Math.sin(b) / (111_320 * Math.cos(centre.latitude * Math.PI / 180))),
                color: VIOLET, tolerance: 50,
            };
        });
        // The edge is dashed 4 on, 4 off: any 9 px box round a point on it
        // shows some of it.
        const showing = (metres) => withoutChrome(page, async () =>
            (await drawnAround(page, canvas, null, ring(metres), ZOOM, 4, 8)).filter((p) => p.inside && p.colored > 0).length);

        const press = await screenPointOf(page, centre);
        await page.mouse.click(press.x, press.y, { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: 'Add Region' }).click();
        const chips = page.locator('.region-radius-chips');
        await chips.locator('button', { hasText: '250 m' }).click();
        await expect.poll(() => showing(250), { message: 'the 250 m circle' }).toBeGreaterThanOrEqual(20);
        await chips.locator('button', { hasText: '100 m' }).click();
        await expect.poll(() => showing(100), { message: 'the 100 m circle' }).toBeGreaterThanOrEqual(20);
        expect(await showing(250)).toBe(0);
        await loseAndRestoreContext(page);
        await expect.poll(() => showing(100), { message: 'the 100 m circle after a context loss' }).toBeGreaterThanOrEqual(20);
        await page.locator('.note-dialog button', { hasText: 'Cancel' }).click();
        await expect.poll(() => showing(100), { message: 'the preview gone with the dialog' }).toBe(0);
    });
});

test.describe('Layers panel on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('a long waypoint list renders only the rows in view and scrolls to its last', async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        const waypoints = Object.fromEntries(Array.from({ length: 300 }, (_, i) => [`wp-${i}`, {
            name: `Mark ${i}`,
            feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [BOAT.longitude, BOAT.latitude] } },
        }]));
        await blockBaseTiles(page);
        await serveResources(page, { regions: {}, notes: {}, waypoints, routes: {}, charts: {} });
        await withoutServerCourse(page);
        await withoutVesselList(page);
        await withoutRadar(page);
        await mockWeatherAbsent(page);
        await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);

        await page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();
        const panel = page.locator('.chart-panel');
        await panel.locator('.section-toggle', { hasText: 'Waypoints' }).click();
        const rows = panel.locator('.chart-item-virtual');
        await expect(rows.first()).toBeVisible();
        expect(await rows.count()).toBeLessThan(100);
        expect((await rows.first().boundingBox()).height).toBe(56);

        const last = panel.locator('.chart-item-virtual', { hasText: 'Mark 299' });
        await expect.poll(async () => {
            await panel.evaluate((el) => el.scrollTo(0, el.scrollHeight));
            return last.count();
        }, { message: 'the last waypoint' }).toBe(1);
        await last.scrollIntoViewIfNeeded();
        await expect(last).toBeInViewport();
    });
});
