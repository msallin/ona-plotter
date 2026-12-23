// What the specs of the chart's edit tools share: the ruler as either engine
// shows it on a dark chart, the gestures a helm edits with, the Layers panel
// an edit starts from, the edit bar, toasts and questions. Leaflet's ruler is
// read from its elements; Engine A draws it on its canvas, so there its pixels
// are read where the engine projects the points (north up).

import { expect, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { CORS_HEADERS, screenPointOf, twoFrames } from './helpers.js';
import { CANVAS_ONLY, drawnAround, drawnCamera, solidPng } from './glPixels.js';

const GL = EXPECTED_ENGINE === ENGINE.gl;

/** --map-measure, the colour of the ruler's points and lines. */
const RULER_COLOR = '#e2e8f0';
const RULER_RGB = 'rgb(226, 232, 240)';
// The pixels in its colour that a point (a 12 px disc, or the boat's 3 px
// ring) and a leg (2 px, dashed) must show round where they are.
const POINT_PIXELS = 30;
const LEG_PIXELS = 5;
// More of the box than a ruler can fill: that is the chart, not the ruler.
const FILLED = 0.9;
const POINT_HALF = 6;
const LEG_HALF = 7;
// How far off the colour a channel may be: a leg is drawn at 0.85.
const POINT_TOLERANCE = 24;
const LEG_TOLERANCE = 60;

/**
 * Serves every chart tile in one dark colour, against which the ruler and
 * the other things a spec draws stand out (the empty chart's own colour is
 * close to the ruler's). Call before the page loads.
 */
export async function darkChart(page) {
    const tile = solidPng([24, 40, 56]);
    const clear = solidPng([0, 0, 0, 0]);
    const serve = body => route => route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body });
    await page.route(/tile\.openstreetmap\.org\//, serve(tile));
    await page.route(/tiles\.openseamap\.org\//, serve(clear));
}

/** The measure button of the control bar. */
export const measureButton = page => page.locator('.ctrl-btn[title^="Measure distance"]');

/** The bar of an open route or region edit. */
export const editBar = page => page.locator('.route-edit-bar');

/** The rows of the points in the open edit. */
export const editPoints = page => page.locator('.route-edit-wp-coord');

export const toast = (page, text) => page.locator('.toast-item', { hasText: text });

export const dialog = page => page.locator('.confirm-dialog');

/** Presses the button `label` of the open dialog. */
export const answerDialog = (page, label) => dialog(page).getByRole('button', { name: label, exact: true }).click();

/** Opens the Layers panel, or closes it. */
export const toggleLayers = page => page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();

/** Opens the Layers panel at the row of `name` under `section`, and returns the row. */
export async function openLayersAt(page, section, name) {
    const header = page.locator('.chart-panel .section-toggle', { hasText: section });
    if (!await header.isVisible()) await toggleLayers(page);
    if (await header.getAttribute('aria-expanded') !== 'true') await header.click();
    const row = page.locator('.chart-panel .chart-item', { hasText: name });
    await expect(row).toBeVisible();
    return row;
}

/** The point halfway between `a` and `b`, by degrees. */
export const between = (a, b) => ({
    latitude: (a.latitude + b.latitude) / 2,
    longitude: (a.longitude + b.longitude) / 2,
});

/** On the canvas, how many pixels of `color` lie within `half` px of each
 * of `places` (in the world nearest the view's centre: the date line), with
 * the page's chrome hidden. The chart must be north up. */
export async function pixelsAt(page, places, color, half, tolerance = POINT_TOLERANCE) {
    const hidden = await page.addStyleTag({ content: CANVAS_ONLY });
    try {
        const { longitude: centre } = await drawnCamera(page);
        const inView = longitude => longitude - 360 * Math.round((longitude - centre) / 360);
        const found = await drawnAround(page, page.locator('#mapDiv canvas.ona-gl-canvas'), null,
            places.map(({ latitude, longitude }) => ({ latitude, longitude: inView(longitude), color, tolerance })), null, half, 0);
        return found.map(f => f.colored);
    } finally {
        await hidden.evaluate(el => el.remove());
    }
}

/** Leaflet's measure points, in order (page centre, whether on the boat,
 * colour), and the strokes of its legs. */
function leafletRuler(page) {
    return page.evaluate(() => ({
        dots: [...document.querySelectorAll('.ona-measure-dot')].map(el => {
            const box = el.getBoundingClientRect();
            const vessel = el.classList.contains('ona-measure-dot-vessel');
            const style = getComputedStyle(el);
            return {
                x: box.x + box.width / 2,
                y: box.y + box.height / 2,
                vessel,
                color: vessel ? style.borderTopColor : style.backgroundColor,
            };
        }),
        legs: [...document.querySelectorAll('.ona-measure-line')].map(el => el.getAttribute('stroke').toLowerCase()),
    }));
}

/**
 * Waits until the ruler runs through `points` ({ latitude, longitude,
 * vessel }, `vessel` true for one on the own boat), in the ruler's colour:
 * a point at each, and a leg between each two. On the canvas it needs
 * `darkChart`, and fails without it.
 */
export async function expectRuler(page, points) {
    const legs = points.slice(1).map((p, i) => between(points[i], p));
    if (GL) {
        const shows = async (places, half, least, tolerance) => (await pixelsAt(page, places, RULER_COLOR, half, tolerance))
            .map(n => n >= least && n < FILLED * (2 * half + 1) ** 2);
        await expect.poll(async () => ({
            points: await shows(points, POINT_HALF, POINT_PIXELS, POINT_TOLERANCE),
            legs: await shows(legs, LEG_HALF, LEG_PIXELS, LEG_TOLERANCE),
        }), { message: 'the ruler on the canvas' }).toEqual({ points: points.map(() => true), legs: legs.map(() => true) });
        return;
    }
    await expect.poll(async () => {
        const { dots, legs: strokes } = await leafletRuler(page);
        const at = await Promise.all(points.map(p => screenPointOf(page, p)));
        return {
            points: dots.map((d, i) => d.color === RULER_RGB && d.vessel === !!points[i]?.vessel
                && Math.hypot(d.x - at[i].x, d.y - at[i].y) < 3),
            legs: strokes,
        };
    }, { message: 'the ruler\'s elements' }).toEqual({ points: points.map(() => true), legs: legs.map(() => RULER_COLOR) });
}

/** Waits until none of a ruler through `points` shows. */
export async function expectNoRuler(page, points) {
    if (GL) {
        const places = [...points, ...points.slice(1).map((p, i) => between(points[i], p))];
        await expect.poll(async () => Math.max(...await pixelsAt(page, places, RULER_COLOR, POINT_HALF, LEG_TOLERANCE)),
            { message: 'the ruler gone from the canvas' }).toBe(0);
        return;
    }
    await expect(page.locator('.ona-measure-dot, .ona-measure-line')).toHaveCount(0);
}

/** The mouse cursor the page shows at (x, y). */
export const cursorAt = (page, { x, y }) => page.evaluate(([px, py]) =>
    getComputedStyle(document.elementFromPoint(px, py)).cursor, [x, y]);

/** Clicks the chart where it draws `position`. */
export async function clickAt(page, position, options) {
    const { x, y } = await screenPointOf(page, position);
    await page.mouse.click(x, y, options);
}

/** Drags with the mouse from where the chart draws `from` to where it draws `to`. */
export async function mouseDrag(page, from, to) {
    const [a, b] = [await screenPointOf(page, from), await screenPointOf(page, to)];
    await page.mouse.move(a.x, a.y);
    await page.mouse.down();
    await page.mouse.move(b.x, b.y, { steps: 8 });
    await page.mouse.up();
}

/** mouseDrag with one finger. Chromium only (Playwright's own touchscreen
 * can only tap), on a page with touch. */
export async function touchDrag(page, from, to) {
    const [a, b] = [await screenPointOf(page, from), await screenPointOf(page, to)];
    const cdp = await page.context().newCDPSession(page);
    const touch = (type, touchPoints) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints });
    await touch('touchStart', [a]);
    for (let i = 1; i <= 8; i++) {
        await touch('touchMove', [{ x: a.x + (b.x - a.x) * i / 8, y: a.y + (b.y - a.y) * i / 8 }]);
    }
    await touch('touchEnd', []);
    await cdp.detach();
}

/** Turns Engine A's chart to `bearing` (degrees) round `centre` and waits
 * for the frame. */
export async function turnTo(page, centre, zoom, bearing) {
    // The engine reads a gesture with its next frame, by the camera of then:
    // one made just before belongs to the chart not turned yet.
    await twoFrames(page);
    await page.evaluate(([lat, lon, z, b]) => {
        window.__onaMap.setCamera(lat, lon, z, b);
        window.__onaMap.endCamera();
    }, [centre.latitude, centre.longitude, zoom, bearing]);
    await expect.poll(() => page.evaluate(() => {
        const out = new Float64Array(4);
        window.__onaMap.cameraInto(out);
        return ((out[3] % 360) + 360) % 360;
    }), { message: 'the chart turned' }).toBeCloseTo(bearing, 3);
}
