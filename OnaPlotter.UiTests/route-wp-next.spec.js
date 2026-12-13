// Make a waypoint of the active route the next one.
//
// Two gestures re-route onto a waypoint:
//   - long-press / right-click it and pick "Make WP N next" from the
//     chart menu: a deliberate two-step choice, so it commits at once
//     and the toast offers Undo;
//   - tap it: a single tap can land by accident mid-passage, so it asks
//     first.
// Each waypoint but the next carries an invisible hit disc
// (path.route-wp-hit, up to 18 px, smaller where waypoints crowd) over
// its 3-5 px dot; the pulsing next waypoint is
// never offered. In measure mode a tap on a disc drops a measure point
// instead of re-routing.
//
// No SignalK server: the WS, the course seed, the route resource and the
// pointIndex PUT are all mocked (same scaffold as active-route-nav.spec.js).
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-wp-next.spec.js --project=chromium

import { test, expect } from '@playwright/test';

const ROUTE_ID = 'abc-123';
const ROUTE_HREF = `/resources/routes/${ROUTE_ID}`;
const COURSE_BODY = JSON.stringify({
    activeRoute: {
        href: ROUTE_HREF,
        name: 'Test Passage',
        pointIndex: 0,
        pointTotal: 3
    },
    nextPoint: {
        type: 'RoutePoint',
        position: { latitude: 48.0, longitude: 7.85 }
    },
    previousPoint: {
        type: 'VesselPosition',
        position: { latitude: 47.98, longitude: 7.84 }
    }
});
const ROUTE_BODY = JSON.stringify({
    feature: {
        type: 'Feature',
        geometry: {
            type: 'LineString',
            coordinates: [[7.85, 48.0], [7.86, 48.05], [7.87, 48.10]]
        },
        properties: { name: 'Test Passage' }
    }
});

const HIT_DISCS = '.leaflet-overlay-pane path.route-wp-hit';

/** Page-pixel centre of an element's bounding box. */
async function centreOf(locator) {
    const box = await locator.boundingBox();
    if (!box) throw new Error('element not laid out');
    return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

test.describe('Make a waypoint of the active route next', () => {
    // Same reason as active-route-nav.spec.js: WebKit's Blazor WASM
    // HttpClient fails on Playwright's fulfilled course seed, so the
    // route never draws and every assertion would be vacuous.
    test.skip(({ browserName }) => browserName === 'webkit',
        'Playwright route fulfilment + Blazor WASM HttpClient race on WebKit');

    /** Bodies of every PUT to .../activeRoute/pointIndex, in order. */
    let pointIndexPuts;

    test.beforeEach(async ({ page }) => {
        pointIndexPuts = [];
        await page.addInitScript(() => {
            localStorage.setItem('ona.hints.welcome.v1.dismissed', '1');
            localStorage.setItem('ona.hints.mapLongPress.dismissed', '1');
        });
        await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
            ws.onMessage(() => {});
        });
        // Catch-all first: Playwright matches routes in reverse order, so
        // the specific routes below win.
        await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => {
            route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
        });
        await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => {
            route.fulfill({ status: 200, contentType: 'application/json', body: COURSE_BODY });
        });
        await page.route(new RegExp(`/signalk/v[12]/api/resources/routes/${ROUTE_ID}\\b.*`), route => {
            route.fulfill({ status: 200, contentType: 'application/json', body: ROUTE_BODY });
        });
        await page.route(/\/navigation\/course\/activeRoute\/pointIndex$/, route => {
            pointIndexPuts.push(route.request().postDataJSON());
            route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
        });

        await page.goto('/map');
        await page.waitForSelector('.leaflet-container', { timeout: 15000 });
        // WP 1 is next (the pulse); WP 2 and WP 3 carry hit discs.
        await expect(page.locator(HIT_DISCS)).toHaveCount(2, { timeout: 15000 });
        await page.evaluate(async () => {
            const mod = await import('/_content/OnaPlotter/js/leafletInterop.js')
                .catch(() => import('/js/leafletInterop.js'));
            mod.fitBounds(47.95, 7.8, 48.15, 7.9);
        });
        // Let the fit settle so the disc positions are final.
        await expect.poll(async () => {
            const a = await page.locator(HIT_DISCS).last().boundingBox();
            await page.waitForTimeout(100);
            const b = await page.locator(HIT_DISCS).last().boundingBox();
            return a && b && a.x === b.x && a.y === b.y;
        }).toBe(true);
    });

    test('right-click on WP 3 offers "Make WP 3 next", which commits without a confirm and offers Undo', async ({ page }) => {
        const { x, y } = await centreOf(page.locator(HIT_DISCS).last());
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
        const box = await page.locator('#mapDiv.leaflet-container').boundingBox();
        await page.mouse.click(box.x + box.width * 0.25, box.y + box.height * 0.35, { button: 'right' });

        await expect(page.locator('.map-context-menu')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Create Waypoint")')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Make WP")')).toHaveCount(0);
    });

    test('right-click on the next waypoint offers no "Make WP" item', async ({ page }) => {
        const { x, y } = await centreOf(page.locator('.active-wp-icon'));
        await page.mouse.click(x, y, { button: 'right' });

        await expect(page.locator('.map-context-menu')).toBeVisible();
        await expect(page.locator('.ctx-menu-item:has-text("Make WP")')).toHaveCount(0);
    });

    test('a tap on a waypoint still asks before skipping', async ({ page }) => {
        const { x, y } = await centreOf(page.locator(HIT_DISCS).last());
        await page.mouse.click(x, y);

        const dialog = page.locator('.confirm-dialog');
        await expect(dialog).toBeVisible();
        await expect(dialog).toContainText('waypoint 3');
        await dialog.locator('button:has-text("Cancel")').click();
        await expect(dialog).toHaveCount(0);
        expect(pointIndexPuts).toEqual([]);
    });

    test('a tap 14 px off a waypoint still lands on its disc', async ({ page }) => {
        // The dot is 5 px; the disc makes a finger-sized target.
        const { x, y } = await centreOf(page.locator(HIT_DISCS).last());
        await page.mouse.click(x + 14, y);

        await expect(page.locator('.confirm-dialog')).toContainText('waypoint 3');
    });

    test('a tap on the line between two waypoints opens the route popup, not the skip', async ({ page }) => {
        // The discs stay within the hit line's half-width, so the line
        // between waypoints keeps its Deactivate / Edit / Delete popup.
        const a = await centreOf(page.locator(HIT_DISCS).first());
        const b = await centreOf(page.locator(HIT_DISCS).last());
        await page.mouse.click((a.x + b.x) / 2, (a.y + b.y) / 2);

        await expect(page.locator('.route-popup .route-deactivate-btn')).toBeVisible();
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
    });

    test('zoomed out on a dense route, the line between waypoints still opens the route popup', async ({ page }) => {
        // ~15 px between waypoints: full-size discs would tile the line,
        // so they shrink to the dot and leave the leg to the hit line.
        await page.evaluate(async () => {
            const mod = await import('/_content/OnaPlotter/js/leafletInterop.js')
                .catch(() => import('/js/leafletInterop.js'));
            mod.fitBounds(47.0, 7.0, 49.0, 8.7);
        });
        await expect.poll(async () => {
            const box = await page.locator(HIT_DISCS).last().boundingBox();
            return box ? box.width : 0;
        }).toBeLessThan(16);
        const a = await centreOf(page.locator(HIT_DISCS).first());
        const b = await centreOf(page.locator(HIT_DISCS).last());
        expect(Math.hypot(b.x - a.x, b.y - a.y)).toBeLessThan(36);
        await page.mouse.click((a.x + b.x) / 2, (a.y + b.y) / 2);

        await expect(page.locator('.route-popup .route-deactivate-btn')).toBeVisible();
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
    });

    test('in measure mode a tap on a waypoint adds a measure point instead of skipping', async ({ page }) => {
        await page.evaluate(async () => {
            const mod = await import('/_content/OnaPlotter/js/leafletInterop.js')
                .catch(() => import('/js/leafletInterop.js'));
            mod.setMeasureMode(true);
        });
        const before = await page.locator('.ona-measure-dot').count();

        const { x, y } = await centreOf(page.locator(HIT_DISCS).last());
        await page.mouse.click(x, y);

        await expect(page.locator('.ona-measure-dot')).toHaveCount(before + 1);
        await expect(page.locator('.confirm-dialog')).toHaveCount(0);
        expect(pointIndexPuts).toEqual([]);
    });
});
