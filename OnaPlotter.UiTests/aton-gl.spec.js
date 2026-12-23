// Aids to navigation on Engine A's chart (WebGL2, ?mapEngine=gl): with the
// dev Signal K stack's fake-data AtoNs (docker/fake-data/scene.js ATONS),
// the chart draws each mark the server reports where the server puts it, in
// its IALA colours, and never shows #blazor-error-ui. The canvas has no
// per-mark DOM, so the spec reads the pixels (glPixels.js): it centres the
// camera on the marks north up, hides the page's chrome over the canvas and
// looks where each AtoN projects. The page gets nothing else to draw from
// the server and the names are off, so nothing lies over a mark and nothing
// is drawn anywhere else. Then the Layers setting hides them, which leaves
// the chart empty, and shows them again, without a new snapshot.
//
//   MAP_ENGINE=gl BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test aton-gl.spec.js --project chromium

import { test, expect, chromiumOnly, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors } from './helpers.js';
import {
    CANVAS_ONLY, centreOn, drawnAround, onlyServerAtons, serverAtons, startAt, withoutRadar,
} from './glPixels.js';

const SK_URL = process.env.SK_URL ?? 'http://localhost:3000';
const ZOOM = 13;
const EDGE = 16;
// Half the box looked at round a mark: its 28 px symbol and the antialiased
// edge.
const BOX = 16;
// Half a box over the whole canvas, whatever its size.
const WHOLE = 4096;

// Places in the symbol (CSS px right and down of its centre) and the colour
// there (atonLayer.js buildAtonSvg), by AIS AtoN type: enough to tell each
// type of the scene from the others. The cardinals' upper place is in the
// corner of their box, outside the isolated danger's disc.
const BLACK = '#1b1b1b', YELLOW = '#f4c430', RED = '#d62828', GREEN = '#06a13a', WHITE = '#ffffff';
const SYMBOL = {
    9: [[-3, -9, BLACK], [-3, 6, YELLOW]], // north cardinal
    10: [[-3, -9, BLACK], [-3, 6, BLACK]], // east
    11: [[-3, -9, YELLOW], [-3, 6, BLACK]], // south
    12: [[-3, -9, YELLOW], [-3, 6, YELLOW]], // west
    13: [[0, -5, RED], [-5, 5, RED]], // port hand
    14: [[0, -2, GREEN], [-3, 5, GREEN]], // starboard hand
    28: [[0, -6, BLACK], [-6, 0, RED]], // isolated danger
    29: [[-6, 0, WHITE], [0, 6, RED]], // safe water
};
// The chart and the spec round to whole pixels each on their own, so a
// symbol may lie a pixel off on either axis.
const OFFSETS = [-1, 0, 1].flatMap((x) => [-1, 0, 1].map((y) => [x, y]));

test.describe('AtoNs on Engine A', () => {
    test('draws every AtoN the server reports at its position; the toggle hides them and brings them back', async ({ page, request, browserName }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'GL only: the Leaflet marks are DOM elements');
        chromiumOnly(browserName, 'a picture scaled down from WebKit\'s two device pixels per CSS pixel blends a symbol\'s small fills');
        // The atons tier is subscribed at a 60 s period.
        test.setTimeout(180_000);
        const errors = collectErrors(page);
        // The built-in OSM and OpenSeaMap charts draw on the GL chart: their
        // tiles are refused, so the most common colour is the empty chart.
        await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, (route) => route.abort());
        await withoutRadar(page);
        await onlyServerAtons(page);
        // The setting of the vessels' names is the AtoNs' too.
        await page.addInitScript(() => localStorage.setItem('ona.aisLabelsVisible.v1', 'false'));
        const marks = await serverAtons(request, SK_URL);
        expect(marks.map((m) => String(m.type))).toEqual(expect.arrayContaining(Object.keys(SYMBOL)));
        // North up on the marks' centre, at a zoom that shows them all, not
        // following the boat.
        const center = {
            latitude: marks.reduce((s, m) => s + m.latitude, 0) / marks.length,
            longitude: marks.reduce((s, m) => s + m.longitude, 0) / marks.length,
        };
        await startAt(page, center, ZOOM);
        await page.goto('map');

        const canvas = page.locator('#mapDiv canvas.ona-gl-canvas');
        await expect(canvas).toBeVisible({ timeout: 30_000 });
        await centreOn(page, center, ZOOM);

        // What to look at: the whole canvas, every mark, and the places of
        // every symbol whose colours are known, 3 px square, at each offset.
        // The fills are flat, so the match is tight: the empty chart is near
        // white.
        const known = marks.filter((m) => m.type in SYMBOL);
        const places = known.flatMap((m) => OFFSETS.flatMap((offset) => SYMBOL[m.type].map(([dx, dy, color]) =>
            ({ id: m.id, offset, latitude: m.latitude, longitude: m.longitude, dx: dx + offset[0], dy: dy + offset[1], color, tolerance: 4, half: 1 }))));
        const points = [{ ...center, half: WHOLE }, ...marks, ...places];
        // What the canvas alone shows wrong: a mark not drawn where it
        // projects or not in its colours, or anything drawn elsewhere.
        const wrong = async () => {
            const seen = await drawnAround(page, canvas, null, points, ZOOM, BOX, EDGE);
            const [all, ...rest] = seen.map((s, i) => ({ ...points[i], ...s }));
            const onMarks = rest.slice(0, marks.length), onPlaces = rest.slice(marks.length);
            const elsewhere = all.drawn - onMarks.reduce((sum, s) => sum + s.drawn, 0);
            return [
                ...onMarks.filter((s) => !s.inside || s.drawn < 30),
                // Its colours fill all its places, at one of the offsets.
                ...known.filter((m) => !OFFSETS.some((offset) =>
                    onPlaces.every((s) => s.id !== m.id || s.offset !== offset || s.colored === 9)))
                    .map((m) => ({ id: m.id, type: m.type, colours: 'wrong' })),
                ...(elsewhere === 0 ? [] : [{ elsewhere }]),
            ];
        };
        // Runs `look` with the chrome hidden: over the canvas it would read
        // as drawn, and the Layers panel needs it back.
        const canvasOnly = async (look) => {
            const style = await page.addStyleTag({ content: CANVAS_ONLY });
            await look();
            await style.evaluate((el) => el.remove());
        };
        await canvasOnly(() => expect.poll(wrong, { timeout: 100_000, message: 'every AtoN mark drawn, and nothing else' }).toEqual([]));

        await page.locator('.ctrl-btn:has-text("Layers")').click();
        const misc = page.locator('.section-toggle:has-text("Misc")');
        if (await misc.getAttribute('aria-expanded') !== 'true') await misc.click();
        const toggle = page.locator('.chart-item:has-text("AtoNs (AIS)") input[type=checkbox]');
        await expect(toggle).toBeChecked();
        await toggle.uncheck();
        await canvasOnly(() => expect.poll(async () => (await drawnAround(page, canvas, null, [center], ZOOM, WHOLE, EDGE))[0].drawn,
            { timeout: 10_000, message: 'pixels drawn with the AtoNs hidden' }).toBe(0));
        await toggle.check();
        await canvasOnly(() => expect.poll(wrong, { timeout: 10_000, message: 'every AtoN mark back' }).toEqual([]));

        await errors.assertBlazorErrorNotVisible();
        expect(errors.errors).toEqual([]);
    });
});
