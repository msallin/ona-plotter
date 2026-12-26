// Following a route from any waypoint on and no further than any other, with
// real presses on the chart. What is asked of the server when, and what each
// failure leaves, is tested in C# (RouteStartTests, RouteEndFlowTests,
// MapPageRouteFollowingTests).
//
// No SignalK server: the course and the routes are mocked and keep what they
// are given (routeScene.js).
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-following.spec.js

import { test, expect } from './fixtures.js';
import {
    LEG_START, ROUTE, expectActiveRoute, mockRoute, openActiveRoutePopup, openChart, openSavedRoutePopup, waypointAt,
} from './routeScene.js';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

const href = id => `/resources/routes/${id}`;

test('a press on a saved waypoint starts the route there, straight from the boat', async ({ page }) => {
    const { courseChanges } = await mockRoute(page, { active: false });
    await openChart(page);
    // Its line is there once the popup opens on it.
    await (await openSavedRoutePopup(page)).locator('.ona-popup-close-button').click();

    const { x, y } = await waypointAt(page, 2);
    await page.mouse.click(x, y, { button: 'right' });
    await page.locator('.ctx-menu-item:has-text("Start route here (WP 2)")').click();

    await expect.poll(() => courseChanges.map(c => c.path)).toEqual(['activeRoute', 'restart']);
    expect(courseChanges[0].body).toMatchObject({ href: href(ROUTE.id), pointIndex: 1, reverse: false });
    await expect(page.locator('.toast-item', { hasText: 'from WP 2' })).toBeVisible();
});

test('the list of the points makes one the next', async ({ page }) => {
    const { pointIndexPuts } = await mockRoute(page);
    await openChart(page);
    await expectActiveRoute(page);
    await (await openActiveRoutePopup(page)).locator('.route-points-btn').click();

    const list = page.getByRole('dialog', { name: 'Route points' });
    await expect(list.locator('.route-points-list .route-point-row')).toHaveCount(3);
    await list.locator('.route-points-list .route-point-row').nth(2).click();
    await list.getByRole('button', { name: 'Make WP 3 next' }).click();

    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }]);
    await expect(list).toHaveCount(0);
});

test('End route here follows a copy that ends there, and leaves the stored route', async ({ page }) => {
    const { courseChanges, routes } = await mockRoute(page, { next: 2 });
    const stored = JSON.stringify(routes[ROUTE.id]);
    await openChart(page);
    await expectActiveRoute(page);

    const { x, y } = await waypointAt(page, 2);
    await page.mouse.click(x, y, { button: 'right' });
    await page.locator('.ctx-menu-item:has-text("End route here (WP 2)")').click();

    await expect(page.locator('.toast-item', { hasText: 'The route ends at WP 2 now' })).toBeVisible();
    const [copyId, ...others] = Object.keys(routes).filter(id => id !== ROUTE.id);
    expect(others).toEqual([]);
    expect(courseChanges).toEqual([{ path: 'activeRoute', body: { href: href(copyId), pointIndex: 1, reverse: false } }]);
    // The leg starts where it did, in place of the waypoint passed, and goes on
    // to the same one with the same number.
    const copy = routes[copyId];
    expect(copy.name).toBe(`${ROUTE.name} → WP 2`);
    expect(copy.feature.geometry.coordinates).toEqual([LEG_START, ROUTE.points[1]].map(p => [p.longitude, p.latitude]));
    // Freeboard would delete its own user's route for one more with its mark.
    expect(copy.feature.properties).not.toHaveProperty('temporary');
    expect(copy.feature.properties.onaPlotter).toMatchObject({ copyOf: ROUTE.name });
    expect(JSON.stringify(routes[ROUTE.id])).toBe(stored);
});
