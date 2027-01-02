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
import { answerDialog } from './editScene.js';
import { screenPointOf, waitForMapReady } from './helpers.js';
import {
    LEG_START, ROUTE, ROUTE_POPUP, expectActiveRoute, mockRoute, openActiveRoutePopup, openChart, openSavedRoutePopup, viewRoute, waypointAt,
} from './routeScene.js';

const href = id => `/resources/routes/${id}`;

test('a press on a saved waypoint starts the route there, straight from the boat', async ({ page }) => {
    const { courseChanges } = await mockRoute(page, { active: false });
    await openChart(page);
    // Its line is there once the popup opens on it.
    await (await openSavedRoutePopup(page)).locator('.ona-popup-close-button').click();

    const { x, y } = await waypointAt(page, 2);
    await page.mouse.click(x, y, { button: 'right' });
    await page.locator('.ctx-menu-item:has-text("Navigate from WP 2")').click();

    await expect.poll(() => courseChanges.map(c => c.path)).toEqual(['activeRoute', 'restart']);
    expect(courseChanges[0].body).toMatchObject({ href: href(ROUTE.id), pointIndex: 1, reverse: false });
    await expect(page.locator('.toast-item', { hasText: 'from WP 2' })).toBeVisible();
});

test('the list of the points makes one the next', async ({ page }) => {
    const { pointIndexPuts } = await mockRoute(page);
    await openChart(page);
    await expectActiveRoute(page);
    await (await openActiveRoutePopup(page)).getByRole('button', { name: 'Points', exact: true }).click();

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

test.describe('on a phone', () => {
    test.use({ viewport: { width: 844, height: 390 }, hasTouch: true });

    /** Twelve waypoints with long names; the boat is near the seventh. */
    async function mockLongRoute(page, options) {
        const boat = { latitude: 48.121, longitude: 7.85 };
        const mocked = await mockRoute(page, { ...options, values: [{ path: 'navigation.position', value: boat }] });
        const route = mocked.routes[ROUTE.id] = structuredClone(mocked.routes[ROUTE.id]);
        route.name = 'Kieler Woche, from the lighthouse round Stollergrund and Schleimünde to the harbour';
        route.feature.geometry.coordinates = Array.from({ length: 12 }, (_, i) => [7.85, 48 + i * 0.02]);
        route.feature.properties.coordinatesMeta = Array.from({ length: 12 }, (_, i) => ({ name: `Stollergrund ${i + 1}` }));
        // Its position is live from the second fix on.
        await page.addInitScript(() => localStorage.setItem('ona.followBoat.v1', 'false'));
        return { ...mocked, fix: () => mocked.send([{ path: 'navigation.position', value: boat }]) };
    }

    const inside = (inner, outer) => inner.y >= outer.y - 1 && inner.y + inner.height <= outer.y + outer.height + 1
        && inner.x >= outer.x - 1 && inner.x + inner.width <= outer.x + outer.width + 1;

    test('held sideways, the active route\'s popup and the menu are in reach over the route card', async ({ page }) => {
        await mockLongRoute(page);
        await openChart(page);
        // Halfway between two waypoints: one of those asks to skip to it.
        const at = await screenPointOf(page, { latitude: 48.05, longitude: 7.85 });
        const popup = page.locator(ROUTE_POPUP);
        await expect.poll(async () => {
            if (await popup.isVisible()) return true;
            await page.mouse.click(at.x, at.y);
            return popup.waitFor({ state: 'visible', timeout: 3_000 }).then(() => true, () => false);
        }, { timeout: 30_000, message: 'the popup of the active route' }).toBe(true);

        await expect(page.locator('.route-panel')).toBeHidden();
        for (const button of await popup.locator('.item-actions button').all()) {
            await button.click({ trial: true });
            expect((await button.boundingBox()).height).toBeGreaterThanOrEqual(43.9);
        }
        await popup.locator('.ona-popup-close-button').click();
        await expect(page.locator('.route-panel')).toBeVisible();

        // The popup had the chart make room for it.
        await viewRoute(page);
        const wp = await screenPointOf(page, { latitude: 48.06, longitude: 7.85 });
        await page.mouse.click(wp.x, wp.y, { button: 'right' });
        const menu = page.locator('.map-context-menu');
        await expect(menu.locator('.ctx-menu-item', { hasText: 'Stop navigation' })).toBeVisible();
        const box = await menu.boundingBox();
        for (const item of await menu.locator('.ctx-menu-item').all())
            expect(inside(await item.boundingBox(), box), await item.textContent()).toBe(true);
    });

    test('the smallest phone tells the routes in Layers apart by name', async ({ page }) => {
        await page.setViewportSize({ width: 320, height: 568 });
        await mockLongRoute(page, { active: false });
        await openChart(page);
        await page.locator('.ctrl-btn', { hasText: 'Layers' }).click();
        await page.locator('.section-toggle', { hasText: 'Routes' }).click();
        const row = page.locator('.chart-item', { hasText: 'Kieler Woche' });
        const panel = await page.locator('.chart-panel').boundingBox();
        // Room for some twenty letters, and no button over them.
        const name = await row.locator('.chart-name').boundingBox();
        expect(name.width).toBeGreaterThan(150);
        expect(inside(name, panel)).toBe(true);
        for (const button of await row.locator('.item-actions button').all()) {
            const box = await button.boundingBox();
            expect(inside(box, panel)).toBe(true);
            expect(box.y).toBeGreaterThanOrEqual(name.y + name.height);
        }
    });

    test('a long route name leaves the route card\'s buttons and values on a tablet\'s chart', async ({ page }) => {
        await page.addInitScript(() => localStorage.setItem('ona.bigType.v1', 'true'));
        await page.setViewportSize({ width: 820, height: 1180 });
        const { send } = await mockLongRoute(page, { next: 6 });
        await openChart(page);
        const card = page.locator('.route-panel');
        const value = (leaf, v) => ({ path: `navigation.course.calcValues.${leaf}`, value: v });
        await expect(async () => {
            send([value('distance', 12345), value('bearingTrue', 2.1), value('crossTrackError', 296),
                value('velocityMadeGood', 5.5), value('timeToGo', 40000)]);
            await expect(card.locator('.route-info-item')).toHaveCount(6, { timeout: 500 });
        }).toPass();

        for (const width of [784, 820, 868, 1180]) {
            await page.setViewportSize({ width, height: 1180 });
            await expect.poll(async () => {
                const map = await page.locator('.map-container').boundingBox();
                const box = await card.boundingBox();
                const parts = await card.locator('button, .route-info-item').all();
                return Promise.all(parts.map(async p => {
                    const at = await p.boundingBox();
                    return inside(at, box) && inside(at, map);
                }));
            }, { message: `in the card and on the chart at ${width}` }).toEqual(Array(9).fill(true));
        }
    });

    test('the list of a saved route opens on the nearest waypoint, and Layers keeps a long name in its row', async ({ page }) => {
        const { fix } = await mockLongRoute(page, { active: false });
        await openChart(page);
        await page.locator('.ctrl-btn', { hasText: 'Layers' }).click();
        await page.locator('.section-toggle', { hasText: 'Routes' }).click();
        const row = page.locator('.chart-item', { hasText: 'Kieler Woche' });
        const panel = await page.locator('.chart-panel').boundingBox();
        expect(await row.locator('.chart-name').evaluate(e => e.getBoundingClientRect().right)).toBeLessThanOrEqual(panel.x + panel.width);
        for (const button of await row.locator('.item-actions button').all())
            expect((await button.boundingBox()).x + (await button.boundingBox()).width).toBeLessThanOrEqual(panel.x + panel.width);

        await expect(async () => {
            fix();
            await row.getByRole('button', { name: 'Points', exact: true }).click();
            await expect(page.locator('.route-point-mark-nearest')).toHaveCount(1, { timeout: 500 });
        }).toPass();
        const list = page.locator('.route-points-list');
        const nearest = list.locator('.route-point-row[aria-pressed="true"]');
        await expect(nearest).toContainText('nearest');
        await expect.poll(async () => inside(await nearest.boundingBox(), await list.boundingBox())).toBe(true);
        for (const target of await page.locator('.route-points-foot .map-btn, .route-points-list .route-point-row').all())
            expect((await target.boundingBox()).height).toBeGreaterThanOrEqual(43.9);
    });

    for (const bigType of [false, true]) {
        test(`a passage in statute miles fits the route card and the list of the smallest phone${bigType ? ', in Big screen mode' : ''}`, async ({ page }) => {
            await page.setViewportSize({ width: 320, height: 568 });
            await page.addInitScript(big => {
                localStorage.setItem('ona.units.v1', 'imperial-us');
                localStorage.setItem('ona.bigType.v1', String(big));
                localStorage.setItem('ona.followBoat.v1', 'false');
            }, bigType);
            const mocked = await mockRoute(page, { next: 3 });
            const route = mocked.routes[ROUTE.id] = structuredClone(mocked.routes[ROUTE.id]);
            // To the Caribbean; the first waypoint is in view, so Layers lists it.
            route.feature.geometry.coordinates = Array.from({ length: 12 }, (_, i) => [7.86 - i * 6, 48.05 - i * 1.5]);
            await openChart(page);

            const value = (leaf, v) => ({ path: `navigation.course.calcValues.${leaf}`, value: v });
            const sail = () => mocked.send([
                { path: 'navigation.position', value: { latitude: 46, longitude: 0 } }, { path: 'navigation.speedOverGround', value: 3.1 },
                value('distance', 1_987_654), value('bearingTrue', 2.1), value('crossTrackError', 18_520), value('velocityMadeGood', 5.5),
                value('timeToGo', 400_000), value('route.distance', 5_400_000), value('route.timeToGo', 1_700_000),
            ]);
            const card = page.locator('.route-panel');
            await expect(async () => {
                sail();
                await expect(card).toContainText('1235.1mi', { timeout: 500 });
                await expect(card).toContainText('11.51miSTBD', { timeout: 500 });
            }).toPass();
            // No text of the card leaves it or goes under a button.
            expect(await card.evaluate(c => {
                const box = c.getBoundingClientRect();
                const buttons = [...c.querySelectorAll('.route-wp-step-btn')].map(b => b.getBoundingClientRect());
                return [...c.querySelectorAll('.route-info-item, .route-total-value')].filter(e => {
                    const text = document.createRange();
                    text.selectNodeContents(e);
                    const t = text.getBoundingClientRect();
                    return t.width > 0 && (t.left < box.left || t.right > box.right
                        || buttons.some(b => t.left < b.right && t.right > b.left && t.top < b.bottom && t.bottom > b.top));
                }).map(e => e.textContent.trim());
            })).toEqual([]);

            await page.locator('.ctrl-btn', { hasText: 'Layers' }).click();
            await page.locator('.section-toggle', { hasText: 'Routes' }).click();
            await page.locator('.chart-panel').getByRole('button', { name: 'Points', exact: true }).click();
            const next = page.locator('.route-point-next');
            await expect(async () => {
                sail();
                await expect(next).toContainText('1235.1', { timeout: 500 });
                await expect(next).toContainText('111h06', { timeout: 500 });
            }).toPass();
            // Each figure in its column.
            expect(await page.locator('.route-points-card').evaluate(c => [...c.querySelectorAll('.route-points-list .route-point-row > span:not(.route-point-name)')]
                .filter(s => {
                    const text = document.createRange();
                    text.selectNodeContents(s);
                    return s.getClientRects().length > 0 && text.getBoundingClientRect().width > s.getBoundingClientRect().width + 0.5;
                }).map(s => s.textContent))).toEqual([]);
        });
    }
});

test('Navigate on the Resources page opens the chart and sets the course once, not again on a reload', async ({ page }) => {
    const { courseChanges } = await mockRoute(page, { active: false });
    await page.goto('resources');
    await page.getByRole('row', { name: ROUTE.name }).getByRole('button', { name: 'Navigate' }).click();

    await expect.poll(() => courseChanges.map(c => c.path)).toContain('activeRoute');
    await expectActiveRoute(page);
    await page.reload();
    await waitForMapReady(page);
    await viewRoute(page);
    await expectActiveRoute(page);

    expect(courseChanges.filter(c => c.path === 'activeRoute').map(c => c.body.href)).toEqual([href(ROUTE.id)]);
});

test('Navigate on the Resources page asks before it replaces a running course', async ({ page }) => {
    const { courseChanges, pointIndexPuts, routes } = await mockRoute(page);
    routes['def-456'] = { ...routes[ROUTE.id], name: 'Harbour run' };
    await page.goto('resources');
    await page.getByRole('row', { name: 'Harbour run' }).getByRole('button', { name: 'Navigate' }).click();

    const question = page.locator('.confirm-dialog');
    await expect(question).toContainText(`Replace active course '${ROUTE.name}' with 'Harbour run'?`);
    await page.waitForTimeout(1000);
    await expect(question).toBeVisible();
    expect(courseChanges).toEqual([]);

    await answerDialog(page, 'Replace');

    await expect.poll(() => courseChanges.map(c => c.body.href)).toEqual([href('def-456')]);
    expect(pointIndexPuts).toEqual([]);
});
