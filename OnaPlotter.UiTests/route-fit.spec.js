// A route opened from the Resources page (map?focus=route:<id>) is fitted
// into the part of the chart the HUD leaves free: every waypoint is seen,
// none under a card or the control bar.
//
// No SignalK server: the route is mocked (routeScene.js) and its waypoints
// found where the chart draws them.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-fit.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { waitForMapReady } from './helpers.js';
import { ROUTE, mockRoute, waypointAt } from './routeScene.js';

// A desktop, and a phone on its side: little is free above the control bar.
for (const [width, height] of [[1280, 800], [852, 393]]) {
    test(`a focused route lies clear of the HUD at ${width}x${height}`, async ({ page, browserName }) => {
        // WebKit looks at the tighter of the two.
        if (width > 852) chromiumOnly(browserName, SHORT_RUN);
        await page.setViewportSize({ width, height });
        await mockRoute(page, { active: false });
        await page.goto(`map?focus=route:${ROUTE.id}`);
        await waitForMapReady(page);

        // Per waypoint: how far it is from the first, and whether the chart is
        // what a tap on it reaches.
        const seen = async () => {
            const points = await Promise.all(ROUTE.points.map((_, i) => waypointAt(page, i + 1)));
            const onChart = await page.evaluate(ps =>
                ps.map(p => !!document.elementFromPoint(p.x, p.y)?.closest('.map-viewport')), points);
            return { onChart, length: Math.hypot(points[2].x - points[0].x, points[2].y - points[0].y) };
        };
        // At the fit's zoom, else every point of the world is on the chart.
        await expect.poll(async () => (await seen()).length, { timeout: 15_000 }).toBeGreaterThan(height / 5);
        await expect.poll(async () => (await seen()).onChart).toEqual([true, true, true]);
    });
}
