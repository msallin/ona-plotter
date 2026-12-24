// Route popup guards.
//
// Two behaviours pinned here:
//
// 1) Two-step delete confirm shows "Really?". A longer string such as
//    "Really delete?" changes the button width on first tap, which
//    bumps the surrounding popup layout under the helm's finger.
//
// 2) Tapping the active route's line opens a popup with Deactivate
//    / Edit / Delete. Without it the helm could only deactivate from
//    the bottom-bar Stop button or the right-click context menu, both
//    far from the line they are already pointing at.
//
// No SignalK server: the route, saved or active, is mocked (routeScene.js)
// and its line tapped where the engine draws it.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-popup.spec.js

import { test, expect, feature, EXPECTED_ENGINE, FEATURE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import {
    ROUTE, ROUTE_POPUP, expectActiveRoute, expectActiveRouteDimmed, mockRoute, openActiveRoutePopup, openChart,
    openSavedRoutePopup,
} from './routeScene.js';

test.describe('Route popups', () => {
    /** Answers the course DELETE when `release(ok)` is called; `asked`
     * resolves once it was sent. */
    async function holdCourseDelete(page) {
        const { promise: asked, resolve: ask } = Promise.withResolvers();
        const { promise: answer, resolve: release } = Promise.withResolvers();
        await page.route(/\/navigation\/course(\/activeRoute)?$/, async route => {
            if (route.request().method() !== 'DELETE') return route.fallback();
            ask();
            const ok = await answer;
            return route.fulfill({
                status: ok ? 200 : 500,
                contentType: 'application/json',
                headers: { 'access-control-allow-origin': '*' },
                body: JSON.stringify(ok ? { state: 'COMPLETED', statusCode: 200 } : { state: 'FAILED', statusCode: 500, message: 'no' }),
            });
        });
        return { asked, release };
    }

    test('saved route: delete asks "Really?" and the second tap deletes it', async ({ page }) => {
        await mockRoute(page, { active: false });
        const deletes = [];
        await page.route(new RegExp(`/resources/routes/${ROUTE.id}$`), route => {
            if (route.request().method() !== 'DELETE') return route.fallback();
            deletes.push(route.request().url());
            return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
        });
        await openChart(page);
        const popup = await openSavedRoutePopup(page);
        await expect(popup.locator('.route-popup-title')).toHaveText(ROUTE.name);

        const button = popup.locator('.route-delete-btn');
        await expect(button).toHaveText('Delete');
        await button.click();
        // Crux of the assertion: short label, no layout shift, nothing
        // sent yet.
        await expect(button).toHaveText('Really?');
        await expect(button).toHaveClass(/\bconfirming\b/);
        expect(deletes).toEqual([]);

        await button.click();
        await expect.poll(() => deletes.length).toBe(1);
        await expect(page.locator(ROUTE_POPUP)).toHaveCount(0);
    });

    test('active route line opens Deactivate / Edit / Delete popup', async ({ page }) => {
        await mockRoute(page);
        await openChart(page);
        await expectActiveRoute(page);
        const popup = await openActiveRoutePopup(page);
        await expect(popup.locator('.route-popup-title')).toHaveText(ROUTE.name);
        await expect(popup.locator('.route-popup-meta')).toContainText('active');
        await expect(popup.locator('.route-popup-actions button')).toHaveText(['Deactivate', 'Edit', 'Delete']);
    });

    test('Deactivate click closes popup and is single-tap (no two-step confirm)', async ({ page }) => {
        // Stop-the-active-course is non-destructive (the route resource
        // stays; only the SignalK course is cleared), so a two-step
        // confirm would be friction. Mirror behaviour pinned: click
        // closes the popup immediately, no "Really?" intermediate.
        // A regression that copy-pasted the delete two-step onto
        // Deactivate would surface here as the popup still being open
        // after the first click.
        await mockRoute(page);
        const { asked, release } = await holdCourseDelete(page);
        await openChart(page);
        await expectActiveRoute(page);
        const popup = await openActiveRoutePopup(page);
        const button = popup.locator('.route-deactivate-btn');
        // Single-tap label - not "Really?" or any confirming variant.
        await expect(button).toHaveText('Deactivate');
        await button.click();
        await expect(page.locator(ROUTE_POPUP)).toHaveCount(0);
        await asked;
        release(true);
    });

    test('stopping dims the route, and a refused stop restores it', async ({ page }) => {
        await mockRoute(page, { next: 2 });
        const { asked, release } = await holdCourseDelete(page);
        await openChart(page);
        await expectActiveRoute(page);
        await (await openActiveRoutePopup(page)).locator('.route-deactivate-btn').click();
        await asked;

        if (EXPECTED_ENGINE === ENGINE.gl) {
            await expect(page.locator(ROUTE_POPUP)).toHaveCount(0);
            await expectActiveRouteDimmed(page);
            release(false);
            await expectActiveRoute(page);
            return;
        }
        // On Leaflet the hit line (36 px) and the waypoint hit discs are
        // elements at opacity 0; the dim must not paint them in at 30 %,
        // nor the restore at 100 %. One hit line plus discs on WP 1 and
        // WP 3 (WP 2 has the destination marker).
        const leg = page.locator(feature(FEATURE.activeRouteLeg)).last();
        const expectTargetsInvisible = async () => {
            await expect(page.locator(feature(FEATURE.activeRouteHit))).toHaveCount(1);
            await expect(page.locator(feature(FEATURE.activeRouteHit))).toHaveAttribute('stroke-opacity', '0');
            const discs = page.locator(feature(FEATURE.activeRouteWpHit));
            await expect(discs).toHaveCount(2);
            for (const disc of await discs.all()) await expect(disc).toHaveAttribute('fill-opacity', '0');
        };
        await expect(leg).toHaveAttribute('stroke-opacity', '0.3');
        await expectTargetsInvisible();
        release(false);
        await expect(leg).toHaveAttribute('stroke-opacity', '0.8');
        await expectTargetsInvisible();
    });
});
