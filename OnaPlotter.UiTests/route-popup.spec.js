// The popup of a route, saved or followed, from a tap on its line: stopping
// it, refused and accepted, and deleting the saved one. What the popups offer
// and do is tested in C# (MapPopupHostTests).
//
// No SignalK server: the route is mocked (routeScene.js) and its line tapped
// where the chart draws it.
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test route-popup.spec.js

import { test, expect } from './fixtures.js';
import {
    ROUTE, ROUTE_POPUP, expectActiveRoute, expectActiveRouteDimmed, mockRoute, openActiveRoutePopup, openChart,
    openSavedRoutePopup,
} from './routeScene.js';
import { fulfillJson } from './helpers.js';
import { answerDialog, dialog } from './editScene.js';

test.describe('Route popups', () => {
    /** Holds each DELETE of the course; the function it returns waits for the
     * next one and returns what answers it, true to stop the course. */
    async function holdCourseDeletes(page) {
        const held = [];
        let stopped = false;
        await page.route(/\/navigation\/course(\/activeRoute)?$/, async route => {
            const method = route.request().method();
            if (method === 'GET' && stopped) return fulfillJson(route, 200, {});
            if (method !== 'DELETE') return route.fallback();
            const { promise: answer, resolve } = Promise.withResolvers();
            held.push(resolve);
            const ok = await answer;
            stopped = ok;
            return fulfillJson(route, ok ? 200 : 500,
                ok ? { state: 'COMPLETED', statusCode: 200 } : { state: 'FAILED', statusCode: 500, message: 'no' });
        });
        return async () => {
            await expect.poll(() => held.length, { message: 'a DELETE of the course' }).toBeGreaterThan(0);
            return held.shift();
        };
    }

    test('stopping dims the route, a refused stop restores it, and the saved route is deleted after the question', async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 500 .*\/navigation\/course/);
        const { send } = await mockRoute(page, { next: 2 });
        // Saved, it stays on the chart.
        await page.addInitScript(id => localStorage.setItem('ona.enabledRouteIds.v1', id), ROUTE.id);
        const nextDelete = await holdCourseDeletes(page);
        const deletes = [];
        await page.route(new RegExp(`/resources/routes/${ROUTE.id}$`), route => {
            if (route.request().method() !== 'DELETE') return route.fallback();
            deletes.push(route.request().url());
            return route.fulfill({ status: 200, contentType: 'application/json', body: '{"state":"COMPLETED","statusCode":200}' });
        });
        await openChart(page);
        await expectActiveRoute(page);
        const stop = async () => {
            await (await openActiveRoutePopup(page)).getByRole('button', { name: 'Stop navigation', exact: true }).click();
            const answer = await nextDelete();
            await expect(page.locator(ROUTE_POPUP)).toHaveCount(0);
            await expectActiveRouteDimmed(page);
            return answer;
        };

        (await stop())(false);
        await expectActiveRoute(page);
        (await stop())(true);
        // As a server tells of the course it cleared.
        send(['activeRoute', 'nextPoint'].map(leaf => ({ path: `navigation.course.${leaf}`, value: null })));
        await expect(page.locator('.route-panel')).toHaveCount(0);

        const popup = await openSavedRoutePopup(page);
        await expect(popup.locator('.route-popup-title')).toHaveText(ROUTE.name);
        const button = popup.getByRole('button', { name: 'Delete', exact: true });
        await expect(button).toHaveText('Delete');
        await button.click();
        await expect(dialog(page)).toContainText(`Delete route '${ROUTE.name}'?`);
        await answerDialog(page, 'Cancel');
        await expect(popup).toBeVisible();
        expect(deletes).toEqual([]);

        await button.click();
        await answerDialog(page, 'Delete');
        await expect.poll(() => deletes.length).toBe(1);
        await expect(page.locator(ROUTE_POPUP)).toHaveCount(0);
    });
});
