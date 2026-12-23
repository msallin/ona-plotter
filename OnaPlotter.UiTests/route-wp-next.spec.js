// Make a waypoint of the active route the next one.
//
// Two gestures re-route onto a waypoint:
//   - long-press / right-click it and pick "Make WP N next" from the
//     chart menu: a deliberate two-step choice, so it commits at once
//     and the toast offers Undo;
//   - tap it: a single tap can land by accident mid-passage, so it asks
//     first.
// Each waypoint but the next takes a tap up to 18 px off its 3-5 px dot,
// less where waypoints crowd; the pulsing next waypoint is never offered.
// In measure mode a tap on a waypoint drops a measure point instead of
// re-routing.
//
// No SignalK server: the WS, the course seed, the route resource and the
// pointIndex PUT are all mocked (routeScene.js). WP 1 is next.
//
// A route followed in reverse counts from its last stored point, on the
// chart, in the HUD and in what goes to the server.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-wp-next.spec.js

import { test, expect } from './fixtures.js';
import { darkChart, expectRuler, measureButton } from './editScene.js';
import {
    ROUTE, ROUTE_POPUP, expectActiveRoute, legAt, mockRoute, openChart, viewRoute, waypointAt,
} from './routeScene.js';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

test.describe('Make a waypoint of the active route next', () => {
    /** Bodies of every PUT to .../activeRoute/pointIndex, in order. */
    let pointIndexPuts;
    /** Another plotter changes the course. */
    let follow;

    test.beforeEach(async ({ page }) => {
        ({ pointIndexPuts, follow } = await mockRoute(page));
        await openChart(page);
        await expectActiveRoute(page);
    });

    test('right-click on WP 3 offers "Make WP 3 next", which commits without a confirm and offers Undo', async ({ page }) => {
        const { x, y } = await waypointAt(page, 3);
        await page.mouse.click(x, y, { button: 'right' });

        const item = page.locator('.ctx-menu-item:has-text("Make WP 3 next")');
        await expect(item).toBeVisible();
        await item.click();

        await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }]);
        await expect(page.locator('.map-context-menu')).toHaveCount(0);
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);

        // Undo puts the boat back on the leg it was on (WP 1).
        const toast = page.locator('.toast-item', { hasText: 'Skipped to WP 3' });
        await expect(toast).toBeVisible();
        await toast.locator('.toast-action:has-text("Undo")').click();
        await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }, { value: 0 }]);
    });

    test('right-click away from the route offers no "Make WP" item', async ({ page }) => {
        // A quarter in from the left, a third down: open chart, clear of
        // the HUD cards in the corners and of the route near the centre.
        const box = await page.locator('[data-ona-map]').boundingBox();
        await page.mouse.click(box.x + box.width * 0.25, box.y + box.height * 0.35, { button: 'right' });

        await expect(page.locator('.map-context-menu')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Create Waypoint")')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Make WP")')).toHaveCount(0);
    });

    test('right-click on the next waypoint offers no "Make WP" item', async ({ page }) => {
        const { x, y } = await waypointAt(page, 1);
        await page.mouse.click(x, y, { button: 'right' });

        await expect(page.locator('.map-context-menu')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Make WP")')).toHaveCount(0);
    });

    test('a tap on a waypoint still asks before skipping', async ({ page }) => {
        const { x, y } = await waypointAt(page, 3);
        await page.mouse.click(x, y);

        const dialog = page.locator('.confirm-dialog');
        await expect(dialog).toBeVisible();
        await expect(dialog).toContainText('waypoint 3');
        await dialog.locator('button:has-text("Cancel")').click();
        await expect(dialog).toHaveCount(0);
        expect(pointIndexPuts).toEqual([]);
    });

    test('a route turned round while the skip is asked about is left alone', async ({ page }) => {
        const { x, y } = await waypointAt(page, 3);
        await page.mouse.click(x, y);
        const dialog = page.locator('.confirm-dialog');
        await expect(dialog).toContainText('waypoint 3');

        // WP 3 is the first stored point now.
        follow({ next: 1, reverse: true });
        await dialog.locator('.confirm-btn:not(.confirm-btn-cancel)').click();

        await expect(page.locator('.toast-item', { hasText: 'Skip to WP 3 failed: the course has changed' })).toBeVisible();
        expect(pointIndexPuts).toEqual([]);
    });

    test('the arrows of the route card step one waypoint and stop at the ends', async ({ page }) => {
        const previous = page.locator('.route-wp-step-btn[aria-label="Previous waypoint"]');
        const next = page.locator('.route-wp-step-btn[aria-label="Next waypoint"]');
        await expect(previous).toBeDisabled();
        await next.click();
        await expect.poll(() => pointIndexPuts).toEqual([{ value: 1 }]);
        await expect(previous).toBeEnabled();
        await next.click();
        await expect.poll(() => pointIndexPuts).toEqual([{ value: 1 }, { value: 2 }]);
        await expect(next).toBeDisabled();
        await previous.click();
        await expect.poll(() => pointIndexPuts).toEqual([{ value: 1 }, { value: 2 }, { value: 1 }]);
    });

    test('a tap 14 px off a waypoint still lands on it', async ({ page }) => {
        // The dot is 5 px; its target is a finger's size.
        const { x, y } = await waypointAt(page, 3);
        await page.mouse.click(x + 14, y);

        await expect(page.locator('.confirm-dialog')).toContainText('waypoint 3');
    });

    test('a tap on the line between two waypoints opens the route popup, not the skip', async ({ page }) => {
        // A waypoint's target stays within the line's half-width, so the
        // line between waypoints keeps its Deactivate / Edit / Delete popup.
        const { x, y } = await legAt(page, 2);
        await page.mouse.click(x, y);

        await expect(page.locator(`${ROUTE_POPUP} .route-deactivate-btn`)).toBeVisible();
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
    });

    test('zoomed out on a dense route, the line between waypoints still opens the route popup', async ({ page }) => {
        // 14 px between waypoints: full-size targets would tile the line,
        // so they shrink to the dot and leave the leg to the line.
        await viewRoute(page, 8);
        const [a, b] = [await waypointAt(page, 2), await waypointAt(page, 3)];
        expect(Math.hypot(b.x - a.x, b.y - a.y)).toBeLessThan(18);
        const { x, y } = await legAt(page, 2);
        await page.mouse.click(x, y);

        await expect(page.locator(`${ROUTE_POPUP} .route-deactivate-btn`)).toBeVisible();
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
    });

    test('in measure mode a tap on a waypoint adds a measure point instead of skipping', async ({ page }) => {
        // Loaded again, on a chart the ruler stands out from.
        await darkChart(page);
        await openChart(page);
        await expectActiveRoute(page);
        await measureButton(page).click();

        const { x, y } = await waypointAt(page, 3);
        await page.mouse.click(x, y);

        await expectRuler(page, [ROUTE.points[2]]);
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
        expect(pointIndexPuts).toEqual([]);
    });
});

test('a route followed in reverse counts from its end, on the chart, in the HUD and for the server', async ({ page }) => {
    const { pointIndexPuts } = await mockRoute(page, { reverse: true });
    // Only the big HUD tells the waypoint's number.
    await page.addInitScript(() => localStorage.setItem('ona.bigType.v1', 'true'));
    await openChart(page);
    await expectActiveRoute(page);
    const progress = page.locator('.hud-card-progress');
    const makeNext = page.locator('.ctx-menu-item:has-text("Make WP")');
    const pressStored = async n => {
        const { x, y } = await waypointAt(page, n);
        await page.mouse.click(x, y, { button: 'right' });
        await expect(page.locator('.map-context-menu')).toBeVisible();
    };
    // The menu can lie over the next waypoint and take its press, so wait
    // until it is gone.
    const closeMenu = async () => {
        await page.keyboard.press('Escape');
        await expect(page.locator('.map-context-menu')).toHaveCount(0);
    };
    await expect(progress).toHaveText('WP 1 of 3');

    // The last stored point is the next one, the first the destination.
    await pressStored(3);
    await expect(makeNext).toHaveCount(0);
    await closeMenu();
    await pressStored(1);
    await expect(makeNext).toHaveText(/Make WP 3 next/);
    await makeNext.click();
    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }]);
    await expect(progress).toHaveText('WP 3 of 3');

    // The chart follows: the destination is next now, the point before it is not.
    await pressStored(1);
    await expect(makeNext).toHaveCount(0);
    await closeMenu();
    await pressStored(2);
    await expect(makeNext).toHaveText(/Make WP 2 next/);
    await makeNext.click();
    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }, { value: 1 }]);
    await expect(progress).toHaveText('WP 2 of 3');

    // At once: the toast stays for a few seconds only.
    await page.locator('.toast-item', { hasText: 'Back to WP 2' }).locator('.toast-action:has-text("Undo")').click();
    await expect.poll(() => pointIndexPuts).toEqual([{ value: 2 }, { value: 1 }, { value: 2 }]);
    await expect(progress).toHaveText('WP 3 of 3');
});
