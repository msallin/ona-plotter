// Notes, regions and the new region's circle preview on the chart, with the
// stream and the saved resources stubbed. The canvas has no per-feature DOM,
// so the spec reads its pixels (chartPixels.js): a region's fill is the empty
// chart seen through its colour, also over the antimeridian and never in a
// concave region's notch; a hazard has its red edge and glyph; a note its
// pin. A tap and the Layers panel's Show open their popups, a hover the
// note's tooltip; the Add region dialog previews its circle until it closes.
// All of them are back after a context loss. Chart tiles are refused, so
// everything else is the empty chart.
//
//   BASE_URL=http://localhost:5282/ npx playwright test notes-regions.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import { controllableStream, screenPointOf, tapUntilOpen, waitForMapReady, blockBaseTiles, centreOn, mockWeatherAbsent, serveResources, expectInReach } from './helpers.js';
import {
    colorsAt, drawnAround, loseAndRestoreContext, mix, near, pageAt, startAt, withoutChrome,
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

    test.beforeEach(async ({ page }) => {
        test.setTimeout(120_000);
        await page.setViewportSize({ width: 1280, height: 800 });
        await blockBaseTiles(page);
        await serveResources(page, {
            regions: { harbour: HARBOUR, cables: CABLES, line: LINE }, notes: { rock: NOTE },
        });
        // No weather card: it takes room from what a camera fit (Show, Fit)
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

    test('Show in the Layers panel shows the note and the region with their popups', async ({ page }) => {
        const layers = page.locator('.map-controls .ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'Layers' }) });
        const show = async (section, row) => {
            await layers.click();
            await page.locator('.chart-panel .section-toggle', { hasText: section }).click();
            await page.locator('.chart-panel .chart-item', { hasText: row }).getByRole('button', { name: 'Show', exact: true }).click();
        };
        await show('Regions', 'Harbour limits');
        const harbour = page.locator(`${popup(POPUP.region)}[data-ona-placed]`);
        await expect(harbour.locator('.resource-popup-title')).toHaveText('Harbour limits');
        // The view eases there.
        const box = await canvas.boundingBox();
        await expect.poll(async () =>
            Math.abs((await pageAt(page, canvas, at(43.2010, -7.60525))).x - (box.x + box.width / 2)),
        { message: 'the region in the middle' }).toBeLessThan(20);

        await show('Notes', 'Rock');
        await expect(page.locator(`${popup(POPUP.note)}[data-ona-placed]`).locator('.resource-popup-title')).toHaveText(NOTE.title);
        await expect(harbour).toBeHidden();
    });

    test('the Add region dialog previews its circle at the picked radius until it closes', async ({ page }) => {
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
        await page.locator('.ctx-menu-item', { hasText: 'Add region' }).click();
        const chips = page.locator('.region-radius-chips');
        await chips.locator('button', { hasText: '250 m' }).click();
        await expect.poll(() => showing(250), { message: 'the 250 m circle' }).toBeGreaterThanOrEqual(20);
        await chips.locator('button', { hasText: '100 m' }).click();
        await expect.poll(() => showing(100), { message: 'the 100 m circle' }).toBeGreaterThanOrEqual(20);
        expect(await showing(250)).toBe(0);
        await loseAndRestoreContext(page);
        await expect.poll(() => showing(100), { message: 'the 100 m circle after a context loss' }).toBeGreaterThanOrEqual(20);
        await page.locator('.map-dialog button', { hasText: 'Cancel' }).click();
        await expect.poll(() => showing(100), { message: 'the preview gone with the dialog' }).toBe(0);
    });
});

test.describe('Layers panel on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('a long waypoint list renders only the rows in view and scrolls to its last', async ({ page }) => {
        // The second is a MOB's, whose row has three buttons and not five.
        const waypoints = Object.fromEntries(Array.from({ length: 300 }, (_, i) => [`wp-${i}`, {
            name: `Mark ${i}`,
            feature: { type: 'Feature', properties: { isMob: i === 1 }, geometry: { type: 'Point', coordinates: [BOAT.longitude, BOAT.latitude] } },
        }]));
        await blockBaseTiles(page);
        await serveResources(page, { waypoints });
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
        // Rows with the same buttons are as tall as each other.
        const sizes = await rows.evaluateAll(els => els.map(el => [el.querySelectorAll('button').length, el.getBoundingClientRect().height]));
        expect(new Set(sizes.map(([buttons]) => buttons))).toEqual(new Set([3, 5]));
        expect(new Set(sizes.filter(([buttons]) => buttons === 5).map(([, height]) => height)).size).toBe(1);
        expect(Math.min(...sizes.map(([, height]) => height))).toBeGreaterThanOrEqual(56);

        const last = panel.locator('.chart-item-virtual', { hasText: 'Mark 299' });
        await expect.poll(async () => {
            await panel.evaluate((el) => el.scrollTo(0, el.scrollHeight));
            return last.count();
        }, { message: 'the last waypoint' }).toBe(1);
        await last.scrollIntoViewIfNeeded();
        await expect(last).toBeInViewport();
    });
});

// Big screen mode's cards leave a popup no room on the smallest phone: it lies
// across them.
for (const { mode, height, big } of [{ mode: '', height: 640, big: false }, { mode: ' in Big screen mode', height: 568, big: true }]) {
test.describe(`Notes and waypoints on a narrow phone${mode}`, () => {
    test.use({ viewport: { width: 320, height }, hasTouch: true });

    test('a row keeps its name and its buttons in the panel, a popup stays on the chart', async ({ page }) => {
        await page.addInitScript(big => localStorage.setItem('ona.bigType.v1', big), big);
        const name = 'Anchorage north of the island';
        const position = at(BOAT.latitude, BOAT.longitude);
        // Halfway along a route's one leg, clear of the waypoint.
        const onRoute = at(43.2012, -7.6000);
        await page.addInitScript(() => localStorage.setItem('ona.enabledRouteIds.v1', 'r'));
        await blockBaseTiles(page);
        await serveResources(page, {
            waypoints: { a: {
                name,
                feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [position.longitude, position.latitude] } },
            } },
            notes: { n: { title: name, position: at(43.1975, -7.6020) } },
            routes: { r: {
                name,
                feature: { type: 'Feature', properties: {}, geometry: { type: 'LineString', coordinates: [[-7.6020, 43.2012], [-7.5980, 43.2012]] } },
            } },
        });
        await mockWeatherAbsent(page);
        const send = await controllableStream(page, []);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);

        await tapUntilOpen(page, POPUP.waypoint, async () => position);
        // Readings, so that the HUD's cards are as large as under way. Not
        // before the tap, which they would take.
        const readings = [
            { path: 'navigation.position', value: BOAT },
            { path: 'navigation.speedOverGround', value: 3 },
            { path: 'navigation.headingTrue', value: 1 },
            { path: 'environment.wind.speedApparent', value: 7 },
            { path: 'environment.wind.angleApparent', value: 0.7 },
            { path: 'environment.depth.belowTransducer', value: 7 },
        ];
        // At least twice: a source is live from its second reading.
        send(readings);
        await expect(async () => {
            send(readings);
            await expect(page.locator('.hud-stack-tl .hud-value').first()).toHaveText(/\d/, { timeout: 1_000 });
        }).toPass();
        await expectInReach(page, `${popup(POPUP.waypoint)} a, ${popup(POPUP.waypoint)} button`);
        const box = await page.locator(popup(POPUP.waypoint)).boundingBox();
        expect(box.x).toBeGreaterThanOrEqual(0);
        expect(box.x + box.width).toBeLessThanOrEqual(320);
        await page.keyboard.press('Escape');
        await tapUntilOpen(page, POPUP.route, async () => onRoute);
        await expectInReach(page, `${popup(POPUP.route)} a, ${popup(POPUP.route)} button`);
        const route = page.locator(popup(POPUP.route));
        const [shown, title, cross] = await Promise.all([route, route.locator('.route-popup-title'), route.getByRole('button', { name: /close/i })]
            .map(locator => locator.boundingBox()));
        expect(shown.x + shown.width).toBeLessThanOrEqual(320);
        expect(title.x + title.width).toBeLessThanOrEqual(cross.x);
        await page.keyboard.press('Escape');

        await page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();
        const panel = page.locator('.chart-panel');
        for (const section of ['Waypoints', 'Notes']) {
            const toggle = panel.locator('.section-toggle', { hasText: section });
            await toggle.click();
            const row = panel.locator('.chart-item', { hasText: name });
            await expect(row).toBeVisible();
            const edge = await panel.boundingBox();
            expect((await row.locator('.chart-name').boundingBox()).width, `${section} name`).toBeGreaterThanOrEqual(90);
            for (const button of await row.getByRole('button').all()) {
                const at = await button.boundingBox();
                const what = `${section} ${await button.textContent()}`;
                expect(at.x, what).toBeGreaterThanOrEqual(edge.x);
                expect(at.x + at.width, what).toBeLessThanOrEqual(edge.x + edge.width);
                expect(at.width, what).toBeGreaterThanOrEqual(44);
                expect(at.height, what).toBeGreaterThanOrEqual(44);
            }
            await toggle.click();
        }
    });
});
}
