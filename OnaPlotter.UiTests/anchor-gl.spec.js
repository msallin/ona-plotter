// The anchor watch on Engine A's chart (WebGL2, ?mapEngine=gl): drop, move
// and set, as the helm does it, with the stream stubbed (like
// anchor-incomplete.spec.js) and the server's replies answered here. The
// canvas has no per-feature DOM, so the spec reads its pixels
// (glPixels.js): the amber pin of a dropped anchor where the server put
// it, labelled "Radius not set"; the amber preview circle of the Auto pick
// and of a radius chip, never green or red; the same pin under the finger
// after a drag on its handle (and gone from where it was); the position the
// Set sends being where it was dragged to; and, once the server arms it, the
// watch circle round it, red while the boat lies outside it and green once
// the boat lies inside. Chart tiles are refused, so the most common colour
// is the empty chart.
//
//   MAP_ENGINE=gl BASE_URL=http://localhost:5282/ npx playwright test anchor-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, controllableStream, waitForMapReady } from './helpers.js';
import {
    CANVAS_ONLY, NO_ALARM_BANNERS, centreOn, destination, drawnAround, drawnCamera, pageAt, startAt, withoutRadar,
    withoutServerWaypoints,
} from './glPixels.js';

const BOAT = { latitude: 43.2, longitude: -7.6 };
// About 130 m north of the boat: clear of the own-boat marker.
const PIN = { latitude: 43.2012, longitude: -7.6 };
const ZOOM = 17;
const PANEL = '.anchor-edit-bar[role=dialog]';
const AMBER = '#f59e0b';
const OK = '#22c55e';
// --map-anchor-drag, the dark theme's --sev-danger.
const DRAG = '#ef4444';

/** Pixels round each point, read with the page's chrome hidden. */
async function look(page, canvas, points, box) {
    const hidden = await page.addStyleTag({ content: CANVAS_ONLY });
    try {
        return await drawnAround(page, canvas, null, points, ZOOM, box, 16);
    } finally {
        await hidden.evaluate(el => el.remove());
    }
}

/** The point `metres` from `p` at `bearingDeg`. */
const offset = (p, metres, bearingDeg) => destination(p, bearingDeg * Math.PI / 180, metres);

test.describe('The anchor watch on Engine A', () => {
    test('drop, preview a radius, drag the pin on its handle and set: the chart and the server agree', async ({ page, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: the Leaflet anchor is SVG and DOM');
        chromiumOnly(browserName, SHORT_GL_RUN);
        test.setTimeout(90_000);
        const errors = collectErrors(page);
        await page.setViewportSize({ width: 1280, height: 800 });
        await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, route => route.abort());
        await withoutRadar(page);
        // An active MOB another spec raised draws its red line over the
        // anchor's circle.
        await withoutServerWaypoints(page);
        const send = await controllableStream(page, [
            { path: 'navigation.position', value: BOAT },
        ]);
        let movedTo = null;
        let radius = null;
        await page.route(/plugins\/anchoralarm\/dropAnchor/, async route => {
            await route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
            // The plugin pins the anchor; the radius waits for step 2.
            send([{ path: 'navigation.anchor.position', value: PIN }, { path: 'navigation.anchor.maxRadius', value: null }]);
        });
        await page.route(/navigation\/anchor\/(position|maxRadius)/, async route => {
            if (route.request().method() !== 'PUT') return route.continue();
            const value = JSON.parse(route.request().postData()).value;
            if (/maxRadius/.test(route.request().url())) radius = value;
            else movedTo = value;
            return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
        });

        const view = { latitude: (BOAT.latitude + PIN.latitude) / 2, longitude: BOAT.longitude };
        await startAt(page, view, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        const canvas = page.locator('#mapDiv canvas.ona-gl-canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        // A MOB another spec raised would put its banner over the controls.
        await page.addStyleTag({ content: NO_ALARM_BANNERS });
        await centreOn(page, view, ZOOM);
        const c = await drawnCamera(page);
        const metresPerPx = 40075016.686 * Math.cos(c.latitude * Math.PI / 180) / (256 * 2 ** c.zoom);

        // Drop.
        await page.locator('.ctrl-btn', { hasText: /^\s*Anchor/ }).first().click();
        await expect(page.locator(PANEL)).toContainText('Drop anchor');
        await page.locator(PANEL + ' .anchor-edit-drop').click();
        await expect(page.locator(PANEL)).toContainText('Set alarm radius');
        await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'incomplete');

        // The amber pin where the server put it, with its "Radius not set"
        // chip above it.
        const label = offset(PIN, 17 * metresPerPx, 0);
        await expect.poll(async () => {
            const [pin] = await look(page, canvas, [{ ...PIN, color: AMBER, tolerance: 30 }], 3);
            const [chip] = await look(page, canvas, [label], 8);
            return pin.inside && pin.colored >= 6 && chip.drawn >= 15;
        }, { timeout: 15_000, message: 'amber pin with its label at the dropped anchor' }).toBe(true);

        // The edge is dashed: most points round it show the colour. A colour
        // that must be absent is looked for on the northern half only, away
        // from the boat, the rode line and whatever lies south of them.
        const AROUND = [0, 45, 90, 135, 180, 225, 270, 315];
        const NORTH = [270, 315, 0, 45, 90];
        const showing = async (centre, metres, color, bearings = AROUND) => (await look(page, canvas,
            bearings.map(b => ({ ...offset(centre, metres, b), color, tolerance: 50 })), 5))
            .filter(s => s.inside && s.colored > 0).length;

        // The panel opens on Auto. Its preview reaches the chart only when
        // the page drew the anchor first (on either engine a preview before
        // the anchor is dropped is lost), so whatever is drawn at the Auto
        // radius is never a watch's green or red.
        // Auto has a number only while the fix is live.
        let auto = NaN;
        await expect.poll(async () => {
            auto = parseInt((await page.locator(PANEL + ' .anchor-edit-auto').innerText()).replace(/\D+/g, ' ').trim(), 10);
            return auto;
        }, { message: 'a radius on the Auto pick' }).toBeGreaterThan(0);
        expect(await showing(PIN, auto, OK, NORTH)).toBe(0);
        expect(await showing(PIN, auto, DRAG, NORTH)).toBe(0);

        // A chip previews its radius: the amber circle, the radius not set yet.
        const chip = page.locator(PANEL + ' .anchor-edit-chips button[role=radio]:not(.anchor-edit-auto)').first();
        const preview = parseInt(await chip.getAttribute('title'), 10);
        expect(preview).toBeGreaterThan(0);
        await chip.click();
        await expect.poll(() => showing(PIN, preview, AMBER), { timeout: 10_000, message: 'amber preview circle of the chip' })
            .toBeGreaterThanOrEqual(5);

        // Move: once the handle is drawn (its amber ring 14 px from the
        // pin), drag it 80 px east with the mouse.
        await page.locator(PANEL + ' .anchor-edit-move').click();
        const handleRing = { ...offset(PIN, 14 * metresPerPx, 90), color: AMBER, tolerance: 40 };
        await expect.poll(async () => (await look(page, canvas, [handleRing], 1))[0].colored,
            { timeout: 10_000, message: 'the move handle on the pin' }).toBeGreaterThan(0);
        const from = await pageAt(page, canvas, PIN);
        await page.mouse.move(from.x + 3, from.y + 2);
        await page.mouse.down();
        await page.mouse.move(from.x + 43, from.y + 2, { steps: 5 });
        await page.mouse.move(from.x + 83, from.y + 2, { steps: 5 });
        await page.mouse.up();
        const dragged = offset(PIN, 80 * metresPerPx, 90);

        // The pin went with the handle; nothing amber is left where it was.
        await expect.poll(async () => {
            const [now, was] = await look(page, canvas,
                [{ ...dragged, color: AMBER, tolerance: 30 }, { ...PIN, color: AMBER, tolerance: 30 }], 3);
            return now.colored >= 6 && was.colored === 0;
        }, { timeout: 10_000, message: 'the pin under the dragged handle' }).toBe(true);

        // Set: the move goes to the server first, where it was dragged to.
        await page.locator(PANEL + ' .anchor-edit-set').click();
        await expect.poll(() => movedTo && radius, { timeout: 10_000 }).toBeTruthy();
        expect(movedTo.latitude).toBeCloseTo(dragged.latitude, 5);
        expect(movedTo.longitude).toBeCloseTo(dragged.longitude, 5);
        expect(radius).toBe(preview);
        // Until the server's echo the pin is where the server still has it.
        await expect.poll(async () => {
            const [ahead, server] = await look(page, canvas,
                [{ ...dragged, color: AMBER, tolerance: 30 }, { ...PIN, color: AMBER, tolerance: 30 }], 3);
            return server.colored >= 6 && ahead.colored === 0;
        }, { timeout: 10_000, message: 'the pin at the server\'s position before the echo' }).toBe(true);

        // The server confirms: the watch is armed round the new position,
        // red with the boat 130 m off, outside the radius.
        send([{ path: 'navigation.anchor.position', value: movedTo }, { path: 'navigation.anchor.maxRadius', value: radius }]);
        await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', 'holding');
        await expect(page.locator(PANEL)).toHaveCount(0);
        await expect.poll(() => showing(movedTo, radius, DRAG), { timeout: 10_000, message: 'red watch circle with the boat outside' })
            .toBeGreaterThanOrEqual(5);
        expect(await showing(movedTo, radius, OK, NORTH)).toBe(0);

        // The boat comes back next to the anchor: the circle turns green.
        send([{ path: 'navigation.position', value: offset(movedTo, radius / 3, 200) }]);
        await expect.poll(() => showing(movedTo, radius, OK), { timeout: 10_000, message: 'green watch circle with the boat inside' })
            .toBeGreaterThanOrEqual(5);
        // The ring is one colour.
        expect(await showing(movedTo, radius, DRAG)).toBe(0);
        // The pin is no longer amber.
        const [pin] = await look(page, canvas, [{ ...movedTo, color: AMBER, tolerance: 30 }], 2);
        expect(pin.colored).toBe(0);

        // Another radius set, which the server takes and does not echo: the
        // circle is back at the radius the server watches.
        const other = page.locator(PANEL + ' .anchor-edit-chips button[role=radio]:not(.anchor-edit-auto)').last();
        await page.locator('.anchor-panel.anchor-panel-tappable').click();
        const larger = parseInt(await other.getAttribute('title'), 10);
        expect(larger).toBeGreaterThan(preview);
        await other.click();
        await expect.poll(() => showing(movedTo, preview, OK), { timeout: 10_000, message: 'the circle follows the preview' }).toBe(0);
        await page.locator(PANEL + ' .anchor-edit-set').click();
        await expect.poll(() => radius).toBe(larger);
        await expect.poll(() => showing(movedTo, preview, OK), { timeout: 10_000, message: 'the circle back at the server\'s radius' })
            .toBeGreaterThanOrEqual(5);

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
