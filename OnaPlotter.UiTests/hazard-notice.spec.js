// A hazard area whose outline the server has wrong, on both engines: it is
// not on the chart, and a notice names it, as the hazard alarm does not
// cover it. A hazard whose outline is valid is drawn all the same. The
// stream, the course and the saved resources are stubbed; the chart is one
// dark colour, so the hazard's fill and edge can be told from it.
//
//   BASE_URL=http://localhost:5282/ npx playwright test hazard-notice.spec.js

import { test, expect } from './fixtures.js';
import { collectErrors, controllableStream, waitForMapReady } from './helpers.js';
import { darkChart } from './editScene.js';
import {
    colorsAt, MAP_ONLY, mix, near, serveResources, startAt, withoutRadar, withoutServerCourse, withoutVesselList,
} from './glPixels.js';

const BOAT = { latitude: 43.2, longitude: -7.6 };
const ZOOM = 15;
const RED = '#dc2626';

/** A hazard with these [lon, lat] corners, closed. */
const hazard = (name, corners) => ({
    name, isHazard: true,
    feature: { type: 'Feature', properties: {}, geometry: { type: 'Polygon', coordinates: [[...corners, corners[0]]] } },
});
// West of the boat, one corner without its latitude: the other four, joined,
// would still make a shape round IN_SHOAL.
const SHOAL = hazard('Shoal', [[-7.6075, 43.2030], [-7.6075, 43.1990], [-7.6050, null], [-7.6030, 43.1990], [-7.6030, 43.2030]]);
const IN_SHOAL = { latitude: 43.1996, longitude: -7.6040 };
// East of it.
const CABLES = hazard('Cables', [[-7.5970, 43.2030], [-7.5970, 43.1990], [-7.5920, 43.1990], [-7.5920, 43.2030]]);
const IN_CABLES = { latitude: 43.1996, longitude: -7.5930 };
/** Points on the south edge of both, ten from `longitude` east and as many a pixel to either side. */
const southEdge = (longitude) => [-1, 0, 1].flatMap((y) => Array.from({ length: 10 }, (_, x) =>
    ({ latitude: 43.1990 + y * 3e-5, longitude: longitude + x * 4e-5 })));
const OPEN = { latitude: 43.1970, longitude: -7.5990 };

test('a hazard area with an invalid outline is named in a notice, a valid one is drawn', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await page.setViewportSize({ width: 1280, height: 800 });
    await darkChart(page);
    await serveResources(page, { regions: { shoal: SHOAL, cables: CABLES }, notes: {}, waypoints: {}, routes: {}, charts: {} });
    await withoutServerCourse(page);
    await withoutRadar(page);
    await withoutVesselList(page);
    await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
    await startAt(page, BOAT, ZOOM);
    await page.goto('map');

    // Before waitForMapReady, which taps the toasts away.
    const notice = page.locator('.toast-message', { hasText: 'hazard area' });
    await expect(notice).toHaveText(
        'The hazard area Shoal is not on the chart and gives no alarm: its data is not valid', { timeout: 30_000 });
    await expect(notice).toBeVisible();

    await waitForMapReady(page);
    await page.addStyleTag({ content: MAP_ONLY });
    await expect.poll(async () => {
        const cablesEdge = southEdge(-7.5950);
        const [open, cables, shoal, ...edges] = await colorsAt(page, page.locator('#mapDiv'),
            [OPEN, IN_CABLES, IN_SHOAL, ...cablesEdge, ...southEdge(-7.6045)]);
        const fill = mix(open, RED, 0.20);
        return {
            cables: near(cables, fill),
            cablesEdge: edges.slice(0, cablesEdge.length).some((c) => near(c, mix(open, RED, 0.92), 40)),
            shoal: [shoal, ...edges.slice(cablesEdge.length)].every((c) => near(c, open)),
        };
    }, { message: 'the valid hazard drawn, the other not', timeout: 20_000 })
        .toEqual({ cables: true, cablesEdge: true, shoal: true });

    await assertBlazorErrorNotVisible();
    expect(errors).toEqual([]);
});
