// Make a waypoint of the active route the next one, with real presses on
// the chart: a tap can land by accident and asks first, the menu of a
// right-click commits at once and offers Undo. What a press lands on and
// everything else the page does with it is tested in C#
// (MapPageNextWaypointTests, ActiveRouteWaypointHitTests, RouteLayerTests).
//
// No SignalK server: the WS, the course seed, the route resource and the
// pointIndex PUT are all mocked (routeScene.js). WP 1 is next.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-wp-next.spec.js

import { test, expect } from './fixtures.js';
import { expectActiveRoute, mockRoute, openChart, waypointAt } from './routeScene.js';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

test('a tap on a waypoint asks before it is made next, the menu does it at once and offers Undo', async ({ page }) => {
    const { pointIndexPuts } = await mockRoute(page);
    await openChart(page);
    await expectActiveRoute(page);
    const { x, y } = await waypointAt(page, 3);

    // The dot is 5 px; its target is a finger's size.
    await page.mouse.click(x + 14, y);
    const dialog = page.locator('.confirm-dialog');
    await expect(dialog).toContainText('waypoint 3');
    await dialog.locator('button:has-text("Cancel")').click();
    await expect(dialog).toHaveCount(0);
    expect(pointIndexPuts).toEqual([]);

    await page.mouse.click(x, y, { button: 'right' });
    await page.locator('.ctx-menu-item:has-text("Make WP 3 next")').click();
    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }]);
    await expect(page.locator('.map-context-menu')).toHaveCount(0);
    await expect(dialog).toHaveCount(0);

    // Undo puts the boat back on the leg it was on (WP 1).
    await page.locator('.toast-item', { hasText: 'Skipped to WP 3' }).locator('.toast-action:has-text("Undo")').click();
    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }, { value: 0 }]);
});
