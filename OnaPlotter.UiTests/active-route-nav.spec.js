// Active-route navigate-back guard.
//
// With a route active and an anchor down, navigating to Dashboard and
// back to /map must not deactivate the route on the SignalK server
// (other plotters would lose it too). Map state is per-mount, so any
// "fresh anchor drop" detection on mount would misread each
// navigate-back with both states already active on the server and
// DELETE the course. Only the manual Anchor button clears the course,
// when the helm taps it explicitly.
//
// This spec mocks both an active anchor (via a WebSocket delta on
// connect) and an active course (via the v2 navigation/course REST
// seed; routeScene.js), then asserts that:
//   1. The active route draws on first mount.
//   2. After Map -> Dashboard -> Map, no DELETE was issued against
//      /v2/api/vessels/self/navigation/course.
//   3. The active route is still drawn on the second mount.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test active-route-nav.spec.js

import { test, expect, feature, EXPECTED_ENGINE, FEATURE, MAP_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { withMapEngine } from './mapEngine.js';
import { waitForMapReady } from './helpers.js';
import { ROUTE, expectActiveRoute, mockRoute, openChart, viewRoute } from './routeScene.js';

// An anchor already down, as signalk-anchoralarm-plugin sends it.
const ANCHOR = [
    { path: 'navigation.anchor.position', value: ROUTE.points[0] },
    { path: 'navigation.anchor.maxRadius', value: 30 },
];

test.describe('Active route survives page navigation', () => {
    test.beforeEach(({ page }) => mockRoute(page, { values: ANCHOR }));

    /** The route is drawn and the page knows the anchor is down. Without
     * the anchor the DELETE check would pass for the wrong reason: no
     * anchor, no auto-clear path. */
    async function expectRouteAndAnchor(page) {
        await expectActiveRoute(page);
        await expect(page.locator('.map-container')).not.toHaveAttribute('data-anchor-state', 'none');
        // On Leaflet the ring is an element too (Engine A's is pixels:
        // anchor-gl.spec.js).
        if (EXPECTED_ENGINE === ENGINE.leaflet) {
            await expect(page.locator(feature(FEATURE.anchorRing))).toHaveCount(1);
        }
    }

    test('active route + anchor coexist on first mount', async ({ page }) => {
        // Sanity: the bug only matters because both states can land
        // simultaneously. Pin the happy path before we exercise the
        // navigation flow.
        await openChart(page);
        await expectRouteAndAnchor(page);
    });

    test('navigate Map -> Dashboard -> Map does not DELETE the course', async ({ page, baseURL }) => {
        // Track every DELETE the page sends to the SK course endpoint.
        // None may fire on Map mount while both anchor + course are
        // active server-side.
        const courseDeletes = [];
        page.on('request', req => {
            if (req.method() === 'DELETE'
                && /\/signalk\/v\d+\/api\/vessels\/self\/navigation\/course/.test(req.url())) {
                courseDeletes.push(req.url());
            }
        });

        await openChart(page);
        await expectRouteAndAnchor(page);

        await page.click('a[title="Dashboard"]');
        await page.waitForURL(url => !url.pathname.endsWith('/map'), { timeout: 5000 });

        // The Chart link carries no engine override, so with one the app
        // is sent to the same address with it; the page mounts anew
        // without a reload either way.
        if (MAP_ENGINE) {
            await page.evaluate(url => window.Blazor.navigateTo(url), withMapEngine('map', baseURL, MAP_ENGINE));
        } else {
            await page.click('a[title="Chart"]');
        }
        await page.waitForURL(url => url.pathname.endsWith('/map'), { timeout: 5000 });
        await waitForMapReady(page);
        await viewRoute(page);
        await expectRouteAndAnchor(page);

        // The crux of the regression test: nothing in the navigate-
        // back flow should issue a DELETE against the course endpoint.
        // The manual Anchor button is the only legitimate path for the
        // auto-clear, and we never touched it in this scenario.
        expect(courseDeletes).toEqual([]);
    });
});
